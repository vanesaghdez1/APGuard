using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using APGuard.Core.Domain;
using APGuard.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace APGuard.Infrastructure.Export;

public class QuickBooksOptions
{
    /// <summary>"sandbox" or "production".</summary>
    public string Environment { get; set; } = "sandbox";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string RealmId { get; set; } = "";
    /// <summary>Initial refresh token from the Intuit OAuth playground. Rotated tokens are kept in ap.IntegrationSettings.</summary>
    public string RefreshToken { get; set; } = "";
    /// <summary>QuickBooks expense account the bill lines are booked to.</summary>
    public string ExpenseAccountId { get; set; } = "";
    /// <summary>Optional account for the tax line; defaults to the expense account.</summary>
    public string? TaxAccountId { get; set; }
    /// <summary>Vendor tax id → QuickBooks Vendor Id. Unmapped vendors are looked up by display name.</summary>
    public Dictionary<string, string> VendorMap { get; set; } = [];
    public int MinorVersion { get; set; } = 75;

    public string ApiBase => Environment.Equals("production", StringComparison.OrdinalIgnoreCase)
        ? "https://quickbooks.api.intuit.com"
        : "https://sandbox-quickbooks.api.intuit.com";

    public const string TokenUrl = "https://oauth.platform.intuit.com/oauth2/v1/tokens/bearer";
}

/// <summary>Access tokens live for an hour; cache them across requests.</summary>
public class QuickBooksTokenCache
{
    public string? AccessToken;
    public DateTime ExpiresAt;
    public readonly SemaphoreSlim Lock = new(1, 1);
}

/// <summary>Creates a Bill in QuickBooks Online for each approved invoice.</summary>
public class QuickBooksExporter(
    HttpClient http, IOptions<QuickBooksOptions> options, QuickBooksTokenCache cache, ApGuardDbContext db)
    : IAccountingExporter
{
    private const string RefreshTokenKey = "quickbooks.refresh_token";
    public string Name => "QuickBooks";

    public async Task<string> ExportAsync(Invoice inv, Vendor? vendor, CancellationToken ct = default)
    {
        var o = options.Value;
        if (string.IsNullOrEmpty(o.RealmId) || string.IsNullOrEmpty(o.ExpenseAccountId))
            throw new ExportException("QuickBooks:RealmId and QuickBooks:ExpenseAccountId must be configured.");

        var vendorId = await ResolveVendorIdAsync(inv, vendor, ct);
        var bill = BuildBill(inv, vendorId, o);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{o.ApiBase}/v3/company/{o.RealmId}/bill?minorversion={o.MinorVersion}")
        {
            Content = new StringContent(bill.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var res = await SendAsync(req, ct);
        var id = res["Bill"]?["Id"]?.GetValue<string>() ?? throw new ExportException("QuickBooks response had no Bill.Id.");
        return $"Bill {id}";
    }

    /// <summary>Bill payload: one expense line per invoice line, plus tax, so the bill total equals the invoice total.</summary>
    internal static JsonObject BuildBill(Invoice inv, string vendorId, QuickBooksOptions o)
    {
        var lines = new JsonArray();
        foreach (var l in inv.Lines)
            lines.Add(ExpenseLine(l.Amount, $"{l.Sku} {l.Description} ({l.Quantity:0.##} x {l.UnitPrice:0.####})".Trim(), o.ExpenseAccountId));
        if (inv.Lines.Count == 0 && inv.Subtotal is { } sub)
            lines.Add(ExpenseLine(sub, "Invoice subtotal", o.ExpenseAccountId));
        if (inv.Tax is > 0 and var tax)
            lines.Add(ExpenseLine(tax, "Tax", o.TaxAccountId ?? o.ExpenseAccountId));

        var bill = new JsonObject
        {
            ["VendorRef"] = new JsonObject { ["value"] = vendorId },
            ["Line"] = lines,
            ["PrivateNote"] = $"AP Guard #{inv.Id}" + (inv.PurchaseOrderNumber is { } po ? $", PO {po}" : ""),
        };
        if (inv.InvoiceNumber is { } n) bill["DocNumber"] = n.Length > 21 ? n[..21] : n;   // QBO limit
        if (inv.InvoiceDate is { } d) bill["TxnDate"] = d.ToString("yyyy-MM-dd");
        if (inv.DueDate is { } due) bill["DueDate"] = due.ToString("yyyy-MM-dd");
        if (inv.Currency is { Length: 3 } cur) bill["CurrencyRef"] = new JsonObject { ["value"] = cur.ToUpperInvariant() };
        return bill;
    }

    private static JsonObject ExpenseLine(decimal amount, string description, string accountId) => new()
    {
        ["DetailType"] = "AccountBasedExpenseLineDetail",
        ["Amount"] = Math.Round(amount, 2),
        ["Description"] = description.Length > 4000 ? description[..4000] : description,
        ["AccountBasedExpenseLineDetail"] = new JsonObject { ["AccountRef"] = new JsonObject { ["value"] = accountId } },
    };

    private async Task<string> ResolveVendorIdAsync(Invoice inv, Vendor? vendor, CancellationToken ct)
    {
        var o = options.Value;
        var taxId = vendor?.TaxId ?? inv.VendorTaxId;
        if (taxId is not null && o.VendorMap.TryGetValue(taxId, out var mapped)) return mapped;

        var name = vendor?.Name ?? inv.VendorName
                   ?? throw new ExportException("Invoice has no vendor to look up in QuickBooks.");
        var query = $"select Id from Vendor where DisplayName = '{name.Replace("\\", "\\\\").Replace("'", "\\'")}'";
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"{o.ApiBase}/v3/company/{o.RealmId}/query?query={Uri.EscapeDataString(query)}&minorversion={o.MinorVersion}");
        var res = await SendAsync(req, ct);
        return res["QueryResponse"]?["Vendor"]?[0]?["Id"]?.GetValue<string>()
               ?? throw new ExportException($"Vendor '{name}' not found in QuickBooks. Add it to QuickBooks:VendorMap.");
    }

    private async Task<JsonNode> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(ct));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            var detail = TryFault(body) ?? body;
            throw new ExportException($"QuickBooks returned {(int)res.StatusCode}: {detail}");
        }
        return JsonNode.Parse(body) ?? throw new ExportException("Empty QuickBooks response.");
    }

    private static string? TryFault(string body)
    {
        try
        {
            var e = JsonNode.Parse(body)?["Fault"]?["Error"]?[0];
            return e is null ? null : $"{e["Message"]} {e["Detail"]}".Trim();
        }
        catch (JsonException) { return null; }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await cache.Lock.WaitAsync(ct);
        try
        {
            if (cache.AccessToken is not null && DateTime.UtcNow < cache.ExpiresAt) return cache.AccessToken;

            var o = options.Value;
            var stored = await db.IntegrationSettings.FirstOrDefaultAsync(s => s.Key == RefreshTokenKey, ct);
            var refreshToken = stored?.Value ?? o.RefreshToken;
            if (string.IsNullOrEmpty(refreshToken) || string.IsNullOrEmpty(o.ClientId))
                throw new ExportException("QuickBooks:ClientId, ClientSecret and RefreshToken must be configured.");

            using var req = new HttpRequestMessage(HttpMethod.Post, QuickBooksOptions.TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = refreshToken,
                }),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{o.ClientId}:{o.ClientSecret}")));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                throw new ExportException($"QuickBooks token refresh failed ({(int)res.StatusCode}). Re-authorize and set a new refresh token.");
            var token = await res.Content.ReadFromJsonAsync<JsonElement>(ct);

            cache.AccessToken = token.GetProperty("access_token").GetString();
            var seconds = token.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
            cache.ExpiresAt = DateTime.UtcNow.AddSeconds(seconds - 120);

            // Intuit rotates refresh tokens; the old one stops working, so persist the new one.
            var rotated = token.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
            if (!string.IsNullOrEmpty(rotated) && rotated != refreshToken)
            {
                if (stored is null) db.IntegrationSettings.Add(new IntegrationSetting { Key = RefreshTokenKey, Value = rotated });
                else { stored.Value = rotated; stored.UpdatedAt = DateTime.UtcNow; }
                await db.SaveChangesAsync(ct);
            }
            return cache.AccessToken!;
        }
        finally
        {
            cache.Lock.Release();
        }
    }
}

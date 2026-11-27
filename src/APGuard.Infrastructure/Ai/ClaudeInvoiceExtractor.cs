using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using APGuard.Core.Extraction;
using Microsoft.Extensions.Options;

namespace APGuard.Infrastructure.Ai;

public class ClaudeOptions
{
    public string Model { get; set; } = "claude-opus-5-5";
    public string Effort { get; set; } = "medium";
    public int MaxTokens { get; set; } = 16000;
}

/// <summary>
/// Reads an invoice (PDF or image) with Claude and returns JSON that matches a strict schema.
/// Uses structured outputs (output_config.format) so the response is always valid JSON,
/// and server-side refusal fallbacks so a policy decline is re-served instead of failing.
/// </summary>
public class ClaudeInvoiceExtractor(AnthropicClient client, IOptions<ClaudeOptions> options) : IInvoiceExtractor
{
    private const string Instructions = """
        You extract data from a supplier invoice for an accounts-payable system.
        Copy values exactly as printed. Do not calculate or correct anything: if the
        printed total looks wrong, still return the printed total. Downstream rules
        compare the numbers, so fixing them here would hide real errors.
        Use null for any field that is not printed on the document.
        Dates as YYYY-MM-DD. Numbers without currency symbols or thousands separators.
        bank_account_number: the account or IBAN the supplier asks to be paid into.
        purchase_order_number: the buyer's PO reference, if printed.
        currency: the 3-letter ISO 4217 code (USD, MXN, EUR), not a symbol; null if it cannot be told.
        """;

    public async Task<ExtractionResult> ExtractAsync(byte[] content, string contentType, CancellationToken ct = default)
    {
        var opt = options.Value;
        var data = Convert.ToBase64String(content);

        BetaContentBlockParam fileBlock = contentType == "application/pdf"
            ? new BetaRequestDocumentBlock { Source = new BetaBase64PdfSource { Data = data } }
            : new BetaImageBlockParam
            {
                Source = new BetaBase64ImageSource { Data = data, MediaType = ToImageMediaType(contentType) },
            };

        var sw = Stopwatch.StartNew();
        BetaMessage response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = opt.Model,
            MaxTokens = opt.MaxTokens,
            Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig
            {
                Effort = ParseEffort(opt.Effort),
                Format = new BetaJsonOutputFormat { Schema = InvoiceSchema.Value.Value },
            },
            Messages =
            [
                new BetaUserMessageParam
                {
                    Content = new List<BetaContentBlockParam>
                    {
                        fileBlock,
                        new BetaTextBlockParam { Text = Instructions },
                    },
                },
            ],
        }, ct);
        sw.Stop();

        if (response.StopReason == "refusal")
            throw new InvalidOperationException("The model declined to process this document.");
        if (response.StopReason == "max_tokens")
            throw new InvalidOperationException("The extraction was cut off (max_tokens). Raise Claude:MaxTokens.");

        var json = string.Concat(response.Content
            .Select(b => b.TryPickText(out var t) ? t.Text : null)
            .Where(t => t is not null));

        return new ExtractionResult(
            Parse(json),
            response.Model,
            response.Usage.InputTokens,
            response.Usage.OutputTokens,
            (int)sw.ElapsedMilliseconds);
    }

    private static Effort ParseEffort(string value) => value.ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "high" => Effort.High,
        "max" => Effort.Max,
        _ => Effort.Medium,
    };

    private static MediaType ToImageMediaType(string contentType) => contentType switch
    {
        "image/png" => MediaType.ImagePng,
        "image/webp" => MediaType.ImageWebP,
        "image/gif" => MediaType.ImageGif,
        _ => MediaType.ImageJpeg,
    };

    // ---------- JSON -> domain ----------

    internal static ExtractedInvoice Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new ExtractedInvoice
        {
            VendorName = Str(r, "vendor_name"),
            VendorTaxId = Str(r, "vendor_tax_id"),
            InvoiceNumber = Str(r, "invoice_number"),
            InvoiceDate = Date(r, "invoice_date"),
            DueDate = Date(r, "due_date"),
            PurchaseOrderNumber = Str(r, "purchase_order_number"),
            BankAccountNumber = Str(r, "bank_account_number"),
            Currency = Str(r, "currency"),
            Subtotal = Num(r, "subtotal"),
            Tax = Num(r, "tax"),
            Total = Num(r, "total"),
            Lines = r.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array
                ? lines.EnumerateArray().Select(l => new ExtractedLine(
                    Str(l, "sku"),
                    Str(l, "description") ?? "",
                    Num(l, "quantity") ?? 0,
                    Num(l, "unit_price") ?? 0,
                    Num(l, "amount") ?? 0)).ToList()
                : [],
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    private static DateOnly? Date(JsonElement e, string name) =>
        DateOnly.TryParseExact(Str(e, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d : null;
}

/// <summary>Strict JSON schema for structured outputs: every field required, nullable where optional.</summary>
internal static class InvoiceSchema
{
    public static readonly Lazy<Dictionary<string, JsonElement>> Value = new(() =>
    {
        object NullableString = new { type = new[] { "string", "null" } };
        object NullableNumber = new { type = new[] { "number", "null" } };

        var line = new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "sku", "description", "quantity", "unit_price", "amount" },
            properties = new Dictionary<string, object>
            {
                ["sku"] = NullableString,
                ["description"] = new { type = "string" },
                ["quantity"] = new { type = "number" },
                ["unit_price"] = new { type = "number" },
                ["amount"] = new { type = "number" },
            },
        };

        var props = new Dictionary<string, object>
        {
            ["vendor_name"] = NullableString,
            ["vendor_tax_id"] = NullableString,
            ["invoice_number"] = NullableString,
            ["invoice_date"] = NullableString,
            ["due_date"] = NullableString,
            ["purchase_order_number"] = NullableString,
            ["bank_account_number"] = NullableString,
            ["currency"] = NullableString,
            ["subtotal"] = NullableNumber,
            ["tax"] = NullableNumber,
            ["total"] = NullableNumber,
            ["lines"] = new { type = "array", items = line },
        };

        return new Dictionary<string, JsonElement>
        {
            ["type"] = JsonSerializer.SerializeToElement("object"),
            ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
            ["required"] = JsonSerializer.SerializeToElement(props.Keys.ToArray()),
            ["properties"] = JsonSerializer.SerializeToElement(props),
        };
    });
}

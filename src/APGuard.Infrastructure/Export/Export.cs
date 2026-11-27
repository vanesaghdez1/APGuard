using System.Globalization;
using System.Text;
using APGuard.Core.Domain;
using APGuard.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace APGuard.Infrastructure.Export;

/// <summary>Sends an approved invoice to the accounting system and returns its id there.</summary>
public interface IAccountingExporter
{
    string Name { get; }
    Task<string> ExportAsync(Invoice invoice, Vendor? vendor, CancellationToken ct = default);
}

public class ExportOptions
{
    /// <summary>"Csv" (file drop for a legacy ERP import job) or "QuickBooks".</summary>
    public string Target { get; set; } = "Csv";
    public string CsvFolder { get; set; } = "exports";
}

public class ExportException(string message) : Exception(message);

/// <summary>Moves Approved invoices to Exported, with an audit entry either way.</summary>
public class ExportService(ApGuardDbContext db, IAccountingExporter exporter, ILogger<ExportService> log)
{
    public async Task<string> ExportAsync(int invoiceId, string user, CancellationToken ct = default)
    {
        var inv = await db.Invoices.Include(i => i.Lines).FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
                  ?? throw new KeyNotFoundException($"Invoice {invoiceId} not found.");
        if (inv.Status != InvoiceStatus.Approved)
            throw new ExportException($"Only approved invoices can be exported; this one is {inv.Status}.");

        var vendor = inv.VendorId is { } vid ? await db.Vendors.AsNoTracking().FirstOrDefaultAsync(v => v.Id == vid, ct) : null;
        try
        {
            var reference = await exporter.ExportAsync(inv, vendor, ct);
            inv.Status = InvoiceStatus.Exported;
            inv.ExportedAt = DateTime.UtcNow;
            inv.ExternalReference = reference;
            db.AuditEntries.Add(new AuditEntry { InvoiceId = inv.Id, Action = "exported", Detail = $"{exporter.Name}: {reference}", User = user });
            await db.SaveChangesAsync(ct);
            return reference;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Export of invoice {Id} to {Target} failed", inv.Id, exporter.Name);
            db.ChangeTracker.Clear();
            db.AuditEntries.Add(new AuditEntry { InvoiceId = invoiceId, Action = "export-failed", Detail = $"{exporter.Name}: {ex.Message}", User = user });
            await db.SaveChangesAsync(ct);
            throw new ExportException($"{exporter.Name} export failed: {ex.Message}");
        }
    }
}

/// <summary>
/// Writes one CSV per invoice into a folder that an existing ERP import job picks up.
/// The most common way to integrate with a legacy system that has no API.
/// </summary>
public class CsvFileExporter(string folder) : IAccountingExporter
{
    public string Name => "Csv";

    private static readonly string[] Header =
    [
        "VendorTaxId", "VendorName", "InvoiceNumber", "InvoiceDate", "DueDate", "PurchaseOrder", "Currency",
        "LineNo", "Sku", "Description", "Quantity", "UnitPrice", "Amount", "Subtotal", "Tax", "Total", "ApGuardId",
    ];

    public async Task<string> ExportAsync(Invoice inv, Vendor? vendor, CancellationToken ct = default)
    {
        var dir = Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMdd"));
        Directory.CreateDirectory(dir);
        var safeNumber = new string((inv.InvoiceNumber ?? "no-number").Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        var fileName = $"AP-{inv.Id}-{safeNumber}.csv";

        var sb = new StringBuilder().AppendLine(string.Join(',', Header));
        var lines = inv.Lines.Count > 0 ? inv.Lines : [new InvoiceLine { Description = "(no lines)" }];
        var n = 0;
        foreach (var l in lines)
        {
            sb.AppendLine(string.Join(',', new[]
            {
                vendor?.TaxId ?? inv.VendorTaxId, vendor?.Name ?? inv.VendorName, inv.InvoiceNumber,
                inv.InvoiceDate?.ToString("yyyy-MM-dd"), inv.DueDate?.ToString("yyyy-MM-dd"), inv.PurchaseOrderNumber,
                inv.Currency, (++n).ToString(CultureInfo.InvariantCulture), l.Sku, l.Description,
                Num(l.Quantity), Num(l.UnitPrice), Num(l.Amount), Num(inv.Subtotal), Num(inv.Tax), Num(inv.Total),
                inv.Id.ToString(CultureInfo.InvariantCulture),
            }.Select(Escape)));
        }

        // Write to a temp name first so the import job never picks up a half-written file.
        var final = Path.Combine(dir, fileName);
        var temp = final + ".tmp";
        await File.WriteAllTextAsync(temp, sb.ToString(), new UTF8Encoding(false), ct);
        File.Move(temp, final, overwrite: true);
        return fileName;
    }

    private static string? Num(decimal? d) => d?.ToString(CultureInfo.InvariantCulture);

    internal static string Escape(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        // Neutralise spreadsheet formula injection, then quote when needed.
        if (v[0] is '=' or '+' or '-' or '@' && !decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            v = "'" + v;
        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }
}

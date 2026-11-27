using APGuard.Core.Domain;
using APGuard.Core.Extraction;
using APGuard.Core.Rules;
using APGuard.Infrastructure.Data;
using APGuard.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace APGuard.Infrastructure.Processing;

/// <summary>Extract → match against ERP data → run rules → approve or hold.</summary>
public class InvoiceProcessor(
    ApGuardDbContext db,
    IDocumentStorage storage,
    IInvoiceExtractor extractor,
    RulesEngine rules,
    ILogger<InvoiceProcessor> log)
{
    public async Task ProcessAsync(int invoiceId, CancellationToken ct = default)
    {
        var invoice = await db.Invoices.Include(i => i.Lines).Include(i => i.Findings)
            .FirstAsync(i => i.Id == invoiceId, ct);

        invoice.Status = InvoiceStatus.Processing;
        await db.SaveChangesAsync(ct);

        try
        {
            var bytes = await storage.ReadAsync(invoice.StoragePath, ct);
            var result = await extractor.ExtractAsync(bytes, invoice.ContentType, ct);
            Apply(invoice, result);
            Log(invoice, "extracted", result.InputTokens + result.OutputTokens > 0
                ? $"{result.Model}, {result.ElapsedMs} ms, {result.InputTokens}+{result.OutputTokens} tokens"
                : result.Model);

            await EvaluateAsync(invoice, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Invoice {Id} failed", invoiceId);
            invoice.Status = InvoiceStatus.Failed;
            invoice.ErrorMessage = ex.Message;
            Log(invoice, "failed", ex.Message);
        }

        invoice.ProcessedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Re-runs the rules, e.g. after a reviewer corrects extracted fields.</summary>
    public async Task EvaluateAsync(Invoice invoice, CancellationToken ct = default)
    {
        var ctx = await BuildContextAsync(invoice, ct);
        invoice.VendorId = ctx.Vendor?.Id;

        db.Findings.RemoveRange(invoice.Findings.Where(f => !f.Resolved));
        var outcome = rules.Run(ctx);
        invoice.Findings.AddRange(outcome.Findings);

        invoice.Status = outcome.CanAutoApprove ? InvoiceStatus.Approved : InvoiceStatus.OnHold;
        Log(invoice, outcome.CanAutoApprove ? "auto-approved" : "held",
            outcome.CanAutoApprove ? null : $"{outcome.Findings.Count} finding(s), {outcome.TotalAtRisk:N2} at risk");
    }

    private async Task<RuleContext> BuildContextAsync(Invoice inv, CancellationToken ct)
    {
        var vendor = await FindVendorAsync(inv, ct);

        PurchaseOrder? po = null;
        var received = new Dictionary<string, decimal>();
        var billedBefore = new Dictionary<string, decimal>();
        var poKey = Keys.Normalize(inv.PurchaseOrderNumber);

        List<Invoice> previous = vendor is null
            ? []
            : await db.Invoices.AsNoTracking().Include(i => i.Lines)
                .Where(i => i.VendorId == vendor.Id && i.Id != inv.Id).ToListAsync(ct);

        if (vendor is not null && poKey.Length > 0)
        {
            // PO numbers are matched ignoring case and punctuation ("po 1001" == "PO-1001").
            var vendorPos = await db.PurchaseOrders.Include(p => p.Lines)
                .Where(p => p.VendorId == vendor.Id).ToListAsync(ct);
            po = vendorPos.FirstOrDefault(p => Keys.Normalize(p.Number) == poKey);

            if (po is not null)
            {
                var lines = await db.GoodsReceiptLines
                    .Where(l => db.GoodsReceipts.Any(r => r.Id == l.GoodsReceiptId && r.PurchaseOrderId == po.Id))
                    .ToListAsync(ct);
                foreach (var g in lines.GroupBy(l => Keys.Normalize(l.Sku)))
                    received[g.Key] = g.Sum(l => l.QuantityReceived);

                // Three-way match: what other live invoices already billed against this PO.
                var poNumberKey = Keys.Normalize(po.Number);
                var billedLines = previous
                    .Where(p => p.Status is not (InvoiceStatus.Rejected or InvoiceStatus.Failed)
                                && Keys.Normalize(p.PurchaseOrderNumber) == poNumberKey)
                    .SelectMany(p => p.Lines);
                foreach (var g in billedLines.GroupBy(l => Keys.Normalize(l.Sku)).Where(g => g.Key.Length > 0))
                    billedBefore[g.Key] = g.Sum(l => l.Quantity);
            }
        }

        return new RuleContext(inv, vendor, po, received, previous, billedBefore);
    }

    /// <summary>Tax id first (ignoring punctuation), then exact vendor name.</summary>
    private async Task<Vendor?> FindVendorAsync(Invoice inv, CancellationToken ct)
    {
        var taxKey = Keys.Normalize(inv.VendorTaxId);
        int? vendorId = null;
        if (taxKey.Length > 0)
        {
            var taxIds = await db.Vendors.AsNoTracking().Select(v => new { v.Id, v.TaxId }).ToListAsync(ct);
            vendorId = taxIds.FirstOrDefault(v => Keys.Normalize(v.TaxId) == taxKey)?.Id;
        }

        var name = inv.VendorName?.Trim();
        return vendorId is { } id
            ? await db.Vendors.Include(v => v.BankAccounts).FirstAsync(v => v.Id == id, ct)
            : string.IsNullOrEmpty(name)
                ? null
                : await db.Vendors.Include(v => v.BankAccounts).FirstOrDefaultAsync(v => v.Name == name, ct);
    }

    private static void Apply(Invoice inv, ExtractionResult r)
    {
        var x = r.Invoice;
        inv.VendorName = x.VendorName;
        inv.VendorTaxId = x.VendorTaxId;
        inv.InvoiceNumber = x.InvoiceNumber;
        inv.InvoiceDate = x.InvoiceDate;
        inv.DueDate = x.DueDate;
        inv.PurchaseOrderNumber = x.PurchaseOrderNumber;
        inv.BankAccountNumber = x.BankAccountNumber;
        inv.Currency = x.Currency;
        inv.Subtotal = x.Subtotal;
        inv.Tax = x.Tax;
        inv.Total = x.Total;
        inv.ModelUsed = r.Model;
        inv.InputTokens = r.InputTokens;
        inv.OutputTokens = r.OutputTokens;
        inv.ExtractionMs = r.ElapsedMs;
        inv.Lines.Clear();
        inv.Lines.AddRange(x.Lines.Select(l => new InvoiceLine
        {
            Sku = l.Sku, Description = l.Description, Quantity = l.Quantity, UnitPrice = l.UnitPrice, Amount = l.Amount,
        }));
    }

    private void Log(Invoice inv, string action, string? detail) =>
        db.AuditEntries.Add(new AuditEntry { InvoiceId = inv.Id, Action = action, Detail = detail });
}

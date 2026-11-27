using APGuard.Core.Domain;

namespace APGuard.Core.Rules;

/// <summary>Normalises references (SKUs, invoice and PO numbers, accounts) so "po 1001" matches "PO-1001".</summary>
public static class Keys
{
    public static string Normalize(string? s) =>
        new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
}

internal static class F
{
    public static Finding New(string code, FindingSeverity sev, string msg, decimal atRisk = 0) =>
        new() { RuleCode = code, Severity = sev, Message = msg, AmountAtRisk = Math.Round(atRisk, 2) };

    public static string Norm(string? s) => Keys.Normalize(s);
}

/// <summary>The vendor on the invoice is not in the vendor master.</summary>
public class UnknownVendorRule : IInvoiceRule
{
    public string Code => "UNKNOWN_VENDOR";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        if (ctx.Vendor is null)
            yield return F.New(Code, FindingSeverity.Critical,
                $"Vendor '{ctx.Invoice.VendorName}' (tax id {ctx.Invoice.VendorTaxId ?? "missing"}) is not registered.",
                ctx.Invoice.Total ?? 0);
    }
}

/// <summary>Lines must add up to the subtotal, and subtotal + tax to the total.</summary>
public class TotalsConsistencyRule : IInvoiceRule
{
    public string Code => "TOTALS_MISMATCH";
    private const decimal Tolerance = 0.02m;

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        var inv = ctx.Invoice;
        if (inv.Lines.Count > 0 && inv.Subtotal is { } sub)
        {
            var linesSum = inv.Lines.Sum(l => l.Amount);
            if (Math.Abs(linesSum - sub) > Tolerance)
                yield return F.New(Code, FindingSeverity.Warning,
                    $"Line items add up to {linesSum:N2} but the subtotal says {sub:N2}.",
                    Math.Max(0, sub - linesSum));
        }

        if (inv.Subtotal is { } s && inv.Tax is { } t && inv.Total is { } total
            && Math.Abs(s + t - total) > Tolerance)
            yield return F.New(Code, FindingSeverity.Warning,
                $"Subtotal {s:N2} + tax {t:N2} = {s + t:N2}, but the total says {total:N2}.",
                Math.Max(0, total - (s + t)));
    }
}

/// <summary>Same vendor already sent this invoice (same number, or same amount and date).</summary>
public class DuplicateInvoiceRule : IInvoiceRule
{
    public string Code => "DUPLICATE";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        var inv = ctx.Invoice;
        var number = F.Norm(inv.InvoiceNumber);

        var dup = ctx.PreviousVendorInvoices.FirstOrDefault(p =>
            p.Id != inv.Id && p.Status != InvoiceStatus.Rejected &&
            ((number.Length > 0 && F.Norm(p.InvoiceNumber) == number) ||
             (p.Total == inv.Total && p.InvoiceDate == inv.InvoiceDate && inv.Total is not null)));

        if (dup is not null)
            yield return F.New(Code, FindingSeverity.Critical,
                $"Possible duplicate of invoice #{dup.InvoiceNumber} (id {dup.Id}, status {dup.Status}).",
                inv.Total ?? 0);
    }
}

public class MissingPurchaseOrderRule : IInvoiceRule
{
    public string Code => "NO_PURCHASE_ORDER";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        if (ctx.PurchaseOrder is null)
            yield return F.New(Code, FindingSeverity.Warning,
                string.IsNullOrWhiteSpace(ctx.Invoice.PurchaseOrderNumber)
                    ? "The invoice does not reference a purchase order."
                    : $"Purchase order '{ctx.Invoice.PurchaseOrderNumber}' was not found for this vendor.");
    }
}

/// <summary>Billed unit price is above the price agreed on the purchase order.</summary>
public class PriceVarianceRule(PricingOptions options) : IInvoiceRule
{
    public string Code => "PRICE_OVER_PO";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        if (ctx.PurchaseOrder is null) yield break;

        foreach (var line in ctx.Invoice.Lines)
        {
            var po = ctx.PurchaseOrder.Lines.FirstOrDefault(p => F.Norm(p.Sku) == F.Norm(line.Sku));
            if (po is null || po.UnitPrice <= 0) continue;

            var limit = po.UnitPrice * (1 + options.PriceTolerancePercent / 100m);
            if (line.UnitPrice > limit)
            {
                var pct = (line.UnitPrice - po.UnitPrice) / po.UnitPrice * 100m;
                yield return F.New(Code, FindingSeverity.Critical,
                    $"{line.Sku}: billed {line.UnitPrice:N2}/unit, PO {ctx.PurchaseOrder.Number} agreed {po.UnitPrice:N2} (+{pct:N1}%).",
                    (line.UnitPrice - po.UnitPrice) * line.Quantity);
            }
        }
    }
}

/// <summary>
/// Billed quantity is more than what the warehouse received, minus what earlier invoices
/// against the same PO already billed (three-way match).
/// </summary>
public class QuantityVsReceiptRule : IInvoiceRule
{
    public string Code => "QTY_OVER_RECEIVED";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        if (ctx.PurchaseOrder is null) yield break;
        var onPo = ctx.PurchaseOrder.Lines.Select(l => F.Norm(l.Sku)).ToHashSet();

        foreach (var line in ctx.Invoice.Lines)
        {
            var key = F.Norm(line.Sku);
            if (key.Length == 0 || !onPo.Contains(key)) continue;   // LineNotOnPurchaseOrderRule covers these

            var received = ctx.ReceivedQuantityBySku.TryGetValue(key, out var q) ? q : 0;
            var billedBefore = ctx.PreviouslyInvoicedQuantityBySku?.TryGetValue(key, out var b) == true ? b : 0;
            var available = Math.Max(0, received - billedBefore);
            if (line.Quantity <= available) continue;

            var detail = billedBefore > 0
                ? $"warehouse received {received:N0}, earlier invoices already billed {billedBefore:N0} ({available:N0} left)."
                : $"warehouse received {received:N0}.";
            yield return F.New(Code, FindingSeverity.Critical,
                $"{line.Sku}: billed {line.Quantity:N0} units, {detail}",
                (line.Quantity - available) * line.UnitPrice);
        }
    }
}

/// <summary>A charge that cannot be matched to the purchase order (unknown SKU, or no SKU such as freight).</summary>
public class LineNotOnPurchaseOrderRule : IInvoiceRule
{
    public string Code => "LINE_NOT_ON_PO";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        if (ctx.PurchaseOrder is null) yield break;
        var onPo = ctx.PurchaseOrder.Lines.Select(l => F.Norm(l.Sku)).ToHashSet();

        foreach (var line in ctx.Invoice.Lines)
        {
            var key = F.Norm(line.Sku);
            if (key.Length > 0 && onPo.Contains(key)) continue;
            yield return F.New(Code, FindingSeverity.Warning,
                key.Length == 0
                    ? $"'{line.Description}' ({line.Amount:N2}) has no SKU and is not on PO {ctx.PurchaseOrder.Number}."
                    : $"{line.Sku} '{line.Description}' ({line.Amount:N2}) is not on PO {ctx.PurchaseOrder.Number}.",
                Math.Max(0, line.Amount));
        }
    }
}

/// <summary>The invoice is in a different currency than the purchase order.</summary>
public class CurrencyMismatchRule : IInvoiceRule
{
    public string Code => "CURRENCY_MISMATCH";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        var invoiceCurrency = F.Norm(ctx.Invoice.Currency);
        if (ctx.PurchaseOrder is null || invoiceCurrency.Length == 0) yield break;

        var poCurrency = F.Norm(ctx.PurchaseOrder.Currency);
        if (poCurrency.Length > 0 && invoiceCurrency != poCurrency)
            yield return F.New(Code, FindingSeverity.Critical,
                $"Invoice is in {ctx.Invoice.Currency} but PO {ctx.PurchaseOrder.Number} is in {ctx.PurchaseOrder.Currency}.",
                ctx.Invoice.Total ?? 0);
    }
}

/// <summary>Bank account on the invoice differs from the vendor's verified accounts. Classic payment fraud.</summary>
public class BankAccountChangeRule : IInvoiceRule
{
    public string Code => "BANK_ACCOUNT_CHANGED";

    public IEnumerable<Finding> Evaluate(RuleContext ctx)
    {
        var account = F.Norm(ctx.Invoice.BankAccountNumber);
        if (ctx.Vendor is null || account.Length == 0) yield break;

        var known = ctx.Vendor.BankAccounts.Select(b => F.Norm(b.AccountNumber)).ToHashSet();
        if (known.Count > 0 && !known.Contains(account))
            yield return F.New(Code, FindingSeverity.Critical,
                $"Bank account ending in {Last4(account)} does not match the verified account(s) for {ctx.Vendor.Name.TrimEnd('.')}. " +
                "Confirm by phone with a known contact before paying.",
                ctx.Invoice.Total ?? 0);
    }

    private static string Last4(string s) => s.Length <= 4 ? s : s[^4..];
}

using APGuard.Core.Domain;

namespace APGuard.Core.Rules;

/// <summary>
/// Everything a rule may look at: the invoice being checked plus the company's own data.
/// Built by Infrastructure from the database, so rules stay pure and unit-testable.
/// </summary>
public record RuleContext(
    Invoice Invoice,
    Vendor? Vendor,
    PurchaseOrder? PurchaseOrder,
    IReadOnlyDictionary<string, decimal> ReceivedQuantityBySku,
    IReadOnlyList<Invoice> PreviousVendorInvoices,
    IReadOnlyDictionary<string, decimal>? PreviouslyInvoicedQuantityBySku = null);

public interface IInvoiceRule
{
    string Code { get; }
    IEnumerable<Finding> Evaluate(RuleContext ctx);
}

public record RulesOutcome(IReadOnlyList<Finding> Findings)
{
    public bool CanAutoApprove => Findings.All(f => f.Severity == FindingSeverity.Info);
    public decimal TotalAtRisk => Findings.Sum(f => f.AmountAtRisk);
}

public class RulesEngine(IEnumerable<IInvoiceRule> rules)
{
    public RulesOutcome Run(RuleContext ctx) =>
        new(rules.SelectMany(r => r.Evaluate(ctx)).ToList());

    public static RulesEngine Default(PricingOptions? pricing = null) => new(
    [
        new UnknownVendorRule(),
        new TotalsConsistencyRule(),
        new DuplicateInvoiceRule(),
        new MissingPurchaseOrderRule(),
        new PriceVarianceRule(pricing ?? new PricingOptions()),
        new QuantityVsReceiptRule(),
        new LineNotOnPurchaseOrderRule(),
        new CurrencyMismatchRule(),
        new BankAccountChangeRule(),
    ]);
}

/// <summary>How far above the PO price a billed unit price may go before it is flagged.</summary>
public record PricingOptions(decimal PriceTolerancePercent = 2m);

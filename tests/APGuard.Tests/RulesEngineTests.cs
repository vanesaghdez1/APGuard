using APGuard.Core.Domain;
using APGuard.Core.Rules;

namespace APGuard.Tests;

public class RulesEngineTests
{
    private static readonly Vendor Acme = new()
    {
        Id = 1, Name = "Acme", TaxId = "AIS-000111",
        BankAccounts = [new() { AccountNumber = "000123456789" }],
    };

    private static readonly PurchaseOrder Po = new()
    {
        Id = 10, Number = "PO-1001", VendorId = 1,
        Lines = [new() { Sku = "BOLT-M8", Description = "Bolt", Quantity = 1000, UnitPrice = 0.45m }],
    };

    private static Invoice CleanInvoice() => new()
    {
        Id = 100, FileName = "x.pdf", StoragePath = "x", ContentType = "application/pdf",
        VendorName = "Acme", VendorTaxId = "AIS-000111", InvoiceNumber = "INV-9000",
        InvoiceDate = new DateOnly(2026, 11, 1), PurchaseOrderNumber = "PO-1001",
        BankAccountNumber = "000123456789",
        Subtotal = 450m, Tax = 72m, Total = 522m,
        Lines = [new() { Sku = "BOLT-M8", Description = "Bolt", Quantity = 1000, UnitPrice = 0.45m, Amount = 450m }],
    };

    private static RuleContext Ctx(
        Invoice inv, Vendor? vendor = null, PurchaseOrder? po = null,
        decimal received = 1000, List<Invoice>? previous = null) =>
        new(inv, vendor ?? Acme, po ?? Po,
            new Dictionary<string, decimal> { ["BOLTM8"] = received },
            previous ?? []);

    private static RulesOutcome Run(RuleContext ctx) => RulesEngine.Default().Run(ctx);

    [Fact]
    public void Clean_invoice_is_auto_approved()
    {
        var outcome = Run(Ctx(CleanInvoice()));

        Assert.Empty(outcome.Findings);
        Assert.True(outcome.CanAutoApprove);
    }

    [Fact]
    public void Price_above_purchase_order_is_held_with_overcharge_amount()
    {
        var inv = CleanInvoice();
        inv.Lines[0].UnitPrice = 0.52m;
        inv.Lines[0].Amount = 520m;
        inv.Subtotal = 520m; inv.Tax = 83.20m; inv.Total = 603.20m;

        var outcome = Run(Ctx(inv));

        var f = Assert.Single(outcome.Findings, x => x.RuleCode == "PRICE_OVER_PO");
        Assert.Equal(70m, f.AmountAtRisk);           // (0.52 - 0.45) * 1000
        Assert.False(outcome.CanAutoApprove);
    }

    [Fact]
    public void Price_within_tolerance_is_not_flagged()
    {
        var inv = CleanInvoice();
        inv.Lines[0].UnitPrice = 0.459m;                // +2%
        inv.Lines[0].Amount = 459m;
        inv.Subtotal = 459m; inv.Tax = 73.44m; inv.Total = 532.44m;

        Assert.DoesNotContain(Run(Ctx(inv)).Findings, f => f.RuleCode == "PRICE_OVER_PO");
    }

    [Fact]
    public void Billing_more_than_received_is_held()
    {
        var outcome = Run(Ctx(CleanInvoice(), received: 800));

        var f = Assert.Single(outcome.Findings, x => x.RuleCode == "QTY_OVER_RECEIVED");
        Assert.Equal(90m, f.AmountAtRisk);           // 200 units * 0.45
    }

    [Fact]
    public void Same_invoice_number_from_same_vendor_is_a_duplicate()
    {
        var earlier = CleanInvoice();
        earlier.Id = 50;
        earlier.Status = InvoiceStatus.Approved;
        earlier.InvoiceNumber = "inv 9000";             // different formatting, same number

        var outcome = Run(Ctx(CleanInvoice(), previous: [earlier]));

        var f = Assert.Single(outcome.Findings, x => x.RuleCode == "DUPLICATE");
        Assert.Equal(522m, f.AmountAtRisk);
    }

    [Fact]
    public void Rejected_earlier_invoice_does_not_count_as_duplicate()
    {
        var earlier = CleanInvoice();
        earlier.Id = 50;
        earlier.Status = InvoiceStatus.Rejected;

        Assert.DoesNotContain(Run(Ctx(CleanInvoice(), previous: [earlier])).Findings, f => f.RuleCode == "DUPLICATE");
    }

    [Fact]
    public void New_bank_account_is_flagged_as_possible_fraud()
    {
        var inv = CleanInvoice();
        inv.BankAccountNumber = "999988887777";

        var f = Assert.Single(Run(Ctx(inv)).Findings, x => x.RuleCode == "BANK_ACCOUNT_CHANGED");
        Assert.Equal(FindingSeverity.Critical, f.Severity);
        Assert.Contains("7777", f.Message);
        Assert.DoesNotContain("999988887777", f.Message);   // never echo the full account
    }

    [Fact]
    public void Totals_that_do_not_add_up_are_flagged()
    {
        var inv = CleanInvoice();
        inv.Total = 600m;                                // 450 + 72 = 522

        var f = Assert.Single(Run(Ctx(inv)).Findings, x => x.RuleCode == "TOTALS_MISMATCH");
        Assert.Equal(78m, f.AmountAtRisk);
    }

    [Fact]
    public void Unknown_vendor_is_critical_and_skips_po_checks()
    {
        var inv = CleanInvoice();
        var ctx = new RuleContext(inv, Vendor: null, PurchaseOrder: null,
            new Dictionary<string, decimal>(), []);

        var outcome = Run(ctx);

        Assert.Contains(outcome.Findings, f => f.RuleCode == "UNKNOWN_VENDOR" && f.Severity == FindingSeverity.Critical);
        Assert.DoesNotContain(outcome.Findings, f => f.RuleCode is "PRICE_OVER_PO" or "QTY_OVER_RECEIVED");
    }

    [Fact]
    public void Several_problems_add_up_total_at_risk()
    {
        var inv = CleanInvoice();
        inv.Lines[0].UnitPrice = 0.52m;
        inv.Lines[0].Amount = 520m;
        inv.Subtotal = 520m; inv.Tax = 83.20m; inv.Total = 603.20m;

        var outcome = Run(Ctx(inv, received: 800));

        // 70 overcharge + 200 missing units * 0.52
        Assert.Equal(70m + 104m, outcome.TotalAtRisk);
    }

    [Fact]
    public void Quantity_already_billed_by_earlier_invoices_is_subtracted()
    {
        // Warehouse received 1000; an earlier invoice already billed 600, so only 400 are left.
        var ctx = Ctx(CleanInvoice()) with
        {
            PreviouslyInvoicedQuantityBySku = new Dictionary<string, decimal> { ["BOLTM8"] = 600 },
        };

        var f = Assert.Single(Run(ctx).Findings, x => x.RuleCode == "QTY_OVER_RECEIVED");
        Assert.Equal(270m, f.AmountAtRisk);          // 600 units over * 0.45
        Assert.Contains("already billed 600", f.Message);
    }

    [Fact]
    public void Partial_invoices_within_received_quantity_pass()
    {
        var inv = CleanInvoice();
        inv.Lines[0].Quantity = 400; inv.Lines[0].Amount = 180m;
        inv.Subtotal = 180m; inv.Tax = 28.80m; inv.Total = 208.80m;
        var ctx = Ctx(inv) with
        {
            PreviouslyInvoicedQuantityBySku = new Dictionary<string, decimal> { ["BOLTM8"] = 600 },
        };

        Assert.True(Run(ctx).CanAutoApprove);
    }

    [Fact]
    public void Line_without_sku_is_a_warning_not_a_quantity_error()
    {
        var inv = CleanInvoice();
        inv.Lines.Add(new() { Sku = null, Description = "Freight", Quantity = 1, UnitPrice = 25m, Amount = 25m });
        inv.Subtotal = 475m; inv.Tax = 76m; inv.Total = 551m;

        var outcome = Run(Ctx(inv));

        var f = Assert.Single(outcome.Findings);
        Assert.Equal("LINE_NOT_ON_PO", f.RuleCode);
        Assert.Equal(FindingSeverity.Warning, f.Severity);
        Assert.Equal(25m, f.AmountAtRisk);
    }

    [Fact]
    public void Sku_not_on_purchase_order_is_flagged_once()
    {
        var inv = CleanInvoice();
        inv.Lines.Add(new() { Sku = "WASHER-M8", Description = "Washer", Quantity = 100, UnitPrice = 0.05m, Amount = 5m });
        inv.Subtotal = 455m; inv.Tax = 72.80m; inv.Total = 527.80m;

        var outcome = Run(Ctx(inv));

        var f = Assert.Single(outcome.Findings);
        Assert.Equal("LINE_NOT_ON_PO", f.RuleCode);
        Assert.Contains("WASHER-M8", f.Message);
    }

    [Fact]
    public void Currency_different_from_purchase_order_is_critical()
    {
        var inv = CleanInvoice();
        inv.Currency = "EUR";

        var f = Assert.Single(Run(Ctx(inv)).Findings);
        Assert.Equal("CURRENCY_MISMATCH", f.RuleCode);
        Assert.Equal(FindingSeverity.Critical, f.Severity);
    }

    [Fact]
    public void Same_currency_written_differently_is_not_flagged()
    {
        var inv = CleanInvoice();
        inv.Currency = "usd";

        Assert.True(Run(Ctx(inv)).CanAutoApprove);
    }

    [Theory]
    [InlineData("PO-1001", "po 1001")]
    [InlineData("INV/9000", "inv-9000")]
    public void Keys_ignore_case_spaces_and_punctuation(string a, string b) =>
        Assert.Equal(Keys.Normalize(a), Keys.Normalize(b));
}

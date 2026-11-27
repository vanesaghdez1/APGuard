using System.Globalization;
using APGuard.Core.Extraction;

namespace APGuard.Eval;

/// <summary>How the document is printed (labels, number and date formats).</summary>
public record Layout(
    string Title = "INVOICE", string Number = "Invoice #", string Date = "Invoice date", string Due = "Due date",
    string Po = "PO number", string TaxId = "Tax ID", string BillTo = "Bill to", string Sku = "SKU",
    string Description = "Description", string Qty = "Qty", string Price = "Unit price", string Amount = "Amount",
    string Subtotal = "Subtotal", string Tax = "Tax", string Total = "Total", string PayTo = "Please pay by bank transfer to account",
    string DateFormat = "yyyy-MM-dd", string MoneyFormat = "N2", string CurrencyPrefix = "");

/// <summary>One synthetic invoice: what is printed (Truth) and which checks must fire.</summary>
public record EvalCase(
    string Id, string Purpose, ExtractedInvoice Truth, string[] ExpectedRules,
    string VendorAddress = "", Layout? Layout = null, string? PrintedTotalOverride = null);

public static class Cases
{
    private static ExtractedLine L(string? sku, string desc, decimal qty, decimal price) => new(sku, desc, qty, price, qty * price);

    private static ExtractedInvoice Acme(string number, DateOnly date, List<ExtractedLine> lines, string? po = "PO-1001",
        string account = "000123456789", string currency = "USD", decimal taxRate = 0.16m, decimal? total = null,
        string taxId = "AIS-000111")
    {
        var sub = lines.Sum(l => l.Amount);
        var tax = Math.Round(sub * taxRate, 2);
        return new ExtractedInvoice
        {
            VendorName = "Acme Industrial Supply", VendorTaxId = taxId, InvoiceNumber = number, InvoiceDate = date,
            DueDate = date.AddDays(30), PurchaseOrderNumber = po, BankAccountNumber = account, Currency = currency,
            Subtotal = sub, Tax = tax, Total = total ?? sub + tax, Lines = lines,
        };
    }

    private static ExtractedInvoice Nova(string number, DateOnly date, List<ExtractedLine> lines, string? po = "PO-1002",
        string account = "000987654321")
    {
        var sub = lines.Sum(l => l.Amount);
        return new ExtractedInvoice
        {
            VendorName = "Nova Packaging Co.", VendorTaxId = "NPC-000222", InvoiceNumber = number, InvoiceDate = date,
            DueDate = date.AddDays(15), PurchaseOrderNumber = po, BankAccountNumber = account, Currency = "USD",
            Subtotal = sub, Tax = 0m, Total = sub, Lines = lines,
        };
    }

    private static readonly DateOnly Nov3 = new(2026, 11, 3);

    public static readonly IReadOnlyList<EvalCase> All =
    [
        new("01-clean-acme", "Matches PO and receipt exactly",
            Acme("INV-7001", Nov3, [L("BOLT-M8", "Steel bolt M8 x 40", 1000, 0.45m), L("NUT-M8", "Hex nut M8", 1000, 0.12m)]),
            [], "120 Foundry Road, Springfield"),

        new("02-price-over-po", "Bolts billed at 0.52, PO agreed 0.45",
            Acme("INV-7002", Nov3, [L("BOLT-M8", "Steel bolt M8 x 40", 1000, 0.52m)]),
            ["PRICE_OVER_PO"], "120 Foundry Road, Springfield"),

        new("03-qty-over-received", "100 boxes billed, warehouse received 80",
            Nova("NP-3301", Nov3, [L("BOX-L", "Corrugated box, large", 100, 45m)]),
            ["QTY_OVER_RECEIVED"], "9 Harbor Street, Bayview"),

        new("04-bank-account-changed", "Asks to be paid into a new account",
            Acme("INV-7004", Nov3, [L("NUT-M8", "Hex nut M8", 500, 0.12m)], account: "4400 9911 2233 7777"),
            ["BANK_ACCOUNT_CHANGED"], "120 Foundry Road, Springfield"),

        new("05-totals-wrong", "Printed total does not equal subtotal + tax",
            Acme("INV-7005", Nov3, [L("BOLT-M8", "Steel bolt M8 x 40", 1000, 0.45m)], total: 600m),
            ["TOTALS_MISMATCH"], "120 Foundry Road, Springfield"),

        new("06-duplicate", "Same number as an invoice already approved",
            Acme("INV-5001", new DateOnly(2026, 10, 9), [L("BOLT-M8", "Steel bolt M8 x 40", 1000, 0.45m), L("NUT-M8", "Hex nut M8", 1000, 0.12m)]),
            ["DUPLICATE"], "120 Foundry Road, Springfield"),

        new("07-unknown-vendor", "Vendor is not in the vendor master",
            new ExtractedInvoice
            {
                VendorName = "Globex Trading LLC", VendorTaxId = "GTL-555000", InvoiceNumber = "G-0042", InvoiceDate = Nov3,
                DueDate = Nov3.AddDays(10), PurchaseOrderNumber = null, BankAccountNumber = "777700001111", Currency = "USD",
                Subtotal = 2400m, Tax = 384m, Total = 2784m,
                Lines = [L(null, "Consulting services, October", 16, 150m)],
            },
            ["UNKNOWN_VENDOR", "NO_PURCHASE_ORDER"], "Suite 400, 1 Market Plaza"),

        new("08-no-po", "Known vendor, no purchase order printed",
            Acme("INV-7008", Nov3, [L("BOLT-M8", "Steel bolt M8 x 40", 200, 0.45m)], po: null),
            ["NO_PURCHASE_ORDER"], "120 Foundry Road, Springfield"),

        new("09-freight-not-on-po", "Adds a freight charge that is not on the PO",
            Nova("NP-3309", Nov3, [L("BOX-L", "Corrugated box, large", 80, 45m), L(null, "Freight and handling", 1, 120m)]),
            ["LINE_NOT_ON_PO"], "9 Harbor Street, Bayview"),

        new("10-currency-mismatch", "Billed in EUR against a USD purchase order",
            Acme("INV-7010", Nov3, [L("NUT-M8", "Hex nut M8", 1000, 0.12m)], currency: "EUR"),
            ["CURRENCY_MISMATCH"], "120 Foundry Road, Springfield"),

        new("11-formatting", "Same clean invoice, printed with spaces, symbols and thousands separators",
            Acme("INV-7011", Nov3, [L("BOLT-M8", "Steel bolt M8 x 40", 1000, 0.45m)], po: "PO 1001", taxId: "AIS 000111"),
            [], "120 Foundry Road, Springfield",
            new Layout(Number: "Invoice No.", DateFormat: "MMMM d, yyyy", CurrencyPrefix: "$")),

        new("12-spanish", "Clean invoice in Spanish with dd/MM/yyyy dates",
            Acme("FAC-7012", Nov3, [L("NUT-M8", "Tuerca hexagonal M8", 800, 0.12m)]),
            [], "Av. Fundición 120, Monterrey",
            new Layout("FACTURA", "Folio", "Fecha de emisión", "Fecha de vencimiento", "Orden de compra", "RFC", "Facturar a",
                "Clave", "Descripción", "Cant.", "Precio unitario", "Importe", "Subtotal", "IVA", "Total",
                "Favor de depositar en la cuenta", "dd/MM/yyyy")),

        new("13-two-problems", "Price above PO and a changed bank account",
            Acme("INV-7013", Nov3, [L("NUT-M8", "Hex nut M8", 1000, 0.15m)], account: "999988887777"),
            ["PRICE_OVER_PO", "BANK_ACCOUNT_CHANGED"], "120 Foundry Road, Springfield"),
    ];

    /// <summary>Draws the invoice from its truth, so the document and the expected answer can never disagree.</summary>
    public static byte[] Render(EvalCase c)
    {
        var t = c.Truth;
        var l = c.Layout ?? new Layout();
        string Money(decimal? d) => d is null ? "" : l.CurrencyPrefix + d.Value.ToString(l.MoneyFormat, CultureInfo.GetCultureInfo("en-US"));
        string Qty(decimal d) => d.ToString(d == Math.Floor(d) ? "N0" : "N2", CultureInfo.GetCultureInfo("en-US"));
        string Date(DateOnly? d) => d?.ToString(l.DateFormat, l.DateFormat.StartsWith("dd") ? CultureInfo.GetCultureInfo("es-MX") : CultureInfo.GetCultureInfo("en-US")) ?? "";

        var p = new PdfPage();
        p.Text(40, 60, t.VendorName ?? "", 16, bold: true);
        p.Text(40, 78, c.VendorAddress, 9);
        p.Text(40, 92, $"{l.TaxId}: {t.VendorTaxId}", 9);
        p.Text(555, 60, l.Title, 20, bold: true, right: true);

        float y = 130;
        void Field(string label, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            p.Text(360, y, label, 9).Text(555, y, value, 9, bold: true, right: true);
            y += 15;
        }
        Field(l.Number, t.InvoiceNumber);
        Field(l.Date, Date(t.InvoiceDate));
        Field(l.Due, Date(t.DueDate));
        Field(l.Po, t.PurchaseOrderNumber);
        Field(l.Title == "FACTURA" ? "Moneda" : "Currency", t.Currency);

        p.Text(40, 130, l.BillTo, 9, bold: true).Text(40, 145, "Northwind Manufacturing Inc.", 9).Text(40, 158, "Accounts Payable", 9);

        y = Math.Max(y, 190) + 10;
        p.Box(40, y - 13, 515, 20);
        p.Text(46, y, l.Sku, 9, true).Text(130, y, l.Description, 9, true)
         .Text(390, y, l.Qty, 9, true, right: true).Text(470, y, l.Price, 9, true, right: true).Text(550, y, l.Amount, 9, true, right: true);
        y += 22;
        foreach (var line in t.Lines)
        {
            p.Text(46, y, line.Sku ?? "", 9).Text(130, y, line.Description, 9)
             .Text(390, y, Qty(line.Quantity), 9, right: true).Text(470, y, Money(line.UnitPrice), 9, right: true)
             .Text(550, y, Money(line.Amount), 9, right: true);
            y += 16;
        }
        p.Line(40, y - 6, 555, y - 6);
        y += 12;
        p.Text(470, y, l.Subtotal, 10, right: true).Text(550, y, Money(t.Subtotal), 10, right: true); y += 16;
        p.Text(470, y, l.Tax, 10, right: true).Text(550, y, Money(t.Tax), 10, right: true); y += 18;
        p.Text(470, y, l.Total, 12, true, right: true).Text(550, y, c.PrintedTotalOverride ?? Money(t.Total), 12, true, right: true);

        if (t.BankAccountNumber is { } acct)
            p.Text(40, 760, $"{l.PayTo}: {acct}", 9, bold: true);
        p.Text(40, 780, l.Title == "FACTURA" ? "Gracias por su preferencia." : "Thank you for your business.", 8);
        return p.ToPdf();
    }
}

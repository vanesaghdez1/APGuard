using APGuard.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace APGuard.Infrastructure.Data;

/// <summary>
/// Fictional "legacy ERP" data for the demo. Every company, tax id and account number is made up.
/// </summary>
public static class SeedData
{
    public static async Task EnsureSeededAsync(ApGuardDbContext db, CancellationToken ct = default)
    {
        if (await db.Vendors.AnyAsync(ct)) return;

        var acme = new Vendor
        {
            Name = "Acme Industrial Supply",
            TaxId = "AIS-000111",
            Email = "billing@acme.example",
            BankAccounts = [new() { AccountNumber = "000123456789", VerifiedAt = new DateTime(2025, 3, 1) }],
        };
        var nova = new Vendor
        {
            Name = "Nova Packaging Co.",
            TaxId = "NPC-000222",
            Email = "ar@nova.example",
            BankAccounts = [new() { AccountNumber = "000987654321", VerifiedAt = new DateTime(2025, 6, 15) }],
        };
        db.Vendors.AddRange(acme, nova);
        await db.SaveChangesAsync(ct);

        var po1 = new PurchaseOrder
        {
            Number = "PO-1001",
            VendorId = acme.Id,
            IssuedOn = new DateOnly(2026, 10, 1),
            Lines =
            [
                // Blanket order: billed in several invoices over the quarter.
                new() { Sku = "BOLT-M8", Description = "Steel bolt M8 x 40", Quantity = 10000, UnitPrice = 0.45m },
                new() { Sku = "NUT-M8", Description = "Hex nut M8", Quantity = 10000, UnitPrice = 0.12m },
            ],
        };
        var po2 = new PurchaseOrder
        {
            Number = "PO-1002",
            VendorId = nova.Id,
            IssuedOn = new DateOnly(2026, 10, 10),
            Lines = [new() { Sku = "BOX-L", Description = "Corrugated box, large", Quantity = 100, UnitPrice = 45.00m }],
        };
        db.PurchaseOrders.AddRange(po1, po2);
        await db.SaveChangesAsync(ct);

        db.GoodsReceipts.AddRange(
            new GoodsReceipt
            {
                PurchaseOrderId = po1.Id,
                ReceivedOn = new DateOnly(2026, 10, 8),
                Lines = [new() { Sku = "BOLT-M8", QuantityReceived = 10000 }, new() { Sku = "NUT-M8", QuantityReceived = 10000 }],
            },
            new GoodsReceipt
            {
                PurchaseOrderId = po2.Id,
                ReceivedOn = new DateOnly(2026, 10, 20),
                Lines = [new() { Sku = "BOX-L", QuantityReceived = 80 }],   // short delivery
            });

        // One invoice already approved, so the duplicate rule has history to catch.
        db.Invoices.Add(new Invoice
        {
            FileName = "acme-INV-5001.pdf",
            StoragePath = "seed/acme-INV-5001.pdf",
            ContentType = "application/pdf",
            Status = InvoiceStatus.Approved,
            VendorId = acme.Id,
            VendorName = acme.Name,
            VendorTaxId = acme.TaxId,
            InvoiceNumber = "INV-5001",
            InvoiceDate = new DateOnly(2026, 10, 9),
            PurchaseOrderNumber = "PO-1001",
            Currency = "USD",
            Subtotal = 570m,
            Tax = 91.20m,
            Total = 661.20m,
        });

        await db.SaveChangesAsync(ct);
    }
}

using APGuard.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace APGuard.Infrastructure.Data;

public class ApGuardDbContext(DbContextOptions<ApGuardDbContext> options) : DbContext(options)
{
    // "Legacy ERP" tables, in their own schema to show AP Guard sits on top of existing data.
    public DbSet<Vendor> Vendors => Set<Vendor>();
    public DbSet<VendorBankAccount> VendorBankAccounts => Set<VendorBankAccount>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseOrderLine> PurchaseOrderLines => Set<PurchaseOrderLine>();
    public DbSet<GoodsReceipt> GoodsReceipts => Set<GoodsReceipt>();
    public DbSet<GoodsReceiptLine> GoodsReceiptLines => Set<GoodsReceiptLine>();

    // AP Guard's own tables.
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceLine> InvoiceLines => Set<InvoiceLine>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<IntegrationSetting> IntegrationSettings => Set<IntegrationSetting>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Vendor>().ToTable("Vendors", "erp").HasIndex(v => v.TaxId).IsUnique();
        b.Entity<VendorBankAccount>().ToTable("VendorBankAccounts", "erp");
        b.Entity<PurchaseOrder>().ToTable("PurchaseOrders", "erp").HasIndex(p => p.Number).IsUnique();
        b.Entity<PurchaseOrderLine>().ToTable("PurchaseOrderLines", "erp");
        b.Entity<GoodsReceipt>().ToTable("GoodsReceipts", "erp");
        b.Entity<GoodsReceiptLine>().ToTable("GoodsReceiptLines", "erp");

        b.Entity<Invoice>().ToTable("Invoices", "ap");
        b.Entity<Invoice>().Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
        b.Entity<Invoice>().HasIndex(i => new { i.VendorId, i.InvoiceNumber });
        b.Entity<InvoiceLine>().ToTable("InvoiceLines", "ap");
        b.Entity<Finding>().ToTable("Findings", "ap");
        b.Entity<Finding>().Property(f => f.Severity).HasConversion<string>().HasMaxLength(20);
        b.Entity<Invoice>().Property(i => i.Source).HasMaxLength(320);
        b.Entity<Invoice>().Property(i => i.ExternalReference).HasMaxLength(200);
        b.Entity<Invoice>().HasIndex(i => i.Status);
        b.Entity<AuditEntry>().ToTable("AuditEntries", "ap");
        b.Entity<IntegrationSetting>().ToTable("IntegrationSettings", "ap").HasKey(s => s.Key);
        b.Entity<IntegrationSetting>().Property(s => s.Key).HasMaxLength(100);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder c)
    {
        c.Properties<decimal>().HavePrecision(18, 4);
    }
}

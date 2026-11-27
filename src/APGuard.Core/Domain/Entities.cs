namespace APGuard.Core.Domain;

// ---------- "ERP" data: what the company already has ----------

public class Vendor
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required string TaxId { get; set; }
    public string? Email { get; set; }
    public List<VendorBankAccount> BankAccounts { get; set; } = [];
}

/// <summary>Bank accounts the company has verified for a vendor.</summary>
public class VendorBankAccount
{
    public int Id { get; set; }
    public int VendorId { get; set; }
    public required string AccountNumber { get; set; }
    public DateTime VerifiedAt { get; set; }
}

public class PurchaseOrder
{
    public int Id { get; set; }
    public required string Number { get; set; }
    public int VendorId { get; set; }
    public Vendor? Vendor { get; set; }
    public DateOnly IssuedOn { get; set; }
    public string Currency { get; set; } = "USD";
    public List<PurchaseOrderLine> Lines { get; set; } = [];
}

public class PurchaseOrderLine
{
    public int Id { get; set; }
    public int PurchaseOrderId { get; set; }
    public required string Sku { get; set; }
    public required string Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

/// <summary>What the warehouse actually received against a PO.</summary>
public class GoodsReceipt
{
    public int Id { get; set; }
    public int PurchaseOrderId { get; set; }
    public DateOnly ReceivedOn { get; set; }
    public List<GoodsReceiptLine> Lines { get; set; } = [];
}

public class GoodsReceiptLine
{
    public int Id { get; set; }
    public int GoodsReceiptId { get; set; }
    public required string Sku { get; set; }
    public decimal QuantityReceived { get; set; }
}

// ---------- AP Guard data ----------

public enum InvoiceStatus
{
    Uploaded,
    Processing,
    OnHold,      // one or more findings need a human
    Approved,
    Rejected,
    Exported,
    Failed,
}

public class Invoice
{
    public int Id { get; set; }
    public required string FileName { get; set; }
    public required string StoragePath { get; set; }
    public required string ContentType { get; set; }
    public InvoiceStatus Status { get; set; } = InvoiceStatus.Uploaded;
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessedAt { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>How the invoice arrived: "upload" or "email:&lt;sender&gt;".</summary>
    public string Source { get; set; } = "upload";

    // Export to the accounting system
    public DateTime? ExportedAt { get; set; }
    /// <summary>Id in the target system (QuickBooks Bill id, or the CSV file name).</summary>
    public string? ExternalReference { get; set; }

    // Extracted fields
    public string? VendorName { get; set; }
    public string? VendorTaxId { get; set; }
    public int? VendorId { get; set; }
    public string? InvoiceNumber { get; set; }
    public DateOnly? InvoiceDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public string? PurchaseOrderNumber { get; set; }
    public string? BankAccountNumber { get; set; }
    public string? Currency { get; set; }
    public decimal? Subtotal { get; set; }
    public decimal? Tax { get; set; }
    public decimal? Total { get; set; }

    // Extraction metadata (cost/latency evidence for the case study)
    public string? ModelUsed { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public int? ExtractionMs { get; set; }

    public List<InvoiceLine> Lines { get; set; } = [];
    public List<Finding> Findings { get; set; } = [];
    public List<AuditEntry> Audit { get; set; } = [];
}

public class InvoiceLine
{
    public int Id { get; set; }
    public int InvoiceId { get; set; }
    public string? Sku { get; set; }
    public required string Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
}

public enum FindingSeverity { Info, Warning, Critical }

public class Finding
{
    public int Id { get; set; }
    public int InvoiceId { get; set; }
    public required string RuleCode { get; set; }
    public FindingSeverity Severity { get; set; }
    public required string Message { get; set; }
    /// <summary>Money that would be lost if this invoice were paid as-is.</summary>
    public decimal AmountAtRisk { get; set; }
    public bool Resolved { get; set; }
}

public class AuditEntry
{
    public int Id { get; set; }
    public int InvoiceId { get; set; }
    public required string Action { get; set; }
    public string? Detail { get; set; }
    public string User { get; set; } = "system";
    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>Small key/value store for integration state, e.g. a rotated OAuth refresh token.</summary>
public class IntegrationSetting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

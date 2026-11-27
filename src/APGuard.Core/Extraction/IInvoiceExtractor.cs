namespace APGuard.Core.Extraction;

/// <summary>Turns an invoice file (PDF or image) into structured data.</summary>
public interface IInvoiceExtractor
{
    Task<ExtractionResult> ExtractAsync(byte[] content, string contentType, CancellationToken ct = default);
}

public record ExtractionResult(
    ExtractedInvoice Invoice,
    string Model,
    long InputTokens,
    long OutputTokens,
    int ElapsedMs);

/// <summary>Shape the AI must return. Mirrors the JSON schema sent to the model.</summary>
public record ExtractedInvoice
{
    public string? VendorName { get; init; }
    public string? VendorTaxId { get; init; }
    public string? InvoiceNumber { get; init; }
    public DateOnly? InvoiceDate { get; init; }
    public DateOnly? DueDate { get; init; }
    public string? PurchaseOrderNumber { get; init; }
    public string? BankAccountNumber { get; init; }
    public string? Currency { get; init; }
    public decimal? Subtotal { get; init; }
    public decimal? Tax { get; init; }
    public decimal? Total { get; init; }
    public List<ExtractedLine> Lines { get; init; } = [];
}

public record ExtractedLine(string? Sku, string Description, decimal Quantity, decimal UnitPrice, decimal Amount);

using APGuard.Core.Domain;
using APGuard.Infrastructure.Data;
using APGuard.Infrastructure.Processing;
using APGuard.Infrastructure.Storage;

namespace APGuard.Infrastructure.Intake;

public record IncomingFile(string FileName, string ContentType, long Length, Func<Stream> Open);

/// <summary>Single entry point for new documents (web upload, email inbox): validate, store, record, queue.</summary>
public class InvoiceIntake(ApGuardDbContext db, IDocumentStorage storage, ProcessingQueue queue)
{
    public static readonly IReadOnlySet<string> AllowedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "application/pdf", "image/png", "image/jpeg", "image/webp", "image/gif" };

    public const long MaxFileBytes = 20 * 1024 * 1024;

    /// <summary>Returns null when the file is acceptable, otherwise the reason it is not.</summary>
    public static string? Validate(IncomingFile f) =>
        !AllowedTypes.Contains(f.ContentType) ? $"{f.FileName}: unsupported type {f.ContentType}."
        : f.Length == 0 ? $"{f.FileName}: file is empty."
        : f.Length > MaxFileBytes ? $"{f.FileName}: larger than 20 MB."
        : null;

    public async Task<int> AcceptAsync(IncomingFile file, string source, string user, CancellationToken ct = default)
    {
        string path;
        await using (var stream = file.Open())
            path = await storage.SaveAsync(stream, file.FileName, ct);

        var invoice = new Invoice
        {
            FileName = Path.GetFileName(file.FileName),
            StoragePath = path,
            ContentType = file.ContentType.ToLowerInvariant(),
            Source = source,
        };
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync(ct);
        db.AuditEntries.Add(new AuditEntry
        {
            InvoiceId = invoice.Id, Action = "uploaded", Detail = $"{invoice.FileName} ({source})", User = user,
        });
        await db.SaveChangesAsync(ct);

        await queue.EnqueueAsync(invoice.Id, ct);
        return invoice.Id;
    }
}

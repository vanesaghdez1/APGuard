using APGuard.Core.Domain;
using APGuard.Core.Rules;
using APGuard.Infrastructure.Data;
using APGuard.Infrastructure.Export;
using APGuard.Infrastructure.Intake;
using APGuard.Infrastructure.Processing;
using APGuard.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace APGuard.Api.Endpoints;

public static class InvoiceEndpoints
{
    public static void MapInvoiceEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/invoices").WithTags("Invoices");

        g.MapPost("/", Upload).DisableAntiforgery();
        g.MapGet("/", List);
        g.MapGet("/{id:int}", Get);
        g.MapGet("/{id:int}/document", Document);
        g.MapPut("/{id:int}", Correct);
        g.MapPost("/{id:int}/approve", (int id, HttpContext http, ApGuardDbContext db) => Decide(id, http, db, InvoiceStatus.Approved));
        g.MapPost("/{id:int}/reject", (int id, HttpContext http, ApGuardDbContext db) => Decide(id, http, db, InvoiceStatus.Rejected));
        g.MapPost("/{id:int}/reprocess", Reprocess);
        g.MapPost("/{id:int}/export", ExportOne);
        g.MapPost("/export", ExportApproved);

        app.MapGet("/api/dashboard", Dashboard).WithTags("Dashboard");
    }

    /// <summary>
    /// Who is acting, for the audit trail. Behind Azure App Service Authentication (Entra ID) the platform sets
    /// X-MS-CLIENT-PRINCIPAL-NAME and strips it from client requests; locally the UI sends X-User.
    /// </summary>
    internal static string UserOf(HttpContext http)
    {
        var name = http.Request.Headers["X-MS-CLIENT-PRINCIPAL-NAME"].FirstOrDefault()
                   ?? Decode(http.Request.Headers["X-User"].FirstOrDefault());
        name = name?.Trim();
        return string.IsNullOrEmpty(name) ? "reviewer" : name.Length > 100 ? name[..100] : name;
    }

    /// <summary>The UI percent-encodes X-User so non-ASCII names ("Méndez") survive HTTP headers.</summary>
    private static string? Decode(string? value)
    {
        if (value is null) return null;
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return value; }
    }

    private static async Task<IResult> Upload(IFormFileCollection files, HttpContext http, InvoiceIntake intake, CancellationToken ct)
    {
        if (files.Count == 0) return Results.BadRequest("Attach at least one file.");

        var incoming = files.Select(f => new IncomingFile(f.FileName, f.ContentType, f.Length, f.OpenReadStream)).ToList();
        // Validate every file before saving any, so a bad file never leaves earlier ones saved but not queued.
        var errors = incoming.Select(InvoiceIntake.Validate).OfType<string>().ToList();
        if (errors.Count > 0) return Results.BadRequest(string.Join(" ", errors));

        var user = UserOf(http);
        var created = new List<int>();
        foreach (var f in incoming) created.Add(await intake.AcceptAsync(f, "upload", user, ct));
        return Results.Accepted("/api/invoices", new { ids = created });
    }

    private static async Task<IResult> List(ApGuardDbContext db, InvoiceStatus? status, string? search, CancellationToken ct)
    {
        var q = db.Invoices.AsNoTracking();
        if (status is not null) q = q.Where(i => i.Status == status);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            q = q.Where(i => (i.VendorName != null && i.VendorName.Contains(s)) || (i.InvoiceNumber != null && i.InvoiceNumber.Contains(s))
                             || i.FileName.Contains(s) || (i.PurchaseOrderNumber != null && i.PurchaseOrderNumber.Contains(s)));
        }

        var rows = await q.OrderByDescending(i => i.UploadedAt)
            .Select(i => new InvoiceRow(
                i.Id, i.FileName, i.Status.ToString(), i.VendorName, i.InvoiceNumber, i.Total, i.Currency, i.UploadedAt,
                i.Findings.Count(f => !f.Resolved),
                i.Findings.Where(f => !f.Resolved).Sum(f => (decimal?)f.AmountAtRisk) ?? 0))
            .Take(200).ToListAsync(ct);
        return Results.Ok(rows.Select(r => r with { AmountAtRisk = CapAtRisk(r.AmountAtRisk, r.Total) }));
    }

    private static async Task<IResult> Get(int id, ApGuardDbContext db, IDocumentStorage storage, CancellationToken ct)
    {
        var inv = await db.Invoices.AsNoTracking()
            .Include(i => i.Lines).Include(i => i.Findings).Include(i => i.Audit.OrderBy(a => a.At))
            .AsSplitQuery()
            .FirstOrDefaultAsync(i => i.Id == id, ct);
        if (inv is null) return Results.NotFound();

        var hasDocument = await SafeExistsAsync(storage, inv.StoragePath, ct);
        return Results.Ok(InvoiceDetail.From(inv, hasDocument));
    }

    /// <summary>The original file, for the reviewer's side-by-side preview.</summary>
    private static async Task<IResult> Document(int id, ApGuardDbContext db, IDocumentStorage storage, HttpContext http, CancellationToken ct)
    {
        var inv = await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (inv is null || !await SafeExistsAsync(storage, inv.StoragePath, ct)) return Results.NotFound();

        var bytes = await storage.ReadAsync(inv.StoragePath, ct);
        // Uploaded files are untrusted. Intake only accepts PDF and raster images (no SVG/HTML), and nosniff stops the
        // browser from reinterpreting them as anything else. (A restrictive CSP here would also block the PDF viewer.)
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(bytes, inv.ContentType, fileDownloadName: null, enableRangeProcessing: true);
    }

    private static async Task<bool> SafeExistsAsync(IDocumentStorage storage, string path, CancellationToken ct)
    {
        try { return await storage.ExistsAsync(path, ct); }
        catch (UnauthorizedAccessException) { return false; }
    }

    public record LineInput(string? Sku, string Description, decimal Quantity, decimal UnitPrice, decimal Amount);

    public record CorrectionRequest(
        string? VendorName, string? VendorTaxId, string? InvoiceNumber, DateOnly? InvoiceDate, DateOnly? DueDate,
        string? PurchaseOrderNumber, string? BankAccountNumber, string? Currency,
        decimal? Subtotal, decimal? Tax, decimal? Total, List<LineInput>? Lines);

    /// <summary>A reviewer fixes extracted fields; every change is audited and the rules run again.</summary>
    private static async Task<IResult> Correct(
        int id, CorrectionRequest req, HttpContext http, ApGuardDbContext db, InvoiceProcessor processor, CancellationToken ct)
    {
        var inv = await db.Invoices.Include(i => i.Lines).Include(i => i.Findings).FirstOrDefaultAsync(i => i.Id == id, ct);
        if (inv is null) return Results.NotFound();
        // A rejected or exported invoice is final: re-running the rules could silently auto-approve it.
        if (inv.Status is InvoiceStatus.Uploaded or InvoiceStatus.Processing or InvoiceStatus.Rejected or InvoiceStatus.Exported)
            return Results.Conflict($"Invoice is {inv.Status}.");
        if (req.Lines?.Any(l => string.IsNullOrWhiteSpace(l.Description)) == true)
            return Results.BadRequest("Every line needs a description.");

        var user = UserOf(http);
        var changes = 0;
        void Set<T>(string field, T? oldValue, T? newValue, Action<T?> apply, bool sensitive = false)
        {
            if (newValue is null || Equals(oldValue, newValue)) return;
            if (newValue is string s && string.Equals(s.Trim(), oldValue as string, StringComparison.Ordinal)) return;
            apply(newValue is string str ? (T)(object)str.Trim() : newValue);
            changes++;
            db.AuditEntries.Add(new AuditEntry
            {
                InvoiceId = id, Action = "corrected", User = user,
                Detail = sensitive ? $"{field}: changed (ending {Last4(newValue as string)})" : $"{field}: '{oldValue}' → '{newValue}'",
            });
        }

        Set("VendorName", inv.VendorName, req.VendorName, v => inv.VendorName = v);
        Set("VendorTaxId", inv.VendorTaxId, req.VendorTaxId, v => inv.VendorTaxId = v);
        Set("InvoiceNumber", inv.InvoiceNumber, req.InvoiceNumber, v => inv.InvoiceNumber = v);
        Set("InvoiceDate", inv.InvoiceDate, req.InvoiceDate, v => inv.InvoiceDate = v);
        Set("DueDate", inv.DueDate, req.DueDate, v => inv.DueDate = v);
        Set("PurchaseOrderNumber", inv.PurchaseOrderNumber, req.PurchaseOrderNumber, v => inv.PurchaseOrderNumber = v);
        Set("BankAccountNumber", inv.BankAccountNumber, req.BankAccountNumber, v => inv.BankAccountNumber = v, sensitive: true);
        Set("Currency", inv.Currency, req.Currency?.ToUpperInvariant(), v => inv.Currency = v);
        Set("Subtotal", inv.Subtotal, req.Subtotal, v => inv.Subtotal = v);
        Set("Tax", inv.Tax, req.Tax, v => inv.Tax = v);
        Set("Total", inv.Total, req.Total, v => inv.Total = v);

        if (req.Lines is not null && !SameLines(inv.Lines, req.Lines))
        {
            db.InvoiceLines.RemoveRange(inv.Lines);
            inv.Lines = req.Lines.Select(l => new InvoiceLine
            {
                Sku = string.IsNullOrWhiteSpace(l.Sku) ? null : l.Sku.Trim(), Description = l.Description.Trim(),
                Quantity = l.Quantity, UnitPrice = l.UnitPrice, Amount = l.Amount,
            }).ToList();
            changes++;
            db.AuditEntries.Add(new AuditEntry { InvoiceId = id, Action = "corrected", User = user, Detail = $"Lines: {req.Lines.Count} line(s) replaced" });
        }

        if (changes == 0) return Results.Ok(new { inv.Id, Status = inv.Status.ToString(), changes });

        inv.ErrorMessage = null;   // a reviewer filled in what extraction could not; the old error no longer applies
        await processor.EvaluateAsync(inv, ct);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { inv.Id, Status = inv.Status.ToString(), changes });
    }

    private static bool SameLines(List<InvoiceLine> current, List<LineInput> incoming) =>
        current.Count == incoming.Count && current.Zip(incoming).All(p =>
            (p.First.Sku ?? "") == (p.Second.Sku?.Trim() ?? "") && p.First.Description == p.Second.Description.Trim()
            && p.First.Quantity == p.Second.Quantity && p.First.UnitPrice == p.Second.UnitPrice && p.First.Amount == p.Second.Amount);

    private static async Task<IResult> Decide(int id, HttpContext http, ApGuardDbContext db, InvoiceStatus decision)
    {
        var inv = await db.Invoices.Include(i => i.Findings).FirstOrDefaultAsync(i => i.Id == id);
        if (inv is null) return Results.NotFound();
        if (inv.Status is not (InvoiceStatus.OnHold or InvoiceStatus.Approved))
            return Results.Conflict($"Cannot change an invoice that is {inv.Status}.");
        if (inv.Status == decision) return Results.Ok(new { inv.Id, Status = inv.Status.ToString() });

        // Approving accepts the open findings, so they no longer count as money at risk.
        // Rejecting keeps them open: that money was stopped.
        string? detail = null;
        if (decision == InvoiceStatus.Approved)
        {
            var open = inv.Findings.Where(f => !f.Resolved).ToList();
            open.ForEach(f => f.Resolved = true);
            if (open.Count > 0)
                detail = $"accepted {open.Count} finding(s): {string.Join(", ", open.Select(f => f.RuleCode).Distinct())}";
        }

        inv.Status = decision;
        db.AuditEntries.Add(new AuditEntry
        {
            InvoiceId = id, Action = decision.ToString().ToLowerInvariant(), Detail = detail, User = UserOf(http),
        });
        await db.SaveChangesAsync();
        return Results.Ok(new { inv.Id, Status = inv.Status.ToString() });
    }

    private static async Task<IResult> Reprocess(int id, HttpContext http, ApGuardDbContext db, ProcessingQueue queue, CancellationToken ct)
    {
        var inv = await db.Invoices.FindAsync([id], ct);
        if (inv is null) return Results.NotFound();
        if (inv.Status is InvoiceStatus.Uploaded or InvoiceStatus.Processing) return Results.Conflict("Already queued or processing.");
        if (inv.Status is InvoiceStatus.Rejected or InvoiceStatus.Exported)
            return Results.Conflict($"Invoice is {inv.Status}.");

        inv.Status = InvoiceStatus.Uploaded;
        inv.ErrorMessage = null;
        db.AuditEntries.Add(new AuditEntry { InvoiceId = id, Action = "reprocess-requested", User = UserOf(http) });
        await db.SaveChangesAsync(ct);
        await queue.EnqueueAsync(id, ct);
        return Results.Accepted($"/api/invoices/{id}");
    }

    private static async Task<IResult> ExportOne(int id, HttpContext http, ExportService export, CancellationToken ct)
    {
        try
        {
            var reference = await export.ExportAsync(id, UserOf(http), ct);
            return Results.Ok(new { id, status = nameof(InvoiceStatus.Exported), reference });
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (ExportException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    }

    /// <summary>Exports every approved invoice; one failure does not stop the others.</summary>
    private static async Task<IResult> ExportApproved(HttpContext http, ApGuardDbContext db, ExportService export, CancellationToken ct)
    {
        var ids = await db.Invoices.Where(i => i.Status == InvoiceStatus.Approved).OrderBy(i => i.Id).Select(i => i.Id).ToListAsync(ct);
        var user = UserOf(http);
        var results = new List<ExportResult>();
        foreach (var id in ids)
        {
            try { results.Add(new ExportResult(id, true, await export.ExportAsync(id, user, ct), null)); }
            catch (ExportException ex) { results.Add(new ExportResult(id, false, null, ex.Message)); }
        }
        return Results.Ok(new { exported = results.Count(r => r.Ok), failed = results.Count(r => !r.Ok), results });
    }

    public record ExportResult(int Id, bool Ok, string? Reference, string? Error);

    private static async Task<IResult> Dashboard(ApGuardDbContext db, CancellationToken ct)
    {
        var byStatus = await db.Invoices.GroupBy(i => i.Status)
            .Select(g => new { Status = g.Key.ToString(), Count = g.Count() }).ToListAsync(ct);

        // Money stopped = open findings on invoices that were held or rejected (approved ones were accepted).
        var byRule = await db.Findings
            .Where(f => !f.Resolved && db.Invoices.Any(i => i.Id == f.InvoiceId &&
                        (i.Status == InvoiceStatus.OnHold || i.Status == InvoiceStatus.Rejected)))
            .GroupBy(f => f.RuleCode)
            .Select(g => new { Rule = g.Key, Count = g.Count(), AmountAtRisk = g.Sum(f => f.AmountAtRisk) })
            .OrderByDescending(x => x.AmountAtRisk).ToListAsync(ct);

        // Several findings on one invoice can overlap (a changed bank account puts the whole total at risk,
        // an overcharge part of it again), so the headline total is capped per invoice.
        var perInvoice = await db.Invoices
            .Where(i => i.Status == InvoiceStatus.OnHold || i.Status == InvoiceStatus.Rejected)
            .Select(i => new { i.Total, AtRisk = i.Findings.Where(f => !f.Resolved).Sum(f => (decimal?)f.AmountAtRisk) ?? 0 })
            .ToListAsync(ct);

        var stats = await db.Invoices.Where(i => i.ExtractionMs != null)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Processed = g.Count(),
                AvgExtractionMs = g.Average(i => i.ExtractionMs),
                InputTokens = g.Sum(i => i.InputTokens),
                OutputTokens = g.Sum(i => i.OutputTokens),
            }).FirstOrDefaultAsync(ct);

        return Results.Ok(new
        {
            byStatus,
            byRule,
            totalAtRisk = perInvoice.Sum(x => CapAtRisk(x.AtRisk, x.Total)),
            extraction = stats,
        });
    }

    /// <summary>Money at risk on one invoice never exceeds what the invoice asks to be paid.</summary>
    internal static decimal CapAtRisk(decimal atRisk, decimal? total) =>
        total is > 0 ? Math.Min(atRisk, total.Value) : atRisk;

    private static string Last4(string? s)
    {
        var k = Keys.Normalize(s);
        return k.Length <= 4 ? k : k[^4..];
    }
}

public record InvoiceRow(
    int Id, string FileName, string Status, string? VendorName, string? InvoiceNumber, decimal? Total, string? Currency,
    DateTime UploadedAt, int Findings, decimal AmountAtRisk);

/// <summary>What the UI sees. The full bank account and the storage path never leave the server.</summary>
public record InvoiceDetail(
    int Id, string FileName, string ContentType, string Status, string Source, DateTime UploadedAt, DateTime? ProcessedAt,
    string? ErrorMessage, bool HasDocument,
    string? VendorName, string? VendorTaxId, int? VendorId, string? InvoiceNumber, DateOnly? InvoiceDate, DateOnly? DueDate,
    string? PurchaseOrderNumber, string? BankAccountLast4, string? Currency, decimal? Subtotal, decimal? Tax, decimal? Total,
    string? ModelUsed, long? InputTokens, long? OutputTokens, int? ExtractionMs, DateTime? ExportedAt, string? ExternalReference,
    decimal AmountAtRisk,
    IReadOnlyList<InvoiceDetail.Line> Lines, IReadOnlyList<InvoiceDetail.FindingDto> Findings, IReadOnlyList<InvoiceDetail.Audit> AuditTrail)
{
    public record Line(int Id, string? Sku, string Description, decimal Quantity, decimal UnitPrice, decimal Amount);
    public record FindingDto(int Id, string RuleCode, string Severity, string Message, decimal AmountAtRisk, bool Resolved);
    public record Audit(int Id, string Action, string? Detail, string User, DateTime At);

    public static InvoiceDetail From(Invoice i, bool hasDocument)
    {
        var account = Keys.Normalize(i.BankAccountNumber);
        return new InvoiceDetail(
            i.Id, i.FileName, i.ContentType, i.Status.ToString(), i.Source, i.UploadedAt, i.ProcessedAt, i.ErrorMessage, hasDocument,
            i.VendorName, i.VendorTaxId, i.VendorId, i.InvoiceNumber, i.InvoiceDate, i.DueDate, i.PurchaseOrderNumber,
            account.Length == 0 ? null : account.Length <= 4 ? account : account[^4..],
            i.Currency, i.Subtotal, i.Tax, i.Total, i.ModelUsed, i.InputTokens, i.OutputTokens, i.ExtractionMs,
            i.ExportedAt, i.ExternalReference,
            InvoiceEndpoints.CapAtRisk(i.Findings.Where(f => !f.Resolved).Sum(f => f.AmountAtRisk), i.Total),
            i.Lines.OrderBy(l => l.Id).Select(l => new Line(l.Id, l.Sku, l.Description, l.Quantity, l.UnitPrice, l.Amount)).ToList(),
            i.Findings.OrderBy(f => f.Resolved).ThenByDescending(f => f.AmountAtRisk)
                .Select(f => new FindingDto(f.Id, f.RuleCode, f.Severity.ToString(), f.Message, f.AmountAtRisk, f.Resolved)).ToList(),
            i.Audit.OrderBy(a => a.At).Select(a => new Audit(a.Id, a.Action, a.Detail, a.User, a.At)).ToList());
    }
}

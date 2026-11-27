using System.Globalization;
using System.Text;
using System.Text.Json;
using Anthropic;
using APGuard.Core.Domain;
using APGuard.Core.Extraction;
using APGuard.Core.Rules;
using APGuard.Eval;
using APGuard.Infrastructure.Ai;
using APGuard.Infrastructure.Data;
using APGuard.Infrastructure.Processing;
using APGuard.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// AP Guard evaluation tool.
//   generate                 write the synthetic invoices (PDF) and their ground truth to eval/invoices
//   run [options]            extract every invoice with Claude, run the real rules, write a report to eval/results
//     --oracle               use the ground truth instead of Claude (checks the rules and the harness; no API cost)
//     --model <id>           default claude-opus-5-5
//     --effort <level>       low | medium | high | max (default medium)
//     --only <case-id>       run one case
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
var root = FindRepoRoot();
var invoicesDir = Path.Combine(root, "eval", "invoices");
var resultsDir = Path.Combine(root, "eval", "results");

var command = args.FirstOrDefault() ?? "help";
string? Opt(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();

switch (command)
{
    case "generate":
        Directory.CreateDirectory(invoicesDir);
        foreach (var c in Cases.All)
            await File.WriteAllBytesAsync(Path.Combine(invoicesDir, c.Id + ".pdf"), Cases.Render(c));
        await File.WriteAllTextAsync(Path.Combine(invoicesDir, "truth.json"),
            JsonSerializer.Serialize(Cases.All.Select(c => new { c.Id, c.Purpose, c.ExpectedRules, c.Truth }),
                new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Wrote {Cases.All.Count} invoices and truth.json to {invoicesDir}");
        return 0;

    case "run":
        var oracle = args.Contains("--oracle");
        var model = Opt("--model") ?? "claude-opus-5-5";
        var effort = Opt("--effort") ?? "medium";
        var only = Opt("--only");
        var cases = Cases.All.Where(c => only is null || c.Id == only).ToList();
        if (cases.Count == 0) { Console.Error.WriteLine($"No case '{only}'."); return 1; }
        if (!File.Exists(Path.Combine(invoicesDir, cases[0].Id + ".pdf")))
        {
            Console.Error.WriteLine("Invoices not generated yet. Run: dotnet run --project tools/APGuard.Eval -- generate");
            return 1;
        }

        IInvoiceExtractor? claude = oracle ? null : new ClaudeInvoiceExtractor(new AnthropicClient(),
            Options.Create(new ClaudeOptions { Model = model, Effort = effort, MaxTokens = 16000 }));

        var results = new List<CaseResult>();
        foreach (var c in cases)
        {
            Console.Write($"{c.Id,-28}");
            var r = await RunCaseAsync(c, oracle ? new OracleExtractor(c.Truth) : claude!, invoicesDir);
            results.Add(r);
            Console.WriteLine(r.Error is not null ? $"ERROR {r.Error}"
                : $"fields {r.FieldsCorrect}/{r.FieldsTotal}  rules {(r.RulesCorrect ? "ok" : "WRONG")}  {r.ElapsedMs} ms");
        }

        Directory.CreateDirectory(resultsDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var label = oracle ? "oracle" : $"{model}-{effort}";
        var report = Report.Markdown(results, label, oracle ? null : model);
        var mdPath = Path.Combine(resultsDir, $"{stamp}-{label}.md");
        await File.WriteAllTextAsync(mdPath, report);
        await File.WriteAllTextAsync(Path.ChangeExtension(mdPath, ".json"),
            JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine();
        Console.WriteLine(Report.Summary(results, oracle ? null : model));
        Console.WriteLine($"Report: {mdPath}");
        return results.All(r => r.Error is null && r.RulesCorrect) ? 0 : 2;

    default:
        Console.WriteLine("Usage: dotnet run --project tools/APGuard.Eval -- generate | run [--oracle] [--model id] [--effort level] [--only case]");
        return command == "help" ? 0 : 1;
}

static async Task<CaseResult> RunCaseAsync(EvalCase c, IInvoiceExtractor extractor, string invoicesDir)
{
    // Every case gets a fresh copy of the demo ERP data, so cases cannot affect each other.
    await using var conn = new SqliteConnection("Data Source=:memory:");
    await conn.OpenAsync();
    await using var db = new ApGuardDbContext(new DbContextOptionsBuilder<ApGuardDbContext>().UseSqlite(conn).Options);
    await db.Database.EnsureCreatedAsync();
    await SeedData.EnsureSeededAsync(db);

    var invoice = new Invoice { FileName = c.Id + ".pdf", StoragePath = c.Id + ".pdf", ContentType = "application/pdf" };
    db.Invoices.Add(invoice);
    await db.SaveChangesAsync();

    var recording = new RecordingExtractor(extractor);
    var processor = new InvoiceProcessor(db, new LocalFileStorage(invoicesDir), recording, RulesEngine.Default(),
        NullLogger<InvoiceProcessor>.Instance);
    await processor.ProcessAsync(invoice.Id);

    if (invoice.Status == InvoiceStatus.Failed || recording.Result is null)
        return new CaseResult(c.Id, c.Purpose, 0, 0, [], false, c.ExpectedRules, [], 0, 0, 0, invoice.ErrorMessage ?? "no result");

    var fields = Compare.Fields(c.Truth, recording.Result.Invoice);
    var got = invoice.Findings.Select(f => f.RuleCode).Distinct().OrderBy(x => x).ToArray();
    var expected = c.ExpectedRules.OrderBy(x => x).ToArray();
    return new CaseResult(c.Id, c.Purpose, fields.Count(f => f.Ok), fields.Count, fields.Where(f => !f.Ok).ToList(),
        got.SequenceEqual(expected), expected, got,
        recording.Result.ElapsedMs, recording.Result.InputTokens, recording.Result.OutputTokens, null);
}

static string FindRepoRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "APGuard.slnx"))) return dir.FullName;
    return Directory.GetCurrentDirectory();
}

namespace APGuard.Eval
{
    public record FieldCheck(string Field, string Expected, string Actual, bool Ok);

    public record CaseResult(
        string Id, string Purpose, int FieldsCorrect, int FieldsTotal, List<FieldCheck> Misses,
        bool RulesCorrect, string[] ExpectedRules, string[] ActualRules,
        int ElapsedMs, long InputTokens, long OutputTokens, string? Error);

    /// <summary>Returns the ground truth as if the model had read it perfectly.</summary>
    public class OracleExtractor(ExtractedInvoice truth) : IInvoiceExtractor
    {
        public Task<ExtractionResult> ExtractAsync(byte[] content, string contentType, CancellationToken ct = default) =>
            Task.FromResult(new ExtractionResult(truth, "oracle", 0, 0, 0));
    }

    public class RecordingExtractor(IInvoiceExtractor inner) : IInvoiceExtractor
    {
        public ExtractionResult? Result { get; private set; }

        public async Task<ExtractionResult> ExtractAsync(byte[] content, string contentType, CancellationToken ct = default) =>
            Result = await inner.ExtractAsync(content, contentType, ct);
    }

    public static class Compare
    {
        public static List<FieldCheck> Fields(ExtractedInvoice t, ExtractedInvoice a)
        {
            var checks = new List<FieldCheck>
            {
                Text("vendor_name", t.VendorName, a.VendorName),
                Key("vendor_tax_id", t.VendorTaxId, a.VendorTaxId),
                Key("invoice_number", t.InvoiceNumber, a.InvoiceNumber),
                new("invoice_date", $"{t.InvoiceDate}", $"{a.InvoiceDate}", t.InvoiceDate == a.InvoiceDate),
                new("due_date", $"{t.DueDate}", $"{a.DueDate}", t.DueDate == a.DueDate),
                Key("purchase_order_number", t.PurchaseOrderNumber, a.PurchaseOrderNumber),
                Key("bank_account_number", t.BankAccountNumber, a.BankAccountNumber),
                Key("currency", t.Currency, a.Currency),
                Num("subtotal", t.Subtotal, a.Subtotal),
                Num("tax", t.Tax, a.Tax),
                Num("total", t.Total, a.Total),
                new("line_count", $"{t.Lines.Count}", $"{a.Lines.Count}", t.Lines.Count == a.Lines.Count),
            };
            for (var i = 0; i < Math.Min(t.Lines.Count, a.Lines.Count); i++)
            {
                var (x, y) = (t.Lines[i], a.Lines[i]);
                checks.Add(Key($"line{i + 1}.sku", x.Sku, y.Sku));
                checks.Add(Num($"line{i + 1}.quantity", x.Quantity, y.Quantity));
                checks.Add(Num($"line{i + 1}.unit_price", x.UnitPrice, y.UnitPrice));
                checks.Add(Num($"line{i + 1}.amount", x.Amount, y.Amount));
            }
            return checks;
        }

        private static FieldCheck Text(string f, string? e, string? a) =>
            new(f, e ?? "null", a ?? "null", string.Equals(e?.Trim(), a?.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>References are compared the way the rules compare them: ignoring case, spaces and punctuation.</summary>
        private static FieldCheck Key(string f, string? e, string? a) =>
            new(f, e ?? "null", a ?? "null", Keys.Normalize(e) == Keys.Normalize(a));

        private static FieldCheck Num(string f, decimal? e, decimal? a) =>
            new(f, e?.ToString() ?? "null", a?.ToString() ?? "null", e is null ? a is null : a is not null && Math.Abs(e.Value - a.Value) < 0.005m);
    }

    public static class Report
    {
        /// <summary>USD per million tokens (input, output), first-party API list prices.</summary>
        private static readonly Dictionary<string, (decimal In, decimal Out)> Prices = new()
        {
            ["claude-opus-5-5"] = (4m, 20m),
            ["claude-sonnet-5-5"] = (2m, 10m),
            ["claude-haiku-5-5"] = (0.10m, 0.50m),
            ["claude-fable-5-2"] = (8m, 40m),
        };

        private static decimal? Cost(CaseResult r, string? model) =>
            model is not null && Prices.TryGetValue(model, out var p)
                ? (r.InputTokens * p.In + r.OutputTokens * p.Out) / 1_000_000m : null;

        public static string Summary(IReadOnlyList<CaseResult> rs, string? model)
        {
            var ok = rs.Where(r => r.Error is null).ToList();
            var fieldAcc = ok.Sum(r => r.FieldsTotal) == 0 ? 0 : 100.0 * ok.Sum(r => r.FieldsCorrect) / ok.Sum(r => r.FieldsTotal);
            var perfect = ok.Count(r => r.FieldsCorrect == r.FieldsTotal);
            var rules = rs.Count(r => r.RulesCorrect);
            var cost = ok.Select(r => Cost(r, model)).Where(c => c is not null).Sum(c => c!.Value);
            var lat = ok.Select(r => r.ElapsedMs).Order().ToList();
            var sb = new StringBuilder();
            sb.AppendLine($"Documents: {rs.Count} ({rs.Count - ok.Count} failed)");
            sb.AppendLine($"Field accuracy: {fieldAcc:0.0}%  ·  documents read perfectly: {perfect}/{ok.Count}");
            sb.AppendLine($"Correct decision (expected checks fired, nothing else): {rules}/{rs.Count}");
            if (model is not null && lat.Count > 0)
            {
                sb.AppendLine($"Latency: median {lat[lat.Count / 2]:N0} ms, p90 {lat[(int)Math.Min(lat.Count - 1, Math.Ceiling(lat.Count * 0.9) - 1)]:N0} ms");
                sb.AppendLine($"Cost: ${cost:0.0000} total, ${(ok.Count == 0 ? 0 : cost / ok.Count):0.0000} per document " +
                              $"({ok.Sum(r => r.InputTokens):N0} in / {ok.Sum(r => r.OutputTokens):N0} out tokens)");
            }
            return sb.ToString();
        }

        public static string Markdown(IReadOnlyList<CaseResult> rs, string label, string? model)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# AP Guard extraction eval — {label}");
            sb.AppendLine();
            sb.AppendLine($"Run {DateTime.Now:yyyy-MM-dd HH:mm}. Synthetic invoices from `tools/APGuard.Eval/Cases.cs`.");
            sb.AppendLine();
            sb.AppendLine("```");
            sb.Append(Summary(rs, model));
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("| Case | Purpose | Fields | Expected checks | Fired | Decision | ms | Cost |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var r in rs)
                sb.AppendLine($"| {r.Id} | {r.Purpose} | {(r.Error is null ? $"{r.FieldsCorrect}/{r.FieldsTotal}" : "error")} | " +
                              $"{Join(r.ExpectedRules)} | {Join(r.ActualRules)} | {(r.RulesCorrect ? "✅" : "❌")} | {r.ElapsedMs:N0} | " +
                              $"{(Cost(r, model) is { } c ? $"${c:0.0000}" : "—")} |");

            var misses = rs.SelectMany(r => r.Misses.Select(m => (r.Id, m))).ToList();
            if (misses.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Field misses");
                sb.AppendLine();
                sb.AppendLine("| Case | Field | Expected | Got |");
                sb.AppendLine("|---|---|---|---|");
                foreach (var (id, m) in misses) sb.AppendLine($"| {id} | {m.Field} | {m.Expected} | {m.Actual} |");
            }

            var errors = rs.Where(r => r.Error is not null).ToList();
            if (errors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Errors");
                foreach (var e in errors) sb.AppendLine($"- {e.Id}: {e.Error}");
            }
            return sb.ToString();
        }

        private static string Join(string[] codes) => codes.Length == 0 ? "—" : string.Join(", ", codes);
    }
}

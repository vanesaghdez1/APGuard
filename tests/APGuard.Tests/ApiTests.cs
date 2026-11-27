using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using APGuard.Core.Domain;
using APGuard.Core.Extraction;
using APGuard.Infrastructure.Data;
using APGuard.Infrastructure.Webhooks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace APGuard.Tests;

/// <summary>End-to-end through HTTP: upload → worker → rules → review → export → webhooks.</summary>
public class ApiTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        await _app.InitAsync();
        _http = _app.CreateClient();
        _http.DefaultRequestHeaders.Add("X-User", Uri.EscapeDataString("maría"));
    }

    public Task DisposeAsync()
    {
        _http.Dispose();
        _app.Dispose();
        return Task.CompletedTask;
    }

    // Nova, PO-1002: 100 boxes ordered at 45.00, warehouse received 80.
    private static ExtractedInvoice Nova(string number, decimal qty, string? account = "000987654321", string po = "PO-1002") => new()
    {
        VendorName = "Nova Packaging Co.", VendorTaxId = "NPC-000222", InvoiceNumber = number,
        InvoiceDate = new DateOnly(2026, 11, 2), PurchaseOrderNumber = po, BankAccountNumber = account, Currency = "USD",
        Subtotal = qty * 45m, Tax = 0m, Total = qty * 45m,
        Lines = [new ExtractedLine("BOX-L", "Corrugated box, large", qty, 45m, qty * 45m)],
    };

    private async Task<int> UploadAsync(string key, ExtractedInvoice extracted)
    {
        _app.Extractor.ByContent[key] = extracted;
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(key));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "files", $"{key}.pdf");

        var res = await _http.PostAsync("/api/invoices", form);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("ids")[0].GetInt32();
    }

    [Fact]
    public async Task Clean_invoice_is_auto_approved_and_detail_hides_sensitive_fields()
    {
        var id = await UploadAsync("clean", Nova("N-100", 80));
        var inv = await _app.WaitProcessedAsync(id);
        Assert.Equal(InvoiceStatus.Approved, inv.Status);

        var json = await _http.GetStringAsync($"/api/invoices/{id}");
        var detail = JsonDocument.Parse(json).RootElement;
        Assert.Equal("4321", detail.GetProperty("bankAccountLast4").GetString());
        Assert.DoesNotContain("000987654321", json);
        Assert.DoesNotContain("storagePath", json, StringComparison.OrdinalIgnoreCase);
        Assert.True(detail.GetProperty("hasDocument").GetBoolean());
        Assert.Contains(detail.GetProperty("auditTrail").EnumerateArray(), a => a.GetProperty("user").GetString() == "maría");

        var doc = await _http.GetAsync($"/api/invoices/{id}/document");
        Assert.Equal("application/pdf", doc.Content.Headers.ContentType?.MediaType);
        Assert.Equal("clean", await doc.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task One_bad_file_rejects_the_whole_upload_and_saves_nothing()
    {
        using var form = new MultipartFormDataContent();
        var good = new ByteArrayContent("good"u8.ToArray());
        good.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        var bad = new ByteArrayContent("bad"u8.ToArray());
        bad.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(good, "files", "good.pdf");
        form.Add(bad, "files", "bad.txt");

        var res = await _http.PostAsync("/api/invoices", form);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        await using var db = _app.NewDb();
        Assert.Equal(1, await db.Invoices.CountAsync());   // only the seeded invoice
    }

    [Fact]
    public async Task Second_invoice_for_already_billed_goods_is_held()
    {
        var first = await _app.WaitProcessedAsync(await UploadAsync("first", Nova("N-200", 60)));
        Assert.Equal(InvoiceStatus.Approved, first.Status);

        // 80 received, 60 already billed: billing 30 more is 10 over.
        var second = await _app.WaitProcessedAsync(await UploadAsync("second", Nova("N-201", 30, po: "po 1002")));

        Assert.Equal(InvoiceStatus.OnHold, second.Status);
        var f = Assert.Single(second.Findings);
        Assert.Equal("QTY_OVER_RECEIVED", f.RuleCode);
        Assert.Equal(450m, f.AmountAtRisk);   // 10 boxes * 45
    }

    [Fact]
    public async Task Approving_a_held_invoice_resolves_its_findings()
    {
        var id = await UploadAsync("fraud", Nova("N-300", 80, account: "999988887777"));
        Assert.Equal(InvoiceStatus.OnHold, (await _app.WaitProcessedAsync(id)).Status);

        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"/api/invoices/{id}/approve", null)).StatusCode);

        await using var db = _app.NewDb();
        Assert.All(await db.Findings.Where(f => f.InvoiceId == id).ToListAsync(), f => Assert.True(f.Resolved));
        var audit = await db.AuditEntries.Where(a => a.InvoiceId == id && a.Action == "approved").SingleAsync();
        Assert.Equal("maría", audit.User);
        Assert.Contains("BANK_ACCOUNT_CHANGED", audit.Detail);
    }

    [Fact]
    public async Task Money_at_risk_on_one_invoice_never_exceeds_its_total()
    {
        // New bank account (whole 4,500 at risk) and 20 boxes over receipt (900): overlapping, not additive.
        var id = await UploadAsync("overlap", Nova("N-350", 100, account: "999988887777"));
        Assert.Equal(InvoiceStatus.OnHold, (await _app.WaitProcessedAsync(id)).Status);

        var detail = JsonDocument.Parse(await _http.GetStringAsync($"/api/invoices/{id}")).RootElement;
        Assert.Equal(2, detail.GetProperty("findings").GetArrayLength());
        Assert.Equal(4500m, detail.GetProperty("amountAtRisk").GetDecimal());
    }

    [Fact]
    public async Task Rejected_invoice_cannot_be_corrected_or_reprocessed()
    {
        var id = await UploadAsync("rejectme", Nova("N-400", 100));   // 100 billed, 80 received
        Assert.Equal(InvoiceStatus.OnHold, (await _app.WaitProcessedAsync(id)).Status);
        await _http.PostAsync($"/api/invoices/{id}/reject", null);

        var correct = await _http.PutAsJsonAsync($"/api/invoices/{id}", new { total = 1m });
        var reprocess = await _http.PostAsync($"/api/invoices/{id}/reprocess", null);

        Assert.Equal(HttpStatusCode.Conflict, correct.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, reprocess.StatusCode);
        await using var db = _app.NewDb();
        Assert.Equal(InvoiceStatus.Rejected, (await db.Invoices.FindAsync(id))!.Status);
    }

    [Fact]
    public async Task Correcting_a_field_reruns_the_rules()
    {
        var wrongPo = Nova("N-500", 80, po: "PO-9999");
        var id = await UploadAsync("wrongpo", wrongPo);
        var held = await _app.WaitProcessedAsync(id);
        Assert.Contains(held.Findings, f => f.RuleCode == "NO_PURCHASE_ORDER");

        var res = await _http.PutAsJsonAsync($"/api/invoices/{id}", new { purchaseOrderNumber = "PO-1002" });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await using var db = _app.NewDb();
        var inv = await db.Invoices.Include(i => i.Findings).FirstAsync(i => i.Id == id);
        Assert.Equal(InvoiceStatus.Approved, inv.Status);
        Assert.DoesNotContain(inv.Findings, f => !f.Resolved);
    }

    [Fact]
    public async Task Approved_invoice_exports_to_csv_and_sends_signed_webhooks()
    {
        var id = await UploadAsync("export", Nova("N-600", 80));
        Assert.Equal(InvoiceStatus.Approved, (await _app.WaitProcessedAsync(id)).Status);

        var res = await _http.PostAsync($"/api/invoices/{id}/export", null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        await using (var db = _app.NewDb())
        {
            var inv = await db.Invoices.FindAsync(id);
            Assert.Equal(InvoiceStatus.Exported, inv!.Status);
            var csv = Directory.GetFiles(Path.Combine(_app.Dir, "exports"), inv.ExternalReference!, SearchOption.AllDirectories).Single();
            var lines = await File.ReadAllLinesAsync(csv);
            Assert.StartsWith("VendorTaxId,", lines[0]);
            Assert.Contains("NPC-000222", lines[1]);
            Assert.Contains("N-600", lines[1]);
        }

        // Exporting twice is refused.
        Assert.Equal(HttpStatusCode.Conflict, (await _http.PostAsync($"/api/invoices/{id}/export", null)).StatusCode);

        var events = await WaitForEventsAsync(id, "invoice.exported");
        Assert.Contains("invoice.received", events.Select(e => e.Event));
        Assert.Contains("invoice.approved", events.Select(e => e.Event));
        foreach (var (req, body) in _app.Webhooks.Calls)
            Assert.Equal("sha256=" + WebhookSender.Sign(TestApp.WebhookSecret, body), req.Headers.GetValues("X-APGuard-Signature").Single());
    }

    [Fact]
    public async Task Invoices_left_processing_are_picked_up_after_a_restart()
    {
        // Simulate a crash: an invoice stuck in Processing with its file already stored.
        _app.Extractor.ByContent["stuck"] = Nova("N-700", 80);
        var uploads = Path.Combine(_app.Dir, "uploads", "stuck");
        Directory.CreateDirectory(uploads);
        await File.WriteAllTextAsync(Path.Combine(uploads, "stuck.pdf"), "stuck");

        int id;
        await using (var db = _app.NewDb())
        {
            var inv = new Invoice { FileName = "stuck.pdf", StoragePath = "stuck/stuck.pdf", ContentType = "application/pdf", Status = InvoiceStatus.Processing };
            db.Invoices.Add(inv);
            await db.SaveChangesAsync();
            id = inv.Id;
        }

        // A fresh host plays the role of the restarted API.
        using var restarted = new TestAppSharing(_app);
        restarted.CreateClient();

        Assert.Equal(InvoiceStatus.Approved, (await _app.WaitProcessedAsync(id)).Status);
    }

    private async Task<List<InvoiceEvent>> WaitForEventsAsync(int id, string last)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var events = _app.Webhooks.Calls
                .Select(c => JsonSerializer.Deserialize<InvoiceEvent>(c.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
                .Where(e => e.InvoiceId == id).ToList();
            if (events.Any(e => e.Event == last)) return events;
            if (DateTime.UtcNow > until) throw new TimeoutException($"No {last} event; got {string.Join(", ", events.Select(e => e.Event))}");
            await Task.Delay(50);
        }
    }
}

/// <summary>A second host over the same database, folders and fakes (used to simulate a restart).</summary>
public class TestAppSharing(TestApp original) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:MigrateOnStartup", "false");
        builder.UseSetting("Storage:Root", Path.Combine(original.Dir, "uploads"));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<ApGuardDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<ApGuardDbContext>>();
            services.AddDbContext<ApGuardDbContext>(o => o.UseSqlite($"Data Source={original.DbPath}"));
            services.RemoveAll<IInvoiceExtractor>();
            services.AddSingleton<IInvoiceExtractor>(original.Extractor);
        });
    }
}

using System.Collections.Concurrent;
using System.Net;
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

/// <summary>Extractor stand-in: returns whatever the test registered for a file name, or throws for unknown files.</summary>
public class FakeExtractor : IInvoiceExtractor
{
    public ConcurrentDictionary<string, ExtractedInvoice> ByContent { get; } = new();

    public Task<ExtractionResult> ExtractAsync(byte[] content, string contentType, CancellationToken ct = default)
    {
        var key = System.Text.Encoding.UTF8.GetString(content);
        if (!ByContent.TryGetValue(key, out var inv)) throw new InvalidOperationException($"No fake extraction for '{key}'.");
        return Task.FromResult(new ExtractionResult(inv, "fake-model", 1000, 200, 5));
    }
}

/// <summary>Records outgoing webhook calls instead of sending them.</summary>
public class RecordingHandler : HttpMessageHandler
{
    public ConcurrentQueue<(HttpRequestMessage Request, string Body)> Calls { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls.Enqueue((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}

/// <summary>
/// The real API (endpoints, worker, rules, intake, export, webhooks) on a SQLite file database,
/// with the AI call replaced by <see cref="FakeExtractor"/>.
/// </summary>
public class TestApp : WebApplicationFactory<Program>
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "apguard-tests", Guid.NewGuid().ToString("N"));
    public FakeExtractor Extractor { get; } = new();
    public RecordingHandler Webhooks { get; } = new();
    public string DbPath => Path.Combine(Dir, "apguard.db");
    public const string WebhookSecret = "test-secret";

    public TestApp() => Directory.CreateDirectory(Dir);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:MigrateOnStartup", "false");
        builder.UseSetting("Storage:Root", Path.Combine(Dir, "uploads"));
        builder.UseSetting("Export:Target", "Csv");
        builder.UseSetting("Export:CsvFolder", Path.Combine(Dir, "exports"));
        builder.UseSetting("Webhooks:Endpoints:0:Url", "https://hooks.test/apguard");
        builder.UseSetting("Webhooks:Endpoints:0:Secret", WebhookSecret);

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<ApGuardDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<ApGuardDbContext>>();
            services.AddDbContext<ApGuardDbContext>((sp, o) => o
                .UseSqlite($"Data Source={DbPath}")
                .AddInterceptors(sp.GetRequiredService<InvoiceEventInterceptor>()));

            services.RemoveAll<IInvoiceExtractor>();
            services.AddSingleton<IInvoiceExtractor>(Extractor);
            services.AddHttpClient("webhooks").ConfigurePrimaryHttpMessageHandler(() => Webhooks);
        });
    }

    /// <summary>Creates and seeds the database before the host (and its worker) starts.</summary>
    public async Task InitAsync()
    {
        var options = new DbContextOptionsBuilder<ApGuardDbContext>().UseSqlite($"Data Source={DbPath}").Options;
        await using var db = new ApGuardDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await SeedData.EnsureSeededAsync(db);
    }

    public ApGuardDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApGuardDbContext>().UseSqlite($"Data Source={DbPath}").Options);

    public async Task<Invoice> WaitProcessedAsync(int id, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            await using var db = NewDb();
            var inv = await db.Invoices.AsNoTracking().Include(i => i.Findings).Include(i => i.Lines).FirstAsync(i => i.Id == id);
            if (inv.Status is not (InvoiceStatus.Uploaded or InvoiceStatus.Processing)) return inv;
            if (DateTime.UtcNow > until) throw new TimeoutException($"Invoice {id} still {inv.Status}.");
            await Task.Delay(50);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
    }
}

using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using APGuard.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace APGuard.Infrastructure.Webhooks;

public class WebhookOptions
{
    public List<WebhookEndpoint> Endpoints { get; set; } = [];
}

public class WebhookEndpoint
{
    public string Url { get; set; } = "";
    /// <summary>Shared secret for the X-APGuard-Signature HMAC. Keep it out of appsettings in production.</summary>
    public string? Secret { get; set; }
    /// <summary>Event names to send (e.g. "invoice.held"); empty means all.</summary>
    public List<string> Events { get; set; } = [];
}

public record InvoiceEvent(
    string Event, int InvoiceId, string Status, string? PreviousStatus,
    string? VendorName, string? InvoiceNumber, decimal? Total, string? Currency, DateTime At)
{
    public static string NameFor(InvoiceStatus status) => status switch
    {
        InvoiceStatus.Uploaded => "invoice.received",
        InvoiceStatus.OnHold => "invoice.held",
        InvoiceStatus.Approved => "invoice.approved",
        InvoiceStatus.Rejected => "invoice.rejected",
        InvoiceStatus.Exported => "invoice.exported",
        InvoiceStatus.Failed => "invoice.failed",
        _ => "invoice.processing",
    };
}

/// <summary>Queue between the database interceptor and the HTTP sender, so saving never waits on a webhook.</summary>
public class WebhookDispatcher(IOptions<WebhookOptions> options)
{
    private readonly Channel<InvoiceEvent> _channel = Channel.CreateUnbounded<InvoiceEvent>();

    public bool Enabled => options.Value.Endpoints.Count > 0;

    public void Publish(InvoiceEvent e)
    {
        if (Enabled && e.Event != "invoice.processing") _channel.Writer.TryWrite(e);
    }

    internal IAsyncEnumerable<InvoiceEvent> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

/// <summary>
/// Watches every SaveChanges for invoices that were created or changed status, and publishes an event
/// once the save has committed. No call site has to remember to send a webhook.
/// </summary>
public class InvoiceEventInterceptor(WebhookDispatcher dispatcher) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, List<(Invoice Invoice, string? Previous)>> _pending = new();

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        Capture(eventData.Context);
        return base.SavingChangesAsync(eventData, result, ct);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
    {
        Flush(eventData.Context);
        return base.SavedChangesAsync(eventData, result, ct);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Flush(eventData.Context);
        return base.SavedChanges(eventData, result);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken ct = default)
    {
        if (eventData.Context is { } c) _pending.Remove(c);
        return base.SaveChangesFailedAsync(eventData, ct);
    }

    private void Capture(DbContext? context)
    {
        if (context is null || !dispatcher.Enabled) return;
        var changes = new List<(Invoice, string?)>();
        foreach (var entry in context.ChangeTracker.Entries<Invoice>())
        {
            if (entry.State == EntityState.Added)
                changes.Add((entry.Entity, null));
            else if (entry.State == EntityState.Modified && entry.Property(i => i.Status).IsModified
                     && entry.Property(i => i.Status).OriginalValue != entry.Entity.Status)
                changes.Add((entry.Entity, entry.Property(i => i.Status).OriginalValue.ToString()));
        }
        if (changes.Count > 0) _pending.AddOrUpdate(context, changes);
    }

    private void Flush(DbContext? context)
    {
        if (context is null || !_pending.TryGetValue(context, out var changes)) return;
        _pending.Remove(context);
        foreach (var (inv, previous) in changes)
            dispatcher.Publish(new InvoiceEvent(
                InvoiceEvent.NameFor(inv.Status), inv.Id, inv.Status.ToString(), previous,
                inv.VendorName, inv.InvoiceNumber, inv.Total, inv.Currency, DateTime.UtcNow));
    }
}

/// <summary>Sends queued events to every configured endpoint, signed with HMAC-SHA256, with retries.</summary>
public class WebhookSender(
    WebhookDispatcher dispatcher, IHttpClientFactory http, IOptions<WebhookOptions> options, ILogger<WebhookSender> log)
    : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxAttempts = 4;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var e in dispatcher.ReadAllAsync(stoppingToken))
        {
            var body = JsonSerializer.Serialize(e, Json);
            foreach (var endpoint in options.Value.Endpoints.Where(x => x.Events.Count == 0 || x.Events.Contains(e.Event)))
                await SendAsync(endpoint, e, body, stoppingToken);
        }
    }

    private async Task SendAsync(WebhookEndpoint endpoint, InvoiceEvent e, string body, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint.Url)
                {
                    Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
                };
                req.Headers.Add("X-APGuard-Event", e.Event);
                if (!string.IsNullOrEmpty(endpoint.Secret))
                    req.Headers.Add("X-APGuard-Signature", "sha256=" + Sign(endpoint.Secret, body));

                using var res = await http.CreateClient("webhooks").SendAsync(req, ct);
                if (res.IsSuccessStatusCode) return;
                log.LogWarning("Webhook {Url} returned {Status} for {Event} (attempt {Attempt})",
                    endpoint.Url, (int)res.StatusCode, e.Event, attempt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Webhook {Url} failed for {Event} (attempt {Attempt})", endpoint.Url, e.Event, attempt);
            }

            if (attempt < MaxAttempts) await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
        }
        log.LogError("Webhook {Url} gave up on {Event} for invoice {Id}", endpoint.Url, e.Event, e.InvoiceId);
    }

    /// <summary>Receivers verify with HMAC-SHA256(secret, raw body), lowercase hex.</summary>
    public static string Sign(string secret, string body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
}

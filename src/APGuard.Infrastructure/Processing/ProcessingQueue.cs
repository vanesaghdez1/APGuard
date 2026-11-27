using System.Threading.Channels;
using APGuard.Core.Domain;
using APGuard.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace APGuard.Infrastructure.Processing;

/// <summary>In-process queue: intake returns immediately and the worker does the slow part.</summary>
public class ProcessingQueue
{
    private readonly Channel<int> _channel = Channel.CreateUnbounded<int>();

    public ValueTask EnqueueAsync(int invoiceId, CancellationToken ct = default) =>
        _channel.Writer.WriteAsync(invoiceId, ct);

    public IAsyncEnumerable<int> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

public class ProcessingWorker(ProcessingQueue queue, IServiceScopeFactory scopes, ILogger<ProcessingWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverPendingAsync(stoppingToken);

        await foreach (var id in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<InvoiceProcessor>().ProcessAsync(id, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Unhandled error processing invoice {Id}", id);
            }
        }
    }

    /// <summary>
    /// The queue lives in memory, so a restart loses it. Invoices left in Uploaded or Processing
    /// (the API stopped mid-run) are queued again on startup instead of staying stuck forever.
    /// </summary>
    private async Task RecoverPendingAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApGuardDbContext>();
            var pending = await db.Invoices
                .Where(i => i.Status == InvoiceStatus.Uploaded || i.Status == InvoiceStatus.Processing)
                .OrderBy(i => i.Id)
                .Select(i => i.Id)
                .ToListAsync(ct);

            foreach (var id in pending) await queue.EnqueueAsync(id, ct);
            if (pending.Count > 0) log.LogInformation("Re-queued {Count} pending invoice(s) after startup", pending.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Could not re-queue pending invoices on startup");
        }
    }
}

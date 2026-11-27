using Anthropic;
using APGuard.Core.Extraction;
using APGuard.Core.Rules;
using APGuard.Infrastructure.Ai;
using APGuard.Infrastructure.Data;
using APGuard.Infrastructure.Export;
using APGuard.Infrastructure.Intake;
using APGuard.Infrastructure.Processing;
using APGuard.Infrastructure.Storage;
using APGuard.Infrastructure.Webhooks;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace APGuard.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddApGuardInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        // Database, with the interceptor that turns status changes into webhook events.
        services.Configure<WebhookOptions>(config.GetSection("Webhooks"));
        services.AddSingleton<WebhookDispatcher>();
        services.AddSingleton<InvoiceEventInterceptor>();
        services.AddDbContext<ApGuardDbContext>((sp, o) => o
            .UseSqlServer(config.GetConnectionString("ApGuard"), sql => sql.EnableRetryOnFailure())
            .AddInterceptors(sp.GetRequiredService<InvoiceEventInterceptor>()));
        services.AddHttpClient("webhooks", c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddHostedService<WebhookSender>();

        // AI extraction. AnthropicClient reads ANTHROPIC_API_KEY from the environment; never put the key in appsettings.
        services.AddSingleton(_ => new AnthropicClient());
        services.Configure<ClaudeOptions>(config.GetSection("Claude"));
        if (string.Equals(config["Claude:Mode"], "Demo", StringComparison.OrdinalIgnoreCase))
        {
            // No API key needed: replays the synthetic sample invoices (see DemoReplayExtractor).
            var folder = config["Demo:InvoicesFolder"] ?? Path.Combine("..", "..", "eval", "invoices");
            services.AddSingleton<IInvoiceExtractor>(_ => new DemoReplayExtractor(Path.GetFullPath(folder)));
        }
        else
        {
            services.AddScoped<IInvoiceExtractor, ClaudeInvoiceExtractor>();
        }

        // Rules and processing.
        services.AddSingleton(_ => RulesEngine.Default(
            new PricingOptions(config.GetValue("Rules:PriceTolerancePercent", 2m))));
        services.AddScoped<InvoiceProcessor>();
        services.AddSingleton<ProcessingQueue>();
        services.AddHostedService<ProcessingWorker>();
        services.AddScoped<InvoiceIntake>();

        // Document storage: local disk in development, Azure Blob Storage in Azure.
        if (string.Equals(config["Storage:Provider"], "AzureBlob", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IDocumentStorage>(_ => new AzureBlobStorage(new BlobContainerClient(
                config["Storage:ConnectionString"] ?? throw new InvalidOperationException("Storage:ConnectionString is required for AzureBlob."),
                config["Storage:Container"] ?? "invoices")));
        }
        else
        {
            services.AddSingleton<IDocumentStorage>(_ => new LocalFileStorage(config["Storage:Root"] ?? "uploads"));
        }

        // Export to the accounting system.
        services.Configure<ExportOptions>(config.GetSection("Export"));
        services.Configure<QuickBooksOptions>(config.GetSection("QuickBooks"));
        services.AddSingleton<QuickBooksTokenCache>();
        services.AddHttpClient<QuickBooksExporter>(c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<IAccountingExporter>(sp =>
            string.Equals(sp.GetRequiredService<IOptions<ExportOptions>>().Value.Target, "QuickBooks", StringComparison.OrdinalIgnoreCase)
                ? sp.GetRequiredService<QuickBooksExporter>()
                : new CsvFileExporter(sp.GetRequiredService<IOptions<ExportOptions>>().Value.CsvFolder));
        services.AddScoped<ExportService>();

        // Email inbox intake (off unless Email:Enabled = true).
        services.Configure<EmailIntakeOptions>(config.GetSection("Email"));
        services.AddHostedService<EmailInboxPoller>();

        return services;
    }
}

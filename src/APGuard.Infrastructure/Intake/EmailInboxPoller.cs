using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace APGuard.Infrastructure.Intake;

public class EmailIntakeOptions
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 993;
    public bool UseSsl { get; set; } = true;
    public string User { get; set; } = "";
    /// <summary>Set through the environment (Email__Password), never in appsettings.</summary>
    public string Password { get; set; } = "";
    public string Folder { get; set; } = "INBOX";
    /// <summary>Processed messages are moved here (created if missing) so they are never read twice.</summary>
    public string ProcessedFolder { get; set; } = "APGuard-Processed";
    public int PollSeconds { get; set; } = 60;
    /// <summary>Optional allow-list of sender domains (e.g. "acme.example"). Empty accepts any sender.</summary>
    public List<string> AllowedSenderDomains { get; set; } = [];
}

/// <summary>
/// Polls an IMAP mailbox (e.g. ap@company.com) and turns every PDF/image attachment into an invoice.
/// </summary>
public class EmailInboxPoller(IOptions<EmailIntakeOptions> options, IServiceScopeFactory scopes, ILogger<EmailInboxPoller> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Enabled) return;
        if (string.IsNullOrEmpty(o.Host) || string.IsNullOrEmpty(o.User))
        {
            log.LogWarning("Email intake is enabled but Email:Host or Email:User is missing; not polling.");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(15, o.PollSeconds)));
        do
        {
            try
            {
                var count = await PollOnceAsync(stoppingToken);
                if (count > 0) log.LogInformation("Email intake created {Count} invoice(s)", count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Email intake poll failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<int> PollOnceAsync(CancellationToken ct)
    {
        var o = options.Value;
        using var client = new ImapClient();
        await client.ConnectAsync(o.Host, o.Port, o.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable, ct);
        await client.AuthenticateAsync(o.User, o.Password, ct);

        var inbox = await client.GetFolderAsync(o.Folder, ct);
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct);
        var processed = await GetOrCreateFolderAsync(client, o.ProcessedFolder, ct);

        var created = 0;
        foreach (var uid in await inbox.SearchAsync(SearchQuery.NotSeen, ct))
        {
            var message = await inbox.GetMessageAsync(uid, ct);
            var sender = message.From.Mailboxes.FirstOrDefault()?.Address ?? "unknown";

            if (!IsAllowedSender(sender, o.AllowedSenderDomains))
            {
                log.LogWarning("Ignoring email from {Sender}: domain not in Email:AllowedSenderDomains", sender);
                await inbox.AddFlagsAsync(uid, MessageFlags.Seen, true, ct);
                continue;
            }

            created += await IngestAsync(message, sender, ct);
            await inbox.AddFlagsAsync(uid, MessageFlags.Seen, true, ct);
            if (processed is not null) await inbox.MoveToAsync(uid, processed, ct);
        }

        await client.DisconnectAsync(true, ct);
        return created;
    }

    internal async Task<int> IngestAsync(MimeMessage message, string sender, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var intake = scope.ServiceProvider.GetRequiredService<InvoiceIntake>();
        var created = 0;

        foreach (var part in message.Attachments.OfType<MimePart>())
        {
            if (part.Content is null) continue;
            var buffer = new MemoryStream();
            await part.Content.DecodeToAsync(buffer, ct);
            var bytes = buffer.ToArray();
            var file = new IncomingFile(part.FileName ?? "attachment", part.ContentType.MimeType, bytes.Length, () => new MemoryStream(bytes));

            if (InvoiceIntake.Validate(file) is { } reason)
            {
                log.LogInformation("Skipping attachment from {Sender}: {Reason}", sender, reason);
                continue;
            }
            await intake.AcceptAsync(file, $"email:{sender}", "email", ct);
            created++;
        }
        return created;
    }

    internal static bool IsAllowedSender(string address, IReadOnlyCollection<string> domains) =>
        domains.Count == 0 || domains.Any(d => address.EndsWith("@" + d.TrimStart('@'), StringComparison.OrdinalIgnoreCase));

    private async Task<IMailFolder?> GetOrCreateFolderAsync(ImapClient client, string name, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(name)) return null;
        try
        {
            return await client.GetFolderAsync(name, ct);
        }
        catch (FolderNotFoundException)
        {
            var root = client.GetFolder(client.PersonalNamespaces[0]);
            return await root.CreateAsync(name, true, ct);
        }
    }
}

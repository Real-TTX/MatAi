using System.Globalization;
using MatAi.Core.Agents;
using MatAi.Core.Automations;
using MatAi.Core.Connectors.Mail;
using MatAi.Core.Connectors.WhatsApp;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Connectors.Events;

/// <summary>
/// Fetches what was attached to the mail or the WhatsApp message that started a run, when the run begins: the event only names it, so a message that waits in line
/// or is skipped costs nothing. What does not come is a sentence in the run's first message, never a failed run.
/// </summary>
public sealed class ConnectorAttachments : IAutomationAttachments
{
    /// <summary>How long one mail or one picture may take.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly MatAiDbContext _db;
    private readonly CredentialService _credentials;
    private readonly IMailboxClient _mail;
    private readonly IWhatsAppClient _whatsApp;
    private readonly ILogger<ConnectorAttachments> _logger;

    public ConnectorAttachments(MatAiDbContext db, CredentialService credentials, IMailboxClient mail, IWhatsAppClient whatsApp, ILogger<ConnectorAttachments> logger)
    {
        _db = db;
        _credentials = credentials;
        _mail = mail;
        _whatsApp = whatsApp;
        _logger = logger;
    }

    public async Task<AutomationFiles> CollectAsync(Automation automation, AutomationRun run, IToolFiles files, CancellationToken ct)
    {
        var e = await _db.ConnectorEvents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == run.EventId, ct);
        if (e is null || e.AttachmentList is not { Count: > 0 } attached)
        {
            return AutomationFiles.None;
        }

        return e.Source == AutomationTrigger.Mail ? await FromMailAsync(e, attached, files, ct) : await FromWhatsAppAsync(e, attached, files, ct);
    }

    private async Task<AutomationFiles> FromMailAsync(ConnectorEvent e, IReadOnlyList<EventAttachment> attached, IToolFiles files, CancellationToken ct)
    {
        AutomationFiles Lost(string why) => new([], [$"The mail has {(attached.Count == 1 ? "an attachment that" : attached.Count + " attachments that")} could not be fetched: {why}"]);
        var colon = e.Reference?.LastIndexOf(':') ?? -1;
        if (colon < 0 || !uint.TryParse(e.Reference![(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            || await _credentials.UnlockConnectorAsync(e.CredentialId, CredentialKind.Mailbox, ct) is not { } mailbox)
        {
            return Lost("the mailbox is no longer in the vault.");
        }

        MailAttachments? found;
        try
        {
            found = await _mail.AttachmentsAsync(MailConnector.AccountOf(mailbox), e.Reference[..colon], uid, Timeout, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "The attachments of the mail of event {Event} did not come", e.Id);
            return Lost(MailConnector.Explain(ex));
        }

        // The number of the mail in its folder may mean another one by now (the server numbered the folder anew): only this mail's files count.
        if (found is null || !found.MessageId.StartsWith(e.ExternalId, StringComparison.Ordinal))
        {
            return Lost("the mail is no longer in its folder.");
        }

        var wanted = found.Files.Where(f => !f.Info.IsDecoration).ToList();
        var (ids, notes) = await ConnectorFiles.TakeAsync(wanted, f => f.Info.Name, async f =>
        {
            await using var content = f.Content;
            return await files.SaveAsync(f.Info.Name, content, ChatFileSource.Mail, f.Info.MediaType, ct);
        });
        return new AutomationFiles(ids, notes);
    }

    private async Task<AutomationFiles> FromWhatsAppAsync(ConnectorEvent e, IReadOnlyList<EventAttachment> attached, IToolFiles files, CancellationToken ct)
    {
        // A voice message, a video or a sticker is nothing a model reads: the message says what it was.
        var wanted = attached.Where(a => a.Type is "image" or "document").ToList();
        if (wanted.Count == 0)
        {
            return AutomationFiles.None;
        }

        if (await _credentials.UnlockConnectorAsync(e.CredentialId, CredentialKind.WhatsApp, ct) is not { } number)
        {
            return new AutomationFiles([], ["The file could not be fetched: the WhatsApp number is no longer in the vault."]);
        }

        var account = WhatsAppConnector.AccountOf(number);
        var (ids, notes) = await ConnectorFiles.TakeAsync(wanted, Name, async a =>
        {
            var (content, error) = await _whatsApp.DownloadAsync(account, a.Id, ChatFileService.MaxFileBytes, Timeout, ct);
            return content is null ? new FileSaved(null, error) : await files.SaveAsync(Name(a), content, ChatFileSource.WhatsApp, a.MediaType, ct);
        });
        return new AutomationFiles(ids, notes);

        string Name(EventAttachment a) => a.Name.Length > 0 ? a.Name
            : (a.Type == "image" ? "picture-" : "document-") + e.ReceivedUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    }
}

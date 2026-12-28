using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatAi.Core.Agents;
using MatAi.Core.Automations;
using MatAi.Core.Connectors.Mail;
using MatAi.Core.Connectors.WhatsApp;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Connectors.Events;

/// <summary>Wakes the connector worker at once (a webhook brought a message, a run ended) instead of at its next tick.</summary>
public sealed class ConnectorSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Wake()
    {
        try
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Awake already.
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>The rules of the messages that start automations (pure, unit-tested): who and what may start one, and the input of the run.</summary>
public static partial class ConnectorEventRules
{
    /// <summary>The most messages of one automation that wait; more are skipped (a flood must not become a bill).</summary>
    public const int MaxPending = 100;

    /// <summary>A WhatsApp message older than this (a delivery Meta repeats after a long outage) starts nothing.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>
    /// Whether the automation wants a message: from a sender of its list (empty: anyone; <c>*</c> matches any text; for WhatsApp the digits of a number) and with
    /// its words in the subject or the text (empty: any).
    /// </summary>
    public static bool Wants(Automation automation, string sender, string? subject, string text)
    {
        var senders = (automation.SourceFrom ?? string.Empty).Split(['\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (senders.Length > 0)
        {
            var whatsApp = automation.Trigger == AutomationTrigger.WhatsApp;
            var who = whatsApp ? WhatsAppNumbers.Digits(sender) : sender.Trim().ToLowerInvariant();
            if (!senders.Any(p => Matches(whatsApp ? NumberPattern(p) : p.ToLowerInvariant(), who)))
            {
                return false;
            }
        }

        var words = automation.SourceMatch?.Trim();
        return string.IsNullOrEmpty(words)
               || (subject ?? string.Empty).Contains(words, StringComparison.OrdinalIgnoreCase)
               || text.Contains(words, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The input of the run: what came, from whom, as data from outside.</summary>
    public static string Input(ConnectorEvent e)
    {
        var text = new StringBuilder();
        if (e.Source == AutomationTrigger.Mail)
        {
            text.Append("From: ").Append(e.SenderName is { Length: > 0 } n ? $"{n} <{e.Sender}>" : e.Sender).Append('\n')
                .Append("Date: ").Append(e.ReceivedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC\n")
                .Append("Subject: ").Append(e.Subject).Append('\n');
            if (e.Reference is { } reference)
            {
                text.Append("In the mailbox: ").Append(reference.Replace(":", " id ", StringComparison.Ordinal)).Append('\n');
            }
        }
        else
        {
            text.Append("From: +").Append(e.Sender).Append(e.SenderName is { Length: > 0 } n ? $" ({n})" : string.Empty).Append('\n')
                .Append("Sent: ").Append(e.ReceivedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC\n");
        }

        return text.Append('\n').Append(e.Text).ToString();
    }

    private static string NumberPattern(string pattern)
    {
        var p = pattern.Trim();
        if (p.StartsWith("00", StringComparison.Ordinal))
        {
            p = p[2..];
        }

        return new string(p.Where(c => char.IsAsciiDigit(c) || c == '*').ToArray());
    }

    private static bool Matches(string pattern, string value)
        => pattern.Length > 0 && Regex.IsMatch(value, "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}

/// <summary>
/// The messages that start automations: a WhatsApp number's webhook brings them (<see cref="AcceptWhatsAppAsync"/>), the mailboxes are looked at every minute
/// (<see cref="PollMailAsync"/>), each one an event per automation that wants it; the dispatcher starts a run for the oldest event of each automation that has no
/// open run (<see cref="DispatchAsync"/>), so nothing is lost while a run goes on. When a run ends and its automation answers the sender, the answer goes back
/// the way the message came (<see cref="ReplyAsync"/>).
/// </summary>
public sealed class ConnectorEventService
{
    /// <summary>How often a mailbox is looked at for an automation.</summary>
    public static TimeSpan MailEvery { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most mails taken from a mailbox in one look.</summary>
    public const int MailBatch = 10;

    /// <summary>The most attachments an event names (a run takes ten of them and says what it left out).</summary>
    private const int MaxAttachments = 50;

    // One look at the mailboxes and one dispatch at a time in the whole process (the worker, and a test or a page that asks for one).
    private static readonly SemaphoreSlim PollLock = new(1, 1);
    private static readonly SemaphoreSlim DispatchLock = new(1, 1);

    private readonly MatAiDbContext _db;
    private readonly AutomationService _automations;
    private readonly CredentialService _credentials;
    private readonly IMailboxClient _mail;
    private readonly IWhatsAppClient _whatsApp;
    private readonly ConnectorSignal _signal;
    private readonly ILogger<ConnectorEventService> _logger;

    public ConnectorEventService(MatAiDbContext db, AutomationService automations, CredentialService credentials, IMailboxClient mail, IWhatsAppClient whatsApp, ConnectorSignal signal,
        ILogger<ConnectorEventService> logger)
    {
        _db = db;
        _automations = automations;
        _credentials = credentials;
        _mail = mail;
        _whatsApp = whatsApp;
        _signal = signal;
        _logger = logger;
    }

    /// <summary>The messages of a WhatsApp number (its webhook, signed): an event for each automation that listens to the number and wants the message.</summary>
    public async Task<int> AcceptWhatsAppAsync(Credential number, IReadOnlyList<WhatsAppIncoming> messages, CancellationToken ct = default)
    {
        var phoneNumberId = ConnectorSettings.Of(number)["phoneNumberId"];
        var listeners = await _db.Automations.AsNoTracking()
            .Where(a => a.Enabled && a.Trigger == AutomationTrigger.WhatsApp && a.SourceCredentialId == number.Id).ToListAsync(ct);
        var added = 0;
        foreach (var message in messages.Where(m => m.PhoneNumberId.Length == 0 || m.PhoneNumberId == phoneNumberId))
        {
            var old = DateTime.UtcNow - message.SentUtc > ConnectorEventRules.MaxAge;
            foreach (var automation in listeners.Where(a => ConnectorEventRules.Wants(a, message.From, null, message.Text)))
            {
                added += await AddAsync(automation, new ConnectorEvent
                {
                    AutomationId = automation.Id,
                    CredentialId = number.Id,
                    Source = AutomationTrigger.WhatsApp,
                    ExternalId = Cut(message.Id, 500),
                    Sender = Cut(WhatsAppNumbers.Digits(message.From), 320),
                    SenderName = message.Name is null ? null : Cut(message.Name, 200),
                    Text = Cut(message.Text, AutomationService.MaxInput - 400),
                    Attachments = Attachments(message.Media is { } m ? [new EventAttachment(m.Id, m.Type, Cut(m.FileName ?? string.Empty, 200), Cut(m.MediaType, 200))] : []),
                    ReceivedUtc = message.SentUtc,
                }, old ? "The message was older than a day when it arrived." : null, ct);
            }
        }

        if (added > 0)
        {
            _signal.Wake();
        }

        return added;
    }

    /// <summary>
    /// Looks at the mailbox of each mail automation whose time has come: the new mails since its last look (at most <see cref="MailBatch"/>) become events. A
    /// mail from the mailbox itself, an auto-reply or a bounce starts nothing. The first look only notes where the mailbox stands.
    /// </summary>
    public async Task<int> PollMailAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        await PollLock.WaitAsync(ct);
        try
        {
            return await PollMailCoreAsync(nowUtc, ct);
        }
        finally
        {
            PollLock.Release();
        }
    }

    private async Task<int> PollMailCoreAsync(DateTime nowUtc, CancellationToken ct)
    {
        var due = nowUtc - MailEvery + TimeSpan.FromSeconds(2);
        var watchers = await _db.Automations
            .Where(a => a.Enabled && a.Trigger == AutomationTrigger.Mail && a.SourceCredentialId != null && (a.SourceCheckedUtc == null || a.SourceCheckedUtc <= due))
            .ToListAsync(ct);
        var added = 0;
        foreach (var automation in watchers)
        {
            automation.SourceCheckedUtc = nowUtc;
            var mailbox = await _credentials.UnlockConnectorAsync(automation.SourceCredentialId!.Value, CredentialKind.Mailbox, ct);
            if (mailbox is null)
            {
                automation.SourceError = "The mailbox is no longer in the vault.";
                await _db.SaveChangesAsync(ct);
                continue;
            }

            var account = MailConnector.AccountOf(mailbox);
            try
            {
                var poll = await _mail.PollAsync(account, automation.SourceFolder ?? "INBOX", automation.SourceCursor, MailBatch, TimeSpan.FromSeconds(30), ct);
                foreach (var mail in poll.Messages)
                {
                    if (mail.AutoSubmitted || mail.FromAddress.Equals(account.Address, StringComparison.OrdinalIgnoreCase)
                        || !ConnectorEventRules.Wants(automation, mail.FromAddress, mail.Subject, mail.Text))
                    {
                        continue;
                    }

                    added += await AddAsync(automation, new ConnectorEvent
                    {
                        AutomationId = automation.Id,
                        CredentialId = mailbox.Credential.Id,
                        Source = AutomationTrigger.Mail,
                        ExternalId = Cut(mail.MessageId, 500),
                        Sender = Cut(mail.FromAddress, 320),
                        SenderName = mail.FromName is null ? null : Cut(mail.FromName, 200),
                        Subject = Cut(mail.Subject, 500),
                        Text = Cut(mail.Text, AutomationService.MaxInput - 600),
                        Reference = Cut($"{mail.Folder}:{mail.Uid}", 300),
                        Attachments = Attachments(mail.Attachments.Where(a => !a.IsDecoration)
                            .Take(MaxAttachments).Select(a => new EventAttachment(a.Number.ToString(CultureInfo.InvariantCulture), "mail", a.Name, Cut(a.MediaType, 200), a.Size))),
                        ReceivedUtc = mail.Date == DateTimeOffset.MinValue ? nowUtc : mail.Date.UtcDateTime,
                        NoReply = mail.Bulk,
                    }, null, ct);
                }

                automation.SourceCursor = poll.Cursor;
                automation.SourceError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogInformation(ex, "The mailbox of automation {Automation} could not be read", automation.Name);
                automation.SourceError = Cut(MailConnector.Explain(ex), 500);
            }

            await _db.SaveChangesAsync(ct);
        }

        return added;
    }

    /// <summary>Starts a run for the oldest waiting event of each automation that has no open run; an event of an automation that is off or gone is skipped.</summary>
    public async Task<int> DispatchAsync(CancellationToken ct = default)
    {
        await DispatchLock.WaitAsync(ct);
        try
        {
            return await DispatchCoreAsync(ct);
        }
        finally
        {
            DispatchLock.Release();
        }
    }

    private async Task<int> DispatchCoreAsync(CancellationToken ct)
    {
        var oldest = await _db.ConnectorEvents.Where(e => e.Status == ConnectorEventStatus.Pending)
            .GroupBy(e => e.AutomationId).Select(g => g.Min(e => e.Id)).ToListAsync(ct);
        var started = 0;
        foreach (var id in oldest)
        {
            var e = await _db.ConnectorEvents.FirstAsync(x => x.Id == id, ct);
            var automation = await _db.Automations.AsNoTracking().FirstOrDefaultAsync(a => a.Id == e.AutomationId, ct);
            if (automation is null || !automation.Enabled || automation.Trigger != e.Source)
            {
                e.Status = ConnectorEventStatus.Skipped;
                e.Note = automation is null ? "The automation was deleted." : !automation.Enabled ? "The automation is switched off." : "The automation listens to something else now.";
                await _db.SaveChangesAsync(ct);
                continue;
            }

            var (run, _) = await _automations.StartAsync(automation.Id, e.Source == AutomationTrigger.Mail ? AutomationStart.Mail : AutomationStart.WhatsApp,
                ConnectorEventRules.Input(e), ct: ct, source: e);
            if (run is null)
            {
                // A run is open: the event waits for the next turn.
                continue;
            }

            e.Status = ConnectorEventStatus.Started;
            e.RunId = run.Id;
            await _db.SaveChangesAsync(ct);
            started++;
        }

        return started;
    }

    /// <summary>The events of an automation, the newest first (its page).</summary>
    public Task<List<ConnectorEvent>> OfAutomationAsync(long automationId, int max = 20, CancellationToken ct = default)
        => _db.ConnectorEvents.AsNoTracking().Where(e => e.AutomationId == automationId).OrderByDescending(e => e.Id).Take(max).ToListAsync(ct);

    public Task<int> PendingAsync(long automationId, CancellationToken ct = default)
        => _db.ConnectorEvents.CountAsync(e => e.AutomationId == automationId && e.Status == ConnectorEventStatus.Pending, ct);

    private async Task<int> AddAsync(Automation automation, ConnectorEvent e, string? skip, CancellationToken ct)
    {
        if (await _db.ConnectorEvents.AnyAsync(x => x.AutomationId == automation.Id && x.ExternalId == e.ExternalId, ct))
        {
            return 0;
        }

        if (skip is null && await _db.ConnectorEvents.CountAsync(x => x.AutomationId == automation.Id && x.Status == ConnectorEventStatus.Pending, ct) >= ConnectorEventRules.MaxPending)
        {
            skip = $"More than {ConnectorEventRules.MaxPending} messages were waiting.";
        }

        e.Status = skip is null ? ConnectorEventStatus.Pending : ConnectorEventStatus.Skipped;
        e.Note = skip;
        _db.ConnectorEvents.Add(e);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The same message at the same time (two deliveries): it is there once.
            _db.ChangeTracker.Clear();
            return 0;
        }

        return skip is null ? 1 : 0;
    }

    private static string? Attachments(IEnumerable<EventAttachment> attachments)
        => attachments.ToList() is { Count: > 0 } list ? JsonSerializer.Serialize(list) : null;

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>Sends an automation's answer back to the sender of the message that started the run (a reply mail, a WhatsApp message).</summary>
public interface IConnectorReplier
{
    /// <summary>Null when the answer went out, else why not.</summary>
    Task<string?> ReplyAsync(AutomationRun run, string text, CancellationToken ct);
}

public sealed class ConnectorReplier : IConnectorReplier
{
    private readonly MatAiDbContext _db;
    private readonly CredentialService _credentials;
    private readonly IMailboxClient _mail;
    private readonly IWhatsAppClient _whatsApp;
    private readonly ILogger<ConnectorReplier> _logger;

    public ConnectorReplier(MatAiDbContext db, CredentialService credentials, IMailboxClient mail, IWhatsAppClient whatsApp, ILogger<ConnectorReplier> logger)
    {
        _db = db;
        _credentials = credentials;
        _mail = mail;
        _whatsApp = whatsApp;
        _logger = logger;
    }

    public async Task<string?> ReplyAsync(AutomationRun run, string text, CancellationToken ct)
    {
        var e = run.EventId is { } id ? await _db.ConnectorEvents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) : null;
        if (e is null)
        {
            return "The message that started the run is gone.";
        }

        if (e.NoReply)
        {
            return "Not answered: the mail came from a mailing list or a newsletter.";
        }

        try
        {
            if (e.Source == AutomationTrigger.Mail)
            {
                var mailbox = await _credentials.UnlockConnectorAsync(e.CredentialId, CredentialKind.Mailbox, ct);
                if (mailbox is null)
                {
                    return "The mailbox is no longer in the vault.";
                }

                if (MailConnector.IsReadOnly(mailbox.Credential))
                {
                    return "Not answered: the mailbox is read only.";
                }

                var subject = e.Subject is { Length: > 0 } s ? (s.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? s : "Re: " + s) : "Re:";
                await _mail.SendAsync(MailConnector.AccountOf(mailbox), new MailDraft([e.Sender], [], subject, text, e.ExternalId), TimeSpan.FromSeconds(30), ct);
                return null;
            }

            var number = await _credentials.UnlockConnectorAsync(e.CredentialId, CredentialKind.WhatsApp, ct);
            if (number is null)
            {
                return "The WhatsApp number is no longer in the vault.";
            }

            var account = WhatsAppConnector.AccountOf(number);
            var result = await _whatsApp.SendTextAsync(account, e.Sender, text, TimeSpan.FromSeconds(30), ct);
            if (result.Ok)
            {
                await _whatsApp.MarkReadAsync(account, e.ExternalId, TimeSpan.FromSeconds(10), ct);
            }

            return result.Ok ? null : result.Error;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The answer of run {Run} did not go out", run.Id);
            return e.Source == AutomationTrigger.Mail ? MailConnector.Explain(ex) : ex.Message;
        }
    }
}

/// <summary>
/// Looks at the mailboxes of the mail automations every minute and starts the runs of waiting messages: every few seconds, and at once when a webhook brought a
/// message or a run ended (<see cref="ConnectorSignal"/>).
/// </summary>
public sealed class ConnectorWorker : BackgroundService
{
    public static TimeSpan TickEvery { get; set; } = TimeSpan.FromSeconds(15);

    private readonly IServiceScopeFactory _scopes;
    private readonly ConnectorSignal _signal;
    private readonly TimeProvider _time;
    private readonly ILogger<ConnectorWorker> _logger;

    public ConnectorWorker(IServiceScopeFactory scopes, ConnectorSignal signal, TimeProvider time, ILogger<ConnectorWorker> logger)
    {
        _scopes = scopes;
        _signal = signal;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(TickEvery, stoppingToken);
                using var scope = _scopes.CreateScope();
                var events = scope.ServiceProvider.GetRequiredService<ConnectorEventService>();
                await events.PollMailAsync(_time.GetUtcNow().UtcDateTime, stoppingToken);
                await events.DispatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The connectors' messages could not be handled; they are looked at again shortly.");
            }
        }
    }
}

using System.Text.Json;

namespace MatAi.Core.Entities;

/// <summary>When an automation runs by itself.</summary>
public enum AutomationTrigger
{
    /// <summary>Only when a person presses Run now.</summary>
    Manual = 0,

    /// <summary>Every so many minutes.</summary>
    Interval = 1,

    /// <summary>Every day at a time of its time zone.</summary>
    Daily = 2,

    /// <summary>Once a week, on a day at a time of its time zone.</summary>
    Weekly = 3,

    /// <summary>When a mail arrives in a mailbox of the vault (<see cref="Automation.SourceCredentialId"/>): one run per mail.</summary>
    Mail = 4,

    /// <summary>When a WhatsApp message arrives at a number of the vault (its webhook): one run per message.</summary>
    WhatsApp = 5,
}

/// <summary>When the report of a run is mailed (through MatSMTP).</summary>
public enum AutomationMail
{
    Off = 0,

    /// <summary>After every run that ends by itself, and when a run waits for an approval.</summary>
    EveryRun = 1,

    /// <summary>Only when a run fails, runs out of tokens or steps, or waits for an approval.</summary>
    Problems = 2,
}

/// <summary>
/// An automation: an agent with a task and no person in the chat. It runs on a schedule, when its webhook is called (a message from another app, with the
/// automation's token) or by hand. A run that would need an approval stops and waits for an administrator; a run that fails, uses up its steps or its token
/// budget stops; nothing retries by itself.
/// </summary>
public class Automation : AuditableEntity
{
    /// <summary>The name in the lists and in the tags of its requests (<c>automation:nightly-check</c>): small letters, digits, <c>-</c>, unique.</summary>
    public string Name { get; set; } = string.Empty;

    public long AgentId { get; set; }

    public Agent? Agent { get; set; }

    /// <summary>What the agent is told to do each time (the first message of the run).</summary>
    public string Task { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public AutomationTrigger Trigger { get; set; } = AutomationTrigger.Manual;

    /// <summary>Interval: the minutes between two runs (at least 5).</summary>
    public int? EveryMinutes { get; set; }

    /// <summary>Daily and weekly: the time of day (minutes after midnight) in <see cref="TimeZone"/>.</summary>
    public int? AtMinute { get; set; }

    /// <summary>Weekly: the day.</summary>
    public DayOfWeek? OnDay { get; set; }

    /// <summary>The time zone of the schedule (an IANA or Windows id).</summary>
    public string TimeZone { get; set; } = "UTC";

    /// <summary>The webhook may start it (with the token whose hash is <see cref="WebhookTokenHash"/>).</summary>
    public bool WebhookEnabled { get; set; }

    public string? WebhookTokenHash { get; set; }

    /// <summary>The start of the token, for the page (the token itself is shown once).</summary>
    public string? WebhookTokenHint { get; set; }

    /// <summary>The most tokens (in and out) one run may use; the run stops when it has used them.</summary>
    public int TokenBudget { get; set; } = 50_000;

    /// <summary>When the report goes out by mail.</summary>
    public AutomationMail MailWhen { get; set; } = AutomationMail.Off;

    /// <summary>Where the report goes: up to ten addresses, separated by ", ".</summary>
    public string? MailTo { get; set; }

    /// <summary>The administrator the runs act for: their requests, their tool calls in the log.</summary>
    public long OwnerUserId { get; set; }

    /// <summary>When the schedule runs it next (null: no schedule, or switched off).</summary>
    public DateTime? NextRunUtc { get; set; }

    public DateTime? LastRunUtc { get; set; }

    /// <summary>Mail and WhatsApp: the connector of the vault whose messages start it.</summary>
    public long? SourceCredentialId { get; set; }

    /// <summary>Mail: the folder that is watched (<c>INBOX</c> when empty).</summary>
    public string? SourceFolder { get; set; }

    /// <summary>
    /// Mail and WhatsApp: only messages from these senders start it (addresses, <c>*@example.com</c>, numbers; one per line or separated by commas); empty: anyone.
    /// </summary>
    public string? SourceFrom { get; set; }

    /// <summary>Mail and WhatsApp: only messages whose subject or text contains this start it (case ignored); empty: every message.</summary>
    public string? SourceMatch { get; set; }

    /// <summary>Mail and WhatsApp: the agent's last answer goes back to the sender (a reply mail, a WhatsApp message).</summary>
    public bool ReplyToSender { get; set; }

    /// <summary>Mail and WhatsApp: one conversation per sender, so the agent remembers what was said before (otherwise each message is a run of its own).</summary>
    public bool ThreadPerSender { get; set; }

    /// <summary>Mail: where the watching stands (<c>uidvalidity:uid</c> of the last mail seen); mail before it never starts a run.</summary>
    public string? SourceCursor { get; set; }

    /// <summary>Mail: when the mailbox was looked at last.</summary>
    public DateTime? SourceCheckedUtc { get; set; }

    /// <summary>Mail: why the last look failed (null when it worked).</summary>
    public string? SourceError { get; set; }

    public bool IsEventDriven => Trigger is AutomationTrigger.Mail or AutomationTrigger.WhatsApp;
}

/// <summary>Where a message that should start an automation stands.</summary>
public enum ConnectorEventStatus
{
    /// <summary>Waits until the automation has no open run.</summary>
    Pending = 0,

    /// <summary>A run was started for it (<see cref="ConnectorEvent.RunId"/>).</summary>
    Started = 1,

    /// <summary>It was not used: the automation was switched off or deleted, or the message was too old.</summary>
    Skipped = 2,
}

/// <summary>
/// Something attached to a message that starts a run, only named: it is fetched when the run begins. <see cref="Id"/> is the number of the attachment in the mail, or
/// Meta's id of the media; <see cref="Type"/> what WhatsApp calls it (image, document, audio, video, sticker) or <c>mail</c>.
/// </summary>
public sealed record EventAttachment(string Id, string Type, string Name, string MediaType, long Size = 0);

/// <summary>
/// A message (a mail, a WhatsApp message) that starts a run of an automation: the inbox between the connector and the runs, because an automation has one open run
/// at a time and a message must not be lost while one runs. One row per automation that wants the message; its content is deleted with the runs.
/// </summary>
public class ConnectorEvent : AuditableEntity
{
    public long AutomationId { get; set; }

    public long CredentialId { get; set; }

    /// <summary>Where it came from: <see cref="AutomationTrigger.Mail"/> or <see cref="AutomationTrigger.WhatsApp"/>.</summary>
    public AutomationTrigger Source { get; set; }

    /// <summary>The message's own id (a mail's Message-ID, WhatsApp's wamid): the same message never starts the automation twice.</summary>
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>The sender: a mail address, a WhatsApp number (digits, as WhatsApp gives it).</summary>
    public string Sender { get; set; } = string.Empty;

    /// <summary>The sender's name as the message gives it.</summary>
    public string? SenderName { get; set; }

    /// <summary>Mail: the subject.</summary>
    public string? Subject { get; set; }

    /// <summary>The text of the message (a mail's plain text, cut).</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>Mail: the folder and the UID (<c>INBOX:42</c>), for the agent's tools and a reply.</summary>
    public string? Reference { get; set; }

    /// <summary>What is attached to it (JSON, <see cref="AttachmentList"/>); null for nothing.</summary>
    public string? Attachments { get; set; }

    public IReadOnlyList<EventAttachment> AttachmentList
        => Attachments is null ? [] : JsonSerializer.Deserialize<List<EventAttachment>>(Attachments) ?? [];

    public DateTime ReceivedUtc { get; set; }

    public ConnectorEventStatus Status { get; set; }

    public long? RunId { get; set; }

    /// <summary>Why it was skipped.</summary>
    public string? Note { get; set; }

    /// <summary>The sender is never answered (a mailing list, a newsletter): a reply could go to many or start a loop.</summary>
    public bool NoReply { get; set; }
}

/// <summary>How a run of an automation started.</summary>
public enum AutomationStart
{
    Manual = 0,
    Schedule = 1,
    Webhook = 2,

    /// <summary>A mail arrived (<see cref="AutomationRun.EventId"/>).</summary>
    Mail = 3,

    /// <summary>A WhatsApp message arrived (<see cref="AutomationRun.EventId"/>).</summary>
    WhatsApp = 4,
}

/// <summary>Where a run of an automation stands.</summary>
public enum AutomationRunStatus
{
    /// <summary>Started, not yet picked up by the worker.</summary>
    Queued = 0,

    Running = 1,

    /// <summary>The agent finished and answered.</summary>
    Done = 2,

    /// <summary>A tool call waits for an administrator; the run goes on once it is approved or denied.</summary>
    Waiting = 3,

    /// <summary>The model or the gateway failed, or the agent is gone.</summary>
    Failed = 4,

    /// <summary>It used up its token budget.</summary>
    OverBudget = 5,

    /// <summary>It used up the agent's steps.</summary>
    OutOfSteps = 6,

    /// <summary>A person stopped it (or MatAi stopped while it ran).</summary>
    Stopped = 7,
}

/// <summary>
/// One run of an automation: its transcript is a conversation of the owner that the chat does not list (<see cref="Conversation.AutomationId"/>), its tool calls are
/// in the tool log. Kept with the tool log (a year).
/// </summary>
public class AutomationRun : AuditableEntity
{
    public long AutomationId { get; set; }

    public string AutomationName { get; set; } = string.Empty;

    public AutomationStart Start { get; set; }

    public AutomationRunStatus Status { get; set; }

    /// <summary>What a webhook sent along (text, cut at 16,000 characters).</summary>
    public string? Input { get; set; }

    public long? ConversationId { get; set; }

    public DateTime? StartedUtc { get; set; }

    public DateTime? EndedUtc { get; set; }

    /// <summary>The agent's last answer.</summary>
    public string? Result { get; set; }

    /// <summary>Why it stopped, when it did not end with an answer.</summary>
    public string? Error { get; set; }

    /// <summary>The tokens it used (in and out, all steps).</summary>
    public int Tokens { get; set; }

    /// <summary>When its report (or the note that it waits) was mailed last, and to whom.</summary>
    public DateTime? MailedUtc { get; set; }

    public string? MailedTo { get; set; }

    /// <summary>Why the last mail of the run did not go out (null when it did, or none was due).</summary>
    public string? MailError { get; set; }

    /// <summary>The person who started it by hand or stopped it.</summary>
    public long? ByUserId { get; set; }

    /// <summary>The message that started it (a mail, a WhatsApp message).</summary>
    public long? EventId { get; set; }

    /// <summary>Who it answers when the automation replies (an address, a number), and when the answer went out.</summary>
    public string? ReplyTo { get; set; }

    public DateTime? RepliedUtc { get; set; }

    /// <summary>Why the answer to the sender did not go out (null when it did, or none was due).</summary>
    public string? ReplyError { get; set; }

    public bool IsOpen => Status is AutomationRunStatus.Queued or AutomationRunStatus.Running or AutomationRunStatus.Waiting;
}

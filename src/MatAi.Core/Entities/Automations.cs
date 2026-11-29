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
}

/// <summary>How a run of an automation started.</summary>
public enum AutomationStart
{
    Manual = 0,
    Schedule = 1,
    Webhook = 2,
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

    public bool IsOpen => Status is AutomationRunStatus.Queued or AutomationRunStatus.Running or AutomationRunStatus.Waiting;
}

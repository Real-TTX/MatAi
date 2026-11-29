using System.Globalization;
using System.Text;
using MatAi.Core.Entities;
using MatAi.Core.Mail;

namespace MatAi.Core.Automations;

/// <summary>
/// The mail of a run: when one is due (<see cref="IsDue"/>) and what it says (<see cref="Compose"/>): the state, the times in the automation's time zone, the
/// call it waits for, the report, and the link to the run's page. Plain text: the report is Markdown and reads well as it is.
/// </summary>
public static class AutomationReport
{
    /// <summary>A run that ended by itself or waits; one a person stopped, or that is still going, mails nothing.</summary>
    public static bool IsDue(AutomationMail when, AutomationRunStatus status) => when switch
    {
        AutomationMail.EveryRun => status is AutomationRunStatus.Done or AutomationRunStatus.Waiting or AutomationRunStatus.Failed or AutomationRunStatus.OverBudget or AutomationRunStatus.OutOfSteps,
        AutomationMail.Problems => status is AutomationRunStatus.Waiting or AutomationRunStatus.Failed or AutomationRunStatus.OverBudget or AutomationRunStatus.OutOfSteps,
        _ => false,
    };

    public static string Subject(string instance, AutomationRun run) => $"[{instance}] {run.AutomationName}: " + run.Status switch
    {
        AutomationRunStatus.Done => $"the report of run {run.Id}",
        AutomationRunStatus.Waiting => $"run {run.Id} waits for your approval",
        AutomationRunStatus.OverBudget => $"run {run.Id} ran out of tokens",
        AutomationRunStatus.OutOfSteps => $"run {run.Id} ran out of steps",
        AutomationRunStatus.Stopped => $"run {run.Id} was stopped",
        _ => $"run {run.Id} failed",
    };

    /// <param name="link">The address of the run's page, or null when MatAi does not know its public address.</param>
    public static OutgoingMail Compose(string instance, Automation automation, AutomationRun run, int toolCalls, ToolRun? waiting, string? link, IReadOnlyList<string> to)
    {
        var zone = AutomationSchedule.Zone(automation.TimeZone);
        DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{run.AutomationName}, run {run.Id}: {AutomationService.StatusLabel(run.Status)}\n");
        var times = new List<string>();
        DateTime? startedLocal = run.StartedUtc is { } started ? Local(started) : null;
        if (startedLocal is { } from)
        {
            times.Add("started " + from.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        }

        if (run.EndedUtc is { } ended)
        {
            // The same day: only the time.
            var until = Local(ended);
            times.Add("ended " + until.ToString(startedLocal?.Date == until.Date ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        }

        var counts = run.Tokens.ToString("N0", CultureInfo.InvariantCulture) + " tokens, " + (toolCalls == 1 ? "1 tool call" : $"{toolCalls} tool calls");
        var summary = times.Count == 0 ? counts : string.Join(", ", times) + $" ({zone.Id}); " + counts;
        text.Append(char.ToUpperInvariant(summary[0])).Append(summary[1..]).Append(".\n");

        if (run.Error is { } error && run.Status != AutomationRunStatus.Done)
        {
            text.Append('\n').Append(error).Append('\n');
        }

        if (waiting is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n{waiting.AgentName} wants to use {waiting.Tool}{(waiting.CredentialName is { } on ? " on " + on : string.Empty)}:\n\n");
            foreach (var line in (waiting.Input ?? string.Empty).Split('\n'))
            {
                text.Append("    ").Append(line.TrimEnd('\r')).Append('\n');
            }

            if (waiting.Reason is { } reason)
            {
                text.Append('\n').Append(reason).Append('\n');
            }

            text.Append("\nThe run goes on once you approve or deny it on the run's page.\n");
        }

        if (run.Result is { Length: > 0 } result && run.Status != AutomationRunStatus.Waiting)
        {
            text.Append(run.Status == AutomationRunStatus.Done ? "\nReport\n------\n\n" : "\nThe last answer\n---------------\n\n").Append(result.Trim()).Append('\n');
        }

        text.Append('\n').Append(link is null ? $"In {instance}: Agents, Automations, Runs, run {run.Id}." : "The run: " + link).Append('\n');
        text.Append(CultureInfo.InvariantCulture, $"-- \n{instance} mails this because the automation {run.AutomationName} says so; change it on the automation's page.\n");
        return new OutgoingMail(to, Subject(instance, run), text.ToString());
    }
}

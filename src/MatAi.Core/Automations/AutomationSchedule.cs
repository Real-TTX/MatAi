using MatAi.Core.Entities;

namespace MatAi.Core.Automations;

/// <summary>
/// When an automation runs next, in one pure place (the tests hold it). Every interval counts from the moment given (a run that was missed while MatAi was down
/// runs once when it is back, never a backlog). Daily and weekly times are wall-clock times of the automation's time zone: a time that does not exist on the day
/// clocks go forward runs at the first minute after the gap, a time that exists twice on the day they go back runs at its first occurrence.
/// </summary>
public static class AutomationSchedule
{
    public const int MinEveryMinutes = 5;
    public const int MaxEveryMinutes = 60 * 24 * 31;

    /// <summary>The next run after <paramref name="afterUtc"/>, or null when the automation has no schedule.</summary>
    public static DateTime? Next(AutomationTrigger trigger, int? everyMinutes, int? atMinute, DayOfWeek? onDay, TimeZoneInfo zone, DateTime afterUtc)
    {
        afterUtc = DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc);
        switch (trigger)
        {
            case AutomationTrigger.Interval when everyMinutes is { } every and >= MinEveryMinutes:
                return afterUtc.AddMinutes(every);
            case AutomationTrigger.Daily when atMinute is { } minute and >= 0 and < 1440:
                return NextAt(zone, afterUtc, minute, null);
            case AutomationTrigger.Weekly when atMinute is { } minute and >= 0 and < 1440 && onDay is { } day:
                return NextAt(zone, afterUtc, minute, day);
            default:
                return null;
        }
    }

    public static DateTime? Next(Automation automation, DateTime afterUtc)
        => automation.Enabled ? Next(automation.Trigger, automation.EveryMinutes, automation.AtMinute, automation.OnDay, Zone(automation.TimeZone), afterUtc) : null;

    /// <summary>The time zone of an id, or UTC when the system does not know it.</summary>
    public static TimeZoneInfo Zone(string? id)
        => !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;

    /// <summary>The schedule in words: every 15 minutes, daily at 06:30, Mondays at 08:00 (Europe/Berlin), by hand.</summary>
    public static string Describe(Automation automation) => automation.Trigger switch
    {
        AutomationTrigger.Interval => automation.EveryMinutes switch
        {
            { } m when m % 1440 == 0 => m == 1440 ? "Every day" : $"Every {m / 1440} days",
            { } m when m % 60 == 0 => m == 60 ? "Every hour" : $"Every {m / 60} hours",
            { } m => $"Every {m} minutes",
            _ => "Every …",
        },
        AutomationTrigger.Daily => $"Daily at {Clock(automation.AtMinute)} ({automation.TimeZone})",
        AutomationTrigger.Weekly => $"{automation.OnDay}s at {Clock(automation.AtMinute)} ({automation.TimeZone})",
        AutomationTrigger.Mail => "When a mail arrives",
        AutomationTrigger.WhatsApp => "When a WhatsApp message arrives",
        _ => "By hand",
    };

    public static string Clock(int? minute) => minute is { } m ? $"{m / 60:00}:{m % 60:00}" : "–";

    private static DateTime NextAt(TimeZoneInfo zone, DateTime afterUtc, int minute, DayOfWeek? day)
    {
        var localDay = TimeZoneInfo.ConvertTimeFromUtc(afterUtc, zone).Date;
        // Eight days reach every weekday once more, whatever the day of the start.
        for (var i = 0; i <= 8; i++)
        {
            var date = localDay.AddDays(i);
            if (day is { } d && date.DayOfWeek != d)
            {
                continue;
            }

            var utc = ToUtc(zone, date.AddMinutes(minute));
            if (utc > afterUtc)
            {
                return utc;
            }
        }

        // Not reachable: one of nine days always matches.
        return afterUtc.AddDays(1);
    }

    /// <summary>A wall-clock time of the zone in UTC: after the gap when it does not exist, its first occurrence when it exists twice.</summary>
    private static DateTime ToUtc(TimeZoneInfo zone, DateTime local)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        if (zone.IsAmbiguousTime(local))
        {
            var offset = zone.GetAmbiguousTimeOffsets(local).Max();
            return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}

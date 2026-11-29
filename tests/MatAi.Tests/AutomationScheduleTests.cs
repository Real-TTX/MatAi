using MatAi.Core.Automations;
using MatAi.Core.Entities;

namespace MatAi.Tests;

/// <summary>When an automation runs next (<see cref="AutomationSchedule"/>): intervals, daily and weekly times in a time zone, the days the clocks change.</summary>
public sealed class AutomationScheduleTests
{
    private static readonly TimeZoneInfo Berlin = AutomationSchedule.Zone("Europe/Berlin");

    private static DateTime Utc(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    [Fact]
    public void An_interval_counts_from_now_and_never_catches_up()
    {
        Assert.Equal(Utc(2026, 11, 29, 12, 15), AutomationSchedule.Next(AutomationTrigger.Interval, 15, null, null, TimeZoneInfo.Utc, Utc(2026, 11, 29, 12, 0)));
        Assert.Null(AutomationSchedule.Next(AutomationTrigger.Interval, 2, null, null, TimeZoneInfo.Utc, Utc(2026, 11, 29, 12, 0)));
    }

    [Fact]
    public void Daily_is_today_when_the_time_is_still_ahead_else_tomorrow_in_the_zone()
    {
        // 06:30 in Berlin in winter is 05:30 UTC.
        Assert.Equal(Utc(2026, 11, 29, 5, 30), AutomationSchedule.Next(AutomationTrigger.Daily, null, 6 * 60 + 30, null, Berlin, Utc(2026, 11, 29, 4, 0)));
        Assert.Equal(Utc(2026, 11, 30, 5, 30), AutomationSchedule.Next(AutomationTrigger.Daily, null, 6 * 60 + 30, null, Berlin, Utc(2026, 11, 29, 5, 30)));
        // Summer: 04:30 UTC.
        Assert.Equal(Utc(2026, 7, 1, 4, 30), AutomationSchedule.Next(AutomationTrigger.Daily, null, 6 * 60 + 30, null, Berlin, Utc(2026, 6, 30, 12, 0)));
    }

    [Fact]
    public void Weekly_is_the_next_such_day_also_a_week_ahead()
    {
        // 2026-11-30 is a Monday.
        var monday6 = AutomationSchedule.Next(AutomationTrigger.Weekly, null, 6 * 60, DayOfWeek.Monday, Berlin, Utc(2026, 11, 29, 12, 0));
        Assert.Equal(Utc(2026, 11, 30, 5, 0), monday6);
        Assert.Equal(Utc(2026, 12, 7, 5, 0), AutomationSchedule.Next(AutomationTrigger.Weekly, null, 6 * 60, DayOfWeek.Monday, Berlin, monday6!.Value));
        Assert.Null(AutomationSchedule.Next(AutomationTrigger.Weekly, null, 6 * 60, null, Berlin, Utc(2026, 11, 29, 12, 0)));
    }

    [Fact]
    public void A_time_in_the_gap_of_spring_runs_after_it_and_one_that_exists_twice_runs_the_first_time()
    {
        // 2026-03-29: 02:00 -> 03:00 in Berlin; 02:30 does not exist, the run is at 03:00 local = 01:00 UTC.
        Assert.Equal(Utc(2026, 3, 29, 1, 0), AutomationSchedule.Next(AutomationTrigger.Daily, null, 2 * 60 + 30, null, Berlin, Utc(2026, 3, 28, 12, 0)));
        // 2026-10-25: 03:00 -> 02:00; 02:30 exists twice, the first is 00:30 UTC.
        Assert.Equal(Utc(2026, 10, 25, 0, 30), AutomationSchedule.Next(AutomationTrigger.Daily, null, 2 * 60 + 30, null, Berlin, Utc(2026, 10, 24, 12, 0)));
    }

    [Fact]
    public void By_hand_or_switched_off_has_no_next_run_and_an_unknown_zone_is_utc()
    {
        Assert.Null(AutomationSchedule.Next(AutomationTrigger.Manual, 15, 60, DayOfWeek.Monday, Berlin, Utc(2026, 11, 29, 12, 0)));
        Assert.Null(AutomationSchedule.Next(new Automation { Enabled = false, Trigger = AutomationTrigger.Interval, EveryMinutes = 15 }, Utc(2026, 11, 29, 12, 0)));
        Assert.Same(TimeZoneInfo.Utc, AutomationSchedule.Zone("Mars/Olympus"));
    }

    [Fact]
    public void The_schedule_reads_as_words()
    {
        Assert.Equal("Every 15 minutes", AutomationSchedule.Describe(new Automation { Trigger = AutomationTrigger.Interval, EveryMinutes = 15 }));
        Assert.Equal("Every 2 hours", AutomationSchedule.Describe(new Automation { Trigger = AutomationTrigger.Interval, EveryMinutes = 120 }));
        Assert.Equal("Mondays at 06:00 (Europe/Berlin)", AutomationSchedule.Describe(new Automation { Trigger = AutomationTrigger.Weekly, AtMinute = 360, OnDay = DayOfWeek.Monday, TimeZone = "Europe/Berlin" }));
        Assert.Equal("By hand", AutomationSchedule.Describe(new Automation()));
    }
}

using System.Globalization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>A stretch of time (UTC ticks) that one workflow's run holds.</summary>
public readonly record struct BusyRange(long Start, long End);

/// <summary>
/// Keeps workflows from being planned on top of each other. Every schedule reserves a stretch of time after
/// each of its runs; random run times of other schedules are generated outside those stretches. At run time
/// the worker still runs one job at a time, so a run that comes due while another is going simply starts later.
/// </summary>
public static class ScheduleConflicts
{
    /// <summary>Used for schedules that never set their own reserved time.</summary>
    public const int DefaultReserveMinutes = 10;

    public static int ReserveOf(WorkflowSchedule schedule) => Math.Max(schedule.ReserveMinutes > 0 ? schedule.ReserveMinutes : DefaultReserveMinutes, schedule.AddVariableDelay ? schedule.MaximumRuntimeMinutes : 0);

    /// <summary>
    /// The time other enabled schedules hold on <paramref name="date"/>: their planned runs when that day is
    /// already planned, otherwise their fixed times (known in advance). Their random times for an unplanned
    /// day are not known yet; they avoid this schedule's runs when they are generated.
    /// </summary>
    public static IReadOnlyList<BusyRange> Reserved(IEnumerable<WorkflowSchedule> others, DateOnly date, TimeZoneInfo zone)
    {
        var busy = new List<BusyRange>();
        foreach (var other in others)
        {
            if (!other.Enabled) continue;
            var length = TimeSpan.FromMinutes(ReserveOf(other)).Ticks;
            if (other.PlanDate == date)
            {
                foreach (var slot in other.Slots)
                    if (slot.Status is ScheduledRunStatus.Pending or ScheduledRunStatus.Running)
                        busy.Add(new(slot.DueAt.UtcTicks, slot.DueAt.UtcTicks + length));
                continue;
            }
            if (other.RuleFor(date) is { Mode: "fixed" } rule)
                foreach (var at in RandomDailyScheduler.FixedInstants(ScheduleStore.ParseFixedTimes(rule.FixedTimes), date, zone))
                    busy.Add(new(at.UtcTicks, at.UtcTicks + length));
        }
        return busy;
    }

    /// <summary>
    /// Fixed times of <paramref name="schedule"/> that fall inside time another schedule reserves around its own
    /// fixed times on the same day. Such runs are not lost: the later one starts when the earlier one finishes.
    /// </summary>
    public static IReadOnlyList<string> FixedCollisions(WorkflowSchedule schedule, IEnumerable<WorkflowSchedule> others, DateOnly from)
    {
        var messages = new List<string>();
        var mine = TimeSpan.FromMinutes(ReserveOf(schedule));
        var list = others.Where(other => other.Enabled && other.Id != schedule.Id).ToArray();
        for (var offset = 0; offset < 7 && messages.Count < 6; offset++)
        {
            var date = from.AddDays(offset);
            if (schedule.RuleFor(date) is not { Mode: "fixed" } rule) continue;
            foreach (var time in ScheduleStore.ParseFixedTimes(rule.FixedTimes))
                foreach (var other in list)
                {
                    if (other.RuleFor(date) is not { Mode: "fixed" } theirs) continue;
                    var reserve = TimeSpan.FromMinutes(ReserveOf(other));
                    var clash = ScheduleStore.ParseFixedTimes(theirs.FixedTimes).Cast<TimeOnly?>()
                        .FirstOrDefault(t => time.ToTimeSpan() < t!.Value.ToTimeSpan() + reserve && t.Value.ToTimeSpan() < time.ToTimeSpan() + mine);
                    if (clash is not { } at) continue;
                    var message = $"{date.DayOfWeek.ToString()[..3]} {time:HH\\:mm} overlaps '{other.WorkflowName}' at {at:HH\\:mm}. Whichever starts second waits for the first to finish.";
                    if (!messages.Contains(message)) messages.Add(message);
                }
        }
        return messages;
    }

    /// <summary>
    /// A suggested reserved time from this schedule's own completed runs: the longest recent successful run
    /// plus a quarter, rounded up to five minutes. Null when no run has finished yet.
    /// </summary>
    public static int? SuggestedReserveMinutes(WorkflowSchedule schedule)
    {
        var durations = schedule.Slots.Concat(schedule.History.SelectMany(day => day.Slots))
            .Where(slot => slot is { Status: ScheduledRunStatus.Succeeded, StartedAt: not null, CompletedAt: not null })
            .Select(slot => (slot.CompletedAt!.Value - slot.StartedAt!.Value).TotalMinutes).Where(minutes => minutes > 0).ToArray();
        if (durations.Length == 0) return null;
        var padded = durations.Max() * 1.25;
        return (int)Math.Clamp(Math.Ceiling(padded / 5) * 5, 5, 720);
    }
}

/// <summary>
/// What a schedule's user configured that decides its run times, independent of plan state: two schedules with the same
/// key plan the same way. The editor uses it to tell whether settings changed; the Server Worker's queue uses it to decide
/// whether a saved copy changes today's plan (0.20.5).
/// </summary>
public static class SchedulePlanKey
{
    public static string Of(WorkflowSchedule schedule)
    {
        var monday = new DateOnly(2024, 1, 1);
        var days = schedule.Recurrence == "date"
            ? [schedule.RuleFor(schedule.SpecificDate ?? default)]
            : Enumerable.Range(0, 7).Select(offset => schedule.TickedRuleFor(monday.AddDays(offset))).ToArray();
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            Recurrence = schedule.Recurrence == "date" ? "date" : "weekly", schedule.RandomDays, RandomSeed = schedule.RandomDays == null ? 0 : schedule.RandomDaysSeed, schedule.SpecificDate, schedule.MinimumGapMinutes, schedule.ReserveMinutes, schedule.AddVariableDelay, schedule.MinimumRuntimeMinutes, schedule.MaximumRuntimeMinutes, schedule.RuntimeGapMinutes, schedule.EndDate, schedule.RunSkippedTimesAfterClockChange,
            Days = days.Select(rule => rule == null ? null : new { rule.Mode, Min = rule.Mode == "fixed" ? 0 : rule.RunsMin, Max = rule.Mode == "fixed" ? 0 : rule.RunsMax,
                Start = rule.Mode == "fixed" ? "" : rule.StartTime, End = rule.Mode == "fixed" ? "" : rule.EndTime, Times = rule.Mode == "fixed" ? string.Join(",", rule.FixedTimes) : "" })
        });
    }
}

/// <summary>One run on the forecast: its time and, for today's plan or history, its state.</summary>
public sealed record ForecastRun(DateTimeOffset At, ScheduledRunStatus Status);

/// <summary>
/// What one schedule does on one day. <see cref="Exact"/> is true when <see cref="Runs"/> are real times
/// (today's plan, a finished day, or fixed times); otherwise the day's random times are not drawn yet and
/// <see cref="Rule"/> describes them.
/// </summary>
public sealed record ForecastDay(DateOnly Date, WorkflowSchedule Schedule, ScheduleDayRule? Rule, IReadOnlyList<ForecastRun> Runs, bool Exact);

/// <summary>The coming days across every schedule, for the "Upcoming runs" view.</summary>
public static class ScheduleForecast
{
    public static IReadOnlyList<ForecastDay> Build(IEnumerable<WorkflowSchedule> schedules, DateOnly from, int days, TimeZoneInfo zone)
    {
        var result = new List<ForecastDay>();
        var list = schedules.Where(schedule => schedule.Enabled).ToArray();
        for (var offset = 0; offset < days; offset++)
        {
            var date = from.AddDays(offset);
            foreach (var schedule in list)
            {
                if (schedule.EndDate is { } end && date > end) continue;   // past its stop date
                if (schedule.PlanDate == date)
                { result.Add(new(date, schedule, schedule.RuleFor(date), schedule.Slots.Select(slot => new ForecastRun(slot.DueAt, slot.Status)).ToArray(), true)); continue; }
                if (schedule.History.FirstOrDefault(day => day.PlanDate == date) is { } past)
                { result.Add(new(date, schedule, schedule.RuleFor(date), past.Slots.Select(slot => new ForecastRun(slot.DueAt, slot.Status)).ToArray(), true)); continue; }
                // A day before the current plan with no history was skipped (for example, enabled after its window).
                if (schedule.PlanDate > date) continue;
                var rule = schedule.RuleFor(date);
                if (rule == null) continue;
                if (rule.Mode == "fixed")
                    result.Add(new(date, schedule, rule, RandomDailyScheduler.FixedInstants(ScheduleStore.ParseFixedTimes(rule.FixedTimes), date, zone)
                        .Select(at => new ForecastRun(at, ScheduledRunStatus.Pending)).ToArray(), true));
                else result.Add(new(date, schedule, rule, [], false));
            }
        }
        return result;
    }

    /// <summary>The next pending run across all schedules, or null.</summary>
    public static (WorkflowSchedule Schedule, ScheduledRun Run)? Next(IEnumerable<WorkflowSchedule> schedules)
    {
        (WorkflowSchedule, ScheduledRun)? best = null;
        foreach (var schedule in schedules.Where(schedule => schedule.Enabled))
            foreach (var slot in schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending))
                if (best == null || slot.DueAt < best.Value.Item2.DueAt) best = (schedule, slot);
        return best;
    }
}

/// <summary>Plain-language descriptions of schedules for cards, previews and logs.</summary>
public static class ScheduleText
{
    private static readonly DayOfWeek[] Week = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];
    public static IReadOnlyList<DayOfWeek> WeekOrder => Week;
    public static string Short(DayOfWeek day) => day.ToString()[..3];

    /// <summary>"Every day", "Mon–Fri", "Mon, Wed, Sat" or "Once on 5 Dec 2026".</summary>
    public static string Days(WorkflowSchedule schedule)
    {
        if (schedule.Recurrence == "date") return schedule.SpecificDate is { } date ? "Once on " + date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "Once";
        var active = schedule.Recurrence == "daily" ? Week : Week.Where(schedule.Weekdays.Contains).ToArray();
        if (schedule.RandomDays is int random && random < active.Length)
            return $"{random} random {(random == 1 ? "day" : "days")} of {(active.Length == 7 ? "the week" : Range(active))} each week";
        return Range(active);
    }

    private static string Range(DayOfWeek[] active)
    {
        if (active.Length == 7) return "Every day";
        if (active.Length == 0) return "No days";
        // One unbroken run of days reads as a range.
        var first = Array.IndexOf(Week, active[0]);
        if (active.Length > 2 && active.Select((day, i) => Array.IndexOf(Week, day) == first + i).All(inOrder => inOrder))
            return Short(active[0]) + "–" + Short(active[^1]);
        return string.Join(", ", active.Select(Short));
    }

    /// <summary>"3–5 runs at random times, 09:00–17:00" or "at 10:00, 15:00".</summary>
    public static string Rule(ScheduleDayRule rule)
    {
        if (rule.Mode == "fixed")
        {
            var times = rule.FixedTimes.Count <= 6 ? string.Join(", ", rule.FixedTimes) : string.Join(", ", rule.FixedTimes.Take(5)) + $" +{rule.FixedTimes.Count - 5} more";
            return "at " + times;
        }
        var count = rule.RunsMin == rule.RunsMax ? rule.RunsMin.ToString(CultureInfo.InvariantCulture) : $"{rule.RunsMin}–{rule.RunsMax}";
        return $"{count} {(rule.RunsMax == 1 ? "run" : "runs")} at random times, {rule.StartTime}–{rule.EndTime}";
    }

    /// <summary>
    /// The schedule's name in lists: its workflow's name, numbered when that workflow has several schedules
    /// ("Orders · schedule 2"), in the order they appear in <paramref name="all"/>.
    /// </summary>
    public static string Name(WorkflowSchedule schedule, IEnumerable<WorkflowSchedule> all)
    {
        var same = all.Where(other => string.Equals(other.WorkflowId, schedule.WorkflowId, StringComparison.OrdinalIgnoreCase)).ToList();
        var index = same.FindIndex(other => string.Equals(other.Id, schedule.Id, StringComparison.OrdinalIgnoreCase));
        return same.Count > 1 && index >= 0 ? $"{schedule.WorkflowName} · schedule {index + 1}" : schedule.WorkflowName;
    }

    public static string Summary(WorkflowSchedule schedule)
    {
        var rules = Week.Select(day => schedule.Recurrence == "date" ? null : schedule.TickedRuleFor(NextDate(day))).Where(rule => rule != null).ToArray();
        if (schedule.Recurrence == "date") return Days(schedule) + " · " + (schedule.RuleFor(schedule.SpecificDate ?? default) is { } only ? Rule(only) : "no plan");
        if (rules.Length == 0) return "No days selected";
        var texts = rules.Select(rule => Rule(rule!)).Distinct().ToArray();
        return Days(schedule) + " · " + (texts.Length == 1 ? texts[0] : "a different plan each day") + Until(schedule);
    }

    /// <summary>" · until 30 Nov" (with the year when it is not this year), or "" without a stop date.</summary>
    public static string Until(WorkflowSchedule schedule) => schedule.EndDate is { } end
        ? " · until " + end.ToString(end.Year == DateTime.Today.Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture) : "";

    // Any date with the given weekday; rules depend only on the weekday for weekly and daily schedules.
    private static DateOnly NextDate(DayOfWeek day) => new DateOnly(2024, 1, 1).AddDays(((int)day + 6) % 7);
}

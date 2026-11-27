using System.Globalization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// The conflict manager (0.21): decides whether a schedule may be switched on alongside the schedules already on. A
/// workflow may have any number of schedules, and every schedule (of the same workflow or another) is checked the same way.
/// <list type="bullet">
/// <item>Fixed times are known in advance: a fixed run whose reserved time overlaps another schedule's fixed run on the
/// same day is a clash, and the schedule cannot be turned on.</item>
/// <item>Random times are drawn day by day around the time the other schedules hold (<see cref="ScheduleConflicts.Reserved"/>),
/// including on weeks where random days picks other days, so they adjust themselves. They only clash when a day's window is
/// too full for the runs it must hold: then the schedule cannot be turned on either.</item>
/// </list>
/// The check covers the next <see cref="HorizonDays"/> days, so it sees each week's random-days choice. At run time one
/// workflow runs at a time; a run that takes longer than planned makes the next due run wait, and that run starts straight
/// after it (RandomDailyScheduler.HoldBehindRun).
/// </summary>
public static class ScheduleConflictManager
{
    /// <summary>How far ahead clashes are looked for: eight weeks.</summary>
    public const int HorizonDays = 56;
    private const int MaximumMessages = 6;

    /// <summary>
    /// Why <paramref name="candidate"/> cannot run alongside the enabled schedules in <paramref name="others"/> (the
    /// candidate itself is ignored there), or an empty list when it can. Each message names the day, the times and the
    /// other schedule; a clash that repeats is reported once with how many days it affects.
    /// </summary>
    public static IReadOnlyList<string> Check(WorkflowSchedule candidate, IEnumerable<WorkflowSchedule> others, DateOnly from, int days = HorizonDays)
    {
        var list = others.Where(other => other.Enabled && !string.Equals(other.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        var found = new Dictionary<string, (DateOnly First, int Days, string Text)>();
        void Add(string key, DateOnly date, string text)
        {
            if (found.TryGetValue(key, out var seen)) found[key] = (seen.First, seen.Days + 1, seen.Text);
            else found[key] = (date, 1, text);
        }
        for (var offset = 0; offset < days; offset++)
        {
            var date = from.AddDays(offset);
            if (!Runs(candidate, date, out var mine)) continue;
            var day = list.Select(other => (Schedule: other, Rule: Runs(other, date, out var rule) ? rule : null)).Where(item => item.Rule != null).ToArray();
            if (day.Length == 0) continue;
            var mineReserve = ScheduleConflicts.ReserveOf(candidate);
            if (mine!.Mode == "fixed")
            {
                foreach (var time in ScheduleStore.ParseFixedTimes(mine.FixedTimes))
                    foreach (var (other, rule) in day.Where(item => item.Rule!.Mode == "fixed"))
                    {
                        var theirs = ScheduleConflicts.ReserveOf(other);
                        foreach (var at in ScheduleStore.ParseFixedTimes(rule!.FixedTimes))
                            if (Minutes(time) < Minutes(at) + theirs && Minutes(at) < Minutes(time) + mineReserve)
                                Add($"fixed|{other.Id}|{time}|{at}", date,
                                    $"{Hm(time)} clashes with {Name(other, candidate)} at {Hm(at)} (each run is given {mineReserve} and {theirs} minutes)");
                    }
            }
            else if (!Fits(candidate, mine, day.Select(item => (item.Schedule, item.Rule!))))
                Add($"full|{candidate.Id}", date, $"{mine.StartTime}–{mine.EndTime} is too full for {RunCount(mine)} with the other schedules that day");
            // Switching the candidate on must not leave another schedule's random window too full for its own runs.
            foreach (var (other, rule) in day.Where(item => item.Rule!.Mode == "random"))
            {
                var rest = day.Where(item => !ReferenceEquals(item.Schedule, other)).Select(item => (item.Schedule, item.Rule!)).ToList();
                if (Fits(other, rule!, rest) && !Fits(other, rule!, rest.Append((candidate, mine))))
                    Add($"crowds|{other.Id}", date, $"it leaves no room for {Name(other, candidate)} ({RunCount(rule!)} between {rule!.StartTime} and {rule.EndTime})");
            }
        }
        return found.Values.OrderBy(item => item.First).Take(MaximumMessages)
            .Select(item => $"{item.First.ToString("ddd d MMM", CultureInfo.InvariantCulture)}: {item.Text}" + (item.Days > 1 ? $", and on {item.Days - 1} more {(item.Days == 2 ? "day" : "days")}." : ".")).ToList();
    }

    /// <summary>The clashes between schedules that are already on (each pair reported once), for the Schedules window.</summary>
    public static IReadOnlyList<string> CheckAll(IReadOnlyList<WorkflowSchedule> schedules, DateOnly from)
    {
        var enabled = schedules.Where(schedule => schedule.Enabled).ToList();
        var messages = new List<string>();
        for (var i = 1; i < enabled.Count && messages.Count < MaximumMessages; i++)
            foreach (var message in Check(enabled[i], enabled.Take(i), from))
                if (messages.Count < MaximumMessages) messages.Add($"{enabled[i].WorkflowName} · {message}");
        return messages;
    }

    /// <summary>The message shown when a schedule is refused: the clashes and what to do.</summary>
    public static string Refusal(IReadOnlyList<string> conflicts) =>
        "This schedule clashes with schedules that are already on, so it cannot be turned on:\n• " + string.Join("\n• ", conflicts) +
        "\nMove its times, shorten the time given to each run, or turn the other schedule off.";

    // ------------------------------------------------------------------ details

    /// <summary>The day's rule when the schedule runs that day (its ticked and random days, its single date, its stop date).</summary>
    private static bool Runs(WorkflowSchedule schedule, DateOnly date, out ScheduleDayRule? rule)
    {
        rule = schedule.EndDate is { } end && date > end ? null : schedule.RuleFor(date);
        return rule != null;
    }

    /// <summary>
    /// Whether a random day still has room for its smallest number of runs: its window, less the time fixed runs of the
    /// other schedules hold (a run may neither start inside one nor run into one), less the share of the window the other
    /// schedules' random runs are expected to take, must hold the runs at their spacing (the planner's own rule).
    /// </summary>
    private static bool Fits(WorkflowSchedule schedule, ScheduleDayRule rule, IEnumerable<(WorkflowSchedule Schedule, ScheduleDayRule Rule)> others)
    {
        var (start, end) = ScheduleStore.ValidateWindow(rule.StartTime, rule.EndTime);
        var own = ScheduleConflicts.ReserveOf(schedule);
        var free = new List<(double From, double To)> { (Minutes(start), Minutes(end)) };
        var shared = 0.0;
        foreach (var (other, theirs) in others)
        {
            var reserve = ScheduleConflicts.ReserveOf(other);
            if (theirs.Mode == "fixed")
            {
                foreach (var at in ScheduleStore.ParseFixedTimes(theirs.FixedTimes))
                {
                    double blockFrom = Minutes(at) - own, blockTo = Minutes(at) + reserve;
                    free = free.SelectMany(range => blockTo <= range.From || blockFrom >= range.To ? new[] { range }
                        : new[] { (range.From, Math.Min(range.To, blockFrom)), (Math.Max(range.From, blockTo), range.To) }.Where(piece => piece.Item2 > piece.Item1)).ToList();
                }
                continue;
            }
            var (otherStart, otherEnd) = ScheduleStore.ValidateWindow(theirs.StartTime, theirs.EndTime);
            var overlap = Math.Min(Minutes(end), Minutes(otherEnd)) - Math.Max(Minutes(start), Minutes(otherStart));
            if (overlap <= 0) continue;
            // Their runs are spread over their window; the part inside this window blocks their run time plus this run's own.
            shared += theirs.RunsMax * (double)(reserve + own) * overlap / (Minutes(otherEnd) - Minutes(otherStart));
        }
        var room = free.Sum(range => range.To - range.From) - shared;
        var gap = ScheduleStore.EffectiveGapMinutes(schedule);
        return room >= 1 + (rule.RunsMin - 1.0) * gap;
    }

    private static double Minutes(TimeOnly time) => time.ToTimeSpan().TotalMinutes;
    private static string Hm(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
    private static string RunCount(ScheduleDayRule rule) => rule.RunsMin == 1 ? "1 run" : $"{rule.RunsMin} runs";
    private static string Name(WorkflowSchedule other, WorkflowSchedule candidate) =>
        other.WorkflowId == candidate.WorkflowId ? $"another schedule of '{other.WorkflowName}'" : $"'{other.WorkflowName}'";
}

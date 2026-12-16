using System.Globalization;
using System.IO;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Deterministic-clock planning and claiming. The caller saves every mutation before executing a claim.</summary>
public sealed class RandomDailyScheduler
{
    private readonly TimeZoneInfo _timeZone;
    private readonly Random? _random;
    /// <param name="random">Tests: one sequence for every plan. Null (the app): each plan draws from its own seed, see <see cref="RandomFor"/>.</param>
    public RandomDailyScheduler(TimeZoneInfo? timeZone = null, Random? random = null)
    { _timeZone = timeZone ?? TimeZoneInfo.Local; _random = random; }

    public TimeZoneInfo TimeZone => _timeZone;

    /// <summary>
    /// Deterministic plan generation (0.20.6): a day's random count and times come from the schedule's identity, its plan
    /// revision and the date, so the same saved state always plans the same way (in the Studio, in the worker, after a
    /// restart), while a new revision or another day gets new times.
    /// </summary>
    private Random RandomFor(WorkflowSchedule schedule, DateOnly date) => _random ?? new Random(StableSeed(schedule.Id, schedule.Revision, date));

    /// <summary>FNV-1a over the schedule ID, revision and day: identical on every machine and .NET version.</summary>
    internal static int StableSeed(string id, int revision, DateOnly date)
    {
        var hash = 2166136261u;
        foreach (var c in $"{id.ToLowerInvariant()}|{revision}|{date.DayNumber}") { hash ^= c; hash *= 16777619u; }
        return (int)(hash & 0x7FFFFFFF);
    }

    // ------------------------------------------------------------------ waiting runs (0.20.6)
    private const string WaitingPrefix = "Waiting: ";

    /// <summary>
    /// The worker cannot start runs right now (for example the private background browser is not installed yet): every
    /// due run of an enabled schedule is noted with why it waits. It stays pending within its window (a fixed time within
    /// its 30-minute grace) and starts when the worker can; if it never can, the reason is kept with the missed run.
    /// </summary>
    public static bool NoteWaiting(WorkflowSchedule schedule, DateTimeOffset now, string reason)
    {
        if (!schedule.Enabled) return false;
        var changed = false;
        var note = Bounded(WaitingPrefix + reason)!;
        foreach (var slot in schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt <= now && slot.Message == null))
        { slot.Message = note; changed = true; }
        return changed;
    }

    // ------------------------------------------------------------------ runs held behind a longer run (0.21)
    /// <summary>
    /// The longest a run held behind other runs still starts late. Beyond it the run is missed as before, so a plan can
    /// never wait forever (for example after a run that hung for half a day).
    /// </summary>
    public static readonly TimeSpan LongestHold = TimeSpan.FromHours(12);

    /// <summary>
    /// Another scheduled run is still going (it took longer than planned): every run of <paramref name="schedule"/> that has
    /// come due is held. A held run is not missed for being past its fixed-time grace or its window; it starts as soon as
    /// the machine is free, the longest-waiting first. Only runs that could still start right now are held, unless
    /// <paramref name="since"/> is given: then every run that came due after that moment is held too (the caller was busy
    /// running and could not look while it ran). Returns whether anything changed.
    /// </summary>
    public static bool HoldBehindRun(WorkflowSchedule schedule, DateTimeOffset now, string what, DateTimeOffset? since = null)
    {
        if (!schedule.Enabled) return false;
        var changed = false;
        foreach (var slot in schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && !slot.HeldBehindRun && slot.DueAt <= now))
        {
            var stillOpen = since is { } from && slot.DueAt >= from
                || (schedule.Mode == "fixed" ? now - slot.DueAt <= ScheduleStore.FixedGrace : schedule.PlanEndsAt > now);
            if (!stillOpen || slot.Revision != schedule.Revision) continue;
            slot.HeldBehindRun = true;
            if (slot.Message == null || slot.Message.StartsWith(WaitingPrefix, StringComparison.Ordinal))
                slot.Message = Bounded($"{WaitingPrefix}{what} is still running; this run starts as soon as it finishes.");
            changed = true;
        }
        return changed;
    }

    /// <summary>A held run that has not waited too long: it is still started, late, rather than missed.</summary>
    private static bool StillHeld(ScheduledRun slot, DateTimeOffset now) => slot.HeldBehindRun && now - slot.DueAt <= LongestHold;

    /// <summary>A missed run's reason, with why it was waiting when it was.</summary>
    private static string MissReason(ScheduledRun slot, string reason) =>
        slot.Message?.StartsWith(WaitingPrefix, StringComparison.Ordinal) == true ? reason + " It could not start: " + slot.Message[WaitingPrefix.Length..] : reason;

    // ------------------------------------------------------------------ sleep and wake
    /// <summary>
    /// Total time this PC has slept since it started (Windows' tick count includes sleep, its unbiased interrupt time
    /// does not). Replaceable for tests. Read-only: nothing about the system is changed.
    /// </summary>
    public static Func<TimeSpan> AsleepSinceBoot { get; set; } = () =>
        QueryUnbiasedInterruptTime(out var awake) ? TimeSpan.FromMilliseconds(Environment.TickCount64) - TimeSpan.FromTicks((long)awake) : TimeSpan.Zero;
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    private static readonly object SleepGate = new();
    private static TimeSpan? _asleepSeen;
    private static readonly List<(DateTimeOffset From, DateTimeOffset To)> Sleeps = new();

    /// <summary>
    /// Notes a sleep that ended since the last look (process-wide, bounded to the last 16). A running app that wakes does
    /// not restart, so without this every random run that came due while it slept would run back to back on waking.
    /// The sleep is placed as ending at <paramref name="now"/>, so the process that claims runs must look often whether or
    /// not anything is due: the worker's heartbeat and the studio's schedule tick both call this. The first look in a
    /// process only sets the baseline.
    /// </summary>
    internal static IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> ObserveSleep(DateTimeOffset now)
    {
        lock (SleepGate)
        {
            var asleep = AsleepSinceBoot();
            if (_asleepSeen is { } seen && asleep - seen > TimeSpan.FromSeconds(30)) { Sleeps.Add((now - (asleep - seen), now)); if (Sleeps.Count > 16) Sleeps.RemoveAt(0); }
            _asleepSeen = asleep;
            return Sleeps.ToList();
        }
    }

    /// <summary>Tests: forget sleeps seen so far.</summary>
    internal static void ResetSleepForTests() { lock (SleepGate) { Sleeps.Clear(); _asleepSeen = null; } }

    /// <summary>Runs that came due while the PC slept and are now more than 30 minutes late are missed, as after a restart.</summary>
    private static bool MissSleptThrough(WorkflowSchedule schedule, DateTimeOffset now)
    {
        var changed = false;
        foreach (var (from, to) in ObserveSleep(now))
            foreach (var slot in schedule.Slots.Where(s => s.Status == ScheduledRunStatus.Pending && s.DueAt >= from.AddMinutes(-1) && s.DueAt <= to && now - s.DueAt > ScheduleStore.FixedGrace))
            { Finish(slot, ScheduledRunStatus.Missed, now, MissReason(slot, "The computer was asleep at the scheduled time.")); changed = true; }
        return changed;
    }

    /// <summary>
    /// Expires the old window and creates one immutable plan when needed. Edits affect only later plans.
    /// Each candidate day is planned from that day's own rule. <paramref name="reserved"/> returns the time
    /// other workflows hold on a day; random runs are never placed where they would overlap it.
    /// </summary>
    public bool EnsurePlan(WorkflowSchedule schedule, DateTimeOffset now, Func<DateOnly, IReadOnlyList<BusyRange>>? reserved = null)
    {
        ScheduleStore.Validate(schedule);
        var changed = ExpireWindow(schedule, now);
        if (!schedule.Enabled || schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running)) return changed;
        // A run held behind a longer run (0.21) keeps its day's plan until it has started.
        if (schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Pending && slot.HeldBehindRun)) return changed;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _timeZone).DateTime);
        if (schedule.PlanDate != null && (schedule.PlanEndsAt > now || schedule.PlanDate > today)) return changed;
        var date = today;
        if (schedule.PlanDate >= date) date = schedule.PlanDate.Value.AddDays(1);
        if (schedule.Recurrence == "date" && schedule.SpecificDate < date) { schedule.Enabled = false; schedule.PauseReason = "The selected date has ended."; return true; }
        if (schedule.Recurrence == "date" && schedule.SpecificDate > date) date = schedule.SpecificDate.Value;
        // A spring-forward gap can remove a complete local window. Skip that date rather than inventing times outside it.
        for (var attempt = 0; ; attempt++, date = date.AddDays(1))
        {
            // Past its stop date: the schedule has finished and switches itself off.
            if (schedule.EndDate is { } end && date > end)
            {
                schedule.Enabled = false;
                schedule.PauseReason = $"Ended on {end.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture)} (its stop date).";
                return true;
            }
            if (attempt > 370) throw new InvalidOperationException("No usable local-time scheduling window was found.");
            if (schedule.Recurrence == "date" && date != schedule.SpecificDate)
            {
                var fixedDay = schedule.RuleFor(schedule.SpecificDate!.Value)?.Mode == "fixed";
                schedule.Enabled = false;
                schedule.PauseReason = fixedDay ? "No remaining execution times on the selected date." : "No remaining execution window on the selected date.";
                return true;
            }
            var rule = schedule.RuleFor(date);
            if (rule == null) continue;
            if (rule.Mode == "fixed" ? PlanFixedDay(schedule, rule, now, date) : PlanRandomDay(schedule, rule, now, date, reserved?.Invoke(date))) return true;
        }
    }

    private void BeginPlan(WorkflowSchedule schedule, ScheduleDayRule rule, int count, DateOnly date, List<TimeRange> complete)
    {
        if (schedule.PlanDate != null) Archive(schedule);
        ScheduleStore.ApplyRule(schedule, rule, count);
        schedule.PlanRuns = count;
        schedule.PlanDate = date; schedule.PlanTimeZoneId = _timeZone.Id;
        schedule.PlanStartTime = schedule.StartTime; schedule.PlanEndTime = schedule.EndTime;
        schedule.PlanStartsAt = new DateTimeOffset(complete[0].Start, TimeSpan.Zero);
        schedule.PlanEndsAt = new DateTimeOffset(complete[^1].End, TimeSpan.Zero);
    }

    /// <summary>Well-spaced random times in what is left of the day's window, outside time other workflows have reserved.</summary>
    private bool PlanRandomDay(WorkflowSchedule schedule, ScheduleDayRule rule, DateTimeOffset now, DateOnly date, IReadOnlyList<BusyRange>? reserved)
    {
        var (start, end) = ScheduleStore.ValidateWindow(rule.StartTime, rule.EndTime);
        var complete = LocalWindow(date, start, end, _timeZone);
        var remaining = complete.Select(range => new TimeRange(range.Start < now.UtcTicks ? now.UtcTicks : range.Start, range.End))
            .Where(range => range.End > range.Start).ToList();
        if (reserved is { Count: > 0 })
            remaining = Subtract(remaining, reserved, TimeSpan.FromMinutes(ScheduleConflicts.ReserveOf(schedule)).Ticks);
        var total = remaining.Sum(range => range.End - range.Start);
        var gap = TimeSpan.FromMinutes(ScheduleStore.EffectiveGapMinutes(schedule)).Ticks;
        bool Fits(int runs) => total >= runs + (long)(runs - 1) * gap;
        // The day's number of runs is drawn from its range. A per-day plan shrinks to what still fits today
        // (a late start, or a day shared with other workflows); an exact count that cannot fit waits for the next day.
        var random = RandomFor(schedule, date);
        var count = rule.RunsMin == rule.RunsMax ? rule.RunsMax : random.Next(rule.RunsMin, rule.RunsMax + 1);
        if (schedule.Days.Count > 0) while (count > 1 && !Fits(count)) count--;
        if (complete.Count == 0 || total <= 0 || !Fits(count)) return false;
        BeginPlan(schedule, rule, count, date, complete);
        schedule.Slots = Spread(random, remaining, total, count, gap).Select(at => new ScheduledRun { DueAt = at, Revision = schedule.Revision }).ToList();
        return true;
    }

    /// <summary>
    /// Comfortable spacing: split the free time into N equal parts and place one run in the middle 70% of each.
    /// Neighbouring runs are therefore always at least 30% of a part apart, never bunched together.
    /// </summary>
    private static List<DateTimeOffset> Spread(Random random, List<TimeRange> remaining, long total, int count, long gap)
    {
        var available = total - (count - 1L) * gap;
        var part = (double)available / count;
        var offsets = new List<long>(count);
        for (var index = 0; index < count; index++)
        {
            var offset = (long)(part * (index + .15 + random.NextDouble() * .7)) + index * gap;
            offset = Math.Clamp(offset, offsets.Count == 0 ? 0 : offsets[^1] + 1, total - (count - index));
            offsets.Add(offset);
        }
        return offsets.Select(offset => Locate(offset, remaining)).ToList();
    }

    // ------------------------------------------------------------------ changed settings during the day (0.20.5, rule refined in 0.20.6)
    /// <summary>
    /// Applies changed settings (or a schedule switched back on) to a schedule that may already have run today, without
    /// starting today again from scratch. Every run of today's plan that has not started is discarded (it belongs to the
    /// previous configuration) and today is planned again from the new settings. Runs that already started or were decided
    /// today stay in the plan as today's record, with their outcomes, but they affect the new plan only as follows
    /// (docs/SCHEDULER.md):
    /// <list type="bullet">
    /// <item>Random times: only runs that succeeded, or are running now, count toward the day's number of runs. Failed,
    /// cancelled, interrupted, missed and never-started runs do not count, so they never stop a newly configured run.</item>
    /// <item>Fixed times: each listed time still ahead runs once, unless a run already started at that exact time. Earlier
    /// runs, whatever their outcome, do not use up listed times.</item>
    /// </list>
    /// 0.20.5 counted every started run, failed ones included, so after a failed run (or a run refused because the browser
    /// was missing) an edit to one fixed time left nothing to run that day: the owner's 0.20.5 incident. The 0.20.5 aim
    /// stands (a run that succeeded is not run again because of an edit); a run that failed simply did not do its job.
    /// Random days, the weekly choice and the per-day rules apply exactly as when planning (RuleFor).
    /// <para>The caller saves the result. The Server Worker's copy is the one that counts: <see cref="BackgroundJobStore"/>
    /// runs this on its own plan under the queue lock, so a stale copy held by the editor cannot add runs.</para>
    /// </summary>
    public bool Reconcile(WorkflowSchedule schedule, DateTimeOffset now, Func<DateOnly, IReadOnlyList<BusyRange>>? reserved = null)
    {
        ScheduleStore.Validate(schedule);
        ExpireWindow(schedule, now);
        if (!schedule.Enabled) return true;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _timeZone).DateTime);
        if (schedule.PlanDate > today)
        {
            // A plan drawn for a later day (after today's window ended) has not started: runs are only claimed on their own
            // day. It is drawn again. When today was planned too, today comes back first, so a later window today counts
            // the runs today already had.
            if (schedule.Slots.Any(slot => slot.Status != ScheduledRunStatus.Pending)) return EnsurePlan(schedule, now, reserved);
            if (schedule.History.LastOrDefault() is { } past && past.PlanDate == today)
            {
                schedule.History.RemoveAt(schedule.History.Count - 1);
                schedule.PlanDate = past.PlanDate; schedule.PlanTimeZoneId = past.TimeZoneId; schedule.PlanStartTime = past.StartTime; schedule.PlanEndTime = past.EndTime;
                schedule.PlanStartsAt = past.StartsAt; schedule.PlanEndsAt = past.EndsAt; schedule.Slots = past.Slots;
            }
            else return DiscardAndPlan(schedule, now, reserved);
        }
        if (schedule.PlanDate != today) return EnsurePlan(schedule, now, reserved);   // no plan, or an earlier day's: nothing has started today
        // Nothing of today's plan has started or been decided: today simply starts again with the new settings.
        // (Unless a listed fixed time is already due and still waits within its grace: replanning today keeps its place.)
        if (schedule.Slots.All(slot => slot.Status == ScheduledRunStatus.Pending) && !FixedTimeWaits(schedule, today, now)) return DiscardAndPlan(schedule, now, reserved);
        ReplanToday(schedule, today, now, reserved?.Invoke(today));
        return true;
    }

    /// <summary>A pending run that is due, within the fixed-time grace, at a time today's (new) fixed rule still lists.</summary>
    private bool FixedTimeWaits(WorkflowSchedule schedule, DateOnly today, DateTimeOffset now)
    {
        if (schedule.RuleFor(today) is not { Mode: "fixed" } rule) return false;
        var listed = FixedInstants(ScheduleStore.ParseFixedTimes(rule.FixedTimes), today, _timeZone, schedule.RunSkippedTimesAfterClockChange);
        return schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt <= now && now - slot.DueAt <= ScheduleStore.FixedGrace && listed.Contains(slot.DueAt));
    }

    /// <summary>
    /// Keeps today's runs that have started or been decided (today's record), discards every run that has not started, and
    /// plans what the day's current rule still allows from now: for random times, the day's count less the runs that
    /// succeeded or are running, no sooner than the spacing after the last start, to the end of the day's window and
    /// outside time other workflows hold; for fixed times, every listed time still ahead that no started run sits on.
    /// </summary>
    private void ReplanToday(WorkflowSchedule schedule, DateOnly date, DateTimeOffset now, IReadOnlyList<BusyRange>? reserved)
    {
        var discarded = schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending).ToList();
        var kept = schedule.Slots.Where(slot => slot.Status != ScheduledRunStatus.Pending).OrderBy(slot => slot.DueAt).ToList();
        var counted = kept.Count(slot => slot.CountsTowardDay);
        var fresh = new List<ScheduledRun>();
        var rule = schedule.RuleFor(date);
        List<TimeRange>? complete = null;
        string? windowStart = null, windowEnd = null;
        if (rule?.Mode == "fixed")
        {
            var times = ScheduleStore.ParseFixedTimes(rule.FixedTimes);
            (windowStart, windowEnd) = ScheduleStore.FixedWindow(times);
            var (start, end) = ScheduleStore.ValidateWindow(windowStart, windowEnd);
            complete = LocalWindow(date, start, end, _timeZone);
            var notes = new Dictionary<DateTimeOffset, string>();
            // Each listed time ahead runs once. A time that already has a run today (one running now, or one that started or
            // was decided at that instant) is not added again. A listed time that was already due and still waits to start
            // within its grace (the worker was busy) keeps its place: an edit to something else must not drop it.
            fresh = FixedInstants(times, date, _timeZone, schedule.RunSkippedTimesAfterClockChange, notes)
                .Where(at => (at >= now || now - at <= ScheduleStore.FixedGrace && discarded.Any(old => old.DueAt == at)) && kept.All(slot => slot.DueAt != at))
                .Select(at => new ScheduledRun { DueAt = at.ToUniversalTime(), Message = notes.GetValueOrDefault(at), Revision = schedule.Revision }).ToList();
            ScheduleStore.ApplyRule(schedule, rule, times.Count);
            schedule.PlanRuns = times.Count;
        }
        else if (rule != null)
        {
            var (start, end) = ScheduleStore.ValidateWindow(rule.StartTime, rule.EndTime);
            (windowStart, windowEnd) = (rule.StartTime, rule.EndTime);
            complete = LocalWindow(date, start, end, _timeZone);
            var random = RandomFor(schedule, date);
            // Today's number of runs was drawn when today was planned; it stays while the day's range still allows it, so an
            // edit to another day (or to the spacing) never draws today's count again and adds runs. Plans from before 0.20.6
            // did not record the count: their number of runs stands in for it.
            var planned = schedule.PlanRuns > 0 ? schedule.PlanRuns : schedule.Slots.Count;
            var count = rule.RunsMin == rule.RunsMax ? rule.RunsMax : planned >= rule.RunsMin && planned <= rule.RunsMax ? planned : random.Next(rule.RunsMin, rule.RunsMax + 1);
            var gap = TimeSpan.FromMinutes(ScheduleStore.EffectiveGapMinutes(schedule)).Ticks;
            var from = Math.Max(now.UtcTicks, kept.Count == 0 ? long.MinValue : kept[^1].DueAt.UtcTicks + 1);   // after every kept run
            // Spacing is kept after any run that started, whatever its outcome: the website saw it.
            if (kept.Where(slot => slot.StartedAt != null).Select(slot => slot.StartedAt!.Value.UtcTicks).DefaultIfEmpty(long.MinValue).Max() is var last && last != long.MinValue)
                from = Math.Max(from, last + gap);
            var remaining = complete.Select(range => new TimeRange(Math.Max(range.Start, from), range.End)).Where(range => range.End > range.Start).ToList();
            if (reserved is { Count: > 0 }) remaining = Subtract(remaining, reserved, TimeSpan.FromMinutes(ScheduleConflicts.ReserveOf(schedule)).Ticks);
            var total = remaining.Sum(range => range.End - range.Start);
            var wanted = count - counted;
            while (wanted > 0 && total < wanted + (long)(wanted - 1) * gap) wanted--;   // what still fits today
            if (wanted > 0)
                fresh = Spread(random, remaining, total, wanted, gap).Where(at => kept.All(slot => slot.DueAt != at)).Select(at => new ScheduledRun { DueAt = at, Revision = schedule.Revision }).ToList();
            ScheduleStore.ApplyRule(schedule, rule, count);
            schedule.PlanRuns = count;
        }
        schedule.Slots = kept.Concat(fresh).OrderBy(slot => slot.DueAt).ToList();
        if (complete is { Count: > 0 })
        {
            // The plan's bounds cover the runs it keeps and the new window; claims follow the new window.
            var starts = Math.Min(complete[0].Start, schedule.PlanStartsAt!.Value.UtcTicks);
            var ends = Math.Max(complete[^1].End, kept.Count == 0 ? long.MinValue : kept[^1].DueAt.UtcTicks + 1);
            schedule.PlanStartsAt = new DateTimeOffset(Math.Min(starts, schedule.Slots[0].DueAt.UtcTicks), TimeSpan.Zero);
            schedule.PlanEndsAt = new DateTimeOffset(ends, TimeSpan.Zero);
            schedule.PlanTimeZoneId = _timeZone.Id; schedule.PlanStartTime = windowStart!; schedule.PlanEndTime = windowEnd!;
        }
        // No rule today any more (the day was unticked or random days left it out): the plan keeps only what already happened.
    }

    /// <summary>Drops a plan none of whose runs has started and plans afresh from now, keeping the history of earlier days.</summary>
    private bool DiscardAndPlan(WorkflowSchedule schedule, DateTimeOffset now, Func<DateOnly, IReadOnlyList<BusyRange>>? reserved)
    {
        var (date, zone, startTime, endTime, starts, ends, slots, history) = (schedule.PlanDate, schedule.PlanTimeZoneId, schedule.PlanStartTime, schedule.PlanEndTime, schedule.PlanStartsAt, schedule.PlanEndsAt, schedule.Slots, schedule.History);
        schedule.PlanDate = null; schedule.PlanStartsAt = schedule.PlanEndsAt = null; schedule.Slots = new(); schedule.History = new();
        schedule.PlanTimeZoneId = schedule.PlanStartTime = schedule.PlanEndTime = "";
        EnsurePlan(schedule, now, reserved);
        if (schedule.PlanDate is { } planned) schedule.History = history.Where(day => day.PlanDate < planned).ToList();
        else
        {
            // Nothing can be planned any more (the schedule switched itself off): the old plan stays as it was, unrun.
            (schedule.PlanDate, schedule.PlanTimeZoneId, schedule.PlanStartTime, schedule.PlanEndTime, schedule.PlanStartsAt, schedule.PlanEndsAt, schedule.Slots, schedule.History) = (date, zone, startTime, endTime, starts, ends, slots, history);
        }
        return true;
    }

    /// <summary>The listed times, if any of them is still ahead on this day; times already past are skipped.</summary>
    private bool PlanFixedDay(WorkflowSchedule schedule, ScheduleDayRule rule, DateTimeOffset now, DateOnly date)
    {
        var times = ScheduleStore.ParseFixedTimes(rule.FixedTimes);
        var (startText, endText) = ScheduleStore.FixedWindow(times);
        var (start, end) = ScheduleStore.ValidateWindow(startText, endText);
        var complete = LocalWindow(date, start, end, _timeZone);
        if (complete.Count == 0) return false;
        var notes = new Dictionary<DateTimeOffset, string>();
        var due = FixedInstants(times, date, _timeZone, schedule.RunSkippedTimesAfterClockChange, notes).Where(at => at >= now).ToList();
        if (due.Count == 0) return false;
        BeginPlan(schedule, rule, times.Count, date, complete);
        schedule.Slots = due.Select(at => new ScheduledRun { DueAt = at.ToUniversalTime(), Message = notes.GetValueOrDefault(at), Revision = schedule.Revision }).ToList();
        return true;
    }

    /// <summary>
    /// The instants of fixed wall-clock times on a date, in order and without duplicates. A time inside the hour
    /// removed when the clocks go forward runs once at the next valid time (with a note in <paramref name="notes"/>),
    /// or is skipped when <paramref name="runSkippedAtNextValidTime"/> is false. Several such times (or one that lands
    /// on another listed time) collapse to a single run. In the hour repeated when the clocks go back, the first
    /// (still daylight-saving) occurrence is used, once: the larger of the two UTC offsets is the earlier instant.
    /// </summary>
    internal static List<DateTimeOffset> FixedInstants(IReadOnlyList<TimeOnly> times, DateOnly date, TimeZoneInfo zone,
        bool runSkippedAtNextValidTime = true, Dictionary<DateTimeOffset, string>? notes = null)
    {
        var due = new List<DateTimeOffset>();
        foreach (var time in times)
        {
            var local = date.ToDateTime(time, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local))
            {
                if (!runSkippedAtNextValidTime) continue;
                var shifted = local;
                for (var i = 0; i < 240 && zone.IsInvalidTime(shifted); i++) shifted = shifted.AddMinutes(1);
                if (zone.IsInvalidTime(shifted) || DateOnly.FromDateTime(shifted) != date) continue;
                var moved = new DateTimeOffset(shifted, zone.GetUtcOffset(shifted));
                if (due.Count == 0 || moved > due[^1])
                {
                    due.Add(moved);
                    notes?.TryAdd(moved, $"Daylight saving: {time.ToString("HH:mm", CultureInfo.InvariantCulture)} does not exist on {date.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} (the clocks go forward), so this run is at {shifted.ToString("HH:mm", CultureInfo.InvariantCulture)}.");
                }
                continue;
            }
            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            var at = new DateTimeOffset(local, offset);
            if (due.Count == 0 || at > due[^1]) due.Add(at);
        }
        return due;
    }

    /// <summary>
    /// Removes reserved time from the free ranges. A run of <paramref name="ownLength"/> may not start inside
    /// a reservation, nor so close before one that it would still be going when the other run starts.
    /// </summary>
    private static List<TimeRange> Subtract(List<TimeRange> free, IReadOnlyList<BusyRange> reserved, long ownLength)
    {
        foreach (var block in reserved.OrderBy(block => block.Start))
        {
            long from = block.Start - ownLength, to = block.End;
            var next = new List<TimeRange>(free.Count + 1);
            foreach (var range in free)
            {
                if (to <= range.Start || from >= range.End) { next.Add(range); continue; }
                if (from > range.Start) next.Add(new(range.Start, from));
                if (to < range.End) next.Add(new(to, range.End));
            }
            free = next;
        }
        return free;
    }

    /// <summary>Call once after loading. Never catches up old claims or rerolls the remaining plan.</summary>
    public bool RecoverOnStartup(WorkflowSchedule schedule, DateTimeOffset startup)
    {
        ScheduleStore.Validate(schedule);
        var changed = false;
        foreach (var slot in schedule.Slots)
        {
            if (slot.Status == ScheduledRunStatus.Running)
            {
                Finish(slot, ScheduledRunStatus.Interrupted, startup, "The app closed before this run finished.");
                schedule.Enabled = false; schedule.NeedsReview = true; schedule.PauseReason = "An interrupted scheduled run needs review before resuming."; changed = true;
            }
            else if (slot.Status == ScheduledRunStatus.Pending && slot.DueAt < startup)
            { Finish(slot, ScheduledRunStatus.Missed, startup, MissReason(slot, "The app was not available at the scheduled time.")); changed = true; }
        }
        return ExpireWindow(schedule, startup) || changed;
    }

    /// <summary>Marks one due slot Running. Persist this claim successfully before starting browser replay.</summary>
    /// <summary>A failed disk write must not leave an in-memory Running slot blocking the rest of the day.</summary>
    public ScheduledRun? ClaimDueAndPersist(WorkflowSchedule schedule, DateTimeOffset now, Action persist)
    {
        var before = schedule.Slots.Select(slot => (slot, slot.Status, slot.StartedAt, slot.CompletedAt, slot.Message)).ToArray();
        try
        {
            var run = ClaimDue(schedule, now);
            if (run != null || before.Any(s => s.slot.Status != s.Status || s.slot.StartedAt != s.StartedAt || s.slot.CompletedAt != s.CompletedAt || s.slot.Message != s.Message)) persist();
            return run;
        }
        catch
        {
            foreach (var saved in before)
            {
                saved.slot.Status = saved.Status; saved.slot.StartedAt = saved.StartedAt;
                saved.slot.CompletedAt = saved.CompletedAt; saved.slot.Message = saved.Message;
            }
            throw;
        }
    }

    public ScheduledRun? ClaimDue(WorkflowSchedule schedule, DateTimeOffset now)
    {
        ExpireWindow(schedule, now);
        MissSleptThrough(schedule, now);
        // A run held behind a longer run (0.21) starts as soon as the machine is free, even after its window has closed.
        var held = schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt <= now && StillHeld(slot, now));
        if (!schedule.Enabled || schedule.PlanDate == null || schedule.PlanStartsAt > now
            || !held && (schedule.PlanEndsAt <= now || !InsideLocalWindow(schedule, now))
            || schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running)) return null;
        var lastStart = schedule.Slots.Where(s => s.StartedAt != null).Select(s => s.StartedAt!.Value).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        if (schedule.Mode == "random" && now - lastStart < TimeSpan.FromMinutes(schedule.MinimumGapMinutes)) return null;
        MissLateFixed(schedule, now);
        // A run planned by an older revision of the settings never starts (0.20.6). Every save that changes the plan replans
        // at once, so this only guards against a copy saved without that.
        foreach (var stale in schedule.Slots.Where(s => s.Status == ScheduledRunStatus.Pending && s.Revision != schedule.Revision))
            Finish(stale, ScheduledRunStatus.Cancelled, now, $"Not run: planned by revision {stale.Revision} of the settings, replaced by revision {schedule.Revision}.");
        var slot = schedule.Slots.FirstOrDefault(candidate => candidate.Status == ScheduledRunStatus.Pending && candidate.DueAt <= now);
        if (slot == null) return null;
        slot.Status = ScheduledRunStatus.Running; slot.StartedAt = now; slot.CompletedAt = null;
        // A daylight-saving note stays with the running slot so it can be logged; the outcome replaces it.
        if (slot.Message?.StartsWith("Daylight saving", StringComparison.Ordinal) != true) slot.Message = null;
        return slot;
    }

    /// <summary>Fixed times more than 30 minutes late are missed (also while the worker waits and claims nothing).</summary>
    public static bool MissLateFixed(WorkflowSchedule schedule, DateTimeOffset now)
    {
        if (schedule.Mode != "fixed") return false;
        var changed = false;
        foreach (var late in schedule.Slots.Where(s => s.Status == ScheduledRunStatus.Pending && now - s.DueAt > ScheduleStore.FixedGrace && !StillHeld(s, now)))
        { Finish(late, ScheduledRunStatus.Missed, now, MissReason(late, "Could not start within 30 minutes of its fixed time.")); changed = true; }
        return changed;
    }

    public void Complete(WorkflowSchedule schedule, string runId, ScheduledRunStatus status, DateTimeOffset now, string? message = null)
    {
        if (status is not (ScheduledRunStatus.Succeeded or ScheduledRunStatus.Failed or ScheduledRunStatus.Interrupted or ScheduledRunStatus.Cancelled))
            throw new ArgumentException("A claimed run must finish as succeeded, failed, interrupted, or cancelled.", nameof(status));
        var slot = schedule.Slots.FirstOrDefault(candidate => candidate.Id == runId)
            ?? throw new InvalidOperationException("The scheduled run was not found.");
        if (slot.Status != ScheduledRunStatus.Running) throw new InvalidOperationException("Only a running scheduled claim can be completed.");
        Finish(slot, status, now, message);
        if (status is ScheduledRunStatus.Interrupted or ScheduledRunStatus.Cancelled) Pause(schedule, message ?? "A scheduled run did not finish successfully. Review it before resuming.", now);
    }

    public void Pause(WorkflowSchedule schedule, string reason, DateTimeOffset now)
    {
        // Paused for review (0.20.6): saving the schedule switched on, after an edit or with Turn On, clears it.
        schedule.Enabled = false; schedule.NeedsReview = true; schedule.PauseReason = Bounded(reason);
        foreach (var slot in schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt <= now))
            Finish(slot, ScheduledRunStatus.Missed, now, MissReason(slot, "The schedule was paused before this run could start."));
    }

    private static bool ExpireWindow(WorkflowSchedule schedule, DateTimeOffset now)
    {
        if (schedule.PlanEndsAt == null || now < schedule.PlanEndsAt) return false;
        var changed = false;
        foreach (var slot in schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && !StillHeld(slot, now)))
        { Finish(slot, ScheduledRunStatus.Missed, now, MissReason(slot, slot.HeldBehindRun ? "It waited behind other runs for more than 12 hours." : "The daily window ended before this run could start.")); changed = true; }
        return changed;
    }
    private bool InsideLocalWindow(WorkflowSchedule schedule, DateTimeOffset now)
    {
        TimeZoneInfo zone;
        try { zone = schedule.PlanTimeZoneId == _timeZone.Id ? _timeZone : TimeZoneInfo.FindSystemTimeZoneById(schedule.PlanTimeZoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var (start, end) = ScheduleStore.ValidateWindow(schedule.PlanStartTime, schedule.PlanEndTime);
        var time = TimeOnly.FromDateTime(local.DateTime);
        return DateOnly.FromDateTime(local.DateTime) == schedule.PlanDate && time >= start && time < end;
    }
    private static void Finish(ScheduledRun slot, ScheduledRunStatus status, DateTimeOffset now, string? message)
    {
        slot.Status = status;
        slot.CompletedAt = slot.StartedAt > now ? slot.StartedAt : now; // Wall-clock corrections must not invalidate persisted outcomes.
        slot.Message = Bounded(message);
    }
    private static string? Bounded(string? message) => message?.Length > 1000 ? message[..1000] : message;
    private static void Archive(WorkflowSchedule schedule)
    {
        if (schedule.Slots.Any(slot => slot.Status is ScheduledRunStatus.Pending or ScheduledRunStatus.Running))
            throw new InvalidOperationException("The previous daily plan still contains unfinished slots.");
        schedule.History.Add(new ScheduleDayHistory
        {
            PlanDate = schedule.PlanDate!.Value, TimeZoneId = schedule.PlanTimeZoneId,
            StartTime = schedule.PlanStartTime, EndTime = schedule.PlanEndTime,
            StartsAt = schedule.PlanStartsAt!.Value, EndsAt = schedule.PlanEndsAt!.Value, Slots = schedule.Slots
        });
        schedule.History = schedule.History.OrderByDescending(day => day.PlanDate).Take(7).OrderBy(day => day.PlanDate).ToList();
    }
    private readonly record struct TimeRange(long Start, long End);
    private static DateTimeOffset Locate(long offset, List<TimeRange> ranges)
    {
        foreach (var range in ranges)
        {
            var length = range.End - range.Start;
            if (offset < length) return new DateTimeOffset(range.Start + offset, TimeSpan.Zero);
            offset -= length;
        }
        throw new InvalidOperationException("Random scheduling offset exceeded its window.");
    }
    private static List<TimeRange> LocalWindow(DateOnly date, TimeOnly start, TimeOnly end, TimeZoneInfo zone)
    {
        var pieces = new List<TimeRange>(); var until = date.ToDateTime(end, DateTimeKind.Unspecified);
        for (var local = date.ToDateTime(start, DateTimeKind.Unspecified); local < until; local = local.AddMinutes(1))
        {
            if (zone.IsInvalidTime(local)) continue;
            var offsets = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local) : new[] { zone.GetUtcOffset(local) };
            foreach (var offset in offsets)
            {
                var begins = new DateTimeOffset(local, offset).UtcTicks;
                pieces.Add(new(begins, begins + TimeSpan.TicksPerMinute));
            }
        }
        var merged = new List<TimeRange>();
        foreach (var piece in pieces.OrderBy(piece => piece.Start))
        {
            if (merged.Count > 0 && merged[^1].End == piece.Start) merged[^1] = new(merged[^1].Start, piece.End);
            else merged.Add(piece);
        }
        return merged;
    }
}

namespace AutoWeaver.Models;

/// <summary>Local automation settings and their persisted plan; never part of exported workflows.</summary>
public sealed class WorkflowSchedule
{
    public int Version { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string WorkflowId { get; set; } = "";
    public string WorkflowName { get; set; } = "";
    public bool Enabled { get; set; }
    public bool IncludePreviousRecipeVersions { get; set; }
    public bool Unattended { get; set; } = true;
    /// <summary>"random": RunsPerDay well-spaced random times between StartTime and EndTime. "fixed": the listed FixedTimes.</summary>
    public string Mode { get; set; } = "random";
    public string Recurrence { get; set; } = "daily";
    public List<DayOfWeek> Weekdays { get; set; } = new();
    public DateOnly? SpecificDate { get; set; }
    public int MinimumGapMinutes { get; set; }
    public bool IncludesDate(DateOnly date) => Recurrence == "daily" || Recurrence == "date" && SpecificDate == date || Recurrence == "weekly" && Weekdays.Contains(date.DayOfWeek);
    /// <summary>
    /// A plan per day. Empty for schedules saved before per-day plans existed: every included day then uses
    /// the Mode, RunsPerDay, StartTime, EndTime and FixedTimes below. Otherwise those fields mirror the day
    /// that was planned last. Weekly schedules hold one rule per active weekday; a one-date schedule holds one rule.
    /// </summary>
    public List<ScheduleDayRule> Days { get; set; } = new();
    /// <summary>
    /// How long one run is expected to take. Other workflows are not planned inside this time after each of
    /// this schedule's runs, and its own runs are at least this far apart. 0 means not set.
    /// </summary>
    public int ReserveMinutes { get; set; }
    public bool AddVariableDelay { get; set; }
    public int MinimumRuntimeMinutes { get; set; } = 3;
    public int MaximumRuntimeMinutes { get; set; } = 10;
    public double RuntimeGapMinutes { get; set; }
    public int ErrorTimeoutMinutes { get; set; } = 15;
    /// <summary>
    /// How many times a failed run restarts from step 1 straight away (0–10). Null means not set: three.
    /// </summary>
    public int? Retries { get; set; }
    /// <summary>AI Recovery Mode for this schedule's runs (null or disabled for every schedule saved before 0.12).</summary>
    public AutoWeaver.Services.AiRecoverySettings? AiRecovery { get; set; }
    /// <summary>The last day this schedule runs (local date), or null to keep going. After it, the schedule switches itself off.</summary>
    public DateOnly? EndDate { get; set; }
    /// <summary>
    /// A fixed time inside the hour skipped when the clocks go forward runs once at the next valid time (logged),
    /// instead of being skipped. On by default; times that land on the same instant still run only once.
    /// </summary>
    public bool RunSkippedTimesAfterClockChange { get; set; } = true;
    /// <summary>
    /// Random days (0.20.2): run on this many of the ticked days each week, a different set every week. Null: every
    /// ticked day. Weekly schedules only; between 1 and one fewer than the number of ticked days.
    /// </summary>
    public int? RandomDays { get; set; }
    /// <summary>Makes this schedule's sequence of weekly day sets its own (drawn once when random days is turned on).</summary>
    public int RandomDaysSeed { get; set; }

    /// <summary>The plan for one calendar day, or null when nothing runs that day (including a ticked day that random
    /// days left out this week).</summary>
    public ScheduleDayRule? RuleFor(DateOnly date)
    {
        var rule = TickedRuleFor(date);
        if (rule == null || RandomDays is not int count || Recurrence == "date") return rule;
        return RandomWeekDays.For(this, date, count).Contains(date.DayOfWeek) ? rule : null;
    }

    /// <summary>The ticked days the schedule chooses from (Mon-Sun order).</summary>
    public IReadOnlyList<DayOfWeek> TickedDays()
    {
        var week = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
        if (Recurrence == "date") return Array.Empty<DayOfWeek>();
        if (Days.Count > 0) return week.Where(day => Days.Any(rule => rule.Day == day)).ToArray();
        return Recurrence == "daily" ? week : week.Where(Weekdays.Contains).ToArray();
    }

    /// <summary>The day's plan as set in the editor, before random days chooses this week's days.</summary>
    public ScheduleDayRule? TickedRuleFor(DateOnly date)
    {
        if (Days.Count == 0)
            return IncludesDate(date) ? new ScheduleDayRule { Day = date.DayOfWeek, Mode = Mode, RunsMin = RunsPerDay, RunsMax = RunsPerDay, StartTime = StartTime, EndTime = EndTime, FixedTimes = FixedTimes.ToList() } : null;
        if (Recurrence == "date") return SpecificDate == date ? Days[0] : null;
        return Days.FirstOrDefault(rule => rule.Day == date.DayOfWeek);
    }
    /// <summary>Fixed mode: ordered 24-hour HH:mm times. StartTime/EndTime are derived from them.</summary>
    public List<string> FixedTimes { get; set; } = new();
    public int RunsPerDay { get; set; } = 10;
    public string StartTime { get; set; } = "09:00";
    public string EndTime { get; set; } = "17:00";
    public string? PauseReason { get; set; }
    /// <summary>
    /// 0.20.6: the schedule was paused by a failed, stopped or interrupted run and waits for review. Cleared when it is
    /// saved switched on (an edit, or Turn On). A schedule the user turned off is not "paused for review".
    /// </summary>
    public bool NeedsReview { get; set; }
    /// <summary>
    /// 0.20.6: the plan revision. The Server Worker's queue raises it whenever a save changes what decides the run times or
    /// switches the schedule on or off, and plans the day again from the new settings. Every run slot records the revision
    /// that planned it; a pending slot (or a queued job) from an older revision never runs. 0 in files from before 0.20.6.
    /// </summary>
    public int Revision { get; set; }
    /// <summary>When the current revision was saved (UTC), or null before 0.20.6.</summary>
    public DateTimeOffset? RevisedAt { get; set; }
    /// <summary>The revision the Server Worker process last read from its queue (its heartbeat acknowledges it).</summary>
    public int WorkerRevision { get; set; }
    /// <summary>Random days: the number of runs drawn for the current plan's day (0: unknown, before 0.20.6).</summary>
    public int PlanRuns { get; set; }
    public DateOnly? PlanDate { get; set; }
    public string PlanTimeZoneId { get; set; } = "";
    public string PlanStartTime { get; set; } = "";
    public string PlanEndTime { get; set; } = "";
    public DateTimeOffset? PlanStartsAt { get; set; }
    public DateTimeOffset? PlanEndsAt { get; set; }
    public List<ScheduledRun> Slots { get; set; } = new();
    public List<ScheduleDayHistory> History { get; set; } = new();
}

/// <summary>
/// Random days: which of a schedule's ticked days run in a given week. Every possible set of <c>count</c> days is put
/// in an order of its own for each schedule (from its seed), and week after week takes the next set in that order. So
/// the choice is the same wherever it is worked out (the Studio, the worker, the forecast), needs nothing stored per
/// week, and two weeks in a row never get the same set (while there are at least two possible sets).
/// </summary>
public static class RandomWeekDays
{
    public static IReadOnlyList<DayOfWeek> For(WorkflowSchedule schedule, DateOnly date, int count)
    {
        var ticked = schedule.TickedDays();
        if (count >= ticked.Count) return ticked;
        if (count < 1) return Array.Empty<DayOfWeek>();
        var sets = new List<DayOfWeek[]>();
        void Choose(int from, List<DayOfWeek> picked)
        {
            if (picked.Count == count) { sets.Add(picked.ToArray()); return; }
            for (var i = from; i <= ticked.Count - (count - picked.Count); i++) { picked.Add(ticked[i]); Choose(i + 1, picked); picked.RemoveAt(picked.Count - 1); }
        }
        Choose(0, new List<DayOfWeek>());
        // The schedule's own order of the sets (a seeded shuffle; SplitMix64, identical on every machine and .NET version).
        var state = unchecked((ulong)(uint)schedule.RandomDaysSeed * 0x9E3779B97F4A7C15UL ^ ((ulong)ticked.Aggregate(0, (h, d) => h * 8 + (int)d + 1) << 3) ^ (ulong)count);
        ulong Next() { state += 0x9E3779B97F4A7C15UL; var z = state; z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL; z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL; return z ^ (z >> 31); }
        for (var i = sets.Count - 1; i > 0; i--) { var j = (int)(Next() % (ulong)(i + 1)); (sets[i], sets[j]) = (sets[j], sets[i]); }
        return sets[(int)(WeekNumber(date) % sets.Count)];
    }

    /// <summary>Weeks since 1 Jan 0001 (a Monday), so every week runs Monday to Sunday.</summary>
    public static long WeekNumber(DateOnly date) => date.DayNumber / 7;

}

/// <summary>
/// What happens on one day. "random": between RunsMin and RunsMax runs (the number is drawn afresh each
/// time that day is planned) at well-spaced random times between StartTime and EndTime. "fixed": one run at
/// each of FixedTimes.
/// </summary>
public sealed class ScheduleDayRule
{
    public DayOfWeek Day { get; set; }
    public string Mode { get; set; } = "random";
    public int RunsMin { get; set; } = 1;
    public int RunsMax { get; set; } = 1;
    public string StartTime { get; set; } = "09:00";
    public string EndTime { get; set; } = "17:00";
    public List<string> FixedTimes { get; set; } = new();
}

public enum ScheduledRunStatus { Pending, Running, Succeeded, Failed, Missed, Interrupted, Cancelled }

public sealed class ScheduledRun
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset DueAt { get; set; }
    public ScheduledRunStatus Status { get; set; } = ScheduledRunStatus.Pending;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Message { get; set; }
    /// <summary>The schedule revision that planned this run (0.20.6). A pending run from an older revision never starts.</summary>
    public int Revision { get; set; }
    /// <summary>
    /// 0.20.6 rule: whether this run counts toward a random day's number of runs after an edit or a Turn On. Only a run
    /// that succeeded, or is running now, counts; failed, cancelled, interrupted, missed and never-started runs do not.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool CountsTowardDay => Status is ScheduledRunStatus.Succeeded or ScheduledRunStatus.Running;
    /// <summary>
    /// 0.21: this run came due while another scheduled run was still going. It is not missed for being late (past its
    /// fixed-time grace or its window): it starts as soon as the run ahead of it finishes (RandomDailyScheduler.HoldBehindRun).
    /// False in files from before 0.21.
    /// </summary>
    public bool HeldBehindRun { get; set; }
}

/// <summary>The seven most recent completed plans are kept for local history.</summary>
public sealed class ScheduleDayHistory
{
    public DateOnly PlanDate { get; set; }
    public string TimeZoneId { get; set; } = "";
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public List<ScheduledRun> Slots { get; set; } = new();
}

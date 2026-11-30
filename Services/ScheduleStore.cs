using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Atomic schedule storage, separate from the workflow library and its exports.</summary>
public sealed class ScheduleStore
{
    private const long MaximumFileBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true, MaxDepth = 20,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    public string FilePath { get; }
    public string? LastLoadWarning { get; private set; }
    public ScheduleStore(string? path = null) => FilePath = Path.GetFullPath(path ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "schedules.json"));

    public List<WorkflowSchedule> Load()
    {
        LastLoadWarning = null;
        if (!File.Exists(FilePath)) return new();
        try
        {
            using var stream = File.OpenRead(FilePath);
            if (stream.Length > MaximumFileBytes) throw new InvalidDataException("Schedule storage exceeds 64 MB.");
            var schedules = JsonSerializer.Deserialize<List<WorkflowSchedule>>(stream, Json)
                ?? throw new InvalidDataException("The schedule file is empty.");
            Validate(schedules); return schedules;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            LastLoadWarning = "Schedules could not be loaded: " + ex.Message + " The original file has been preserved; scheduled runs are disabled.";
            return new();
        }
    }

    public void Save(IEnumerable<WorkflowSchedule> schedules)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        var snapshot = schedules.ToList(); Validate(snapshot);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (bytes.LongLength > MaximumFileBytes) throw new InvalidDataException("Schedule storage exceeds 64 MB.");
        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".schedules-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static void Validate(IEnumerable<WorkflowSchedule> schedules)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        var ids = new HashSet<Guid>(); var count = 0;
        foreach (var schedule in schedules)
        {
            if (++count > 1000) throw new InvalidDataException("Keep at most 1,000 workflow schedules.");
            Validate(schedule);
            // A workflow may have several schedules (0.21); each schedule has its own ID.
            if (!ids.Add(Guid.Parse(schedule.Id))) throw new InvalidDataException("Schedule IDs must be unique.");
        }
    }

    public static void Validate(WorkflowSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (schedule.Version != 1) throw new InvalidDataException("Only schedule version 1 is supported.");
        if (!Guid.TryParse(schedule.Id, out _) || !Guid.TryParse(schedule.WorkflowId, out _)) throw new InvalidDataException("Schedule and workflow IDs must be GUIDs.");
        if (schedule.WorkflowName == null || schedule.WorkflowName.Length > 200 || schedule.WorkflowName.Any(char.IsControl)) throw new InvalidDataException("Workflow name must contain at most 200 printable characters.");
        if (schedule.RunsPerDay is < 1 or > 10000) throw new InvalidDataException("Daily runs must be between 1 and 10,000.");
        var window = ValidateWindow(schedule.StartTime, schedule.EndTime);
        if (schedule.Recurrence is not ("daily" or "weekly" or "date") || schedule.Weekdays == null || schedule.Weekdays.Any(d => !Enum.IsDefined(d))) throw new InvalidDataException("Invalid recurrence settings.");
        if (schedule.Recurrence == "weekly" && schedule.Weekdays.Count == 0) throw new InvalidDataException("Select at least one weekday.");
        if (schedule.RandomDays is int randomDays)
        {
            var ticked = schedule.TickedDays().Count;
            if (schedule.Recurrence == "date") throw new InvalidDataException("Random days needs a weekly schedule.");
            if (ticked < 2) throw new InvalidDataException("Random days needs at least two days ticked to choose from.");
            if (randomDays < 1 || randomDays >= ticked) throw new InvalidDataException($"Random days must be between 1 and {ticked - 1} (one fewer than the {ticked} days ticked).");
        }
        if (schedule.Recurrence == "date" && schedule.SpecificDate == null) throw new InvalidDataException("Select a calendar date.");
        if (schedule.MinimumGapMinutes is < 0 or > 1440) throw new InvalidDataException("Minimum interval must be 0–1440 minutes.");
        if (schedule.Mode == "random" && (long)(schedule.RunsPerDay - 1) * schedule.MinimumGapMinutes >= (window.Item2 - window.Item1).TotalMinutes)
            throw new InvalidDataException("The requested runs and minimum interval do not fit in the time window. Reduce the count or widen the window.");
        if (schedule.Mode is not ("random" or "fixed")) throw new InvalidDataException("Schedule mode must be random or fixed.");
        if (schedule.FixedTimes == null) throw new InvalidDataException("Fixed schedule times are missing.");
        if (schedule.Mode == "fixed")
        {
            var times = ParseFixedTimes(schedule.FixedTimes);
            var (start, end) = FixedWindow(times);
            if (schedule.RunsPerDay != times.Count || schedule.StartTime != start || schedule.EndTime != end)
                throw new InvalidDataException("Fixed schedule times do not match their saved window.");
        }
        ValidateDays(schedule);
        if (schedule.PauseReason?.Length > 1000) throw new InvalidDataException("Schedule pause reason is too long.");
        if (schedule.Revision < 0 || schedule.WorkerRevision < 0 || schedule.PlanRuns is < 0 or > 10000) throw new InvalidDataException("Schedule revision data is invalid.");
        if (schedule.Slots == null || schedule.History == null || schedule.History.Count > 7) throw new InvalidDataException("Schedule history is invalid.");
        var runIds = new HashSet<Guid>();
        if (schedule.PlanDate == null)
        {
            if (schedule.PlanStartsAt != null || schedule.PlanEndsAt != null || schedule.Slots.Count != 0)
                throw new InvalidDataException("Unplanned schedules cannot contain run slots.");
        }
        else
        {
            if (schedule.PlanStartsAt == null || schedule.PlanEndsAt == null) throw new InvalidDataException("A plan needs its original window boundaries.");
            ValidatePlan(schedule.PlanTimeZoneId, schedule.PlanStartTime, schedule.PlanEndTime,
                schedule.PlanStartsAt.Value, schedule.PlanEndsAt.Value, schedule.Slots, runIds, archived: false);
        }
        var dates = new HashSet<DateOnly>();
        foreach (var history in schedule.History)
        {
            if (history == null || !dates.Add(history.PlanDate) || schedule.PlanDate == null || history.PlanDate >= schedule.PlanDate)
                throw new InvalidDataException("Schedule history dates must be unique and precede the current plan.");
            ValidatePlan(history.TimeZoneId, history.StartTime, history.EndTime, history.StartsAt, history.EndsAt, history.Slots, runIds, archived: true);
        }
    }

    /// <summary>Per-day plans: one valid rule per active weekday, or exactly one for a one-date schedule.</summary>
    private static void ValidateDays(WorkflowSchedule schedule)
    {
        if (schedule.Days == null || schedule.Days.Count > 7 || schedule.Days.Any(rule => rule == null)) throw new InvalidDataException("The per-day plan is invalid.");
        if (schedule.ErrorTimeoutMinutes is < 1 or > 120) throw new InvalidDataException("Error timeout must be 1–120 minutes.");
        if (schedule.AddVariableDelay && (schedule.MinimumRuntimeMinutes < 1 || schedule.MaximumRuntimeMinutes < schedule.MinimumRuntimeMinutes || schedule.MaximumRuntimeMinutes > 720))
            throw new InvalidDataException("Variable runtime must be between 1 and 720 minutes, with maximum at least minimum.");
        ScheduleRuntime.ValidateGap(schedule);
        if (schedule.ReserveMinutes is < 0 or > 720) throw new InvalidDataException("Time reserved per run must be 0–720 minutes.");
        if (schedule.Retries is < 0 or > ScheduledRunRetry.MaximumRetries) throw new InvalidDataException($"Retries must be 0–{ScheduledRunRetry.MaximumRetries}.");
        if (schedule.Days.Count == 0) return;
        if (schedule.Recurrence == "date") { if (schedule.Days.Count != 1) throw new InvalidDataException("A one-date schedule has exactly one day plan."); }
        else if (schedule.Recurrence != "weekly" || schedule.Days.Select(rule => rule.Day).Distinct().Count() != schedule.Days.Count
            || !schedule.Days.Select(rule => rule.Day).ToHashSet().SetEquals(schedule.Weekdays))
            throw new InvalidDataException("A weekly plan needs one rule for each selected weekday.");
        foreach (var rule in schedule.Days) ValidateRule(rule, EffectiveGapMinutes(schedule));
    }

    /// <summary>The spacing between one schedule's own runs: the larger of its minimum interval and the time reserved per run.</summary>
    public static int EffectiveGapMinutes(WorkflowSchedule schedule) => Math.Max(schedule.MinimumGapMinutes, Math.Max(schedule.ReserveMinutes, schedule.AddVariableDelay ? schedule.MaximumRuntimeMinutes : 0));

    public static void ValidateRule(ScheduleDayRule rule, int gapMinutes)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!Enum.IsDefined(rule.Day)) throw new InvalidDataException("A day plan names an unknown weekday.");
        if (rule.Mode is not ("random" or "fixed") || rule.FixedTimes == null) throw new InvalidDataException("A day plan must use random or fixed times.");
        if (rule.Mode == "fixed") { ParseFixedTimes(rule.FixedTimes); return; }
        if (rule.RunsMin is < 1 or > 10000 || rule.RunsMax < rule.RunsMin || rule.RunsMax > 10000)
            throw new InvalidDataException($"{rule.Day}: runs must be between 1 and 10,000, and the lower number cannot exceed the higher one.");
        var (start, end) = ValidateWindow(rule.StartTime, rule.EndTime);
        if ((long)(rule.RunsMin - 1) * gapMinutes >= (end - start).TotalMinutes)
            throw new InvalidDataException($"{rule.Day}: {rule.RunsMin} runs spaced {gapMinutes} minutes apart do not fit between {rule.StartTime} and {rule.EndTime}. Reduce the runs or widen the window.");
    }

    /// <summary>Writes a day's rule into the schedule's active-day fields, which the claim and window checks read.</summary>
    public static void ApplyRule(WorkflowSchedule schedule, ScheduleDayRule rule, int count)
    {
        schedule.Mode = rule.Mode;
        if (rule.Mode == "fixed")
        {
            var times = ParseFixedTimes(rule.FixedTimes);
            schedule.FixedTimes = times.Select(time => time.ToString("HH:mm", CultureInfo.InvariantCulture)).ToList();
            schedule.RunsPerDay = times.Count;
            (schedule.StartTime, schedule.EndTime) = FixedWindow(times);
        }
        else { schedule.RunsPerDay = count; schedule.StartTime = rule.StartTime; schedule.EndTime = rule.EndTime; }
    }

    /// <summary>How late a fixed-time run may still start before it counts as missed.</summary>
    public static readonly TimeSpan FixedGrace = TimeSpan.FromMinutes(30);

    /// <summary>Parses 1–100 distinct 24-hour times (00:00–23:58) and returns them in order.</summary>
    public static List<TimeOnly> ParseFixedTimes(IEnumerable<string> values)
    {
        var times = new SortedSet<TimeOnly>();
        foreach (var value in values)
        {
            if (!TimeOnly.TryParseExact(value?.Trim(), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                throw new InvalidDataException($"'{value}' is not a 24-hour time. Use HH:mm, for example 07:30 or 21:15.");
            if (time > new TimeOnly(23, 58)) throw new InvalidDataException("Fixed times must be no later than 23:58.");
            if (!times.Add(time)) throw new InvalidDataException($"{time:HH\\:mm} is listed twice.");
        }
        if (times.Count is < 1 or > 100) throw new InvalidDataException("Enter between 1 and 100 fixed times.");
        return times.ToList();
    }

    /// <summary>The claim window for fixed times: from the first time until the grace period after the last.</summary>
    public static (string Start, string End) FixedWindow(IReadOnlyList<TimeOnly> times)
    {
        var last = times[^1].ToTimeSpan() + FixedGrace;
        var end = last >= TimeSpan.FromMinutes(23 * 60 + 59) ? new TimeOnly(23, 59) : TimeOnly.FromTimeSpan(last);
        return (times[0].ToString("HH:mm", CultureInfo.InvariantCulture), end.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    public static (TimeOnly Start, TimeOnly End) ValidateWindow(string? start, string? end)
    {
        if (!TimeOnly.TryParseExact(start, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            || !TimeOnly.TryParseExact(end, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
            throw new InvalidDataException("Use 24-hour HH:mm times, for example 09:00 and 17:30.");
        if (to <= from) throw new InvalidDataException("The end time must be later than the start time on the same day. Overnight windows are not supported.");
        return (from, to);
    }

    private static void ValidatePlan(string zone, string start, string end, DateTimeOffset begins, DateTimeOffset ends,
        List<ScheduledRun> slots, HashSet<Guid> ids, bool archived)
    {
        ValidateWindow(start, end);
        if (string.IsNullOrWhiteSpace(zone) || zone.Length > 256 || ends <= begins || ends - begins > TimeSpan.FromDays(2)
            || slots == null || slots.Count is < 1 or > 10000) throw new InvalidDataException("The saved daily plan is invalid.");
        DateTimeOffset? previous = null; var running = 0;
        foreach (var slot in slots)
        {
            if (slot == null || !Guid.TryParse(slot.Id, out var id) || !ids.Add(id)) throw new InvalidDataException("Run IDs must be unique GUIDs.");
            if (slot.DueAt < begins || slot.DueAt >= ends || previous >= slot.DueAt) throw new InvalidDataException("Planned runs must be unique, ordered, and inside their original window.");
            previous = slot.DueAt;
            if (!Enum.IsDefined(slot.Status) || slot.Message?.Length > 1000 || slot.Revision < 0 || archived && slot.Status is ScheduledRunStatus.Pending or ScheduledRunStatus.Running)
                throw new InvalidDataException("A saved run has an invalid status or message.");
            if (slot.Status == ScheduledRunStatus.Pending && (slot.StartedAt != null || slot.CompletedAt != null)
                || slot.Status == ScheduledRunStatus.Running && (slot.StartedAt == null || slot.CompletedAt != null || ++running > 1)
                || slot.Status is not (ScheduledRunStatus.Pending or ScheduledRunStatus.Running) && slot.CompletedAt == null
                || slot.Status is ScheduledRunStatus.Succeeded or ScheduledRunStatus.Failed or ScheduledRunStatus.Interrupted && slot.StartedAt == null
                || slot.StartedAt != null && slot.CompletedAt != null && slot.CompletedAt < slot.StartedAt)
                throw new InvalidDataException("A saved run has inconsistent execution timestamps.");
        }
    }
}

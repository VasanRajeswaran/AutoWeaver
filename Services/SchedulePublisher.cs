using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Sends the upcoming week of scheduled runs to AW Jobs (api.php?action=schedule), so the page can show it.
/// Only names, plan descriptions and run times are sent: no workflow steps, values, machine name or VPN data.
/// A snapshot is sent when it changes, and again every 10 minutes so the page knows it is current. One upload
/// at a time; a failed one is simply tried again on the next call. Never throws and never blocks a run.
/// </summary>
public static class SchedulePublisher
{
    public const int Days = 7;
    private static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(10);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _lastFingerprint;
    private static DateTimeOffset _lastSent;
    private static DateTimeOffset _retryAfter;

    public static string LastStatus { get; private set; } = "The schedule has not been sent yet.";

    /// <summary>The snapshot body exactly as api.php expects it (generated_at is filled in when sending).</summary>
    public static Dictionary<string, object?> Build(IEnumerable<WorkflowSchedule> schedules, DateTimeOffset now, TimeZoneInfo zone, string source, int days = Days)
    {
        // A stable order (and so a stable colour per workflow) regardless of how the stores list them.
        var list = schedules.Where(schedule => schedule != null).OrderBy(schedule => schedule.WorkflowName, StringComparer.OrdinalIgnoreCase).ThenBy(schedule => schedule.Id).ToList();
        var index = new Dictionary<WorkflowSchedule, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < list.Count; i++) index[list[i]] = i;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var runs = new List<object>();
        var ranges = new List<object>();
        foreach (var day in ScheduleForecast.Build(list, today, days, zone))
        {
            var s = index[day.Schedule];
            if (day.Exact)
                foreach (var run in day.Runs)
                    runs.Add(new Dictionary<string, object?> { ["s"] = s, ["at"] = run.At.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["status"] = run.Status.ToString().ToLowerInvariant() });
            else if (day.Rule is { } rule && rule.RunsMax >= 1)
                ranges.Add(new Dictionary<string, object?>
                {
                    ["s"] = s, ["date"] = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["from"] = rule.StartTime, ["to"] = rule.EndTime,
                    ["min"] = Math.Max(1, rule.RunsMin), ["max"] = Math.Max(Math.Max(1, rule.RunsMin), rule.RunsMax)
                });
        }
        return new Dictionary<string, object?>
        {
            ["source"] = source, ["days"] = days, ["time_zone"] = zone.Id,
            ["schedules"] = list.Select((schedule, i) => new Dictionary<string, object?>
            {
                ["id"] = schedule.Id, ["name"] = schedule.WorkflowName, ["enabled"] = schedule.Enabled, ["color"] = i % 16,
                ["summary"] = Describe(schedule), ["state"] = State(schedule),
                ["ends"] = schedule.EndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }).ToList(),
            ["runs"] = runs, ["ranges"] = ranges
        };
    }

    /// <summary>The snapshot sent while sharing is off: no schedules, runs or ranges, and hidden = true.</summary>
    public static Dictionary<string, object?> Hidden(string source) => new()
    {
        ["source"] = source, ["days"] = Days, ["hidden"] = true,
        ["schedules"] = new List<object>(), ["runs"] = new List<object>(), ["ranges"] = new List<object>()
    };

    private static string Describe(WorkflowSchedule schedule)
    {
        var retries = ScheduledRunRetry.RetriesOf(schedule);
        return ScheduleText.Summary(schedule) + " · " + (retries == 0 ? "no retries" : retries == 1 ? "1 retry" : $"{retries} retries");
    }

    private static string State(WorkflowSchedule schedule)
    {
        if (schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running)) return "Running now";
        if (schedule.Enabled) return "On";
        return string.IsNullOrEmpty(schedule.PauseReason) || schedule.PauseReason == "Turned off." ? "Off" : "Paused · " + schedule.PauseReason;
    }

    /// <summary>ISO 8601 with offset and milliseconds, e.g. 2026-11-29T22:10:46.123+00:00.</summary>
    public static string GeneratedAt(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    /// <summary>Fire and forget: publishes when the snapshot changed or the heartbeat is due.</summary>
    public static void Publish(IEnumerable<WorkflowSchedule> schedules, string source, bool force = false)
    {
        List<WorkflowSchedule> copy;
        try { copy = schedules.ToList(); } catch { return; }
        _ = Task.Run(() => PublishAsync(copy, source, force));
    }

    public static async Task<bool> PublishAsync(IReadOnlyList<WorkflowSchedule> schedules, string source, bool force = false, TimeZoneInfo? zone = null)
    {
        if (JobReporting.Suppressed) return false;
        // One upload at a time; the next call catches up. A forced send (a run just ended) waits for one in flight, which
        // may have been built before the run's outcome was saved, so the up-to-date snapshot is the one sent last.
        if (!await Gate.WaitAsync(force ? TimeSpan.FromSeconds(15) : TimeSpan.Zero)) return false;
        try
        {
            var settings = JobReporting.Load();
            if (!settings.Enabled) return false;
            var key = JobReporting.Key(settings);
            if (key.Length == 0) return false;
            JobReporting.ValidateEndpoint(settings.Endpoint);
            var now = DateTimeOffset.UtcNow;
            if (!force && now < _retryAfter) return false;
            // With sharing turned off, one empty snapshot marked hidden replaces what the website showed (no names or times).
            var body = settings.PublishSchedules ? Build(schedules, now, zone ?? TimeZoneInfo.Local, source) : Hidden(source);
            var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body))) + "|" + settings.Endpoint;
            if (!force && fingerprint == _lastFingerprint && now - _lastSent < Heartbeat) return false;
            // Between runs (no verified tunnel) the snapshot may use the normal connection: see ReportRoute.CreateControlClient.
            using var http = ReportRoute.CreateControlClient(settings, TimeSpan.FromSeconds(20), out var noRoute);
            if (http == null) { LastStatus = "The schedule is waiting for a verified VPN connection; it is never sent over the normal connection."; return false; }
            // When this snapshot was built, to the millisecond: the server keeps the copy with the newest generated_at and
            // ignores an older one (a delayed retry). Never the time the day's plan was made.
            body["generated_at"] = GeneratedAt(now);
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint + "?action=schedule")
            { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request);
            var answer = response.IsSuccessStatusCode ? null : await response.Content.ReadAsStringAsync();
            ServerCallLog.Write("schedule", null, (int)response.StatusCode, "generated_at " + body["generated_at"]
                + (answer == null ? "" : "  " + System.Text.RegularExpressions.Regex.Replace(answer, @"\s+", " ").Trim()));
            if (!response.IsSuccessStatusCode)
            {
                LastStatus = $"Schedule upload returned HTTP {(int)response.StatusCode}.";
                _retryAfter = now.AddMinutes(1);
                return false;
            }
            using var ack = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!ack.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) throw new InvalidDataException("Incomplete acknowledgement.");
            _lastFingerprint = fingerprint; _lastSent = now; _retryAfter = default;
            LastStatus = (settings.PublishSchedules ? "Schedule sent at " : "Schedule sharing is off; the website was told at ") + DateTimeOffset.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + ".";
            return true;
        }
        catch (Exception)
        {
            // An old server without action=schedule, no network or a bad key: try again in a minute.
            LastStatus = "The schedule could not be sent; it will be tried again.";
            _retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
            return false;
        }
        finally { Gate.Release(); }
    }
}

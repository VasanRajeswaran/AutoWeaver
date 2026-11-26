using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>One observed value of a monitored target.</summary>
public sealed class ChangeObservation
{
    public bool Present { get; set; } = true;
    /// <summary>The value as read (trimmed to 100,000 characters).</summary>
    public string Value { get; set; } = "";
    /// <summary>The value after the step's normalisation rules: what is actually compared.</summary>
    public string Normalized { get; set; } = "";
    public string Hash { get; set; } = "";
    public decimal? Number { get; set; }
    public string Currency { get; set; } = "";
    public DateTimeOffset ObservedAt { get; set; }
    public string ExecutionId { get; set; } = "";
    /// <summary>studio (captured when the step was created), firstRun, or run.</summary>
    public string Source { get; set; } = "run";
}

public sealed class ChangeHistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset At { get; set; }
    public string ExecutionId { get; set; } = "";
    public string Previous { get; set; } = "";
    public string Current { get; set; } = "";
    /// <summary>baseline, changed, increased, decreased, appeared, disappeared, currency, unchanged.</summary>
    public string ChangeType { get; set; } = "";
    public string Difference { get; set; } = "";
    public string Percent { get; set; } = "";
    public decimal? CurrentNumber { get; set; }
    public bool Detected { get; set; }
    public string Note { get; set; } = "";
    public string AlertEventId { get; set; } = "";
    /// <summary>none, queued, delivered, failed.</summary>
    public string AlertStatus { get; set; } = "none";
    public string Engine { get; set; } = "";
    /// <summary>The page address and baseline at the time (so an alert can be rebuilt after a crash).</summary>
    public string Url { get; set; } = "";
    public string Baseline { get; set; } = "";
}

/// <summary>Baseline, last observation and history of one Change Detection step (workflow ID + step ID).</summary>
public sealed class ChangeRecord
{
    public int Version { get; set; } = 1;
    public string WorkflowId { get; set; } = "";
    public string StepId { get; set; } = "";
    public string WorkflowName { get; set; } = "";
    public string StepLabel { get; set; } = "";
    /// <summary>Selector and alternatives the baseline was captured for; a changed target identity is noted in history.</summary>
    public string TargetIdentity { get; set; } = "";
    public string Detect { get; set; } = "";
    public ChangeObservation? Baseline { get; set; }
    public ChangeObservation? Last { get; set; }
    /// <summary>Kept for files written before 0.11 (no longer used).</summary>
    public string LastAlertedHash { get; set; } = "";
    /// <summary>Increases with every alerted change: part of each alert's event ID, so a value seen again later is a new event.</summary>
    public long ChangeSequence { get; set; }
    /// <summary>Whether the previous run's rule matched (an unchanged value is then not alerted again).</summary>
    public bool LastDetected { get; set; }
    public long Observations { get; set; }
    public DateTimeOffset? LastObservedAt { get; set; }
    public List<ChangeHistoryEntry> History { get; set; } = new();
    /// <summary>
    /// Visual detection only: the baseline and last screenshot per engine ("Studio (WebView2)", "Background (Patchright)").
    /// Engines render differently (fonts, scaling, window size), so screenshots are only ever compared within one engine.
    /// </summary>
    public Dictionary<string, ChangeObservation> VisualBaselines { get; set; } = new();
    public Dictionary<string, ChangeObservation> VisualLast { get; set; } = new();
}

public sealed record ChangeResult(bool Compared, bool Changed, bool Detected, string ChangeType, decimal? Difference, decimal? Percent, string Note, ChangeObservation? Reference);

/// <summary>Normalisation and comparison rules (no I/O).</summary>
public static class ChangeComparer
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);
    // Dynamic content that must not count as a change.
    private static readonly Regex[] Dynamic =
    [
        new(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?\b", RegexOptions.CultureInvariant, RegexTimeout),
        new(@"\b\d{1,2}:\d{2}(:\d{2})?\s?(AM|PM|am|pm)?\b", RegexOptions.CultureInvariant, RegexTimeout),
        new(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant, RegexTimeout),
        new(@"([?&;](sid|session|sessionid|jsessionid|phpsessid|token|csrf|_csrf|nonce|ts|timestamp|cb|cachebuster|_)=)[^&""'\s>]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout),
        new(@"\b(?=[A-Za-z0-9_-]{32,}\b)(?=[A-Za-z_-]*\d)[A-Za-z0-9_-]{32,}\b", RegexOptions.CultureInvariant, RegexTimeout),
        new(@"\b1[5-9]\d{8}(\d{3})?\b", RegexOptions.CultureInvariant, RegexTimeout),   // Unix timestamps (s / ms)
    ];
    private static readonly Regex Scripts = new(@"<(script|style|noscript|template)\b[^>]*>[\s\S]*?</\1\s*>|<!--[\s\S]*?-->", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex VolatileAttributes = new(@"\s(nonce|integrity|data-reactid|data-reactroot|data-csrf[\w-]*|data-session[\w-]*|data-timestamp|data-ts)=(""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    public static ChangeObservation Observe(ChangeDetectionOptions options, bool present, string raw, DateTimeOffset at, string executionId)
    {
        var value = raw.Length > 100000 ? raw[..100000] : raw;
        // A screenshot is named by its hash: compared as an image, never through the text rules.
        var normalized = present ? (options.Detect == "visual" ? value.Trim() : Normalize(options, value)) : "";
        var observation = new ChangeObservation { Present = present, Value = present ? value.Trim() : "", Normalized = normalized, ObservedAt = at, ExecutionId = executionId };
        if (options.Detect is "number" or "price" && present)
        {
            var price = PriceParser.Parse(value);
            observation.Number = price.Amount; observation.Currency = options.Detect == "price" ? price.Currency : "";
            if (price.Amount is { } amount) observation.Normalized = amount.ToString(CultureInfo.InvariantCulture) + (observation.Currency.Length > 0 ? " " + observation.Currency : "");
        }
        if (options.Detect is "appeared" or "disappeared") observation.Normalized = present ? "present" : "absent";
        observation.Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(observation.Normalized)))[..32];
        return observation;
    }

    public static string Normalize(ChangeDetectionOptions options, string value)
    {
        var text = value;
        try
        {
            if (options.Detect is "html" or "page" || options.Target == "page")
            {
                text = Scripts.Replace(text, " ");
                if (options.IgnoreDynamic) text = VolatileAttributes.Replace(text, "");
            }
            if (options.IgnoreDynamic && options.Detect is not ("number" or "price")) foreach (var pattern in Dynamic) text = pattern.Replace(text, m => m.Groups.Count > 1 && m.Groups[1].Success && m.Value.Contains('=') ? m.Groups[1].Value : "");
            foreach (var pattern in options.IgnorePatterns) text = Regex.Replace(text, pattern, "", RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (RegexMatchTimeoutException) { throw new InvalidOperationException("A change-detection ignore pattern took too long on this page. Simplify the pattern."); }
        if (options.IgnoreWhitespace) text = Regex.Replace(text, @"\s+", " ").Trim();
        if (options.IgnoreCase) text = text.ToLowerInvariant();
        return text;
    }

    /// <summary>Compares <paramref name="current"/> with <paramref name="reference"/> and applies the step's rule.</summary>
    public static ChangeResult Compare(ChangeDetectionOptions options, ChangeObservation? reference, ChangeObservation current, Func<string, string, double>? visual = null)
    {
        if (reference == null) return new(false, false, false, "baseline", null, null, "No baseline existed: this value is now the baseline. No comparison was possible on this run.", null);
        if (options.Detect == "visual" && reference.Present && current.Present)
        {
            if (reference.Hash == current.Hash) return new(true, false, false, "unchanged", null, 0, "The screenshot is identical.", reference);
            var percent = visual?.Invoke(reference.Value, current.Value) ?? 100;
            var detected = percent > 0 && percent >= options.VisualSensitivity;
            return new(true, percent > 0, detected, detected ? "changed" : "unchanged", null, (decimal)Math.Round(percent, 2),
                $"{percent:0.##}% of the image changed (a change is reported from {options.VisualSensitivity:0.##}%).", reference);
        }
        if (options.Detect == "appeared")
        {
            var appeared = !reference.Present && current.Present;
            return new(true, reference.Present != current.Present, appeared, appeared ? "appeared" : reference.Present != current.Present ? "disappeared" : "unchanged", null, null, "", reference);
        }
        if (options.Detect == "disappeared")
        {
            var gone = reference.Present && !current.Present;
            return new(true, reference.Present != current.Present, gone, gone ? "disappeared" : reference.Present != current.Present ? "appeared" : "unchanged", null, null, "", reference);
        }
        if (!current.Present) return new(true, reference.Present, reference.Present && options.WhenMissing == "change", reference.Present ? "disappeared" : "unchanged", null, null, "The target is not on the page.", reference);
        if (!reference.Present) return new(true, true, true, "appeared", null, null, "", reference);
        var changed = current.Hash != reference.Hash;
        if (options.Detect is "number" or "price")
        {
            if (current.Number is not { } now) throw new InvalidOperationException($"The monitored value '{WorkflowVariables.Trim(current.Value)}' is not a {(options.Detect == "price" ? "price" : "number")}.");
            if (reference.Number is not { } then) return new(true, changed, changed && options.Rule == "any", changed ? "changed" : "unchanged", null, null, "The earlier value was not a number; only 'any change' can be evaluated.", reference);
            if (options.Detect == "price" && current.Currency.Length > 0 && reference.Currency.Length > 0 && current.Currency != reference.Currency)
                return new(true, true, options.Rule == "any", "currency", null, null, $"The currency changed from {reference.Currency} to {current.Currency}; amounts in different currencies are not compared.", reference);
            var delta = now - then;
            decimal? percent = then == 0 ? null : Math.Round(delta / then * 100, 4);
            var threshold = ValueConversion.TryNumber(options.Threshold, out var t) ? t : 0;
            var detected = options.Rule switch
            {
                "any" => delta != 0,
                "increased" => delta > 0,
                "decreased" => delta < 0,
                "below" => delta != 0 && now < threshold,
                "above" => delta != 0 && now > threshold,
                "percentGreater" => percent is { } p && Math.Abs(p) > threshold,
                "absoluteGreater" => Math.Abs(delta) > threshold,
                _ => false
            };
            return new(true, delta != 0, detected, delta > 0 ? "increased" : delta < 0 ? "decreased" : "unchanged", delta, percent, "", reference);
        }
        return new(true, changed, changed, changed ? "changed" : "unchanged", null, null, "", reference);
    }
}

/// <summary>
/// Persistent Change Detection state, one JSON file per workflow step under the data folder. Writes are atomic and
/// serialised by a cross-process lock, so the Studio, the background worker and overlapping scheduled runs never
/// interleave updates of the same baseline. Timestamps are UTC.
/// </summary>
public sealed class ChangeDetectionStore
{
    public const int MaximumHistory = 1000;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, MaxDepth = 16 };
    public string DirectoryPath { get; }
    public ChangeDetectionStore(string? directory = null) => DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(AppPaths.DataRoot, "ChangeDetection"));

    public string PathFor(string workflowId, string stepId)
    {
        if (!Guid.TryParse(workflowId, out var w) || !Guid.TryParse(stepId, out var s)) throw new InvalidDataException("Change detection needs a workflow ID and a step ID.");
        return Path.Combine(DirectoryPath, w.ToString("N"), s.ToString("N") + ".json");
    }

    public ChangeRecord? Load(string workflowId, string stepId)
    {
        var path = PathFor(workflowId, stepId);
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > 64L * 1024 * 1024) throw new InvalidDataException("The change history file is too large.");
        return JsonSerializer.Deserialize<ChangeRecord>(stream, Json) ?? throw new InvalidDataException("The change history file is empty.");
    }

    /// <summary>Reads, changes and writes a record under the cross-process lock for that step.</summary>
    public T Update<T>(string workflowId, string stepId, Func<ChangeRecord?, (ChangeRecord? Record, T Result)> change)
    {
        var path = PathFor(workflowId, stepId);
        using var mutex = CrossProcessLock.Create("ChangeDetection." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..24]);
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromSeconds(30)); } catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new TimeoutException("Another run is updating this change detection baseline. Try again.");
            ChangeRecord? current;
            try { current = Load(workflowId, stepId); }
            catch (JsonException)
            {
                // Keep the damaged file for inspection; never silently replace a baseline.
                var kept = path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Move(path, kept);
                throw new InvalidDataException($"The change history for this step was damaged and has been kept as {Path.GetFileName(kept)}. Reset the baseline to start again.");
            }
            var (updated, result) = change(current);
            if (updated != null)
            {
                if (updated.History.Count > MaximumHistory) updated.History.RemoveRange(0, updated.History.Count - MaximumHistory);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { file.Write(JsonSerializer.SerializeToUtf8Bytes(updated, Json)); file.Flush(flushToDisk: true); }
                    File.Move(temporary, path, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return result;
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    /// <summary>Studio: captures the creation-time baseline. Replaces an existing baseline only when <paramref name="reset"/> is set.</summary>
    public void SetBaseline(Workflow workflow, WorkflowStep step, ChangeObservation observation, bool reset, string engine)
    {
        Update<bool>(workflow.Id, step.Id, record =>
        {
            if (record?.Baseline != null && !reset) throw new InvalidOperationException("This step already has a baseline. Choose Reset baseline to replace it.");
            record ??= new ChangeRecord { WorkflowId = workflow.Id, StepId = step.Id };
            record.WorkflowName = workflow.Name; record.StepLabel = step.Label; record.Detect = step.Change?.Detect ?? "";
            record.TargetIdentity = TargetIdentity(step);
            observation.Source = "studio";
            record.Baseline = observation; record.Last = null; record.LastAlertedHash = "";
            record.History.Add(new() { At = observation.ObservedAt, ExecutionId = observation.ExecutionId, Current = Shorten(observation.Value), ChangeType = "baseline", CurrentNumber = observation.Number, Note = reset ? "Baseline reset in the Studio." : "Baseline captured in the Studio.", Engine = engine });
            return (record, true);
        });
    }

    /// <summary>Removes the baseline and last value; history is kept and notes the reset.</summary>
    public void ResetBaseline(string workflowId, string stepId)
    {
        Update<bool>(workflowId, stepId, record =>
        {
            if (record == null) return (null, false);
            record.Baseline = null; record.Last = null; record.LastAlertedHash = "";
            record.History.Add(new() { At = DateTimeOffset.UtcNow, ChangeType = "reset", Note = "Baseline reset; the next run sets a new one." });
            return (record, true);
        });
    }

    public static string TargetIdentity(WorkflowStep step) => step.Change?.Target == "page" ? "page" : string.Join("\n", new[] { step.Selector }.Concat(step.Candidates));
    public static string Shorten(string text) => text.Length <= 2000 ? text : text[..2000] + "…";
}

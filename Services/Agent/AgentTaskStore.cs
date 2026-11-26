using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.Agent;

/// <summary>
/// Durable agent tasks: one JSON file per task in the data folder, written atomically (temporary file, then replace)
/// under a per-task lock, with a schema version. A damaged file is kept aside, never overwritten silently.
/// </summary>
public static class AgentTaskStore
{
    public static string Folder => Path.Combine(AppPaths.DataRoot, "agent-tasks");
    /// <summary>Compact JSON (0.20.5): the files are read by AutoWeaver, and indentation made every write of a long task about a third larger.</summary>
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static readonly object Gate = new();

    private static string PathOf(string id) => Regex.IsMatch(id, "^[a-f0-9]{32}$") ? Path.Combine(Folder, id + ".json") : throw new InvalidDataException("Invalid task id.");

    public static void Save(AgentTask task) => Write(task.Id, Serialize(task));

    private static void Trim<T>(List<T> list, int max, int keepFirst = 0) { if (list.Count > max) list.RemoveRange(keepFirst, list.Count - max); }

    /// <summary>
    /// The task as JSON, bounded first (the caller holds the task's own lock, so the copy is consistent): the action log
    /// keeps the latest 2,000 entries, facts 200, instructions 1,000 (the goal is always kept), approvals 500, files 500,
    /// refused downloads, evidence, grants and policy history 200 each.
    /// </summary>
    public static string Serialize(AgentTask task)
    {
        task.Updated = DateTimeOffset.UtcNow;
        Trim(task.Actions, 2000); Trim(task.Facts, 200); Trim(task.Instructions, 1000, keepFirst: 1); Trim(task.Approvals, 500);
        Trim(task.Files, 500); Trim(task.RefusedDownloads, 200); Trim(task.Evidence, 200); Trim(task.Grants, 200); Trim(task.PolicyHistory, 200); Trim(task.Decisions, 500);
        return JsonSerializer.Serialize(task, Json);
    }

    /// <summary>
    /// Writes a serialised task atomically and durably: a temporary file flushed to the disk, then a replace (a crash leaves
    /// either the previous file or the new one, never a partial one). Throws on an I/O failure.
    /// </summary>
    public static void Write(string id, string json)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            var path = PathOf(id);
            var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
                Interlocked.Increment(ref _writes);
            }
            catch (Exception) { try { File.Delete(temp); } catch (Exception) { } throw; }
        }
    }

    private static long _writes;
    /// <summary>Task files written by this process (measurements and checks).</summary>
    internal static long Writes => Interlocked.Read(ref _writes);

    public static AgentTask? Load(string id)
    {
        lock (Gate)
        {
            var path = PathOf(id);
            if (!File.Exists(path)) return null;
            try
            {
                var task = JsonSerializer.Deserialize<AgentTask>(File.ReadAllText(path));
                if (task == null || task.Schema > AgentTask.CurrentSchema) throw new InvalidDataException("The task was saved by a newer AutoWeaver.");
                return task;
            }
            catch (JsonException)
            {
                // Moved aside once (never copied on every listing); the damaged content is kept for inspection.
                try { File.Move(path, path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture), overwrite: false); }
                catch (IOException) { }
                throw new InvalidDataException("The task file is damaged; it was kept beside the task list.");
            }
        }
    }

    /// <summary>Recent tasks, newest first (damaged files are skipped).</summary>
    public static List<AgentTask> List(int max = 50)
    {
        if (!Directory.Exists(Folder)) return new();
        var tasks = new List<AgentTask>();
        foreach (var file in new DirectoryInfo(Folder).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Take(max))
            try { if (Load(Path.GetFileNameWithoutExtension(file.Name)) is { } t) tasks.Add(t); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }   // one unreadable file never hides the others
        return tasks;
    }

    /// <summary>
    /// After an app restart: tasks left running are marked interrupted (paused), never resumed by themselves. Paused and
    /// Outcome-uncertain tasks keep their status (calling this again changes nothing).
    /// </summary>
    public static List<AgentTask> RecoverInterrupted()
    {
        var recovered = new List<AgentTask>();
        foreach (var task in List(200)) if (RecoverOne(task)) recovered.Add(task);
        return recovered;
    }

    /// <summary>
    /// The same recovery for ONE task (the 0.19.2 worker components recover only the task of their own job: a store-wide
    /// sweep could mark a task the open app is running as interrupted). True when the task was left running and is now
    /// recovered and saved; Paused, Outcome-uncertain and final tasks are left as they are.
    /// </summary>
    public static bool RecoverOne(AgentTask task)
    {
        if (AgentStatuses.IsFinal(task.Status) || task.Status is AgentTaskStatus.Paused or AgentTaskStatus.OutcomeUncertain) return false;
        {
            // A consequential action recorded (and saved) as started but without a result: it may or may not have happened.
            var inFlight = task.Actions.LastOrDefault() is { Class: "consequential" } last && last.Result.Length == 0 ? task.Actions[^1] : null;
            task.Status = inFlight != null ? AgentTaskStatus.OutcomeUncertain : AgentTaskStatus.Paused;
            task.StatusReason = inFlight != null
                ? "AutoWeaver closed while a consequential action was in progress: whether it happened is unknown. Check the website before resuming."
                : "AutoWeaver closed during this task. Resume it to continue from where it stopped.";
            if (inFlight != null)
            {
                inFlight.Uncertain = true;
                inFlight.Result = "unknown: AutoWeaver closed while this action was in progress";
                // The same identity the runtime checks before any consequential action, so the action is never repeated.
                var key = inFlight.Key.Length > 0 ? inFlight.Key : AgentTask.ActionKey(inFlight.Summary, inFlight.Url);
                // A purchase or checkout step whose outcome is unknown counts against the spending cap (it may have been
                // placed); its checkout is closed, so the next step there is counted afresh (matrix §3.5).
                var spend = inFlight.Spend ?? inFlight.Amount ?? 0;
                if (spend > 0 || inFlight.Merchant.Length > 0)
                    AgentCheckouts.Commit(task, inFlight.Merchant, inFlight.Currency, Math.Max(0, spend), key, close: true, "AutoWeaver closed while an action of this checkout was in progress");
                if (!task.UncertainActions.Contains(key)) task.UncertainActions.Add(key);
            }
            // An approval that was waiting when AutoWeaver closed is void: the action is decided again after resuming.
            foreach (var approval in task.Approvals.Where(a => a.Decision == "pending")) { approval.Decision = "interrupted"; approval.Decided = DateTimeOffset.UtcNow; }
            AgentActionCount.Reconcile(task);   // the action in progress counts against the limit (it may have happened)
            Save(task);
        }
        return true;
    }
}

/// <summary>
/// The person's resolution of an uncertain action. Only the app calls this (the runtime's <c>ResolveUncertain</c> or, for
/// a task that is not running, <see cref="Resolve(AgentTask, string, AgentUncertainResolution)"/>): typed chat text never
/// resolves anything, so neither the page nor the model can fake an answer.
/// </summary>
public static class AgentUncertainty
{
    public const string RetryReason = "you said the earlier attempt did not happen; this one more attempt is always asked";

    /// <summary>
    /// Applies the decision to the task (the caller holds the task's lock or owns the task). Null when the key is not
    /// uncertain, or when the person already said "did not happen" for it once in this task (no second retry).
    /// Happened: the action counts as done (never repeated; spending stays counted). DidNotHappen: one more attempt is
    /// allowed, always asked; spending counted for the uncertain attempt is released and recorded in the policy history.
    /// </summary>
    internal static AgentInstruction? Apply(AgentTask task, string key, AgentUncertainResolution how)
    {
        if (string.IsNullOrEmpty(key) || !task.UncertainActions.Contains(key)) return null;
        if (how == AgentUncertainResolution.DidNotHappen && (task.RetryUsed.Contains(key) || task.UncertainDecisions.Any(d => d.Key == key && d.Resolution == AgentUncertainResolution.DidNotHappen))) return null;
        var now = DateTimeOffset.UtcNow;
        task.UncertainActions.Remove(key);
        decimal released = 0;
        var attempt = task.Actions.LastOrDefault(a => a.Key == key && a.Uncertain);
        if (how == AgentUncertainResolution.Happened)
        {
            if (!task.ConsequentialDone.Contains(key)) task.ConsequentialDone.Add(key);
        }
        else
        {
            if (!task.RetryAllowed.Contains(key)) task.RetryAllowed.Add(key);
            // A checkout step or order: its checkout's whole reservation is released (matrix §3.5); an older record: its own amount.
            var amount = AgentCheckouts.Contains(task, key) ? AgentCheckouts.Release(task, key) : attempt?.Spend ?? attempt?.Amount ?? 0;
            if (amount > 0)
            {
                var spent = Math.Max(task.Spent, task.Policy.Purchases?.Spent ?? 0);
                released = Math.Min(amount, spent);
                task.Spent = spent - released;
                if (task.Policy.Purchases is { } buy) buy.Spent = task.Spent;
                task.PolicyHistory.Add($"{now:O} spending released: {released.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} (you said “{key}” did not happen)");
            }
        }
        if (attempt != null) attempt.Result += how == AgentUncertainResolution.Happened ? " · you confirmed it happened" : " · you said it did not happen";
        task.UncertainDecisions.Add(new AgentUncertainDecision { Key = key, Resolution = how, At = now, Released = released });
        var entry = new AgentInstruction
        {
            Seq = task.Instructions.Count == 0 ? 1 : task.Instructions[^1].Seq + 1, At = now, Kind = "resolution", Source = "person",
            Text = how == AgentUncertainResolution.Happened
                ? $"The person checked “{key}”: it happened. It is done; never repeat it."
                : $"The person checked “{key}”: it did not happen. It may be tried once more; that attempt will be asked."
        };
        task.Instructions.Add(entry);
        return entry;
    }

    /// <summary>
    /// For a task that is not running (for example recovered after a restart, before Resume): applies the decision and
    /// saves the task. When nothing uncertain remains, an Outcome-uncertain task becomes Paused (resumable). Do not use
    /// while a runtime runs the task: use the runtime's <c>ResolveUncertain</c> then.
    /// </summary>
    public static bool Resolve(AgentTask task, string key, AgentUncertainResolution how)
    {
        lock (task)
        {
            if (Apply(task, key, how) == null) return false;
            task.Interventions++;
            if (task.Status == AgentTaskStatus.OutcomeUncertain && task.UncertainActions.Count == 0)
            {
                task.Status = AgentTaskStatus.Paused;
                task.StatusReason = "You resolved the uncertain action" + (how == AgentUncertainResolution.DidNotHappen ? " (it did not happen: one more attempt will be asked)" : " (it happened)") + ". Resume the task to continue.";
            }
            AgentTaskStore.Save(task);
            return true;
        }
    }
}

/// <summary>Model prices (USD per million tokens, Standard tier) for the cost meter. Unknown models count at the highest listed rate.</summary>
public static class AgentPrices
{
    // From https://developers.openai.com/api/docs/pricing, read 2026-11-18 (docs/autonomy/model-prices.json).
    private static readonly Dictionary<string, (decimal In, decimal Out)> Prices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-6.2-astra"] = (8.00m, 40.00m), ["gpt-6.2-sol"] = (2.00m, 10.00m), ["gpt-6-astra"] = (10.00m, 50.00m), ["gpt-6.1-sol"] = (2.00m, 10.00m),
        ["gpt-6.1-terra"] = (1.00m, 5.00m), ["gpt-6-luna"] = (0.10m, 0.50m), ["gpt-6-sol"] = (2.00m, 10.00m),
        ["gpt-5.5"] = (5.00m, 30.00m), ["gpt-5.5-pro"] = (30.00m, 180.00m), ["gpt-5.4"] = (2.50m, 15.00m), ["gpt-5.4-mini"] = (0.75m, 4.50m), ["gpt-5.4-nano"] = (0.20m, 1.25m),
        ["gpt-5.6-luna"] = (0.20m, 1.20m), ["gpt-5.6-sol"] = (4.00m, 20.00m), ["gpt-5.6-terra"] = (2.00m, 12.00m), ["gpt-5.2"] = (1.75m, 14.00m), ["gpt-5.1"] = (1.25m, 10.00m),
        ["gpt-5"] = (1.25m, 10.00m), ["gpt-5-mini"] = (0.25m, 2.00m), ["gpt-5-nano"] = (0.05m, 0.40m), ["gpt-4.1"] = (2.00m, 8.00m), ["gpt-4.1-mini"] = (0.40m, 1.60m), ["o3"] = (2.00m, 8.00m),
    };

    /// <summary>Cost of one call, counting every input token as uncached (the stop comes early, never late).</summary>
    public static decimal Cost(string model, long input, long output)
    {
        var key = Prices.Keys.Where(k => model.StartsWith(k, StringComparison.OrdinalIgnoreCase)).OrderByDescending(k => k.Length).FirstOrDefault();
        var (inPrice, outPrice) = key != null ? Prices[key] : (30.00m, 180.00m);
        return (input * inPrice + output * outPrice) / 1_000_000m;
    }

    public static bool Known(string model) => Prices.Keys.Any(k => model.StartsWith(k, StringComparison.OrdinalIgnoreCase));
}

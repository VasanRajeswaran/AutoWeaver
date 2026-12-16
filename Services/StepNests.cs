using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>One execution position: a plain step, or the enabled members of a randomized nest.</summary>
public sealed record NestSlot(StepNest? Nest, IReadOnlyList<WorkflowStep> Steps);

/// <summary>
/// Resolves randomized nests into the concrete steps of one run. A nest executes exactly one enabled
/// member, at the position of its first member; the other members are skipped for that run.
/// </summary>
public static class StepNests
{
    public const string RandomMode = "random", RotateMode = "rotate";
    public static readonly IReadOnlySet<string> Modes = new HashSet<string>(StringComparer.Ordinal) { RandomMode, RotateMode };

    /// <summary>Returns the index (0..count-1) of the member that runs this time.</summary>
    public delegate int Chooser(Workflow workflow, StepNest nest, int count);

    /// <summary>Random picks use <see cref="Random.Shared"/>; rotations persist their position per workflow and nest.</summary>
    public static Chooser DefaultChooser { get; } = (workflow, nest, count) =>
        count <= 1 ? 0 : nest.Mode == RotateMode ? NestRotationStore.Default.Next(workflow.Id, nest.Id, count) : Random.Shared.Next(count);

    public static string ModeName(string mode) => mode == RotateMode ? "in turn" : "random";

    /// <summary>Groups enabled steps into execution slots, preserving order by each nest's first member.</summary>
    public static List<NestSlot> Slots(Workflow workflow, IEnumerable<WorkflowStep> steps)
    {
        static string Key(string id) => Guid.TryParse(id, out var guid) ? guid.ToString("N") : id;
        var nests = workflow.Nests.Where(n => n != null).GroupBy(n => Key(n.Id), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var slots = new List<NestSlot>();
        var open = new Dictionary<string, List<WorkflowStep>>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps.Where(s => s.Enabled))
        {
            if (string.IsNullOrEmpty(step.NestId) || !nests.TryGetValue(Key(step.NestId), out var nest)) { slots.Add(new(null, [step])); continue; }
            if (open.TryGetValue(nest.Id, out var members))
            {
                if (slots.LastOrDefault()?.Nest?.Id != nest.Id || members[^1].GroupId != step.GroupId)
                    throw new InvalidDataException("This nest spans separated step blocks. Open and save the workflow in the editor to preserve each block at its recorded position.");
                members.Add(step); continue;
            }
            members = [step];
            open[nest.Id] = members;
            slots.Add(new(nest, members));
        }
        return slots;
    }

    /// <summary>Chooses one member per nest and returns the steps to execute for a single run.</summary>
    public static WorkflowStep[] Plan(Workflow workflow, IEnumerable<WorkflowStep> steps, Chooser? choose = null,
        Action<StepNest, WorkflowStep, IReadOnlyList<WorkflowStep>>? chosen = null,
        Dictionary<string, string>? retained = null)
    {
        choose ??= DefaultChooser;
        var plan = new List<WorkflowStep>();
        foreach (var slot in Slots(workflow, steps))
        {
            if (slot.Nest == null) { plan.AddRange(slot.Steps); continue; }
            // A placeholder preserves the execution slot; no random pick or rotation is consumed before its page exists.
            WorkflowStep pick;
            if (retained != null && retained.TryGetValue(slot.Nest.Id, out var previous))
            {
                pick = slot.Steps.FirstOrDefault(s => s.Id == previous)
                    ?? throw new InvalidOperationException("The selected nest member changed while the recipe was suspended. Review the workflow before continuing.");
            }
            else
            {
                var index = slot.Nest.ChooseAvailable ? 0 : choose(workflow, slot.Nest, slot.Steps.Count);
                if (index < 0 || index >= slot.Steps.Count) throw new InvalidOperationException("Nest choice was out of range.");
                pick = slot.Steps[index];
                if (retained != null) retained[slot.Nest.Id] = pick.Id;
            }
            chosen?.Invoke(slot.Nest, pick, slot.Steps);
            plan.Add(pick);
        }
        return plan.ToArray();
    }

    /// <summary>True when any enabled step belongs to a nest that has more than one enabled member.</summary>
    public static bool HasChoices(Workflow workflow, IEnumerable<WorkflowStep> steps) =>
        Slots(workflow, steps).Any(slot => slot.Nest != null && slot.Steps.Count > 1);
}

/// <summary>Remembers the next member of "in turn" nests across runs, app restarts and the background worker.</summary>
public sealed class NestRotationStore
{
    private static readonly Lazy<NestRotationStore> Shared = new(() => new NestRotationStore());
    public static NestRotationStore Default => Shared.Value;
    private readonly string _path;

    public NestRotationStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "nest-rotation.json"));
    }

    /// <summary>Returns the member index for this run and advances the stored position.</summary>
    public int Next(string workflowId, string nestId, int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        var key = workflowId + ":" + nestId;
        // String hash codes differ per process, so the cross-process lock name uses a stable digest of the path.
        var pathKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_path.ToUpperInvariant())))[..16];
        using var mutex = CrossProcessLock.Create("NestRotation." + pathKey);
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromSeconds(5)); } catch (AbandonedMutexException) { owned = true; }
            var state = Load();
            state.TryGetValue(key, out var position);
            if (position < 0) position = 0;
            state[key] = position + 1;
            Save(state);
            return (int)(position % count);
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    private Dictionary<string, long> Load()
    {
        try
        {
            if (!File.Exists(_path) || new FileInfo(_path).Length > 1024 * 1024) return new(StringComparer.Ordinal);
            return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(_path)) is { } loaded
                ? new(loaded, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(StringComparer.Ordinal); }
    }

    private void Save(Dictionary<string, long> state)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, "." + Path.GetFileName(_path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(state));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Rotation is best effort; the run still proceeds. */ }
    }
}

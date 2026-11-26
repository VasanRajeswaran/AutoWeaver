using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>What one successful recovery did, kept as a hint for the next time the same step fails.</summary>
public sealed class AiRecoveryLesson
{
    public string WorkflowId { get; set; } = "";
    public string Workflow { get; set; } = "";
    public string StepId { get; set; } = "";
    public string StepLabel { get; set; } = "";
    public string StepKind { get; set; } = "";
    public string Website { get; set; } = "";
    public string FailureType { get; set; } = "";
    /// <summary>The actions in order, without typed values (for example "click 'Next'", "fill 'Library card number'").</summary>
    public List<string> Actions { get; set; } = new();
    /// <summary>For a suggested repair: the control the AI used instead of the recorded one, when it has a stable selector.</summary>
    public string ReplacementLabel { get; set; } = "";
    public string ReplacementSelector { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public int Times { get; set; } = 1;
    /// <summary>pending, applied, dismissed (only for suggestions).</summary>
    public string Suggestion { get; set; } = "";
}

/// <summary>
/// Recovery memory and suggested repairs. After a recovery succeeds, what worked is remembered per workflow step (no
/// typed values, no page content). The next recovery of the same step receives it as a hint (the page may have
/// changed again, so every action is still validated). When the AI repeatedly used a different control in place of a
/// recorded click, a repair is suggested; the owner applies it to the workflow (a backup is kept) or dismisses it.
/// </summary>
public static class AiRecoveryMemory
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(AppPaths.DataRoot, "ai-recovery-memory.json");

    public static List<AiRecoveryLesson> All()
    {
        lock (Gate)
        {
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<AiRecoveryLesson>>(File.ReadAllText(FilePath)) ?? new() : new(); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
        }
    }

    private static void Write(List<AiRecoveryLesson> lessons)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(lessons.OrderByDescending(l => l.At).Take(300).ToList(), new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, FilePath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void Remember(Workflow workflow, WorkflowStep failed, string website, string failureType, IReadOnlyList<string> actions, RecoveryElement? replacement)
    {
        if (actions.Count == 0) return;
        lock (Gate)
        {
            var lessons = All();
            var same = lessons.FirstOrDefault(l => l.WorkflowId == workflow.Id && l.StepId == failed.Id && l.Actions.SequenceEqual(actions));
            if (same != null) { same.Times++; same.At = DateTimeOffset.UtcNow; }
            else lessons.Add(new AiRecoveryLesson
            {
                WorkflowId = workflow.Id, Workflow = workflow.Name, StepId = failed.Id, StepLabel = failed.Label, StepKind = failed.Kind, Website = website, FailureType = failureType,
                Actions = actions.ToList(), ReplacementLabel = replacement?.Label ?? "", ReplacementSelector = replacement?.Stable ?? "",
                Suggestion = failed.Kind == "click" && replacement is { Stable.Length: > 0 } ? "pending" : "",
            });
            Write(lessons);
        }
    }

    /// <summary>The most recent successful recovery of this step (a hint for the model), or null.</summary>
    public static AiRecoveryLesson? Hint(string workflowId, string stepId) =>
        All().Where(l => l.WorkflowId == workflowId && l.StepId == stepId).OrderByDescending(l => l.At).FirstOrDefault();

    /// <summary>Strips typed values from an action summary ("fill 'Name' = '…'" → "fill 'Name'").</summary>
    public static string WithoutValue(string action) { var i = action.IndexOf(" = ", StringComparison.Ordinal); return i > 0 ? action[..i] : action; }

    public static List<AiRecoveryLesson> Suggestions() => All().Where(l => l.Suggestion == "pending").ToList();

    /// <summary>Applies a suggested repair: the recorded click now targets the control the AI used. A backup copy of the workflow is saved first.</summary>
    public static string Apply(AiRecoveryLesson lesson, WorkflowStore? store = null)
    {
        store ??= new WorkflowStore();
        var workflow = store.LoadAll().FirstOrDefault(w => w.Id == lesson.WorkflowId) ?? throw new InvalidDataException($"The workflow '{lesson.Workflow}' was not found.");
        var step = workflow.Steps.FirstOrDefault(s => s.Id == lesson.StepId) ?? throw new InvalidDataException($"The step '{lesson.StepLabel}' is no longer in '{lesson.Workflow}'.");
        if (lesson.ReplacementSelector.Length == 0) throw new InvalidDataException("This suggestion has no stable way to find the new control.");
        var backup = Path.Combine(AppPaths.DataRoot, "Workflow backups", $"{DataArchive.SafeFileName(workflow.Name).Trim()}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.WriteAllText(backup, JsonSerializer.Serialize(workflow, new JsonSerializerOptions { WriteIndented = true }));
        var before = step.Selector;
        step.Selector = lesson.ReplacementSelector;
        if (lesson.ReplacementLabel.Length > 0) step.Label = lesson.ReplacementLabel;
        store.Save(workflow);
        Mark(lesson, "applied");
        return $"'{lesson.Workflow}': the step now clicks '{lesson.ReplacementLabel}' ({lesson.ReplacementSelector}; was {before}). Backup: {backup}";
    }

    public static void Mark(AiRecoveryLesson lesson, string state)
    {
        lock (Gate)
        {
            var lessons = All();
            foreach (var l in lessons.Where(l => l.WorkflowId == lesson.WorkflowId && l.StepId == lesson.StepId && l.Suggestion == "pending")) l.Suggestion = state;
            Write(lessons);
        }
    }
}

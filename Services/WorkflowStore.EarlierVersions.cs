using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Going back to an earlier AutoWeaver (0.20.4). Format 4 (0.20.2) is refused by 0.20.1 and earlier, so:
/// <list type="bullet">
/// <item><b>Export For Earlier Version</b> writes a workflow as format 2, or 3 when it uses logic features, without the
/// format 4 information fields (<see cref="ForEarlierVersion"/>). The result is checked against the rules an earlier
/// AutoWeaver applies when it opens a file (<see cref="ReadAsEarlierVersion"/>) before anything is written.</item>
/// <item><b>Copies before the first rewrite.</b> Before this AutoWeaver rewrites a file that an earlier one wrote (format 1
/// to 3), the original is copied to <see cref="EarlierFormatBackupDirectory"/>. The first time, every earlier-format file of
/// the library is copied at once, with a note on how to use the copies; later, any earlier-format file is copied the first
/// time it is rewritten (for example one restored or copied in later). Copies are never overwritten.</item>
/// </list>
/// </summary>
public sealed partial class WorkflowStore
{
    private static readonly object WriteGate = new();
    private const int ReplaceAttempts = 6;

    /// <summary>The step kinds AutoWeaver 0.10 to 0.20.3 know (formats 2 and 3). Earlier versions refuse a file with any other kind.</summary>
    public static readonly IReadOnlySet<string> EarlierVersionKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "navigate", "click", "doubleClick", "rightClick", "fill", "type", "select", "check", "uncheck",
        "scroll", "key", "move", "wait", "manual", "waitFor", "waitHidden", "waitText", "waitUrl",
        "assertText", "extract", "screenshot", "back", "reload",
        "newTab", "switchTab", "closeTab", "expectPopup", "waitPopup", "upload", "download", "waitDownload", "dialog", "agent",
        "condition", "setVariable", "changeDetect", "dataFetch", "downloadFile", "apiRequest", "aiAgent"
    };

    /// <summary>Format 4 fields at the top level of a file; earlier formats have none of them.</summary>
    internal static readonly string[] Format4Fields = ["CreatedAt", "SavedWith", "Editor", "LastRun"];

    /// <summary>A workflow ready to be written for an earlier AutoWeaver: its format, its JSON and what was left out.</summary>
    public sealed record EarlierVersionExport(int Version, byte[] Json, IReadOnlyList<string> Dropped);

    /// <summary>
    /// The workflow as an earlier AutoWeaver can open it: format 2, or 3 when it uses logic features (conditions, called
    /// groups, logic and integration steps, continue-on-error), without the format 4 fields. Steps, settings, groups and
    /// nests are kept as they are. Refused, with the steps named, when a step uses an action earlier versions don't have.
    /// </summary>
    public static EarlierVersionExport ForEarlierVersion(Workflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        Validate(workflow);
        var unknown = workflow.Steps.Select((step, index) => (Step: step, Number: index + 1)).Where(x => !EarlierVersionKinds.Contains(x.Step.Kind)).ToList();
        if (unknown.Count > 0)
            throw new InvalidDataException("Earlier versions of AutoWeaver can't open this workflow: "
                + string.Join("; ", unknown.Take(5).Select(x => $"step {x.Number} ('{(x.Step.Sensitive ? "Sensitive field" : x.Step.Label)}') is a '{x.Step.Kind}' action, which they don't have"))
                + (unknown.Count > 5 ? $" (and {unknown.Count - 5} more)" : "") + ". Remove or replace those steps first, or keep using this version.");
        var dropped = new List<string>();
        var collapsed = workflow.Groups.Count(g => g.Collapsed);
        if (collapsed > 0) dropped.Add(collapsed == 1 ? "which group is collapsed (1 group)" : $"which groups are collapsed ({collapsed} groups)");
        if (workflow.Editor != null) dropped.Add("the selected steps and the scroll position of the step list");
        if (workflow.LastRun != null) dropped.Add("the last-run summary and the run totals");
        if (workflow.CreatedAt != null || workflow.SavedWith != null) dropped.Add("when the workflow was created and which version saved it");
        static bool ItemPart(string? selector) => !string.IsNullOrEmpty(selector)
            && selector.Split(" >>> ").Any(part => part.TrimStart().StartsWith("item=", StringComparison.Ordinal));
        var itemOnly = workflow.Steps.Select((step, index) => (Step: step, Number: index + 1))
            .Where(x => ItemPart(x.Step.Selector) && !x.Step.Candidates.Any(c => !ItemPart(c))).ToList();
        if (itemOnly.Count > 0)
            throw new InvalidDataException("Earlier versions of AutoWeaver can't find the element of "
                + string.Join("; ", itemOnly.Take(5).Select(x => $"step {x.Number} ('{(x.Step.Sensitive ? "Sensitive field" : x.Step.Label)}')"))
                + (itemOnly.Count > 5 ? $" (and {itemOnly.Count - 5} more)" : "")
                + ": it is identified by which list item it is (new in 0.20.4), and it has no other saved way to find its element. Pick its element again or keep using this version.");
        var version = WorkflowLogic.RequiresVersion3(workflow) ? WorkflowLogic.SchemaVersion : 2;
        var node = JsonSerializer.SerializeToNode(workflow, JsonOptions)!.AsObject();
        node["Version"] = version;
        var replaced = 0;
        if (node["Steps"] is JsonArray stepNodes)
            for (var i = 0; i < stepNodes.Count && i < workflow.Steps.Count; i++)
            {
                if (stepNodes[i] is not JsonObject stepNode) continue;
                var step = workflow.Steps[i];
                if (!ItemPart(step.Selector) && !step.Candidates.Any(ItemPart)) continue;
                var others = step.Candidates.Where(c => !ItemPart(c)).ToList();
                if (ItemPart(step.Selector)) { stepNode["Selector"] = others[0]; others.RemoveAt(0); replaced++; }
                stepNode["Candidates"] = new JsonArray(others.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
            }
        if (replaced > 0) dropped.Add($"which list item {(replaced == 1 ? "1 step acts on" : $"{replaced} steps act on")} (earlier versions find {(replaced == 1 ? "it" : "them")} by the next saved selector, which may depend on the item's position)");
        foreach (var field in Format4Fields) node.Remove(field);
        if (node["Groups"] is JsonArray groups) foreach (var group in groups.OfType<JsonObject>()) group.Remove("Collapsed");
        var json = Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions));
        ReadAsEarlierVersion(json);   // fail closed: never write a file an earlier version would refuse
        return new(version, json, dropped);
    }

    /// <summary>Writes an export for an earlier AutoWeaver (atomically, like every workflow file). The library is not changed.</summary>
    public static void WriteEarlierVersion(EarlierVersionExport export, string path)
    {
        ReadAsEarlierVersion(export.Json);
        WriteAtomic(Path.GetFullPath(path), export.Json);
    }

    /// <summary>
    /// Opens a file by the rules of AutoWeaver 0.20.1 and earlier: format 1, 2 or 3 only, the step kinds those versions
    /// know, and the same validation of every field (validation changed in 0.20.2 only by adding the format 4 fields).
    /// Also checks that no format 4 field is present. Throws InvalidDataException with the reason.
    /// </summary>
    public static Workflow ReadAsEarlierVersion(byte[] json)
    {
        if (json.LongLength > MaximumFileBytes) throw new InvalidDataException("Workflow files must be smaller than 32 MB.");
        using (var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 }))
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The workflow file is not a JSON object.");
            var version = root.EnumerateObject().FirstOrDefault(p => p.Name.Equals("Version", StringComparison.OrdinalIgnoreCase));
            if (version.Value.ValueKind != JsonValueKind.Number || !version.Value.TryGetInt32(out var number) || number is not (1 or 2 or 3))
                throw new InvalidDataException("Only workflow versions 1, 2 and 3 are supported. This file may come from a newer AutoWeaver.");
            foreach (var property in root.EnumerateObject())
                if (Format4Fields.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The file still contains the format 4 field '{property.Name}'.");
            if (root.TryGetProperty("Groups", out var groups) && groups.ValueKind == JsonValueKind.Array && groups.EnumerateArray().Any(g => g.ValueKind == JsonValueKind.Object && g.TryGetProperty("Collapsed", out _)))
                throw new InvalidDataException("The file still contains the format 4 field 'Collapsed'.");
        }
        var workflow = JsonSerializer.Deserialize<Workflow>(json, JsonOptions) ?? throw new InvalidDataException("The workflow file is empty.");
        if (workflow.Steps?.FirstOrDefault(s => s?.Kind is null || !EarlierVersionKinds.Contains(s.Kind)) is { } step)
            throw new InvalidDataException($"Step {workflow.Steps.IndexOf(step) + 1}: unrecognized action kind.");
        Validate(workflow);
        return workflow;
    }

    // ---- Copies of earlier-format files before the first rewrite ----

    /// <summary>Where the originals of earlier-format files are kept (inside the library, which lists only its top folder).</summary>
    public string EarlierFormatBackupDirectory => Path.Combine(DirectoryPath, "Backups", "Before format 4");

    /// <summary>A copy was kept (the message names the folder; for the Studio's log).</summary>
    public static event Action<string>? EarlierFormatBackedUp;

    /// <summary>The format number a file says it has (1 to 3: written by an earlier AutoWeaver), or null when unreadable.</summary>
    public static int? PeekVersion(string path)
    {
        try
        {
            byte[] bytes;
            lock (WriteGate)
            using (var stream = OpenShared(path))
            {
                // "Version" is the first field of every file AutoWeaver writes; a hand-made file may have it later.
                bytes = new byte[(int)Math.Min(stream.Length, 64 * 1024)];
                stream.ReadExactly(bytes);
                if (FindVersion(bytes, stream.Length <= bytes.Length) is { } early) return early;
                if (stream.Length <= bytes.Length || stream.Length > MaximumFileBytes) return null;
                stream.Position = 0;
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            return FindVersion(bytes, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static int? FindVersion(byte[] bytes, bool final)
    {
        var reader = new Utf8JsonReader(WithoutBom(bytes), final, default);
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("Version"))
                    return reader.Read() && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var version) ? version : null;
            }
        }
        catch (JsonException) { /* cut short or not JSON */ }
        return null;
    }

    private static FileStream OpenShared(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Before <paramref name="path"/> is rewritten: when it was written by an earlier AutoWeaver (format 1 to 3), its
    /// original is kept. The first time, every earlier-format file of the library is kept at once. Copies are never
    /// replaced; a different original of the same workflow (written again by an earlier version later) gets a dated name.
    /// Fails closed: when the copy cannot be made, the file is not rewritten.
    /// </summary>
    private void KeepEarlierFormatCopy(string path)
    {
        if (!File.Exists(path) || PeekVersion(path) is not (>= 1 and < FileVersion)) return;
        var folder = EarlierFormatBackupDirectory;
        try
        {
            var first = !Directory.Exists(folder);
            Directory.CreateDirectory(folder);
            var kept = 0;
            var files = first ? Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly).ToList() : [path];
            foreach (var file in files)
            {
                if (!string.Equals(file, path, StringComparison.OrdinalIgnoreCase) && PeekVersion(file) is not (>= 1 and < FileVersion)) continue;
                var original = File.ReadAllBytes(file);
                var target = Path.Combine(folder, Path.GetFileName(file));
                if (File.Exists(target))
                {
                    if (File.ReadAllBytes(target).AsSpan().SequenceEqual(original)) continue;
                    target = Path.Combine(folder, Path.GetFileNameWithoutExtension(file) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
                    if (File.Exists(target)) continue;
                }
                File.WriteAllBytes(target, original);
                kept++;
            }
            if (first)
                File.WriteAllText(Path.Combine(folder, "README.txt"),
                    "These are workflow files as an earlier AutoWeaver (0.20.1 or older) saved them, copied by AutoWeaver " + AppVersion + " before it first saved them in its newer format (format 4).\r\n"
                    + "Earlier versions can't open format 4 files. To go back to an earlier AutoWeaver, copy the files you need from here into its Workflows folder.\r\n"
                    + "Changes made since then are only in the newer files. To take a single workflow back with them, use File › Export for Earlier Version.\r\n");
            if (kept > 0)
                EarlierFormatBackedUp?.Invoke($"Kept the original{(kept == 1 ? "" : "s")} of {kept} workflow file{(kept == 1 ? "" : "s")} saved by an earlier AutoWeaver in {folder}, before saving in the newer format.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"The workflow was not saved: a copy of its earlier-format file could not be kept in {folder} first ({ex.Message}).", ex);
        }
    }
}

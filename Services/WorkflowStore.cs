using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Versioned, local-only workflow files. Browser credentials never belong in this store.</summary>
public sealed partial class WorkflowStore
{
    private const long MaximumFileBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 32
    };
    public static readonly IReadOnlySet<string> SupportedKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "navigate", "click", "doubleClick", "rightClick", "fill", "type", "select", "check", "uncheck",
        "scroll", "key", "move", "wait", "manual", "waitFor", "waitHidden", "waitText", "waitUrl",
        "assertText", "extract", "screenshot", "back", "reload",
        "newTab", "switchTab", "closeTab", "expectPopup", "waitPopup", "upload", "download", "waitDownload", "dialog", "agent",
        "drag",   // 0.20.4: Selector = dragged element, Value = drop target selector, X/Y = drop point as a fraction of its box
        // Schema version 3 (AutoWeaver 0.10): logic, monitoring, data and integration steps. See WorkflowLogic.
        "condition", "setVariable", "changeDetect", "dataFetch", "downloadFile", "apiRequest", "aiAgent"
    };
    private static readonly Regex VariableReference = new(@"\{\{[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*\}\}", RegexOptions.CultureInvariant);
    private static readonly Regex Identifier = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex ReservedProfile = new(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly IReadOnlySet<string> OutcomeKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "text", "value", "checked", "unchecked", "visible", "hidden", "url", "response"
    };

    /// <summary>The workflow file format written by this AutoWeaver. Files of formats 1-4 still load and are
    /// written as 5 at their next save. See docs/WORKFLOW-FILE-FORMAT.md.</summary>
    public const int FileVersion = 5;
    public string DirectoryPath { get; }
    public List<string> Warnings { get; } = new();

    public WorkflowStore(string? directory = null)
    {
        DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "Workflows"));
    }

    private WorkflowReferences References => new(DirectoryPath);
    private string DefaultSaveDirectory => TestIsolation.Active
        ? Path.Combine(DirectoryPath, "Saved files")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoWeaver Workflows");

    private string NewSourcePath(Workflow workflow)
    {
        var name = string.Concat(workflow.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (name.Length == 0) name = "Untitled workflow";
        return Path.Combine(DefaultSaveDirectory, name + "-" + workflow.Id[..8] + ".awflow");
    }

    // One-time migration of older hidden library content into visible files or existing authoritative locations.
    private void MigrateLibraryCopies()
    {
        if (!Directory.Exists(DirectoryPath)) return;
        foreach (var file in Directory.GetFiles(DirectoryPath).Where(p => Guid.TryParse(Path.GetFileNameWithoutExtension(p), out _))
            .OrderByDescending(p => Path.GetExtension(p) == ".awflow"))
        {
            if (!File.Exists(file)) continue;
            // A damaged database must never fall back to an older JSON copy.
            if (Path.GetExtension(file) == ".json" && File.Exists(Path.ChangeExtension(file, ".awflow"))) continue;
            try
            {
                var workflow = ReadFile(file);
                var source = workflow.LibrarySource ?? (File.Exists(file + ".source") ? File.ReadAllText(file + ".source") : null);
                source ??= References.Read().FirstOrDefault(e => e.Id == workflow.Id)?.Path;
                if (source == null || string.Equals(Path.GetFullPath(source), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                {
                    source = NewSourcePath(workflow);
                    if (!File.Exists(source)) WorkflowDatabase.Write(source, workflow);
                    else
                    {
                        source = Path.Combine(DefaultSaveDirectory, Path.GetFileNameWithoutExtension(source) + "-migrated-" + Guid.NewGuid().ToString("N")[..8] + ".awflow");
                        WorkflowDatabase.Write(source, workflow);
                    }
                }
                References.Register(workflow.Id, source);
                // Only files belonging to this exact legacy cache entry are removed.
                foreach (var old in new[] { file, file + ".source", file + ".previous.awflow", file + ".previous" }) if (File.Exists(old)) File.Delete(old);
                var json = Path.ChangeExtension(file, ".json");
                if (json != file && File.Exists(json) && ReadFile(json).Id == workflow.Id) File.Delete(json);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            { Warnings.Add("Could not migrate " + Path.GetFileName(file) + ": " + ex.Message); }
        }
    }

    public IReadOnlyList<Workflow> LoadAll()
    {
        Warnings.Clear(); MigrateLibraryCopies();
        var result = new List<Workflow>();
        foreach (var entry in References.Read())
        {
            try
            {
                if (!File.Exists(entry.Path)) { Warnings.Add("Workflow file no longer exists: " + entry.Path); continue; }
                var workflow = ReadFile(entry.Path);
                if (workflow.Id != entry.Id) throw new InvalidDataException("The file was replaced by a different workflow. Open it explicitly.");
                result.Add(workflow);
            }
            catch (WorkflowLockedException) { result.Add(new Workflow { Id=entry.Id, Name=Path.GetFileNameWithoutExtension(entry.Path), FilePath=entry.Path, IsLocked=true }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
            { Warnings.Add("Could not load " + entry.Path + ": " + ex.Message); }
        }
        return result.OrderByDescending(w => w.UpdatedAt).ToArray();
    }

    /// <summary>The name a workflow has until it is renamed or named after its first recorded page.</summary>
    public const string DefaultName = "Untitled workflow";
    public static bool HasDefaultName(Workflow workflow) =>
        string.IsNullOrWhiteSpace(workflow.Name) || workflow.Name.Trim().StartsWith(DefaultName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A workflow only exists once it has a step: a blank one is never written to the library, so nothing
    /// creates empty "Untitled workflow" entries. Recording (or adding a step) is what creates a workflow.
    /// </summary>
    public void Save(Workflow workflow, bool writeSource = true)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (workflow.Steps.Count == 0 && workflow.FilePath == null) throw new InvalidDataException("This workflow has no steps yet. Record or add a step before saving it.");
        if (workflow.FilePath is { } legacy && Path.GetExtension(legacy).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            var migrated = Path.ChangeExtension(legacy, ".awflow");
            if (File.Exists(migrated)) throw new IOException("An .awflow file already exists beside this JSON. Open that file or choose Save Workflow As.");
            workflow.FilePath = migrated;
        }
        if (!string.IsNullOrEmpty(workflow.FilePath)) workflow.Name = Path.GetFileNameWithoutExtension(workflow.FilePath);
        WorkflowLayout.SplitSeparatedNests(workflow);
        if (string.IsNullOrWhiteSpace(workflow.Name)) workflow.Name = DefaultName;   // a workflow started from the empty editor
        Validate(workflow);
        workflow.Version = CurrentVersion(workflow);
        workflow.UpdatedAt = DateTimeOffset.UtcNow;
        workflow.CreatedAt ??= workflow.UpdatedAt;
        workflow.SavedWith = AppVersion;
        if (workflow.FilePath == null) workflow.FilePath = NewSourcePath(workflow);
        var path = Path.GetFullPath(workflow.FilePath);
        workflow.Name = Path.GetFileNameWithoutExtension(path);
        lock (WriteGate)
        {
            if (!File.Exists(path) && workflow.StorageRevisions.ContainsKey(path))
                throw new IOException("The workflow file was deleted or moved. It will not be recreated automatically. Use Save Workflow As to explicitly save another file.");
            if (writeSource)
            {
                if (workflow.RecipeEdit != null) WorkflowDatabase.SaveRecipeEditor(workflow);
                else WriteAtomic(path, workflow);
            }
            References.Register(workflow.Id, path);
        }
    }

    private static string AppVersion => typeof(WorkflowStore).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>
    /// Writes only the view state (which groups are collapsed, the editor's selection and scroll position) into an
    /// already saved workflow file, leaving every step, setting and the saved time as they are on disk. Unsaved edits are
    /// never written by this; false when the workflow has no file yet.
    /// </summary>
    public bool SaveViewState(Workflow workflow) => workflow.RecipeEdit == null && Patch(workflow, stored =>
    {
        var changed = stored.Editor?.TopStepId != workflow.Editor?.TopStepId ||
            !(stored.Editor?.SelectedStepIds ?? []).SequenceEqual(workflow.Editor?.SelectedStepIds ?? [], StringComparer.OrdinalIgnoreCase);
        var groups = workflow.Groups.ToDictionary(g => g.Id, g => g.Collapsed, StringComparer.OrdinalIgnoreCase);
        var nests = workflow.Nests.ToDictionary(n => n.Id, n => n.Collapsed, StringComparer.OrdinalIgnoreCase);
        foreach (var group in stored.Groups)
            if (groups.TryGetValue(group.Id, out var folded) && folded != group.Collapsed)
            { group.Collapsed = folded; changed = true; }
        foreach (var nest in stored.Nests)
            if (nests.TryGetValue(nest.Id, out var folded) && folded != nest.Collapsed)
            { nest.Collapsed = folded; changed = true; }
        stored.Editor = workflow.Editor;
        return changed;
    });

    /// <summary>Writes only the last-run summary into an already saved workflow file (see <see cref="SaveViewState"/>).</summary>
    public bool RecordRun(Workflow workflow) => Patch(workflow, stored => { stored.LastRun = workflow.LastRun; return true; });

    private bool Patch(Workflow workflow, Func<Workflow, bool> change)
    {
        var path = workflow.FilePath ?? References.Read().FirstOrDefault(e => e.Id == workflow.Id)?.Path;
        if (path == null) return false;
        // One writer at a time: the read-change-write of a patch never interleaves with a save of the same file.
        lock (WriteGate)
        {
            if (!File.Exists(path)) return false;
            var stored = ReadFile(path);
            if (stored.Id != workflow.Id) return false;
            if (stored.LibrarySource is { } authoritative)
            {
                if (!File.Exists(authoritative)) return false;
                path = authoritative; stored = ReadFile(path);
            }
            // A delayed UI update must never adopt another editor's revision or a
            // replacement document. A stale selection is safer to discard.
            path = Path.GetFullPath(path);
            var priorRevision = stored.StorageRevisions.GetValueOrDefault(path);
            if (stored.Id != workflow.Id || workflow.StorageRevisions.GetValueOrDefault(path) != priorRevision) return false;
            if (!change(stored)) return true;
            Validate(stored);
            stored.Version = CurrentVersion(stored);
            if (Path.GetExtension(path) == ".json") KeepEarlierFormatCopy(path);
            WriteAtomic(path, stored, stored.LibrarySource);
            if (priorRevision != null) workflow.StorageRevisions[path] = stored.StorageRevisions[path];
            return true;
        }
    }

    /// <summary>Import creates an independent library entry, never overwriting an existing identity.</summary>
    public Workflow Import(string path)
    {
        var workflow = ReadFile(path);
        workflow.Id = Guid.NewGuid().ToString("N");
        if (Path.GetExtension(path).Equals(".awflow", StringComparison.OrdinalIgnoreCase) && WorkflowDatabase.RecipeCatalogFor(path) != null)
        {
            SaveAs(workflow, NewSourcePath(workflow));
            return workflow;
        }
        workflow.FilePath = null;
        Save(workflow);
        return workflow;
    }

    public Workflow Open(string path)
    {
        var workflow = ReadFile(path);
        References.Register(workflow.Id, workflow.FilePath!);
        return workflow;
    }

    public void SaveAs(Workflow workflow, string path)
    {
        var oldPath = workflow.FilePath; var oldName = workflow.Name;
        if (oldPath != null && !Path.GetFullPath(oldPath).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
            && File.Exists(oldPath) && Path.GetExtension(oldPath).Equals(".awflow", StringComparison.OrdinalIgnoreCase)
            && WorkflowDatabase.RecipeCatalogFor(oldPath) != null)
        {
            if (!Path.GetExtension(path).Equals(".awflow", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Workflows with recipes must be saved as .awflow files.");
            WorkflowDatabase.SaveRecipeContainerAs(workflow, path);
            References.Register(workflow.Id, workflow.FilePath!);
            return;
        }
        try { workflow.FilePath = Path.GetFullPath(path); Save(workflow); }
        catch { workflow.FilePath = oldPath; workflow.Name = oldName; throw; }
    }

    public void Export(Workflow workflow, string path)
    {
        if(workflow.EncryptionIdentity!=null && !Path.GetExtension(path).Equals(".awflow",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Encrypted workflows must be exported as encrypted .awflow files.");
        Validate(workflow);
        workflow.Version = CurrentVersion(workflow);
        if (workflow.FilePath is { } source && Path.GetExtension(source).Equals(".awflow", StringComparison.OrdinalIgnoreCase)
            && WorkflowDatabase.RecipeCatalogFor(source) != null)
        {
            var exported = Snapshot(workflow); exported.FilePath = source; exported.RecipeEdit = workflow.RecipeEdit;
            foreach (var item in workflow.StorageRevisions) exported.StorageRevisions[item.Key] = item.Value;
            SaveAs(exported, path); return;
        }
        var copy = Snapshot(workflow); copy.Name = Path.GetFileNameWithoutExtension(path); WriteAtomic(Path.GetFullPath(path), copy);
    }

    public void Delete(Workflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        lock (WriteGate)
        {
            if (workflow.FilePath == null) return;
            var path = Path.GetFullPath(workflow.FilePath);
            if (File.Exists(path))
            {
                // Take the same guard as the SQLite writers before checking identity.
                // Never infer ownership of another file from a suffix.
                using var guard = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                var current = ReadFile(path);
                if (current.Id != workflow.Id || current.StorageRevisions.GetValueOrDefault(path) != workflow.StorageRevisions.GetValueOrDefault(path))
                    throw new IOException("This workflow has changed or been replaced. Reopen it before deleting it.");
                File.Delete(path);
            }
            References.Remove(workflow.Id, path);
        }
    }

    /// <summary>
    /// Removes saved workflows that never got a step and still have the default name (left by earlier
    /// versions). Workflows that <paramref name="keep"/> names (for example, ones with a schedule) are left alone.
    /// </summary>
    // The library now refers to user-owned files. Empty documents must never be deleted on startup.
    public int DeleteEmptyUntitled(Func<string, bool>? keep = null) => 0;

    private string PathFor(Workflow workflow)
    {
        if (!Guid.TryParse(workflow.Id, out var id)) throw new InvalidDataException("Workflow ID must be a GUID.");
        return Path.Combine(DirectoryPath, id.ToString("N") + ".awflow");
    }

    /// <summary>Reads and validates a workflow, upgrading legacy defaults in memory without rewriting the source.</summary>
    public static Workflow ReadFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The workflow file was deleted or moved. Open its current location before running it.", path);
        if (Path.GetExtension(path).Equals(".awflow", StringComparison.OrdinalIgnoreCase) || WorkflowDatabase.IsDatabase(path))
        {
            var stored = WorkflowDatabase.Read(path);
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(path), out _)) stored.Name = Path.GetFileNameWithoutExtension(path);
            stored.FilePath = Path.GetFullPath(path);
            return stored;
        }
        // The file is read whole and closed before it is parsed, and never while this process writes it (WriteGate): a
        // reader holds it open as briefly as possible, so a save rarely meets it (and retries briefly when it does).
        byte[] bytes;
        lock (WriteGate)
        {
            using var stream = OpenShared(path);
            if (stream.Length > MaximumFileBytes) throw new InvalidDataException("Workflow files must be smaller than 32 MB.");
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        var workflow = JsonSerializer.Deserialize<Workflow>(WithoutBom(bytes), JsonOptions)
            ?? throw new InvalidDataException("The workflow file is empty.");
        WorkflowLayout.VerifyFile(workflow);
        WorkflowLayout.SplitSeparatedNests(workflow);
        if (!Guid.TryParse(Path.GetFileNameWithoutExtension(path), out _)) workflow.Name = Path.GetFileNameWithoutExtension(path);
        workflow.FilePath = Path.GetFullPath(path);
        Validate(workflow);
        workflow.Version = CurrentVersion(workflow);
        return workflow;
    }

    /// <summary>The JSON without a leading UTF-8 byte-order mark (review 0.20.4): parsing bytes, unlike a stream, does not skip
    /// it, and files edited by hand or written by Windows PowerShell 5.1 often start with one.</summary>
    internal static ReadOnlySpan<byte> WithoutBom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? bytes.AsSpan(3) : bytes;

    /// <summary>Creates an isolated, validated execution snapshot without runtime statuses or shared mutable collections.</summary>
    public static Workflow Snapshot(Workflow workflow)
    {
        Validate(workflow);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(workflow, JsonOptions);
        if (bytes.LongLength > MaximumFileBytes) throw new InvalidDataException("Workflow files must be smaller than 32 MB.");
        var snapshot = JsonSerializer.Deserialize<Workflow>(bytes, JsonOptions)!;
        snapshot.Version = CurrentVersion(snapshot);
        snapshot.EncryptionIdentity=workflow.EncryptionIdentity;
        return snapshot;
    }

    private static void WriteAtomic(string path, Workflow workflow, string? sourceFile = null)
    {
        if (Path.GetExtension(path).Equals(".awflow", StringComparison.OrdinalIgnoreCase)) WorkflowDatabase.Write(path, workflow, sourceFile);
        else WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(workflow, JsonOptions));
    }

    private static void WriteAtomic(string path, byte[] json)
    {
        if (json.LongLength > MaximumFileBytes) throw new InvalidDataException("Workflow files must be smaller than 32 MB.");
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(json);
                file.Flush(flushToDisk: true);
            }
            // The replace is atomic. It fails while another program holds the file open without sharing it (an indexer,
            // a virus scanner, a backup tool reading it): try again briefly before giving up.
            for (var attempt = 1; ; attempt++)
            {
                try { File.Move(temporary, path, overwrite: true); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < ReplaceAttempts) { Thread.Sleep(40 * attempt); }
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static void Validate(Workflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        RecordedViewport.Validate(workflow.AdaptedViewport);
        if (workflow.Version is < 1 or > FileVersion) throw new InvalidDataException($"Only workflow file formats 1 to {FileVersion} are supported. This file may come from a newer AutoWeaver.");
        ValidateInformation(workflow);
        if (!Guid.TryParse(workflow.Id, out _)) throw new InvalidDataException("Workflow ID must be a GUID.");
        Services.Observation.ConsolePolicy.Validate(workflow.ConsolePolicy);
        if (string.IsNullOrWhiteSpace(workflow.Name) || workflow.Name.Length > 200)
            throw new InvalidDataException("Workflow name must contain 1–200 characters.");
        ValidateUrl(workflow.StartUrl, "Start URL");
        if (workflow.ExecutionMode is not ("interactive" or "background"))
            throw new InvalidDataException("Execution mode must be interactive or background.");
        ValidateIdentifier(workflow.BrowserProfile, "Browser profile");
        if (workflow.AiMaxActions is < 1 or > 50) throw new InvalidDataException("AI action limit must be between 1 and 50 per autonomous step.");
        if (ReservedProfile.IsMatch(workflow.BrowserProfile))
            throw new InvalidDataException("Browser profile cannot be a reserved Windows device name.");
        if (workflow.Steps is null || workflow.Steps.Count > 10000)
            throw new InvalidDataException("A workflow can contain at most 10,000 steps.");
        if (workflow.Nests is null || workflow.Nests.Count > 1000)
            throw new InvalidDataException("A workflow can contain at most 1,000 randomized nests.");
        var nestIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nest in workflow.Nests)
        {
            if (nest is null || !Guid.TryParse(nest.Id, out var nestId) || !nestIds.Add(nestId.ToString("N")))
                throw new InvalidDataException("Each randomized nest needs a unique GUID.");
            if (string.IsNullOrWhiteSpace(nest.Name) || nest.Name.Length > 200)
                throw new InvalidDataException("Randomized nest names must contain 1–200 characters.");
            if (nest.Mode is null || !StepNests.Modes.Contains(nest.Mode))
                throw new InvalidDataException("Randomized nest mode must be random or rotate.");
        }
        if (workflow.Groups is null || workflow.Groups.Count > 1000)
            throw new InvalidDataException("A workflow can contain at most 1,000 step groups.");
        var groupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in workflow.Groups)
        {
            if (group is null || !Guid.TryParse(group.Id, out var groupId) || !groupIds.Add(groupId.ToString("N")))
                throw new InvalidDataException("Each step group needs a unique GUID.");
            if (string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 200 || group.Name.Any(char.IsControl))
                throw new InvalidDataException("Step group names must contain 1–200 printable characters.");
            if (group.Color is null || !Regex.IsMatch(group.Color, "^#[0-9A-Fa-f]{6}$"))
                throw new InvalidDataException("A step group's colour must be #RRGGBB.");
            if (group.Run is not (null or GroupRunModes.OnCall))
                throw new InvalidDataException("A step group either always runs in order or runs only when a condition calls it.");
        }
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < workflow.Steps.Count; index++)
        {
            var step = workflow.Steps[index];
            var prefix = $"Step {index + 1}: ";
            if (step is null) throw new InvalidDataException(prefix + "step is null.");
            if (!Guid.TryParse(step.Id, out var stepId) || !ids.Add(stepId.ToString("N")))
                throw new InvalidDataException(prefix + "ID must be a unique GUID.");
            if (step.Kind is null || !SupportedKinds.Contains(step.Kind))
                throw new InvalidDataException(prefix + "unrecognized action kind.");
            ActionSafety.Validate(step, prefix);
            QuestionMatching.Validate(step);
            if (step.NestId is null || step.NestId.Length > 0 && (!Guid.TryParse(step.NestId, out var memberOf) || !nestIds.Contains(memberOf.ToString("N"))))
                throw new InvalidDataException(prefix + "belongs to a randomized nest that does not exist.");
            if (step.GroupId is null || step.GroupId.Length > 0 && (!Guid.TryParse(step.GroupId, out var inGroup) || !groupIds.Contains(inGroup.ToString("N"))))
                throw new InvalidDataException(prefix + "belongs to a step group that does not exist.");
            if (step.Label is null || step.Selector is null || step.Value is null || step.Url is null || step.ApiEndpoint is null ||
                step.Label.Length > 1000 || step.Selector.Length > 20000 || step.Value.Length > 100000 || step.Url.Length > 20000)
                throw new InvalidDataException(prefix + "missing or oversized text field.");
            if (step.DelayMs is < 0 or > 3600000) throw new InvalidDataException(prefix + "delay must be 0–3,600,000 ms.");
            if (step.TimeoutMs is < 100 or > 300000) throw new InvalidDataException(prefix + "timeout must be 100–300,000 ms.");
            if (!double.IsFinite(step.X) || !double.IsFinite(step.Y))
                throw new InvalidDataException(prefix + "coordinates must be finite.");
            if (step.Kind is "navigate" or "newTab" || step.Url.Length > 0) ValidateUrl(step.Url, prefix + "URL");
            if (step.IsApiValue)
            {
                if (!step.SupportsApiValue) throw new InvalidDataException(prefix + "this action does not accept an API value.");
                ApiValueProvider.ValidateEndpoint(step.ApiEndpoint);
                if (step.Value.Length != 0) throw new InvalidDataException(prefix + "API-backed steps must keep their saved Value empty.");
            }
            ValidateContextAndOutcome(step, prefix);
            WorkflowLogic.ValidateStep(step, prefix);
            if (step.Kind == "agent" && (string.IsNullOrWhiteSpace(step.Value) || step.Value.Length > 4000 || VariableReference.IsMatch(step.Value) || step.Outcome == null))
                throw new InvalidDataException(prefix + "an autonomous task needs a plain-text goal (maximum 4,000 characters) and an explicit required outcome. Use separate input steps for runtime values.");
            if (step.Kind is "newTab" or "switchTab" or "closeTab" or "expectPopup" or "waitPopup")
                ValidateIdentifier(step.Value, prefix + "page alias");
            if (step.Kind is "upload" or "download" or "waitDownload")
                ValidateFilePath(step.Value, prefix);
            if (step.Kind == "drag" && (step.Selector.Trim().Length == 0 || step.Value.Trim().Length == 0 || step.IsApiValue || step.X is < 0 or > 1 || step.Y is < 0 or > 1))
                throw new InvalidDataException(prefix + "a drag needs the dragged element's selector, the drop target's selector as its value, and a drop point from 0 to 1 within the drop target.");
            if (step.Kind == "dialog" && step.Value is not ("accept" or "dismiss"))
                throw new InvalidDataException(prefix + "dialog action must be accept or dismiss.");
            if (step.Path is null || step.Path.Count > 10000)
                throw new InvalidDataException(prefix + "pointer path can contain at most 10,000 points.");
            var previousTime = -1;
            foreach (var point in step.Path)
            {
                if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
                    point.T < 0 || point.T < previousTime || point.T > 3600000)
                    throw new InvalidDataException(prefix + "pointer path contains invalid coordinates or timing.");
                previousTime = point.T;
            }
        }
        foreach (var nest in workflow.Nests) AvailableNestSelection.Validate(workflow, nest);
    }

    /// <summary>Every workflow is written in the current format (4 from 0.20.2; before, 2 or 3 depending on the features used).</summary>
    public static int CurrentVersion(Workflow workflow) => FileVersion;

    /// <summary>Format 4 information fields: bounded, IDs only, no values.</summary>
    private static void ValidateInformation(Workflow workflow)
    {
        if (workflow.SavedWith is { Length: > 40 }) throw new InvalidDataException("The saving AutoWeaver version is too long.");
        if (workflow.Editor is { } editor)
        {
            editor.SelectedStepIds ??= new();
            if (editor.SelectedStepIds.Count > 10000 || editor.SelectedStepIds.Any(id => id is null || id.Length > 64) || editor.TopStepId is { Length: > 64 })
                throw new InvalidDataException("The editor state lists an invalid step.");
        }
        if (workflow.LastRun is { } run)
        {
            if (run.Outcome is not ("succeeded" or "failed" or "stopped") || run.Scope is not ("all" or "partial" or "debug") || run.Engine is not ("Studio" or "Background"))
                throw new InvalidDataException("The last-run summary is not valid.");
            if (run.Message is { Length: > 300 } || run.FailedStep is { Length: > 200 } || run.FailedStepId is { Length: > 64 } || run.Runs < 0 || run.Succeeded < 0 || run.Failed < 0 || run.Stopped < 0 || run.DurationMs < 0)
                throw new InvalidDataException("The last-run summary is not valid.");
        }
    }

    private static void ValidateContextAndOutcome(WorkflowStep step, string prefix)
    {
        if (step.Context is null) throw new InvalidDataException(prefix + "browser context is required.");
        ValidateIdentifier(step.Context.Page, prefix + "context page");
        ValidateSelectors(step.Context.Frames, prefix + "frame chain");
        ValidateSelectors(step.Candidates, prefix + "fallback candidates");
        if (step.Intent is { } intent)
        {
            // Dynamic navigation: what a page change must reach. Bounded; rules from a fixed set.
            if (intent.Title is null || intent.Heading is null || intent.LinkText is null || intent.Provenance is null || intent.Parts is null
                || intent.Title.Length > 1000 || intent.Heading.Length > 1000 || intent.LinkText.Length > 1000 || intent.Parts.Count > 32)
                throw new InvalidDataException(prefix + "missing or oversized navigation intent.");
            foreach (var part in intent.Parts)
                if (part?.Name is not { Length: > 0 and <= 200 } || part.Rule is not ("auto" or "mustMatch" or "mayVary" or "ask"))
                    throw new InvalidDataException(prefix + "navigation rules need a name and one of: auto, mustMatch, mayVary, ask.");
        }
        if (step.Outcome is not { } outcome) return;
        if (outcome.Kind is null || !OutcomeKinds.Contains(outcome.Kind))
            throw new InvalidDataException(prefix + "unrecognized outcome kind.");
        if (outcome.Selector is null || outcome.Expected is null || outcome.Selector.Length > 20000 || outcome.Expected.Length > 100000)
            throw new InvalidDataException(prefix + "missing or oversized outcome text.");
        if (outcome.TimeoutMs is < 100 or > 300000)
            throw new InvalidDataException(prefix + "outcome timeout must be 100–300,000 ms.");
        if (!step.SupportsApiValue && outcome.Expected.Contains("{{input}}", StringComparison.Ordinal))
            throw new InvalidDataException(prefix + "the {{input}} outcome binding requires a text, keyboard, selection or text-check action.");
        if (outcome.Kind == "url")
        {
            if (string.IsNullOrWhiteSpace(outcome.Expected))
                throw new InvalidDataException(prefix + "URL outcome requires an expected value.");
        }
        else if (outcome.Kind == "response")
        {
            // Network & Console Intelligence: the response that must follow the action.
            if (outcome.Network is not { } network) throw new InvalidDataException(prefix + "response outcome requires the expected request.");
            if (network.UrlContains is null || network.Method is null || network.Status is null || network.JsonPath is null || network.JsonExpected is null
                || network.UrlContains.Length > 2000 || network.JsonPath.Length > 500 || network.JsonExpected.Length > 10000 || network.Status.Length > 100)
                throw new InvalidDataException(prefix + "missing or oversized response outcome fields.");
            if (network.Method.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(network.Method, "^(GET|POST|PUT|PATCH|DELETE|HEAD|OPTIONS)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new InvalidDataException(prefix + "response outcome method must be GET, POST, PUT, PATCH, DELETE, HEAD or OPTIONS.");
            if (!System.Text.RegularExpressions.Regex.IsMatch(network.Status.Trim(), @"^(|any|[1-5]xx|\d{3}(-\d{3})?)(\s*,\s*([1-5]xx|\d{3}(-\d{3})?))*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new InvalidDataException(prefix + "response outcome status must look like 2xx, 200, 200-299 or 200,201.");
        }
        else if (string.IsNullOrWhiteSpace(outcome.Selector) && string.IsNullOrWhiteSpace(step.Selector) && step.Candidates.Count == 0)
            throw new InvalidDataException(prefix + "element outcome requires an outcome or action selector.");
    }

    private static void ValidateSelectors(List<string>? selectors, string field)
    {
        if (selectors is null || selectors.Count > 16)
            throw new InvalidDataException(field + " must contain at most 16 selectors.");
        foreach (var selector in selectors)
            if (string.IsNullOrWhiteSpace(selector) || selector.Length > 20000)
                throw new InvalidDataException(field + " contains an empty or oversized selector.");
    }

    private static void ValidateIdentifier(string? value, string field)
    {
        if (value is null || !Identifier.IsMatch(value))
            throw new InvalidDataException(field + " must contain 1–64 letters, numbers, underscores or hyphens, starting with a letter or number.");
    }

    private static void ValidateFilePath(string value, string prefix)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 32000 || value.Any(char.IsControl) ||
            (!VariableReference.IsMatch(value) && !Path.IsPathFullyQualified(value)))
            throw new InvalidDataException(prefix + "file path must be absolute or use a runtime variable.");
    }

    private static void ValidateUrl(string? value, string field)
    {
        if (value is null || value.Length > 20000 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (!LocalPage.IsSupported(uri) && ((uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host))) || uri.UserInfo.Length > 0)
            throw new InvalidDataException(field + " must be an HTTP(S) URL without credentials or a local HTML/MHTML file URL.");
    }
}

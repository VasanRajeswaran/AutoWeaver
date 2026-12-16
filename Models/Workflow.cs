using System.Text;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace AutoWeaver.Models;

public class ObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)); return true;
    }
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    protected void PropertyChangedFor(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class Workflow : ObservableModel
{
    /// <summary>The file format. 4 (0.20.2) is always written; 1-3 still load. See docs/WORKFLOW-FILE-FORMAT.md.</summary>
    public int Version { get; set; } = Services.WorkflowStore.FileVersion;
    [JsonIgnore] public string? FilePath { get; set; }
    private Services.Recipes.RecipeEditLease? _recipeEdit;
    [JsonIgnore] internal Services.Recipes.RecipeEditLease? RecipeEdit { get => _recipeEdit; set { _recipeEdit = value; PropertyChangedFor(nameof(EditorName)); } }
    [JsonIgnore] internal string? EncryptionIdentity { get; set; }
    [JsonIgnore] public bool IsLocked { get; set; }
    [JsonIgnore] internal string? LibrarySource { get; set; }
    [JsonIgnore] internal Dictionary<string, string> StorageRevisions { get; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] public List<Services.WorkflowLayoutEntry>? LoadedLayout { get; private set; }
    public List<Services.WorkflowLayoutEntry> Layout { get => Services.WorkflowLayout.Capture(this); set => LoadedLayout = value; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    private string _name = "Untitled workflow";
    public string Name { get => _name; set { if (Set(ref _name, value)) PropertyChangedFor(nameof(EditorName)); } }
    [JsonIgnore] public string EditorName => RecipeEdit is { } recipe ? Name + " · " + recipe.RecipeName : Name;
    public string StartUrl { get; set; } = "https://www.google.com/";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    private string _executionMode = "interactive", _browserProfile = "default";
    private bool _headless = true;
    public string ExecutionMode { get => _executionMode; set => Set(ref _executionMode, value); }
    public string BrowserProfile { get => _browserProfile; set => Set(ref _browserProfile, value); }
    public bool Headless { get => _headless; set => Set(ref _headless, value); }
    public bool UseAiRecovery { get; set; }
    /// <summary>
    /// Scroll with small mouse-wheel notches in each run's own rhythm (slower, human-like). Off by default: targets are
    /// brought into view with the browser's own scrolling and missing content is found with adaptive page scrolls.
    /// </summary>
    public bool NaturalScrolling { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Services.RecordedViewport? AdaptedViewport { get; set; }
    /// <summary>What a page error during a step does: ignore (the default), warn in the log, or fail the step. Null = ignore.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Services.Observation.ConsolePolicy? ConsolePolicy { get; set; }
    /// <summary>Preferences › Network &amp; Connections: the connection this workflow uses. Null: the default connection, or
    /// (when none is set) the existing automatic NordVPN rotation. Omitted from the file when unused.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NetworkProfileId { get; set; }
    public int AiMaxActions { get; set; } = 12;
    public ObservableCollection<WorkflowStep> Steps { get; set; } = new();
    /// <summary>Randomized nests: each run executes exactly one enabled member step per nest.</summary>
    public List<StepNest> Nests { get; set; } = new();
    /// <summary>Named, coloured groups for organising the step list. Display only: they never change what runs or its order.</summary>
    public List<StepGroup> Groups { get; set; } = new();

    // ---- Format 4 (0.20.2): information about the workflow, not about what it does. None of it changes a run, and none
    // of it makes the workflow "unsaved" (view state and run history are written straight to the file).
    /// <summary>When the workflow was first saved (format 4 on; older files get it at their next save).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? CreatedAt { get; set; }
    /// <summary>The AutoWeaver version that last saved the file (diagnostics).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SavedWith { get; set; }
    /// <summary>How the step editor last showed this workflow: the selected steps and where the list was scrolled.
    /// Which groups were collapsed is kept on each group (<see cref="StepGroup.Collapsed"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WorkflowEditorState? Editor { get; set; }
    /// <summary>The last Studio run of this workflow and its running totals.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WorkflowRunSummary? LastRun { get => _lastRun; set { _lastRun = value; PropertyChangedFor(nameof(LastRunText)); } }
    private WorkflowRunSummary? _lastRun;
    /// <summary>For the workflow list: "Last run 2 h ago · Succeeded", or "Not run yet".</summary>
    [JsonIgnore] public string LastRunText => LastRun?.Describe() ?? "Not run yet";
    public override string ToString() => Name;
}

/// <summary>The step editor's view of a workflow (format 4). Step IDs only; never values.</summary>
public sealed class WorkflowEditorState
{
    public List<string> SelectedStepIds { get; set; } = new();
    /// <summary>The step at the top of the list when it was saved (to scroll back to it).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TopStepId { get; set; }
}

/// <summary>The last run (format 4): when, how it ended, how far it got and why it stopped (masked), plus totals.</summary>
public sealed class WorkflowRunSummary
{
    public DateTimeOffset At { get; set; }
    /// <summary>"Studio" (the Background engine and scheduled runs keep their own history in Records and Jobs).</summary>
    public string Engine { get; set; } = "Studio";
    /// <summary>succeeded, failed or stopped.</summary>
    public string Outcome { get; set; } = "";
    /// <summary>all (the whole workflow), partial (Run from this step, Run this step) or debug.</summary>
    public string Scope { get; set; } = "all";
    public long DurationMs { get; set; }
    public int StepsCompleted { get; set; }
    public int Repetitions { get; set; } = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FailedStepId { get; set; }
    /// <summary>The failed step's label ("Sensitive field" for a sensitive one).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FailedStep { get; set; }
    /// <summary>Why it failed, with this run's runtime values masked; at most 300 characters.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Message { get; set; }
    public int Runs { get; set; }
    public int Succeeded { get; set; }
    public int Failed { get; set; }
    public int Stopped { get; set; }

    public string Describe()
    {
        var ago = DateTimeOffset.UtcNow - At;
        var when = ago.TotalMinutes < 1 ? "just now" : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago" : ago.TotalDays < 1 ? $"{(int)ago.TotalHours} h ago" : ago.TotalDays < 30 ? $"{(int)ago.TotalDays} d ago" : At.LocalDateTime.ToString("d MMM yyyy");
        var outcome = Outcome switch { "succeeded" => "Succeeded", "failed" => "Failed" + (FailedStep is { Length: > 0 } s ? " at '" + s + "'" : ""), "stopped" => "Stopped", _ => Outcome };
        return $"Last run {when} · {outcome} · {Runs} run(s): {Succeeded} succeeded, {Failed} failed, {Stopped} stopped";
    }
}

/// <summary>
/// A group of alternative steps. During every run (and every repetition) exactly one enabled member is
/// executed, at the position of the nest's first member. Mode "random" picks independently each run;
/// "rotate" takes the members one after another across runs.
/// </summary>
public sealed class StepNest : ObservableModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    private string _name = "Nest", _mode = "random";
    private bool _chooseAvailable;
    /// <summary>Choose from strictly matched, enabled options when this nest is reached.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChooseAvailable { get => _chooseAvailable; set => Set(ref _chooseAvailable, value); }
    // Keep ChooseAvailable for workflows saved by earlier releases.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VariableNesting { get => ChooseAvailable; set => ChooseAvailable = value; }
    private bool _collapsed = true;
    public bool Collapsed { get => _collapsed; set => Set(ref _collapsed, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Mode { get => _mode; set => Set(ref _mode, value); }
}

/// <summary>A named, coloured section of the step list. Purely organisational: replay ignores it.</summary>
public sealed class StepGroup : ObservableModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    private string _name = "Group", _color = "#C084FC";
    private bool _collapsed;
    public string Name { get => _name; set => Set(ref _name, value); }
    /// <summary>#RRGGBB.</summary>
    public string Color { get => _color; set => Set(ref _color, value); }
    private string? _run;
    /// <summary>Empty (default, display-only: steps run in order) or "onCall": runs only when a condition runs or jumps into it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Run { get => _run; set => Set(ref _run, string.IsNullOrEmpty(value) ? null : value); }
    [JsonIgnore] public bool RunsOnlyWhenCalled => Run == GroupRunModes.OnCall;
    /// <summary>Whether the studio shows only the group's header. Not saved.</summary>
    /// <summary>Folded in the step editor. Saved from format 4 on (0.20.2), so a workflow reopens as it was left.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Collapsed { get => _collapsed; set => Set(ref _collapsed, value); }
}

public sealed class WorkflowStep : ObservableModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    private string _kind = "click", _label = "Click element", _selector = "", _value = "", _url = "", _status = "", _apiEndpoint = "", _nestId = "", _nestCaption = "";
    private bool _enabled = true, _sensitive, _optional;
    private int _delayMs = 350, _timeoutMs = 10000;
    public string Kind { get => _kind; set { Set(ref _kind, value); Refresh(); } }
    public string Label { get => _label; set { if (Set(ref _label, value)) PropertyChangedFor(nameof(DisplayLabel)); } }
    public string Selector { get => _selector; set => Set(ref _selector, value); }
    public string Value { get => _value; set { Set(ref _value, value); Refresh(); } }
    public string ApiEndpoint { get => _apiEndpoint; set { Set(ref _apiEndpoint, value); Refresh(); } }
    public bool TrackApiValueOnJobs { get; set; }
    public string Url { get => _url; set => Set(ref _url, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public bool Sensitive { get => _sensitive; set => Set(ref _sensitive, value); }
    public bool Optional { get => _optional; set => Set(ref _optional, value); }
    private bool _variableNesting;
    /// <summary>When selected in a nest, allow an available sibling if this option is absent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VariableNesting { get => _variableNesting; set => Set(ref _variableNesting, value); }
    public int DelayMs { get => _delayMs; set => Set(ref _delayMs, value); }
    public int TimeoutMs { get => _timeoutMs; set => Set(ref _timeoutMs, value); }
    public double X { get; set; }
    public double Y { get; set; }
    public List<PointerPoint> Path { get; set; } = new();
    public BrowserStepContext Context { get; set; } = new();
    public List<string> Candidates { get; set; } = new();
    public StepOutcome? Outcome { get; set; }
    // Schema version 3 step configuration (see WorkflowLogic.cs). Omitted from the JSON when unused.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StepCondition? Condition { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<VariableAssignment>? Assign { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ChangeDetectionOptions? Change { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataFetchOptions? Fetch { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DownloadFileOptions? Download { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ApiRequestOptions? Api { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AiStepOptions? Ai { get; set; }
    /// <summary>Navigation checkpoints recorded from 0.16.0 on: what the page change was meant to reach (title, heading,
    /// rules for address parts). Null for older checkpoints, which keep their original matching rules.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public NavigationIntent? Intent { get; set; }
    /// <summary>Monitoring, data, download and API steps only: record the failure in variables and continue instead of stopping.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ContinueOnError { get; set; }
    /// <summary>
    /// Repeat safety: null = automatic (a step seen sending an order-like request is never repeated automatically),
    /// "never" = never repeat this step automatically (payment, order, deletion), "safe" = repeating it is harmless.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Repeat { get; set; }
    /// <summary>Recorded from 0.19.1 on: a privacy-safe outline of the page the step acted on (hashed structure tokens,
    /// never values). Used only to group steps by page (StepPageGrouping); replay ignores it. Null for older steps.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PageFingerprint? Fingerprint { get; set; }
    /// <summary>Recorded from 0.20.6 on: the top-level document and logical page the step was recorded on, with the page
    /// boundary evidence (StepPageInfo). Used only to group steps by page; replay ignores it. Null for older steps.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StepPageInfo? Page { get; set; }
    /// <summary>Recorded from 0.20.0 on: the requests this action started when it was recorded (privacy-safe signatures,
    /// see Services/Observation/RecordingSignals.cs). Replay waits for the expected ones and reports a missing or failed
    /// one. Null for older steps and for actions that started no relevant request.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StepSignals? Signals { get; set; }
    /// <summary>Recorded from 0.20.0 on: what the target was besides its selector, for repair and review. Null for older
    /// steps and for steps without a target; replay does not use it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TargetHints? Hints { get; set; }
    private QuestionMatch? _question;
    /// <summary>User-edited question only; original recorded hints are retained.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public QuestionMatch? Question
    { get => _question; set { if (Set(ref _question, value)) { PropertyChangedFor(nameof(QuestionDisplay)); PropertyChangedFor(nameof(HasQuestion)); } } }
    [JsonIgnore] public string QuestionDisplay => Question?.Pattern ?? Services.QuestionMatching.Recorded(this).Text;
    [JsonIgnore] public bool HasQuestion => QuestionDisplay.Length > 0;
    /// <summary>Empty, or the ID of a <see cref="StepNest"/> in the owning workflow.</summary>
    public string NestId { get => _nestId; set { if (Set(ref _nestId, value)) Refresh(); } }
    [JsonIgnore] public bool IsNested => !string.IsNullOrEmpty(NestId);
    /// <summary>Display-only nest description maintained by the studio.</summary>
    [JsonIgnore] public string NestCaption { get => _nestCaption; set => Set(ref _nestCaption, value); }
    private string _groupId = "";
    /// <summary>Empty, or the ID of a <see cref="StepGroup"/> in the owning workflow.</summary>
    public string GroupId { get => _groupId; set => Set(ref _groupId, value); }
    // Display state maintained by the studio from the workflow's groups; never saved.
    private string? _groupColor;
    private string _groupHeader = "";
    private bool _groupHidden, _groupHeaderOnly, _groupCollapsed;
    /// <summary>The group's colour when this step belongs to one, otherwise null.</summary>
    [JsonIgnore] public string? GroupColor { get => _groupColor; set => Set(ref _groupColor, value); }
    private string? _groupTint;
    /// <summary>The group's colour at low opacity, for the row background; null when not grouped.</summary>
    [JsonIgnore] public string? GroupTint { get => _groupTint; set => Set(ref _groupTint, value); }
    private string? _groupHeaderTop, _groupHeaderBottom;
    /// <summary>The group header's gradient colours (top lighter, bottom darker); null when not grouped.</summary>
    [JsonIgnore] public string? GroupHeaderTop { get => _groupHeaderTop; set => Set(ref _groupHeaderTop, value); }
    [JsonIgnore] public string? GroupHeaderBottom { get => _groupHeaderBottom; set => Set(ref _groupHeaderBottom, value); }
    /// <summary>Non-empty on the first step of each unbroken run of a group's steps: the header shown above it.</summary>
    [JsonIgnore] public string GroupHeader { get => _groupHeader; set { if (Set(ref _groupHeader, value)) PropertyChangedFor(nameof(HasGroupHeader)); } }
    [JsonIgnore] public bool HasGroupHeader => GroupHeader.Length > 0;
    /// <summary>Hidden because its group is collapsed and it does not carry the header.</summary>
    [JsonIgnore] public bool GroupHidden { get => _groupHidden; set => Set(ref _groupHidden, value); }
    /// <summary>Carries a collapsed group's header: the header is shown, the step itself is not.</summary>
    [JsonIgnore] public bool GroupHeaderOnly { get => _groupHeaderOnly; set => Set(ref _groupHeaderOnly, value); }
    [JsonIgnore] public bool GroupCollapsed { get => _groupCollapsed; set => Set(ref _groupCollapsed, value); }
    [JsonIgnore] public string Status { get => _status; set => Set(ref _status, value); }
    private string _nestHeader = "";
    private bool _nestHidden, _nestHeaderOnly, _nestCollapsed;
    [JsonIgnore] public string NestHeader { get => _nestHeader; set => Set(ref _nestHeader, value); }
    [JsonIgnore] public bool NestHidden { get => _nestHidden; set => Set(ref _nestHidden, value); }
    [JsonIgnore] public bool NestHeaderOnly { get => _nestHeaderOnly; set => Set(ref _nestHeaderOnly, value); }
    [JsonIgnore] public bool NestCollapsed { get => _nestCollapsed; set => Set(ref _nestCollapsed, value); }
    [JsonIgnore] public string DisplayLabel => DisplayText(Label);
    [JsonIgnore] public string DisplaySummary => DisplayText(Summary);
    private static string DisplayText(string value) => string.Concat(value.EnumerateRunes().Where(r => System.Text.Rune.GetUnicodeCategory(r) != System.Globalization.UnicodeCategory.PrivateUse && r.Value != 0xfffd).Select(r => r.ToString()));
    [JsonIgnore] public string KindDisplay => Kind.ToUpperInvariant();
    /// <summary>A plain name for the step kind where its code is not one (drag, from 0.20.4); otherwise the kind itself.</summary>
    [JsonIgnore] public string KindLabel => Kind == "drag" ? "Drag and drop" : Kind;
    [JsonIgnore] public bool SupportsApiValue => Kind is "fill" or "type" or "key" or "select" or "waitText" or "assertText";
    [JsonIgnore] public bool IsApiValue => !string.IsNullOrEmpty(ApiEndpoint);
    [JsonIgnore] public string Glyph => Kind switch { "navigate" or "newTab" => "↗", "click" => "↖", "fill" or "type" => "T", "select" => "≡", "scroll" => "↕", "key" => "⌘", "wait" or "waitPopup" or "waitDownload" => "◷", "manual" => "Ⅱ", "move" => "⌁", "drag" => "⇄", "upload" => "↑", "download" or "downloadFile" => "↓", "condition" => "◇", _ => "•" };
    /// <summary>Set by the studio for logic steps (e.g. "IF … → Run group X · ELSE next"); empty for other kinds.</summary>
    private string _logicSummary = "";
    [JsonIgnore] public string LogicSummary { get => _logicSummary; set { if (Set(ref _logicSummary, value)) PropertyChangedFor(nameof(Summary)); } }
    [JsonIgnore] public string Summary => LogicSummary.Length > 0 ? LogicSummary : IsApiValue ? "API value · fetched on every execution" : Sensitive ? (Value.StartsWith("{{", StringComparison.Ordinal) ? "Runtime variable " + Value : Value.Length == 0 ? "Password · empty" : "Password · " + new string('•', Math.Min(Value.Length, 12))) : Kind switch { "navigate" or "newTab" => Url, "fill" or "type" or "select" or "key" or "switchTab" or "closeTab" or "expectPopup" or "waitPopup" or "upload" or "download" or "waitDownload" or "dialog" => Value, "wait" => $"{DelayMs} ms", "scroll" => $"Position {X:0}, {Y:0}", "drag" => $"{Selector} → {Value}", _ => Selector };
}

/// <summary>
/// The structure of the page a step was recorded on, for "Auto Group Steps by Page". Each mark is a kind letter and an
/// 8-hex-digit keyed hash ("h:1a2b3c4d") of one heading, form field (name/id/label, never its value), button or landmark
/// outside the site's header, navigation and footer: the recorder's plain hash is replaced, before the step is kept, by
/// an HMAC with this installation's secret key (PageOutlineKey), so a saved or exported workflow cannot be used to
/// confirm a guessed name or email. Anything else is dropped on load, so a page cannot inject text here.
/// </summary>
public sealed class PageFingerprint
{
    public const int MaxMarks = 200;
    private List<string> _marks = new(), _self = new();
    /// <summary>The page's structure, excluding the element the step acted on.</summary>
    public List<string> Marks { get => _marks; set => _marks = Clean(value); }
    /// <summary>The element the step acted on (excluded when pages are compared).</summary>
    public List<string> Self { get => _self; set => _self = Clean(value).Take(4).ToList(); }
    private string _targetKind = "";
    /// <summary>What the step acted on: text (a text field), picker (combobox, autocomplete, date or read-only picker,
    /// aria-haspopup, list), submit, button, link or other. Empty when unknown. Used by "Clean Up Steps".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string TargetKind { get => _targetKind; set => _targetKind = value is "text" or "picker" or "submit" or "button" or "link" or "other" ? value : ""; }
    /// <summary>The outline was taken when the action began (0.20.6: a scroll's at the start of its gesture), so a change
    /// seen at this step happened before it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool AtStart { get; set; }
    /// <summary>The step submitted a form (a submit button, or Enter in a form field).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Submit { get; set; }
    private string? _keyId;
    /// <summary>
    /// Which installation key the marks were re-keyed with (an 8-hex-digit identifier derived from it, not the key; see
    /// Services.PageOutlineKey). Marks are only compared with marks of the same key. Null: not re-keyed (never stored by
    /// the Studio from 0.19.1 on; only in development builds before that).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KeyId { get => _keyId; set => _keyId = value is { Length: 8 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? value : null; }
    public static bool IsMark(string? mark) => mark is { Length: 10 } && mark[0] is >= 'a' and <= 'z' && mark[1] == ':' && mark.Skip(2).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static List<string> Clean(List<string>? marks) => (marks ?? new()).Where(IsMark).Distinct(StringComparer.Ordinal).Take(MaxMarks).ToList();
}

/// <summary>
/// The recorder's description of a step's target (0.20.0), complementary to its selector and candidates: role and
/// accessible name, a field's label (never its value), a control's caption, descriptive class names, the named regions
/// around it, its box in the viewport and how many shadow roots it is inside. A drag also keeps where it was dropped.
/// Nothing but the element kind is kept for a sensitive field. Every value is bounded on load, so a page cannot store
/// large text here.
/// </summary>
public sealed class TargetHints
{
    /// <summary>Full recorded question where available; legacy recordings keep their truncated context.</summary>
    private string? _questionText;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Question { get => _questionText; set => _questionText = value is null ? null : value[..Math.Min(value.Length, 1000)]; }
    /// <summary>How the full question was read. Null on older recordings means an accessible name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? QuestionSource { get; set; }
    private static string Cut(string? value, int max) => value is null ? "" : value.Length <= max ? value : value[..max];
    private static double Finite(double value) => double.IsFinite(value) ? Math.Clamp(value, -1_000_000, 1_000_000) : 0;
    private string _tag = "", _role = "", _type = "", _name = "", _label = "", _text = "", _dropSelector = "";
    private List<string> _classes = new();
    private List<TargetRegion> _regions = new();
    private double _x, _y, _width, _height, _viewportWidth, _viewportHeight, _dropX, _dropY;
    public string Tag { get => _tag; set => _tag = Cut(value, 40); }
    public string Role { get => _role; set => _role = Cut(value, 40); }
    public string Type { get => _type; set => _type = Cut(value, 40); }
    /// <summary>The accessible name (empty for a sensitive field).</summary>
    public string Name { get => _name; set => _name = Cut(value, 120); }
    /// <summary>A field's label or placeholder; never its value.</summary>
    public string Label { get => _label; set => _label = Cut(value, 120); }
    /// <summary>A control's own caption (not for fields).</summary>
    public string Text { get => _text; set => _text = Cut(value, 120); }
    public List<string> Classes { get => _classes; set => _classes = (value ?? new()).Where(c => c is { Length: > 0 and <= 40 }).Distinct(StringComparer.Ordinal).Take(4).ToList(); }
    /// <summary>Named regions around the target (form, dialog, navigation, table…), innermost first.</summary>
    public List<TargetRegion> Regions { get => _regions; set => _regions = (value ?? new()).Where(r => r != null).Take(3).ToList(); }
    public double X { get => _x; set => _x = Finite(value); }
    public double Y { get => _y; set => _y = Finite(value); }
    public double Width { get => _width; set => _width = Finite(value); }
    public double Height { get => _height; set => _height = Finite(value); }
    public double ViewportWidth { get => _viewportWidth; set => _viewportWidth = Finite(value); }
    public double ViewportHeight { get => _viewportHeight; set => _viewportHeight = Finite(value); }
    /// <summary>The page's scroll offset when the step was recorded (0.20.5; null in older files): with it, the matcher
    /// compares vertical position in the document rather than in the window.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? ScrollX { get => _scrollX; set => _scrollX = value is { } v ? Finite(v) : null; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? ScrollY { get => _scrollY; set => _scrollY = value is { } v ? Finite(v) : null; }
    private double? _scrollX, _scrollY;
    public int ShadowDepth { get; set; }
    /// <summary>The selector names the element by its position in the page (no stable identity was found).</summary>
    public bool Positional { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public string DropSelector { get => _dropSelector; set => _dropSelector = Cut(value, 2000); }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double DropX { get => _dropX; set => _dropX = Finite(value); }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double DropY { get => _dropY; set => _dropY = Finite(value); }
    /// <summary>The repeated item (card, row, list entry) the target belongs to and the text that tells that item apart
    /// (0.20.4); null when the target is not one of many alike items. Replay prefers it over position.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TargetItem? Item { get; set; }
    /// <summary>The named group the target is in (0.20.6): the fieldset, radiogroup or group around a radio button or
    /// checkbox, with its accessible name (a survey question). Optional; null when there is none. Replay scores it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TargetGroup? Group { get; set; }
}

/// <summary>An item identity: the CSS of the repeated containers, the CSS of the distinguishing text inside one ("" = the
/// container's own text), that text, and the CSS of the target inside the container ("" = the container itself).
/// The same meaning as the item= selector part (Services/TargetMatch.cs).</summary>
public sealed class TargetItem
{
    private static string Cut(string? value, int max) => value is null ? "" : value.Length <= max ? value : value[..max];
    private string _item = "", _key = "", _text = "", _target = "";
    public string Item { get => _item; set => _item = Cut(value, 2000); }
    public string Key { get => _key; set => _key = Cut(value, 500); }
    public string Text { get => _text; set => _text = Cut(value, 120); }
    public string Target { get => _target; set => _target = Cut(value, 2000); }
    /// <summary>The group the item is inside (0.20.6, optional): the question of a survey answer. Its containers are
    /// found first, and the item's containers inside them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TargetItemScope? Within { get; set; }
}

/// <summary>A named group around a target (0.20.6): its role (fieldset, radiogroup, group) and accessible name.</summary>
public sealed class QuestionMatch
{
    public string Pattern { get; set; } = "";
    /// <summary>Older recordings retained only the start of a question. Explicitly preserved by the editor.</summary>
    public bool Prefix { get; set; }
}

public sealed class TargetGroup
{
    private string _role = "", _name = "";
    public string Role { get => _role; set => _role = value is null ? "" : value.Length <= 40 ? value : value[..40]; }
    public string Name { get => _name; set => _name = value is null ? "" : value.Length <= 120 ? value : value[..120]; }
}

/// <summary>The group an item identity is scoped to (0.20.6): its containers, key and text, as in an item identity.</summary>
public sealed class TargetItemScope
{
    private static string Cut(string? value, int max) => value is null ? "" : value.Length <= max ? value : value[..max];
    private string _item = "", _key = "", _text = "";
    public string Item { get => _item; set => _item = Cut(value, 2000); }
    public string Key { get => _key; set => _key = Cut(value, 500); }
    /// <summary>A question can be longer than an item's caption.</summary>
    public string Text { get => _text; set => _text = Cut(value, 300); }
}

public sealed class TargetRegion
{
    private string _role = "", _name = "";
    public string Role { get => _role; set => _role = value is null ? "" : value.Length <= 40 ? value : value[..40]; }
    public string Name { get => _name; set => _name = value is null ? "" : value.Length <= 60 ? value : value[..60]; }
}

/// <summary>Stable workflow page alias and an ordered chain of iframe selectors.</summary>
public sealed class BrowserStepContext : ObservableModel
{
    private string _page = "main";
    public string Page { get => _page; set => Set(ref _page, value); }
    public List<string> Frames { get; set; } = new();
}

/// <summary>A required observation after an action; no matching evidence must never imply success.</summary>
public sealed class StepOutcome : ObservableModel
{
    private string _kind = "visible", _selector = "", _expected = "";
    private int _timeoutMs = 10000;
    public string Kind { get => _kind; set => Set(ref _kind, value); }
    /// <summary>Empty uses the action's target. URL outcomes do not use an element selector.</summary>
    public string Selector { get => _selector; set => Set(ref _selector, value); }
    public string Expected { get => _expected; set => Set(ref _expected, value); }
    public int TimeoutMs { get => _timeoutMs; set => Set(ref _timeoutMs, value); }
    /// <summary>Kind "response": the network response that must follow the action. Omitted from the file otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public NetworkExpectation? Network { get; set; }
}

/// <summary>
/// What a recorded page change was meant to reach, beyond its address (dynamic navigation). Recorded with navigation
/// checkpoints from 0.16.0 on; workflows without it keep their earlier matching rules unchanged.
/// </summary>
public sealed class NavigationIntent
{
    /// <summary>The destination page's title when it was recorded (redacted).</summary>
    public string Title { get; set; } = "";
    /// <summary>The destination's main heading (the first h1) when it was recorded (redacted).</summary>
    public string Heading { get; set; } = "";
    /// <summary>The name of the link or button that led there, when a click did.</summary>
    public string LinkText { get; set; } = "";
    /// <summary>Rules for parts of the address that may differ on a later visit (query values and path segments).</summary>
    public List<UrlPartRule> Parts { get; set; } = new();
    /// <summary>observed (recorded) or user (edited).</summary>
    public string Provenance { get; set; } = "observed";
}

/// <summary>How one part of a destination address is treated when it differs from the recording.</summary>
public sealed class UrlPartRule
{
    /// <summary>A query parameter name ("id"), or "path:N" for the N-th path segment (from 1).</summary>
    public string Name { get; set; } = "";
    /// <summary>auto (decided from evidence), mustMatch (a record or account identity: a difference stops the run),
    /// mayVary (session values, cache busters), ask (stop and ask before continuing).</summary>
    public string Rule { get; set; } = "auto";
}

/// <summary>
/// A response the page must receive after an action (Network &amp; Console Intelligence): which request, which statuses
/// count as success, and optionally a JSON value in its body. A completed HTTP response is not success by itself: an
/// error status, a GraphQL "errors" list or "success": false fails the check unless explicitly allowed.
/// </summary>
public sealed class NetworkExpectation
{
    /// <summary>Text the request's address contains ("/api/save"), or a wildcard pattern ("*/api/orders/*").</summary>
    public string UrlContains { get; set; } = "";
    /// <summary>GET, POST, … or empty for any method.</summary>
    public string Method { get; set; } = "";
    /// <summary>Accepted statuses: "2xx" (default), "200", "200-299", "200,201", "4xx" or "any".</summary>
    public string Status { get; set; } = "2xx";
    /// <summary>Optional JSON value to check in the response body ("data.order.state").</summary>
    public string JsonPath { get; set; } = "";
    /// <summary>The value JsonPath must have; empty: it must only exist.</summary>
    public string JsonExpected { get; set; } = "";
    /// <summary>Fail on an application error reported inside a successful response (GraphQL errors, "success": false).</summary>
    public bool RejectApplicationErrors { get; set; } = true;
}

/// <summary>
/// Browser and network context an action showed when it was recorded (0.20.0): the requests it started, as privacy-safe
/// signatures. Observed evidence that supplements the page's own state; it never proves by itself that an operation
/// succeeded. Values are cleaned when set, so a hand-edited or imported file cannot carry anything else.
/// </summary>
public sealed class StepSignals
{
    public const int MaxRequests = 4;
    private List<RequestSignature> _requests = new();
    public List<RequestSignature> Requests { get => _requests; set => _requests = (value ?? new()).Where(r => r is { Path.Length: > 0 }).Take(MaxRequests).ToList(); }
}

/// <summary>
/// One request an action started: method, type and an address pattern (no query, no fragment, identifiers as "*"; a
/// path alone for the page's own website, host and path for another one). Never a body, header, cookie or token.
/// </summary>
public sealed class RequestSignature
{
    private string _method = "GET", _path = "", _type = "fetch", _status = "", _redirect = "";
    private int _ms;
    public string Method { get => _method; set => _method = value is "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" ? value : "GET"; }
    /// <summary>"/api/settings", "/api/orders/*" or "api.example.com/v1/save".</summary>
    public string Path { get => _path; set => _path = Services.Observation.RecordingSignals.CleanPattern(value); }
    /// <summary>fetch (fetch and XMLHttpRequest) or document (a form post or page load).</summary>
    public string Type { get => _type; set => _type = value is "document" ? "document" : "fetch"; }
    /// <summary>How it ended when recorded: 2xx, 3xx, 4xx, 5xx, failed (no response), cancelled, blocked, or pending.</summary>
    public string Status { get => _status; set => _status = value is "2xx" or "3xx" or "4xx" or "5xx" or "failed" or "cancelled" or "blocked" or "pending" ? value : ""; }
    /// <summary>Where a redirect led (pattern as <see cref="Path"/>); empty without one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Redirect { get => _redirect; set => _redirect = Services.Observation.RecordingSignals.CleanPattern(value); }
    /// <summary>Milliseconds from the action to the answer when recorded (bounds the wait at replay).</summary>
    public int Ms { get => _ms; set => _ms = Math.Clamp(value, 0, 60000); }
    /// <summary>Replay waits for this request after the action (a change the page sent: POST, PUT, PATCH, DELETE).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Wait { get; set; }
    /// <summary>Sent by a frame or worker of the page rather than the page itself (informational).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Frame { get; set; }
}

public sealed class PointerPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public int T { get; set; }
}

public sealed class ReplayOptions
{
    public bool UseRecipeDefault { get; set; } = true;
    public bool IncludePreviousRecipeVersions { get; set; }
    public Services.Recipes.RecipeRunManifest? RecipeManifest { get; set; }
    public double TargetRuntimeSeconds { get; set; }
    [JsonIgnore] public Action<string>? ErrorObserved { get; set; }
    [JsonIgnore] public Action<string>? ErrorRecovered { get; set; }
    /// <summary>A continuation after a worker restart: steps before this one were completed and are not repeated.</summary>
    public string? ResumeAtStepId { get; set; }
    public Dictionary<string,string>? ResumeNestChoices { get; set; }
    public double Speed { get; set; } = 1;
    public int RepeatCount { get; set; } = 1;
    public bool UseWindowsCursor { get; set; } = true;
    /// <summary>With UseWindowsCursor: use the real mouse only while AutoWeaver is in front, browser input otherwise.</summary>
    public bool AdaptiveInput { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Visible runs only: when a step cannot find its element or its recorded page, pause for the user to
    /// repair the workflow instead of failing. Never saved with a queued request.
    /// </summary>
    [JsonIgnore] public bool PauseForRepair { get; set; }
    /// <summary>How long a paused run waits to be acknowledged before failing normally. Infinite by default.</summary>
    [JsonIgnore] public TimeSpan RepairAcknowledgeTimeout { get; set; } = Timeout.InfiniteTimeSpan;
}

public sealed record RunProgress(int Index, int Total, int Iteration, string Message);

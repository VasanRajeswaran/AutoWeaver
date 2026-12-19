using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed class WorkflowRunException(string message) : InvalidOperationException(message);

public sealed class BackgroundBrowserOptions
{
    public string ProfileDirectory { get; set; } = "";
    public string ProxyServer { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public string ArtifactsDirectory { get; set; } = "";
    public bool Headless { get; set; } = true;
    public bool CaptureTrace { get; set; }
    public bool ProfileSession { get; set; }
    public bool ReportCompletion { get; set; }
    public int ReportIteration { get; set; } = 1;
    public DateTimeOffset? ReportStarted { get; set; }
    public JobRunMetadata? ReportMetadata { get; set; }
    public string? ReportId { get; set; }
    /// <summary>The worker's log for this report (VPN lines included); without it the runner collects its own lines.</summary>
    public JobRunLog? ReportLog { get; set; }
    public Action? ReportFinalized { get; set; }
    /// <summary>Force runs: the current step, sent with each live preview.</summary>
    public Func<string?>? ReportStep { get; set; }
    public HostedModelClient? ModelClient { get; set; }
    /// <summary>AI Recovery Mode (scheduled runs only): the schedule's settings and the agent they name.</summary>
    public AiRecoverySettings? AiRecovery { get; set; }
    public AiAgent? AiAgent { get; set; }
    /// <summary>Checks only: a provider that answers locally.</summary>
    internal IAiProvider? AiProviderForTests { get; set; }
    public Action<IReadOnlyDictionary<string, string>>? CompletedVariables { get; set; }
    /// <summary>Scheduled runs: where to save the restart checkpoint (DPAPI-protected) before each direct page load.</summary>
    public string? CheckpointFile { get; set; }
    /// <summary>The request to keep in the checkpoint, so a continuation can be started after a restart.</summary>
    public BackgroundExecutionRequest? CheckpointRequest { get; set; }
}

/// <summary>One deterministic browser owner. Repairs may change a locator, never replay an action.</summary>
public sealed partial class PlaywrightWorkflowRunner
{
    // 0.20.0: a contenteditable field is compared by its normalised innerText. textContent drops the line breaks Chromium
    // stores as <div>/<br>, so a multi-line value never matched and the fill timed out (recorder fidelity check, scenario 08).
    // 0.20.6: the field is read where Playwright types. Fill retargets a label (or text inside one) to the label's control,
    // so a step whose target was the label typed into the input but was verified against the label's own text: an API fill
    // that was visibly in the field failed its check three times ("API fill verification failed").
    private const string ResolveFieldScript = "if (!e.matches('input,textarea,select') && !e.isContentEditable) { const l = e.closest('label'); if (l && l.control) e = l.control; }";
    // Normalize both sides only for contenteditable. Native value fields retain NBSPs and textarea trailing newlines.
    private const string FieldValueScript = @"(e, expected) => { " + ResolveFieldScript + @"
        const editable = !('value' in e) && e.isContentEditable;
        const normalize = s => s.replace(/\r/g, '').replace(/\u00a0/g, ' ').replace(/\n+$/, '');
        return { Actual: 'value' in e ? e.value : editable ? normalize(e.innerText) : e.textContent,
            Expected: editable ? normalize(expected) : expected, MaxLength: typeof e.maxLength === 'number' ? e.maxLength : -1 };
    }";
    private sealed class FieldValueObservation
    {
        public string? Actual { get; set; }
        public string Expected { get; set; } = "";
        public int MaxLength { get; set; } = -1;
        public bool Matches => Actual == Expected;
    }

    public event Action<string>? Log;
    private WindowsSignInMonitor.Reading? _signInBefore;
    public event Action<RunProgress>? Progress;
    private static readonly Regex Variables = new(@"\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}");
    private readonly Dictionary<string, IPage> _pages = new(StringComparer.Ordinal);
    /// <summary>Network &amp; Console Intelligence for this run: requests, responses, failures and page errors, linked to steps.</summary>
    public Services.Observation.ObservationHub Observations { get; } = new();
    private Services.Observation.PlaywrightObserver? _observer;
    private DateTimeOffset _actionStarted;
    private readonly Dictionary<string, TaskCompletionSource<IPage>> _popups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<IDownload>> _downloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<IPage> _armedPopupPages = new();
    private readonly HashSet<IPage> _armedDownloadPages = new();
    private readonly Dictionary<string, ILocator> _resolvedTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<IPage, (string Action, string Prompt)> _dialogs = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<object, Action> _unsubscribe = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> _evidence = new();
    private Dictionary<string, string> _variables = new(StringComparer.Ordinal);
    private string? _unexpectedDialog;
    private bool _privateRun;
    private string _artifacts = "";
    private int _running;
    private int _currentRepetition = 1;
    private readonly List<string> _trackedApiComments = new();
    private string? _stepInput;
    private Dictionary<string, string> _completedRunVariables = new(StringComparer.Ordinal);
    private WorkflowStep? _followingCheckpoint, _checkpointAnchor;
    private readonly Dictionary<IPage, long> _navigationEpochs = new(), _navigationBaselines = new();
    private string _stepStage = "preparation";

    /// <summary>Selects each randomized nest's member for a repetition. Tests can make this deterministic.</summary>
    public StepNests.Chooser NestChooser { get; set; } = StepNests.DefaultChooser;

    internal static bool RequiresPrivateRun(Workflow workflow, Recipes.RecipeRunManifest? manifest)
    {
        static bool Private(WorkflowStep s) => s.Enabled && (s.Sensitive || s.IsApiValue || s.Kind == "agent");
        return workflow.UseAiRecovery || workflow.Steps.Any(Private)
            || manifest is { MatchingEnabled: true } && manifest.Versions.Any(v => v.Recording.Steps.Any(Private));
    }

    public static void ValidateCapabilities(Workflow workflow)
    {
        WorkflowStore.Validate(workflow);
        if (!workflow.Steps.Any(s => s.Enabled)) throw new InvalidDataException("Add an enabled step before running.");
        var manual = workflow.Steps.FirstOrDefault(s => s.Enabled && s.Kind == "manual");
        if (manual != null) throw new InvalidDataException("Manual pause needs interactive replay. Use 'Sign in to profile' first for background authentication.");
        // Conditions that name deleted steps or groups are refused before the run starts.
        WorkflowLogic.RequireValidReferences(workflow);
    }

    public async Task RunAsync(Workflow workflow, ReplayOptions options, BackgroundBrowserOptions settings, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("This runner already owns a browser session.");
        BeginPauseScope();
        try
        {
            if (settings.ProfileSession) options.UseRecipeDefault = false;
            Recipes.RecipeRunPreparation.Prepare(workflow, options);
            RunCheckpoints.ValidateStart(workflow, options);
            if (settings.CheckpointRequest != null) settings.CheckpointRequest.Options.RecipeManifest = options.RecipeManifest;
            _evidence.Clear(); _unexpectedDialog = null;
            if (options.RepeatCount is < 1 or > 100) throw new InvalidDataException("Invalid replay count.");
            _signInBefore = WindowsSignInMonitor.Read();
            Ledger.Clear();
            var variables = new Dictionary<string, string>(options.Variables, StringComparer.Ordinal);
            try
            {
                for (var repetition = 1; repetition <= (settings.ProfileSession ? 1 : options.RepeatCount); repetition++)
                {
                    _currentRepetition = repetition;
                    _completedRunVariables.Clear();
                    await RunCoreAsync(workflow, new ReplayOptions { RepeatCount = 1, Speed = options.Speed,
                        UseWindowsCursor = false, UseRecipeDefault = options.UseRecipeDefault, RecipeManifest = options.RecipeManifest, IncludePreviousRecipeVersions = options.IncludePreviousRecipeVersions, TargetRuntimeSeconds = options.TargetRuntimeSeconds, ErrorObserved = options.ErrorObserved, ErrorRecovered = options.ErrorRecovered, Variables = new(variables, StringComparer.Ordinal), ResumeAtStepId = repetition == 1 ? options.ResumeAtStepId : null, ResumeNestChoices = repetition == 1 ? options.ResumeNestChoices : null }, settings, ct);
                    variables.Clear();
                    foreach (var pair in _completedRunVariables) variables[pair.Key] = pair.Value;
                }
            }
            finally { variables.Clear(); _completedRunVariables.Clear(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            BrowserCrashGuard.Trace("bg: run failed " + ex.GetType().Name);
            var failure = new WorkflowRunException(SafeFailure(ex));
            foreach (System.Collections.DictionaryEntry entry in ex.Data) failure.Data[entry.Key] = entry.Value;
            throw failure;
        }
        finally
        {
            BrowserCrashGuard.Trace("bg: outer finally");
            try
            {
                Observations.EndBrowserSession();
                var writer = _evidenceWriter;
                _evidenceWriter = null;
                _evidence.Clear();
                if (writer != null) { try { await writer.DisposeAsync(); } catch (IOException) { } }
                if (_signInBefore is { } signInBefore && WindowsSignInMonitor.Compare(signInBefore, WindowsSignInMonitor.Read(), $"the background run of '{workflow.Name}'") is { } signInWarning)
                    Log?.Invoke("WARNING: " + signInWarning);
            }
            finally
            {
                _signInBefore = null;
                try { EndPauseScope(); }
                finally { Volatile.Write(ref _running, 0); }
                BrowserCrashGuard.Trace("bg: run exit");
            }
        }
    }

    private Action<string>? _scheduledErrorObserved;
    private async Task RunCoreAsync(Workflow workflow, ReplayOptions options, BackgroundBrowserOptions settings, CancellationToken ct)
    {
        try { await RunSessionAsync(workflow, options, settings, ct); }
        finally
        {
            // A closed page or locator can root its entire context and transport.
            // Release after every repetition, even if startup or reporting failed.
            // The completed variables and the evidence file span repetitions.
            DetachPageHandlers();
            _observer = null; // RunSessionAsync owns the await using scope.
            _pages.Clear(); _mousePositions.Clear(); _aims.Clear(); _resolvedTargets.Clear();
            _navigationEpochs.Clear(); _navigationBaselines.Clear();
            _followingCheckpoint = _checkpointAnchor = null;
            _variables.Clear(); _vars = null; _executor = null; _model = null;
            _stepInput = _unexpectedDialog = null;
            _apiInputValues.Clear(); _trackedApiComments.Clear();
            _scheduledErrorObserved = null;
            ReleaseRecovery();
        }
    }

    private void DetachPageHandlers()
    {
        foreach (var unsubscribe in _unsubscribe.Values)
        {
            try { unsubscribe(); }
            catch (Exception ex) { BrowserCrashGuard.Trace("bg: detach failed " + ex.GetType().Name); }
        }
        _unsubscribe.Clear(); _dialogs.Clear(); _popups.Clear(); _downloads.Clear();
        _armedPopupPages.Clear(); _armedDownloadPages.Clear();
    }

    private async Task RunSessionAsync(Workflow workflow, ReplayOptions options, BackgroundBrowserOptions settings, CancellationToken ct)
    {
        Recipes.RecipeRunPreparation.Prepare(workflow, options);
        _scheduledErrorObserved = options.ErrorObserved;
        ct.ThrowIfCancellationRequested();
        if (!settings.ProfileSession) ValidateCapabilities(workflow); else WorkflowStore.Validate(workflow);
        if (options.RepeatCount is < 1 or > 100 || !double.IsFinite(options.Speed) || options.Speed is < .1 or > 10)
            throw new InvalidDataException("Invalid replay count or speed.");
        using var api = new ApiValueProvider(new Uri(settings.ProxyServer)); // Validates mandatory local gateway.
        if (!settings.ProfileSession) PrepareAiRecovery(settings, settings.ProxyServer);
        using var ownedModel = !settings.ProfileSession && settings.ModelClient == null && (workflow.UseAiRecovery || workflow.Steps.Any(s => s.Enabled && s.Kind == "agent"))
            ? new HostedModelClient(new HostedModelStore().Load(), new Uri(settings.ProxyServer)) : null;
        _model = settings.ModelClient ?? ownedModel;
        _aiCallsRemaining = _model?.MaximumCallsPerRun ?? 0; _useAiRecovery = workflow.UseAiRecovery; _aiMaxActions = workflow.AiMaxActions;
        _variables = new(options.Variables, StringComparer.Ordinal);
        _naturalScrolling = workflow.NaturalScrolling;
        // Tracing starts before the first step. It cannot be made private retroactively
        // when a side recipe introduces an API input or a sensitive field.
        _privateRun = RequiresPrivateRun(workflow, options.RecipeManifest) || _variables.Count > 0;
        if (!settings.ProfileSession && _privateRun && workflow.Steps.Any(s => s.Enabled && s.Kind == "screenshot"))
            throw new InvalidOperationException("Disable screenshot steps for background runs that use API, sensitive, runtime or AI inputs. No browser action has started.");
        _artifacts = Path.GetFullPath(settings.ArtifactsDirectory);
        Directory.CreateDirectory(_artifacts);
        Directory.CreateDirectory(settings.ProfileDirectory);
        using var profileLock = new FileStream(Path.Combine(settings.ProfileDirectory, "autoweaver.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await using var temporaryProfile = settings.ProfileSession ? null : new TemporaryProfileLease(Log);   // deleted last (PlaywrightWorkflowRunner.Cleanup.cs)
        var browserDirectory = temporaryProfile?.DirectoryPath ?? settings.ProfileDirectory;
        TemporaryBrowserProfile.SeedLocalState(browserDirectory);   // no blank-password sign-in attempt (account lockout)
        if (!settings.ProfileSession) Log?.Invoke("Starting with a new empty browser profile; previous cookies, cache and history are not loaded.");
        PrepareBackgroundLaunch(Log);
        // Do not abandon a launch task on cancellation: a late successful launch must be closed.
        BrowserCrashGuard.Trace("bg: creating Playwright");
        // Never Playwright's own Dispose here: it can block this (window) thread for minutes after a browser crash.
        // The driver and the browser it starts are tied to this process (kill-on-close job): nothing outlives the run or AutoWeaver.
        await using var session = await PlaywrightSession.StartAsync(killOnClose: true);
        if (!session.TiedToProcess) Log?.Invoke("WARNING: the background browser's processes could not be tied to AutoWeaver's lifetime (job object); they are still closed at the end of the run.");
        var playwright = session.Playwright;
        using var released = new Breadcrumb("bg: context released");   // disposed after the context block, before the session
        BrowserCrashGuard.Trace("bg: Playwright created");
        ct.ThrowIfCancellationRequested();
        var launchOptions = BackgroundLaunchOptions(settings.ProxyServer, settings.Headless && !settings.ProfileSession, settings.UserAgent);
        var viewport = settings.ProfileSession ? null : workflow.AdaptedViewport;
        if (viewport != null)
        {
            RecordedViewport.Validate(viewport);
            launchOptions.ViewportSize = new() { Width = viewport.Width, Height = viewport.Height };
            launchOptions.ScreenSize = new() { Width = viewport.Width, Height = viewport.Height };
            Log?.Invoke($"Adapt Viewport: using saved recording size {viewport.Width} × {viewport.Height}; independent of the server/RDP display.");
        }
        var context = await LaunchBackgroundContextAsync(playwright, browserDirectory, launchOptions, ct);
        // Stop starts the browser's close at once; the end of the run waits for that same close before the driver stops.
        await using (var closer = new ContextCloser(context, session))
        {
            BrowserCrashGuard.Trace("bg: in context");
            using var cancel = ct.Register(closer.Start);
            await RoutePracticeSiteAsync(context);
            BrowserCrashGuard.Trace("bg: routed; getting page");
            var main = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            BrowserCrashGuard.Trace("bg: page ready");
            _pages["main"] = main;
            await File.WriteAllTextAsync(Path.Combine(_artifacts, "environment.json"), JsonSerializer.Serialize(new
            {
                engine = EngineUpdateService.InstalledDescription, browserVersion = context.Browser?.Version,
                headless = settings.Headless && !settings.ProfileSession, processSessionId = Process.GetCurrentProcess().SessionId,
                userInteractive = Environment.UserInteractive, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                nativeIdentity = string.IsNullOrEmpty(settings.UserAgent), viewportEmulated = viewport != null, adaptedViewport = viewport
            }, new JsonSerializerOptions { WriteIndented = true }), ct);
            if (!settings.ProfileSession) RegisterPage(main);
            using var observerReleased = new Breadcrumb("bg: observer released");
            await using var observer = settings.ProfileSession ? null
                : await Services.Observation.PlaywrightObserver.AttachAsync(context, Observations, p => _pages.FirstOrDefault(kv => ReferenceEquals(kv.Value, p)).Key ?? "popup");
            _observer = observer;
            using var releasing = new Breadcrumb("bg: releasing observer and context");
            BrowserCrashGuard.Trace("bg: observer attached");
            // This run's own sensitive values (sensitive inputs, runtime variables) are masked wherever they appear.
            foreach (var secret in _variables.Values.Concat(workflow.Steps.Where(s => s.Sensitive).Select(s => s.Value))) Observations.AddRunSecret(secret);
            var trace = settings.CaptureTrace && !_privateRun && !settings.ProfileSession;
            if (trace) await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = false });
            if (settings.CaptureTrace && _privateRun) Log?.Invoke("Trace disabled: this workflow uses API inputs, sensitive inputs or runtime variables.");
            var reportSettings = settings.ReportCompletion && !settings.ProfileSession ? JobReporting.Begin(settings.ReportMetadata?.RunMode ?? "background") : null;
            var reportStarted = settings.ReportStarted ?? DateTimeOffset.UtcNow;
            var reportId = settings.ReportId ?? await JobReporting.StartAsync(reportSettings, workflow.Name, settings.ReportIteration, reportStarted, settings.ReportMetadata);
            var reportSucceeded = false;
            _trackedApiComments.Clear();
            var reportMetadata = (settings.ReportMetadata ?? new JobRunMetadata { RunMode = "background" }) with { UserAgent = await main.EvaluateAsync<string>("navigator.userAgent"), BrowserVersion = context.Browser?.Version ?? "" };
            BrowserCrashGuard.Trace("bg: user agent read");
            IPage livePage = main;
            PrepareLogic(workflow, context, () => livePage, settings.ProxyServer, options.Speed);
            var liveScreenshots = JobReporting.StartLive(reportSettings, reportId, workflow.Name, reportStarted,
                () => livePage.ScreenshotAsync(new() { Type = ScreenshotType.Png, Timeout = 2500 }), ct, settings.ReportStep);
            int reportCompletedSteps = 0;
            int? reportFailedStep = null;
            string? reportFailedAction = null;
            string? reportError = null;
            var reportSteps = new List<JobStepResult>();
            // A return builds fresh objects. Hold alternatives until run end in
            // case a deferred choice picks a different member on the live page.
            var alternatives = new Dictionary<(string? Revision, string Step), JobStepResult>();
            var reported = new HashSet<(string? Revision, string Step)>();
            var reportingRecipe = options.RecipeManifest?.Versions.Single(v => v.Latest && v.RecipeId == options.RecipeManifest.DefaultRecipeId);
            var runLog = settings.ReportLog ?? (reportSettings != null ? new JobRunLog() : null);
            Action<string>? ownLog = settings.ReportLog == null && runLog != null ? runLog.Add : null;
            if (ownLog != null) Log += ownLog;
            Task CaptureStep(WorkflowStep step, string phase) => JobReporting.CaptureStepAsync(reportSettings, reportId, workflow.Name,
                settings.ReportIteration, reportStarted, workflow.Steps.IndexOf(step) + 1, step.Sensitive ? "Sensitive field" : step.Label,
                step.Kind, phase, () => livePage.ScreenshotAsync(new() { Type = ScreenshotType.Png, Timeout = 2500 }), ct, reportingRecipe, step.Id);
            void Record(int iteration, WorkflowStep step, string status, DateTimeOffset? started = null, string? error = null)
            {
                reported.Add((reportingRecipe?.RevisionId, step.Id));
                reportSteps.Add(new(iteration, workflow.Steps.IndexOf(step) + 1, step.Sensitive ? "Sensitive field" : step.Label,
                    step.Kind, status, started is { } at ? JobStepResult.Elapsed(at) : null, JobStepResult.Trim(error))
                { RecipeId = reportingRecipe?.RecipeId, RecipeRevision = reportingRecipe?.RevisionId, RecipeName = reportingRecipe?.Name, StepId = reportingRecipe == null ? null : step.Id });
                if (status != "Not run") Observations.StepEnded("background", step.Id, step.Sensitive ? "Sensitive field" : step.Label, step.Kind, status, error ?? "");
            }
            void RememberAlternatives()
            {
                if (workflow.Nests.Count == 0 || settings.ProfileSession) return;
                for (var i = 0; i < workflow.Steps.Count; i++)
                {
                    var member = workflow.Steps[i];
                    if (!member.Enabled || member.NestId.Length == 0 || member.Status != "Not chosen this run") continue;
                    var key = (reportingRecipe?.RevisionId, member.Id);
                    alternatives[key] = new(_currentRepetition, i + 1, member.Sensitive ? "Sensitive field" : member.Label,
                        member.Kind, "Not chosen", null, null)
                    { RecipeId = reportingRecipe?.RecipeId, RecipeRevision = reportingRecipe?.RevisionId,
                        RecipeName = reportingRecipe?.Name, StepId = reportingRecipe == null ? null : member.Id };
                }
            }
            try
            {
                if (settings.ProfileSession)
                {
                    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    context.Close += (_, _) => closed.TrySetResult();
                    void WatchPage(IPage openPage) => openPage.Close += (_, _) =>
                    { if (context.Pages.All(p => p.IsClosed)) closed.TrySetResult(); };
                    foreach (var openPage in context.Pages) WatchPage(openPage);
                    context.Page += (_, openPage) => WatchPage(openPage);
                    await LoadPageAsync(main, Resolve(workflow.StartUrl), 30000, ct);
                    Log?.Invoke("Profile browser open. Sign in, then close its windows or cancel this session to return the worker to the queue.");
                    await closed.Task.WaitAsync(ct);
                    return;
                }
                for (var iteration = _currentRepetition; iteration < _currentRepetition + options.RepeatCount; iteration++)
                {
                    // Randomized nests: exactly one enabled member of each nest runs in this repetition.
                    var recipes = options.RecipeManifest is { MatchingEnabled: true } manifest ? new Recipes.RecipeRecoveryCoordinator(manifest) : null;
                    var availableNests = recipes?.CurrentPlan.Available ?? new AvailableNestSelection();
                using var recipeStatistics = new Recipes.RecipeRunStatistics(workflow, options.RecipeManifest, recipes, m => Log?.Invoke(m));
                var pacer = new WorkflowPacer(options.TargetRuntimeSeconds);
                    var straightChoices = new Dictionary<string,string>(options.ResumeNestChoices ?? new(), StringComparer.OrdinalIgnoreCase);
                    WorkflowStep[] PlanRecipe() => StepNests.Plan(workflow, workflow.Steps, NestChooser, (nest, pick, members) =>
                    {
                        if (nest.ChooseAvailable) { Log?.Invoke($"{nest.Name}: will choose from available options when its question is reached."); return; }
                        foreach (var member in members) if (!ReferenceEquals(member, pick)) member.Status = "Not chosen this run";
                        _evidence.Add(new { iteration, nest = nest.Id, nestMode = nest.Mode, chosen = pick.Id, members = members.Count });
                    }, retained: recipes?.CurrentPlan.Choices ?? straightChoices);
                    var steps = PlanRecipe();
                    if (iteration > 1)
                    {
                        foreach (var extra in _pages.Where(p => p.Key != "main").Select(p => p.Value).Distinct().ToArray()) await extra.CloseAsync();
                        foreach (var alias in _pages.Keys.Where(k => k != "main").ToArray()) _pages.Remove(alias);
                    }
                    _resolvedTargets.Clear(); _aims.Clear();
                    // Every repetition (and every retry, which builds a new runner) moves, scrolls and types in its own style.
                    _rhythm = new InputRhythm();
                    Log?.Invoke(_rhythm.Describe());
                    // A recorded initial navigate already opens this page. Visiting twice can repeat site effects.
                    var startPosition = 0;
                    if (options.ResumeAtStepId is { } resumeAt)
                    {
                        startPosition = Array.FindIndex(steps,s => s.Id == resumeAt);
                        if (startPosition <= 0) throw new InvalidDataException("Restart checkpoint is no longer in the execution plan.");
                        for (var done = 0; done < startPosition; done++)
                        {
                            steps[done].Status = "Done before the restart";
                            Record(iteration, steps[done], "Skipped", null, "Completed before the worker restarted.");
                        }
                        Log?.Invoke($"Continuing after a worker restart at step {startPosition+1} (a page load).");
                    }
                    else if (steps[0] is not { Kind: "navigate", Value: not "checkpoint" } || steps[0].Context.Page != "main")
                        await LoadPageAsync(main, Resolve(workflow.StartUrl), 30000, ct);
                    // Workflows with conditions or called groups follow the shared flow controller (identical in both
                    // engines); all others run their steps in order, exactly as before.
                    var flow = WorkflowLogic.UsesFlow(workflow) ? new WorkflowFlow(workflow, () => steps) : null;
                    var repetition = iteration;
                    if (flow != null) flow.Skipped += (skipped, why) =>
                    {
                        skipped.Status = why == "condition" ? "Skipped by a condition" : "Not called";
                        Record(repetition, skipped, "Skipped", null, why == "condition" ? "Skipped by a condition." : "Group runs only when called.");
                        if (why == "condition") Log?.Invoke($"  Skipped '{skipped.Label}' (condition).");
                    };
                    for (var position = startPosition; ; position++)
                    {
                        var step = flow != null ? flow.Next() : position < steps.Length ? steps[position] : null;
                        if (step == null)
                        {
                            if (recipes?.HasReturn == true && await recipes.ReturnAsync(t => CaptureRecipePageAsync(livePage, t), (s,t) => ProbeRecipeTargetAsync(livePage,s,t), Resolve, m => Log?.Invoke(m), ct, probeBatch: (steps, t) => ProbeRecipeTargetsAsync(livePage, steps, t)) is { } returning)
                            {
                                RememberAlternatives();
                                reportingRecipe = returning.Version; returning.Version.Recording.ApplyTo(workflow);
                                steps = PlanRecipe();
                                var resume = workflow.Steps[returning.Index];
                                position = Array.FindIndex(steps, s => s.Id == resume.Id || resume.NestId.Length > 0 && s.NestId == resume.NestId) - 1;
                                if (position < -1) throw new InvalidOperationException("Side recipe return target is not in the execution plan.");
                                availableNests = recipes.CurrentPlan.Available; _resolvedTargets.Clear(); _aims.Clear();
                                continue;
                            }
                            break;
                        }
                        var index = Array.IndexOf(steps, step);
                        ct.ThrowIfCancellationRequested(); CheckDialogs();
                        var remainingSteps = (flow != null ? flow.Upcoming().Skip(1) : steps.Skip(index + 1)).ToArray();
                        var following = remainingSteps.Where(s => s.Kind != "wait").ToArray();
                        _followingCheckpoint = following.FirstOrDefault() is { Kind: "navigate", Value: "checkpoint" } checkpoint
                            && checkpoint.Context.Page == step.Context.Page ? checkpoint : null;
                        _checkpointAnchor = following.Skip(_followingCheckpoint == null ? 0 : 1).FirstOrDefault(s => s.Kind is not ("move" or "scroll"));
                        if (settings.CheckpointFile != null && settings.CheckpointRequest != null && flow == null && iteration == 1 && step is { Kind: "navigate" } && step.Value != "checkpoint" && index > 0)
                            RunCheckpoints.Save(settings.CheckpointFile, settings.CheckpointRequest, step, index, _variables, _vars, straightChoices);
                        if (_replacedByRecovery.Remove(step))
                        {
                            options.ErrorRecovered?.Invoke(step.Id);
                            step.Status = "Replaced by AI Recovery";
                            Record(iteration, step, "Skipped", null, "AI Recovery already did this step's work.");
                            Log?.Invoke($"  '{step.Label}': replaced by the AI Recovery actions (its page is already shown).");
                            flow?.Complete(step);
                            continue;
                        }
                        // Pause/Resume (PlaywrightWorkflowRunner.Pause.cs): the previous step has finished; this one has not begun.
                        // The execution plan collapses nests. User-facing numbers refer to the
                        // saved recipe, even if recovery replaces the workflow before finally.
                        var sourceNumber = workflow.Steps.IndexOf(step) + 1;
                        await WaitAtStepBoundaryAsync(step, sourceNumber, ct);
                        CheckDialogs();
                        if (_pages.TryGetValue(step.Context.Page, out var stepPage) && !stepPage.IsClosed) livePage = stepPage;
                        if (step is not { Kind: "navigate", Value: "checkpoint" } && step.Kind != "wait")
                            _navigationBaselines[livePage] = _navigationEpochs.GetValueOrDefault(livePage);
                        _stepStage = "pre-action delay";
                        step.Status = "Running";
                        Progress?.Invoke(new(index, steps.Length, iteration, step.Kind));
                        Recipes.RecipeContinuation? matchedRecipe = null;
                        async Task<bool> MatchRecipeAsync()
                        {
                            if (recipes == null || flow != null) return false;
                            matchedRecipe = await recipes.FindAsync(t => CaptureRecipePageAsync(livePage, t),
                                (s,t) => ProbeRecipeTargetAsync(livePage, s, t), Resolve, m => Log?.Invoke(m), ct,
                                failedIndex: workflow.Steps.IndexOf(step), executing: workflow,
                                probeBatch: (batch,t) => ProbeRecipeTargetsAsync(livePage, batch, t));
                            return matchedRecipe != null;
                        }
                        var actionIdentity = reportingRecipe?.RevisionId + ":" + step.Id;
                        var started = DateTimeOffset.UtcNow;
                        try
                        {
                            _stepStage = "target lookup";
                            step = await availableNests.ResolveAsync(workflow, step, (members, token) => ProbeAvailableNestAsync(livePage, members, token), NestChooser, m => Log?.Invoke(m), ct);
                            if (!ReferenceEquals(steps[index], step)) sourceNumber = workflow.Steps.IndexOf(step) + 1;
                            steps[index] = step;
                            actionIdentity = reportingRecipe?.RevisionId + ":" + step.Id;
                            if (recipes != null && AvailableNestSelection.Applies(workflow, step))
                                recipes.CurrentPlan.Choices[step.NestId] = step.Id;
                            _stepStage = "pre-action delay";
                            await pacer.BeforeAsync(step, remainingSteps, m => Log?.Invoke(m), ct, options.Speed);
                            // Recorded DelayMs belongs before this action, matching interactive replay and exports.
                            if (step.Kind != "wait") await Task.Delay((int)(_rhythm.BeforeAction(step.DelayMs) / options.Speed), ct);
                            await CaptureStep(step, "Before");
                            if (recipes != null) await recipes.VerifyContinuationAsync(t => CaptureRecipePageAsync(livePage,t), (s,t) => ProbeRecipeTargetAsync(livePage,s,t), ct);
                            if(recipes!=null)await recipes.VerifyStagedActionAsync(step,t=>CaptureRecipePageAsync(livePage,t),(s,t)=>ProbeRecipeTargetAsync(livePage,s,t),ct);
                            if (recipes != null) await recipes.ObserveBeforeAsync(t => CaptureRecipePageAsync(livePage, t, false), ct);
                            // A restart must not resume before an action that may change something: the checkpoint (the
                            // last page load) is dropped as such a step begins; the next page load makes a new one.
                            if (settings.CheckpointFile != null && ActionSafety.MayCommit(step)) RunCheckpoints.InvalidateBeforeAction(settings.CheckpointFile);
                            _actionStarted = Observations.Now();
                            var consoleSince = Observations.LastSeq;
                            Observations.BeginAction(step.Id, step.Sensitive ? "Sensitive field" : step.Label, step.Kind);
                            await ExecuteWithRecoveryAsync(workflow, livePage, step, following, api, ct, options.Speed,
                                _aiRecovery != null && recipes != null && flow == null ? MatchRecipeAsync : null);
                            if (step.Status is "Replaced by AI Recovery" or "Skipped after AI Recovery")
                            {
                                options.ErrorRecovered?.Invoke(step.Id);
                                // Not "Passed": the recorded action did not run; the report says what happened instead.
                                Record(iteration, step, "Skipped", started, step.Status + ".");
                                flow?.Complete(step);
                                continue;
                            }
                            CheckDialogs();
                            if (step.Outcome != null) await VerifyOutcomeWithRecoveryAsync(workflow, livePage, step, following, api, ct, options.Speed);
                            if (step.Signals != null) { _stepStage = "recorded request check"; await Services.Observation.RecordingSignals.VerifyAsync(Observations, step, _actionStarted, m => Log?.Invoke(m), Services.Observation.PlaywrightObserver.Engine, ct); }   // recording signals
                            if (workflow.ConsolePolicy is { } consolePolicy)
                            {
                                _stepStage = "page-error policy";
                                if (_observer != null && !livePage.IsClosed) await _observer.CollectPageErrorsAsync(livePage);
                                var (stop, warnings) = consolePolicy.Evaluate(Observations.ConsoleEntries(), consoleSince);
                                foreach (var warning in warnings.Take(5)) Log?.Invoke("Warning: the page reported an error during this step: " + warning.Text.Split('\n')[0]);
                                if (stop != null) throw new InvalidOperationException(Services.Observation.ConsolePolicy.Explain(stop));
                            }
                            step.Status = "Passed";
                            if (recipes != null)
                            {
                                Recipes.RecipeTargetState? state = null;
                                if (step.Kind is "fill" or "type" or "select" or "check" or "uncheck")
                                    try { state = await ProbeRecipeTargetAsync(livePage, step, ct); } catch (Exception) when (!ct.IsCancellationRequested) { /* Redirected fields cannot be reconciled on this page. */ }
                                recipes.Completed(step, state);
                            }
                            options.ErrorRecovered?.Invoke(step.Id);
                            reportCompletedSteps++;
                            Record(iteration, step, "Passed", started);
                            await CaptureStep(step, "After");
                            _evidence.Add(new { index, iteration, step.Id, step.Kind, status = "Passed", started, finished = DateTimeOffset.UtcNow });
                        }
                        catch (Exception ex) when (step.Kind == "move" && step.Optional && ex is System.TimeoutException && !ct.IsCancellationRequested)
                        {
                            step.Status = "Skipped optional hover";
                            Record(iteration, step, "Skipped", started, "Optional hover was unavailable.");
                            _evidence.Add(new { index, iteration, step.Id, step.Kind, status = "Skipped", started });
                        }
                        catch (Exception) when (ct.IsCancellationRequested)
                        {
                            step.Status = "Stopped";
                            Record(iteration, step, "Stopped", started);
                            _evidence.Add(new { index, iteration, step.Id, step.Kind, status = "Stopped", started });
                            throw new OperationCanceledException(ct);
                        }
                        catch (Exception ex)
                        {
                            if (recipes != null && flow == null && Recipes.RecipeRecoveryCoordinator.IsMismatch(ex, _stepStage))
                            {
                                if (matchedRecipe == null) await MatchRecipeAsync();
                                if (matchedRecipe is { } continuation)
                                {
                                    Record(iteration, step, "Replaced by recipe", started, continuation.Description);
                                    if (TestIsolation.Active && RecipeBoundaryForTests != null) await RecipeBoundaryForTests(livePage);
                                    RememberAlternatives();
                                    reportingRecipe = continuation.Version;
                                    continuation.Version.Recording.ApplyTo(workflow);
                                    foreach (var field in workflow.Steps.Where(s => s.Sensitive)) Observations.AddRunSecret(field.Value);
                                    if (_executor == null) PrepareLogic(workflow, context, () => livePage, settings.ProxyServer, options.Speed);
                                    steps = PlanRecipe();
                                    var nextEntry = workflow.Steps[continuation.Index];
                                    var nextPosition = Array.FindIndex(steps, s => s.Id == nextEntry.Id || nextEntry.NestId.Length > 0 && s.NestId == nextEntry.NestId);
                                    if (nextPosition < 0) throw new InvalidOperationException("The recipe continuation is not in the execution plan.");
                                    position = nextPosition - 1;
                                    availableNests = recipes.CurrentPlan.Available; _resolvedTargets.Clear(); _aims.Clear();
                                    options.ErrorRecovered?.Invoke(step.Id);
                                    continue;
                                }
                            }
                            options.ErrorObserved?.Invoke(step.Id);
                            BrowserCrashGuard.Trace("bg: step failed " + ex.GetType().Name + " at " + string.Join(" / ", (ex.StackTrace ?? "").Split('\n').Take(4).Select(l => l.Trim())));   // where it failed (test traces only; no values)
                            step.Status = "Failed";
                            await CaptureStep(step, "Failed");
                            BrowserCrashGuard.Trace("bg: failure captured");
                            reportFailedStep = workflow.Steps.IndexOf(step) + 1; reportFailedAction = step.Kind;
                            // Marked so the studio can offer a repair when someone next opens it.
                            var reason = (RepairPlanner.IsWebsiteChange(_stepStage, ex) ? RepairPlanner.WebsiteChangedMessage + " " : "") + SafeFailure(ex) + " Stage: " + _stepStage + ".";
                            if (step is { Kind: "navigate", Value: "checkpoint" } && WorkflowLogic.MisplacedNavigationWaits(workflow.Steps).FirstOrDefault(m => ReferenceEquals(workflow.Steps[m.StepIndex], step)) is { } misplaced)
                                reason += " Likely cause: " + misplaced.Message;
                            if (reportingRecipe != null)
                                reason += $" Recipe '{reportingRecipe.Name}' v{reportingRecipe.Number}.";
                            Record(iteration, step, "Failed", started, reason);
                            reportError = $"Step {workflow.Steps.IndexOf(step) + 1} ({step.Kind}) failed: {reason}";
                            // The rest of this repetition never ran.
                            foreach (var rest in steps.Skip(index + 1)) Record(iteration, rest, "Not run");
                            // Network & Console Intelligence: what the page and the server did in response (observed evidence only).
                            object? network = null;
                            try
                            {
                                if (_observer != null) await _observer.CollectPageErrorsAsync(livePage);
                                await Observations.EnrichAsync(step.Id, CancellationToken.None);
                                var performed = _stepStage is "required outcome" or "fill value verification" or "auto-submit navigation verification";
                                if (Services.Observation.FailureDiagnosis.Explain(step, Observations, performed) is { } diagnosis)
                                {
                                    reason += " " + diagnosis.Summary;
                                    reportError = $"Step {workflow.Steps.IndexOf(step) + 1} ({step.Kind}) failed: {reason}";
                                    Log?.Invoke("Diagnosis: " + diagnosis.Summary);
                                    foreach (var line in diagnosis.Evidence) Log?.Invoke("  evidence: " + line);
                                    network = new { diagnosis = diagnosis.Summary, diagnosis.Certainty, evidence = diagnosis.Evidence };
                                }
                            }
                            catch (Exception) { /* the diagnosis is additional; the failure stands without it */ }
                            Log?.Invoke(reportError);
                            BrowserCrashGuard.Trace("bg: diagnosed");
                            var observation = await ObserveFailureAsync(livePage, step);
                            BrowserCrashGuard.Trace("bg: observed");
                            _evidence.Add(new { index, iteration, step.Id, step.Kind, status = "Failed", reason, stage = _stepStage, observation, network, diagnostic = ex.GetType().Name + "\n" + ex.StackTrace, started });
                            var failure = new InvalidOperationException($"Step {workflow.Steps.IndexOf(step) + 1} ({step.Kind}) failed: {reason}", ex);
                            failure.Data["WorkflowStep"] = workflow.Steps.IndexOf(step) + 1;
                            failure.Data["WorkflowAction"] = step.Kind;
                            failure.Data["WorkflowStage"] = _stepStage;
                            throw failure;
                        }
                        finally
                        {
                            // Not after Stop: the page is closing, and reading it could only delay the stop.
                            if (_observer != null && !livePage.IsClosed && !ct.IsCancellationRequested) await _observer.CollectPageErrorsAsync(livePage);
                            Observations.EndAction();
                            var acted = _stepStage is not ("pre-action delay" or "target lookup" or "pointer positioning" or "input preparation");
                            if (Ledger.Assess(step, sourceNumber, Observations, acted, actionIdentity) is { } committed)
                            {
                                Log?.Invoke($"  Step {sourceNumber} {committed.Evidence}: if this run fails later it is not repeated automatically.");
                                // A restart must not resume at or before it either (a page load that itself sent the order).
                                RunCheckpoints.InvalidateBeforeAction(settings.CheckpointFile);
                            }
                            _resolvedTargets.Clear();
                            _aims.Clear();
                            _stepInput = null; await SaveEvidenceAsync();
                            BrowserCrashGuard.Trace("bg: step finally done");
                        }
                        if (flow != null)
                        {
                            flow.Complete(step);
                            if (_executor?.TakeBranch() is { } branch) Log?.Invoke("  → " + _executor.ApplyBranch(flow, branch, step));
                            if (flow.Stopped) { Log?.Invoke("Workflow stopped successfully by a condition" + (flow.StopReason.Length > 0 ? ": " + flow.StopReason : ".")); break; }
                        }
                    }
                    if (_popups.Count > 0 || _downloads.Count > 0 || _dialogs.Count > 0)
                        throw new InvalidOperationException("An armed popup, download or dialog was not completed. Add its wait step or trigger.");
                    recipeStatistics.Succeeded = true;
                }
                _completedRunVariables = new(_variables, StringComparer.Ordinal);
                settings.CompletedVariables?.Invoke(new Dictionary<string, string>(_variables, StringComparer.Ordinal));
                reportSucceeded = true;
            }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (Exception ex) { reportError ??= SafeFailure(ex); throw; }
            finally
            {
                if (_executor?.ConditionSummary() is { Count: > 0 } conditionSummary) foreach (var line in conditionSummary) Log?.Invoke(line);
                if (ownLog != null) Log -= ownLog;
                BrowserCrashGuard.Trace("bg: run finally");
                RememberAlternatives();
                foreach (var (key, row) in alternatives)
                    if (!reported.Contains(key)) reportSteps.Add(row);
                if (TestIsolation.Active) RecipeReportForTests?.Invoke(reportSteps);
                if (liveScreenshots != null) await liveScreenshots.DisposeAsync();
                await JobReporting.CompleteAsync(reportSettings, workflow.Name, settings.ReportIteration, reportStarted,
                    reportSucceeded ? "success" : ct.IsCancellationRequested ? "cancelled" : "failed",
                    // After Stop the browser is closing: no final screenshot is waited for (the report says it is unavailable).
                    () => ct.IsCancellationRequested ? Task.FromCanceled<byte[]>(ct) : livePage.ScreenshotAsync(new() { Type = ScreenshotType.Png, Timeout = 10000 }), Log,
                    reportMetadata with { Comments = string.Join("\n", _trackedApiComments), CompletedSteps = reportCompletedSteps, FailedStep = reportFailedStep, FailedAction = reportFailedAction,
                        Steps = reportSteps, RunLog = runLog?.Text ?? "", Error = reportError }, reportId);
                _trackedApiComments.Clear();
                _apiInputValues.Clear();
                BrowserCrashGuard.Trace("bg: reported");
                settings.ReportFinalized?.Invoke();
                DetachPageHandlers();
                _variables.Clear(); _vars = null; _executor = null;
                if (trace) { try { await context.Tracing.StopAsync(new() { Path = Path.Combine(_artifacts, "trace.zip") }); } catch (PlaywrightException) { } }
                // Network & Console Intelligence evidence (redacted when recorded; bounded by the hub).
                try
                {
                    if (!settings.ProfileSession)
                        await File.WriteAllTextAsync(Path.Combine(_artifacts, "network.json"), JsonSerializer.Serialize(new
                        {
                            requests = Observations.Requests(), console = Observations.ConsoleEntries(),
                            dropped = new { requests = Observations.DroppedRequests, console = Observations.DroppedConsole }, capabilities = Observations.Capabilities
                        }, new JsonSerializerOptions { WriteIndented = false, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
                    if (!settings.ProfileSession)
                    {
                        // The unified timeline and a sanitised HAR (no headers, cookies or bodies), both from the redacted hub.
                        await File.WriteAllTextAsync(Path.Combine(_artifacts, "timeline.txt"), Services.Observation.ExecutionTimeline.ToText(Services.Observation.ExecutionTimeline.Build(Observations)));
                        await File.WriteAllTextAsync(Path.Combine(_artifacts, "network.har"), Services.Observation.HarExport.Build(Observations.Requests(), typeof(PlaywrightWorkflowRunner).Assembly.GetName().Version?.ToString(3) ?? ""));
                    }
                }
                catch (Exception) { }
                BrowserCrashGuard.Trace("bg: run finally done");
            }
        }
    }

    /// <summary>
    /// A verified left click. The press is held briefly (like a person), and pages move and re-render, so where the
    /// press and release landed and where the click event went are recorded (capture-phase listeners) and judged:
    /// <list type="bullet">
    /// <item>the click reached the target (or the element that now matches it): done;</item>
    /// <item>the page acted on the press or release and removed its own button (no click followed): done, never pressed again;</item>
    /// <item>the button was replaced between press and release (the browser sends that click to a parent or nowhere):
    /// the press was lost, so it is made again on the current element;</item>
    /// <item>the press landed on a different element (the page moved under the pointer): it is made again on the target.</item>
    /// </list>
    /// A second press is never made after the step's page sent an order-like request (it may have counted), and at most
    /// two more presses are made. Found by the step fault matrix (hydration, layout shifts).
    /// </summary>
    private async Task ClickGuardedAsync(ILocator target, WorkflowStep step)
    {
        for (var press = 1; ; press++)
        {
            IJSHandle? probe = null;
            var position = press == 1 ? AimOf(target) : null;
            if (position != null)
            {
                var point = await target.EvaluateAsync<double[]?>(PointerHitPoint.Choose,
                    new[] { .5, .5, position.X, position.Y });
                position = point is { Length: 4 } ? new Position { X = (float)point[2], Y = (float)point[3] } : null;
            }
            try
            {
                probe = await target.EvaluateHandleAsync(@"el => {
                    const rec = { el, down: null, up: null, click: null, fired: false };
                    // The event's composed path, not e.target: seen from the document, an event inside a shadow root is
                    // retargeted to its host (judging by e.target failed every click inside shadow DOM).
                    const on = (type, e) => { const path = e.composedPath(); if (type === 'click') { if (!rec.fired) { rec.fired = true; rec.click = path; } } else if (!rec[type]) rec[type] = path; };
                    const handlers = { down: e => on('down', e), up: e => on('up', e), click: e => on('click', e) };
                    document.addEventListener('mousedown', handlers.down, true);
                    document.addEventListener('mouseup', handlers.up, true);
                    document.addEventListener('click', handlers.click, true);
                    rec.off = () => { document.removeEventListener('mousedown', handlers.down, true); document.removeEventListener('mouseup', handlers.up, true); document.removeEventListener('click', handlers.click, true); };
                    return rec; }");
            }
            catch (PlaywrightException) { }
            Interlocked.Increment(ref _pressesDispatched);   // counted before the click (AI Mode's "not pressed" signal)
            string? verdict = null;
            try
            {
                try { await target.ClickAsync(new() { Delay = _rhythm.PressHold(), Position = position }); }
                catch (System.TimeoutException error) { throw new ClickTimeoutException(error); }
                if (probe == null) return;
                try
                {
                    verdict = await target.EvaluateAsync<string>(@"(current, rec) => {
                    rec.off();
                    // A path is on the target when it passes through the pressed element or the one now matching the target.
                    const onTarget = path => Array.isArray(path) && (path.includes(rec.el) || path.includes(current));
                    if (rec.fired && onTarget(rec.click)) return 'reached';
                    if (rec.down && !onTarget(rec.down)) return 'stray';
                    if (rec.down && rec.up && !rec.up.includes(rec.down[0]) && !rec.el.isConnected) return 'swapped';
                    // Pressed on the target, released elsewhere while the target is still there: the page moved it.
                    if (rec.down && rec.up && !onTarget(rec.up) && rec.el.isConnected) return 'stray';
                    return 'acted'; }", probe, new() { Timeout = 1500 });
                }
                catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { return; }
            }
            finally
            {
                // On timeout or removal, the old locator may no longer resolve. The handle
                // still owns the event listeners in the original document, even in a frame.
                if (probe != null)
                {
                    if (verdict == null)
                        try { await probe.EvaluateAsync("rec => rec.off()"); } catch (PlaywrightException) { }
                    try { await probe.DisposeAsync(); } catch (PlaywrightException) { }
                }
            }
            if (verdict is "reached" or "acted") return;
            if (Observations.RequestsFor(step.Id).FirstOrDefault(ActionSafety.IsStateChanging) is { } sent)
            {
                Log?.Invoke($"'{step.Label}': the press was not confirmed on the button, but the page sent {sent.Method} {sent.Url}: it acted, so the button is not pressed again.");
                return;
            }
            if (press >= 3) throw new InvalidOperationException($"The click never reached its target in 3 presses (the page kept {(verdict == "stray" ? "moving it" : "replacing it")}). Nothing was sent; the step stopped.");
            Log?.Invoke(verdict == "stray"
                ? $"'{step.Label}': the page moved while the pointer pressed, so the press landed beside the target; nothing was sent, so it is pressed again on the target."
                : $"'{step.Label}': the page replaced the element while it was being pressed, so the page never received the click; it is pressed once more on the current element.");
            await Task.Delay(150);
        }
    }

    /// <summary>This run's actions that may not be repeated automatically (see <see cref="ActionSafety"/>).</summary>
    public ActionLedger Ledger { get; } = new();

    private static async Task CloseQuietly(IBrowserContext context) { BrowserCrashGuard.Trace("bg: closing context"); try { await context.CloseAsync(); } catch { } BrowserCrashGuard.Trace("bg: context closed"); }
    private EvidenceWriter? _evidenceWriter;
    /// <summary>steps.json stays a complete JSON array after every step; only the new entries are written (no full rewrite per step).</summary>
    private Task SaveEvidenceAsync()
    {
        var path = Path.Combine(_artifacts, "steps.json");
        if (_evidenceWriter?.Path != path) { _ = _evidenceWriter?.DisposeAsync().AsTask(); _evidenceWriter = new EvidenceWriter(path); }
        return _evidenceWriter.SaveAsync(_evidence);
    }
    // Driver call logs can contain page content, selectors, typed values and URLs.
    // Only propagate a fixed description, never the raw driver message.
    private sealed class ClickTimeoutException(System.TimeoutException error)
        : System.TimeoutException("Click timed out. " + Describe(error.Message) + " Check the page before retrying.", error)
    {
        private static string Describe(string message)
        {
            foreach (var line in message.Split('\n').Reverse())
            {
                if (line.Contains("intercepts pointer events", StringComparison.OrdinalIgnoreCase)) return "Another element intercepted the pointer.";
                if (line.Contains("element is not stable", StringComparison.OrdinalIgnoreCase)) return "The target did not stay still.";
                if (line.Contains("element is not enabled", StringComparison.OrdinalIgnoreCase)) return "The target was disabled.";
                if (line.Contains("element is not visible", StringComparison.OrdinalIgnoreCase)) return "The target was hidden.";
                if (line.Contains("element was detached", StringComparison.OrdinalIgnoreCase)) return "The target was removed or replaced.";
                if (line.Contains("waiting for scheduled navigations", StringComparison.OrdinalIgnoreCase)) return "The click was sent but navigation did not finish.";
            }
            return "The browser could not confirm the click.";
        }
    }
    private static string SafeFailure(Exception ex) => ex switch
    {
        ClickTimeoutException e => e.Message,
        System.TimeoutException e when e.Message.StartsWith("API input", StringComparison.Ordinal) || e.Message.StartsWith("Expected response", StringComparison.Ordinal)
            || e.Message.StartsWith("Navigation checkpoint failed:", StringComparison.Ordinal)
            || e.Message.StartsWith("Target unavailable:", StringComparison.Ordinal) || e.Message.StartsWith("Required outcome", StringComparison.Ordinal) => e.Message,
        System.TimeoutException => "Timed out waiting for a target or required outcome. This attempt stopped.",
        PlaywrightException e when e.GetType().Name == "TargetClosedException" => "The browser or its page closed during this step (the browser crashed or was closed). The run was stopped; no action was repeated. Run the workflow again.",
        // 0.20.4: a page load that failed on the network was reported as a target problem ("ambiguous, covered…").
        PlaywrightException e when NetworkError(e) is { } code => new PageLoadFailedException(code).Message,
        PlaywrightException => "Browser action failed: target may be ambiguous, covered, detached, disabled, or in the wrong context. Review its context and outcome.",
        InvalidDataException or InvalidOperationException => ex.Message,
        IOException => "File or browser profile could not be accessed.",
        _ => "Execution could not be verified (" + ex.GetType().Name + "); inspect the workflow before retrying."
    };
    /// <summary>The browser's network error code (net::ERR_…) of a failed page load, or null. Only the code is kept (never the address).</summary>
    internal static string? NetworkError(Exception ex) =>
        Regex.Match(ex.Message, @"\bnet::ERR_[A-Z_]+\b") is { Success: true } match ? match.Value : null;
    // With schema-3 steps, {{dotted.names}} such as {{change.currentValue}} resolve too; unknown names are always an error.
    private string Resolve(string value) => _vars != null ? _vars.Resolve(value)
        : Variables.Replace(value, m => _variables.TryGetValue(m.Groups[1].Value, out var v) ? v : throw new InvalidOperationException("Missing runtime variable: " + m.Groups[1].Value));
    private IPage Page(WorkflowStep step) => _pages.TryGetValue(step.Context.Page, out var page) && !page.IsClosed ? page : throw new InvalidOperationException("Page alias is unavailable. Add newTab or expectPopup/waitPopup before using it.");
    private void CheckDialogs() { if (_unexpectedDialog != null) throw new InvalidOperationException(_unexpectedDialog); }
    private void RegisterPage(IPage page)
    {
        var alias = () => _pages.FirstOrDefault(kv => ReferenceEquals(kv.Value, page)).Key ?? "popup";
        EventHandler<IFrame> navigated = (_, frame) => { if (frame == page.MainFrame) { _navigationEpochs[page] = _navigationEpochs.GetValueOrDefault(page) + 1; Observations.Mark("background", "navigation", frame.Url, "", alias()); } };
        EventHandler<IDownload> downloaded = (_, download) => Observations.Mark("background", "download", download.SuggestedFilename, "started", alias());
        EventHandler<IPage> popup = (_, opened) => Observations.Mark("background", "page", "popup opened", "", alias());
        EventHandler<IDialog> dialogHandler = async (_, dialog) =>
        {
            try
            {
                if (_dialogs.Remove(page, out var command))
                { Observations.Mark("background", "dialog", dialog.Type, command.Action == "accept" ? "accepted" : "dismissed"); if (command.Action == "accept") await dialog.AcceptAsync(command.Prompt); else await dialog.DismissAsync(); }
                else { Observations.Mark("background", "dialog", dialog.Type + " (unexpected)", "dismissed"); _unexpectedDialog = "Unexpected browser dialog was dismissed. Add a dialog action before its trigger."; await dialog.DismissAsync(); }
            }
            catch { _unexpectedDialog = "Browser dialog could not be handled."; }
        };
        void Closed(object? sender, IPage closed)
        {
            if (_unsubscribe.TryRemove(page, out var detach)) detach();
        }
        if (!_unsubscribe.TryAdd(page, () =>
        {
            page.Close -= Closed;
            page.Download -= downloaded;
            page.Popup -= popup;
            page.FrameNavigated -= navigated;
            page.Dialog -= dialogHandler;
        })) return;
        page.Download += downloaded;
        page.Popup += popup;
        page.FrameNavigated += navigated;
        page.Dialog += dialogHandler;
        page.Close += Closed;
        if (page.IsClosed) Closed(null, page);
    }

    private async Task ExecuteAsync(WorkflowStep step, ApiValueProvider api, CancellationToken ct, double speed = 1)
    {
        _resolvedTargets.Remove(step.Id);
        _stepInput = null;
        _stepStage = "browser action";
        if (WorkflowStepExecutor.Handles(step))
        {
            _stepStage = step.Kind switch { "condition" => "condition", "changeDetect" => "change detection", "dataFetch" => "data fetch", "downloadFile" => "download", "apiRequest" => "API request", "aiAgent" => "AI request", _ => "variables" };
            await (_executor ?? throw new InvalidOperationException("Logic steps were not prepared for this run.")).ExecuteAsync(step, ct);
            return;
        }
        var page = Page(step);
        if (step.Kind == "agent") { await RunAgentAsync(page, step, api, ct); return; }
        page.SetDefaultTimeout(step.TimeoutMs);
        var timeout = step.TimeoutMs;
        if (step.Kind == "newTab")
        {
            if (_pages.ContainsKey(step.Value) || _popups.ContainsKey(step.Value)) throw new InvalidOperationException("Page alias already exists.");
            var tab = await page.Context.NewPageAsync(); _pages.Add(step.Value, tab); RegisterPage(tab);
            await LoadPageAsync(tab, Resolve(step.Url), timeout, ct); return;
        }
        if (step.Kind == "switchTab") { if (!_pages.TryGetValue(step.Value, out var tab)) throw new InvalidOperationException("Unknown page alias."); await tab.BringToFrontAsync(); return; }
        if (step.Kind == "closeTab")
        {
            if (step.Value == "main") throw new InvalidOperationException("Keep the main page open for this run.");
            if (!_pages.Remove(step.Value, out var tab)) throw new InvalidOperationException("Unknown page alias.");
            await tab.CloseAsync();
            _mousePositions.Remove(tab);
            _navigationEpochs.Remove(tab);
            _navigationBaselines.Remove(tab);
            _dialogs.Remove(tab);
            return;
        }
        if (step.Kind == "expectPopup")
        {
            if (_pages.ContainsKey(step.Value) || _popups.ContainsKey(step.Value)) throw new InvalidOperationException("Popup alias already exists.");
            if (!_armedPopupPages.Add(page)) throw new InvalidOperationException("Only one popup can be armed on a page. Wait for it before arming another.");
            var signal = new TaskCompletionSource<IPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<IPage>? handler = null; handler = (_, popup) => { page.Popup -= handler; _armedPopupPages.Remove(page); RegisterPage(popup); signal.TrySetResult(popup); };
            _unsubscribe[signal] = () => page.Popup -= handler;
            page.Popup += handler; _popups.Add(step.Value, signal); return;
        }
        if (step.Kind == "waitPopup")
        {
            if (!_popups.TryGetValue(step.Value, out var pending)) throw new InvalidOperationException("Add expectPopup before the action that opens the popup.");
            var popup = await pending.Task.WaitAsync(TimeSpan.FromMilliseconds(timeout), ct);
            _unsubscribe.TryRemove(pending, out _);
            _popups.Remove(step.Value); _pages.Add(step.Value, popup);
            await popup.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = timeout }); return;
        }
        if (step.Kind == "dialog")
        { if (!_dialogs.TryAdd(page, (step.Value, Resolve(step.Selector)))) throw new InvalidOperationException("A dialog handler is already armed for this page."); return; }
        if (step.Kind == "download")
        {
            var path = AbsoluteFile(Resolve(step.Value));
            if (_downloads.ContainsKey(path)) throw new InvalidOperationException("This download is already armed.");
            if (!_armedDownloadPages.Add(page)) throw new InvalidOperationException("Only one download can be armed on a page. Wait for it before arming another.");
            var signal = new TaskCompletionSource<IDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<IDownload>? handler = null; handler = (_, download) => { page.Download -= handler; _armedDownloadPages.Remove(page); signal.TrySetResult(download); };
            _unsubscribe[signal] = () => page.Download -= handler;
            page.Download += handler; _downloads.Add(path, signal); return;
        }
        if (step.Kind == "waitDownload")
        {
            var path = AbsoluteFile(Resolve(step.Value));
            if (!_downloads.TryGetValue(path, out var pending)) throw new InvalidOperationException("Arm the download before clicking its link.");
            var download = await pending.Task.WaitAsync(TimeSpan.FromMilliseconds(timeout), ct);
            _unsubscribe.TryRemove(pending, out _);
            if (File.Exists(path)) throw new InvalidOperationException("Download destination already exists. Choose a new path to avoid overwriting it.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Save to an app-created temporary path, then commit without overwriting another run's file.
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".partial";
            try { await download.SaveAsAsync(temp).WaitAsync(TimeSpan.FromMilliseconds(timeout), ct); File.Move(temp, path, false); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            _downloads.Remove(path); return;
        }
        if (step.Kind == "navigate")
        {
            var url = Resolve(step.Url);
            if (step.Value == "checkpoint") { _stepStage = "navigation checkpoint"; await VerifyRecordedNavigationAsync(page, step, _checkpointAnchor, timeout, ct); }
            else await LoadPageAsync(page, url, timeout, ct);
            return;
        }
        if (step.Kind == "wait") { await Task.Delay((int)(step.DelayMs / speed), ct); return; }
        if (step.Kind == "back")
        {
            // The browser's own history Back. A page restored from the back-forward cache fires no load event (waiting for
            // one timed out although the browser had gone back), so success is the address changing; a page that really
            // loads then gets a bounded wait for its content.
            var before = page.Url;
            await page.EvaluateAsync("() => history.back()");
            var waited = Stopwatch.StartNew();
            while (page.Url == before && waited.ElapsedMilliseconds < timeout) { ct.ThrowIfCancellationRequested(); await Task.Delay(50, ct); }
            if (page.Url == before) throw new InvalidOperationException("No previous page: the address did not change.");
            // The document's own readyState, not a load event: a back-forward-cache restore fires none, and waiting for
            // one cost the whole step timeout (15 s measured). "interactive" or "complete" means the content is there.
            var limit = Math.Max(1000, timeout - (int)waited.ElapsedMilliseconds);
            var ready = Stopwatch.StartNew();
            while (ready.ElapsedMilliseconds < limit)
            {
                ct.ThrowIfCancellationRequested();
                try { if (await page.EvaluateAsync<string>("() => document.readyState") is "interactive" or "complete") break; }
                catch (PlaywrightException) { /* the old document went away mid-check: ask the new one */ }
                await Task.Delay(50, ct);
            }
            return;
        }
        if (step.Kind == "reload") { CheckNavigation(await page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout })); return; }
        if (step.Kind == "waitUrl") { var expected = Resolve(step.Value.Length > 0 ? step.Value : step.Url); await WaitAsync(() => Task.FromResult(step.Value.Length > 0 ? page.Url.Contains(expected, StringComparison.Ordinal) : page.Url == new Uri(expected).AbsoluteUri), timeout, ct); return; }
        if (step.Kind == "screenshot")
        { if (_privateRun) throw new InvalidOperationException("Screenshot persistence is disabled for runs containing API, sensitive or runtime values."); await page.ScreenshotAsync(new() { Path = Path.Combine(_artifacts, "capture-" + Guid.NewGuid().ToString("N") + ".png") }); return; }
        if (step.Url.Length > 0 && new Uri(Resolve(step.Url)).GetLeftPart(UriPartial.Authority) != new Uri(page.Url).GetLeftPart(UriPartial.Authority))
            throw new InvalidOperationException("The page origin differs from the recorded step. Add navigation or correct its page context.");
        if (step.Kind == "scroll" && step.Selector.Length == 0)
        { await WheelScrollAsync(page, null, step, speed, ct); return; }
        if (step.Kind == "move" && step.Selector.Length == 0) { await MovePointerAsync(page, step, step.X, step.Y, speed, ct); return; }
        if (step.Kind is "click" or "doubleClick" or "rightClick" && step.Selector.Length == 0 && step.Candidates.Count == 0)
        {
            if (step.Context.Frames.Count > 0) throw new InvalidOperationException("Coordinate clicks in frames need a semantic selector.");
            await MovePointerAsync(page, step, step.X, step.Y, speed, ct);
            await page.Mouse.ClickAsync((float)step.X, (float)step.Y, new()
            { ClickCount = step.Kind == "doubleClick" ? 2 : 1, Button = step.Kind == "rightClick" ? MouseButton.Right : MouseButton.Left, Delay = _rhythm.PressHold() });
            return;
        }
        var selector = Resolve(step.Selector);
        if (step.Kind == "waitHidden")
        { await WaitAsync(async () => { var l = Locator(page, step.Context, selector); var n = await l.CountAsync(); if (n > 1) throw new InvalidOperationException("The target is ambiguous."); return n == 0 || !await l.IsVisibleAsync(); }, timeout, ct); return; }
        ILocator? target = null;
        _stepStage = "target lookup";
        if (selector.Length > 0 || step.Candidates.Count > 0) target = await FindAsync(page, step, ct, speed);
        // Resolve visibility before pointer/keyboard dispatch or fetching rotating API data.
        // A hidden locator returned by FindAsync is identity evidence, not an action yet.
        // Keep its timeout in target lookup so recipe recovery can run safely.
        if(target!=null && step.Kind is "click" or "doubleClick" or "rightClick" or "move" or "fill" or "type" or "key" or "check" or "uncheck" or "select") {
            try { await WaitAsync(()=>target.IsVisibleAsync(),timeout,ct); }
            catch(System.TimeoutException) when(!ct.IsCancellationRequested) {
                throw new TargetUnavailableException("Target unavailable: the recorded control did not become visible before its timeout. No input action was dispatched.");
            }
        }
        if (target != null) _resolvedTargets[step.Id] = target;
        if (target == null && step.Kind is not ("key" or "type")) throw new InvalidOperationException("This action requires a selector.");
        // Fetch once after target discovery. Response data is never reinterpreted as template syntax.
        _stepStage = step.IsApiValue ? "API request" : "input preparation";
        ApiInputValue? apiInput = null;
        if (step.IsApiValue)
        {
            var field = target != null ? await target.EvaluateAsync<ApiFieldSnapshot>(ApiFieldDom.Script, new { action = "read" }).WaitAsync(ct)
                : await page.EvaluateAsync<ApiFieldSnapshot>("() => (" + ApiFieldDom.Script + ")(document.activeElement, {action:'read'})").WaitAsync(ct);
            apiInput = await api.FetchInputAsync(step.ApiEndpoint, timeout, field, ct);
            _apiInputValues.Add(apiInput);
            apiInput.Log(message => Log?.Invoke(message));
        }
        var value = apiInput?.Normalized ?? (step.Kind == "extract" ? step.Value : Resolve(step.Value));
        if (step.IsApiValue && step.TrackApiValueOnJobs) _trackedApiComments.Add(step.Label + ": " + value);
        if (target != null && step.Kind is "fill" or "type")
        {
            var descriptor = await target.EvaluateAsync<string[]>("e => { " + ResolveFieldScript + " return [e.tagName.toLowerCase(), e.type || '']; }");
            var compatibleValue = step.IsApiValue ? value : TextInputValue.ForTarget(value, descriptor[0], descriptor[1]);
            if (compatibleValue != value) Log?.Invoke("Single-line input: removed response line breaks before typing and verification; other characters are unchanged.");
            value = compatibleValue;
            if (step.IsApiValue && value.Length == 0) throw new InvalidOperationException("API returned an empty value for text entry after normalization. The workflow stopped before the next action.");
        }
        if (step.SupportsApiValue) _stepInput = value;
        if (target != null && step.Kind is "click" or "doubleClick" or "rightClick" or "move" or "fill" or "type" or "key" or "check" or "uncheck" or "select")
        {
            _stepStage = "pointer positioning";
            if (step.Context.Frames.Count == 0)
            {
                // A page that re-renders its controls can detach the element while the pointer travels to it. The
                // locator finds the current element on every call: retry, and if the page keeps replacing it, skip the
                // travel and let the browser's own click find the current element (with its usual actionability checks).
                for (var attempt = 1; ; attempt++)
                {
                    try { await MovePointerToTargetAsync(page, target, step, speed, ct); break; }
                    catch (PlaywrightException ex) when (!ct.IsCancellationRequested && Detached(ex))
                    {
                        _aims.Remove(target);
                        if (attempt >= 3) { Log?.Invoke($"'{step.Label}': the page kept replacing the element while the pointer moved to it; the browser clicks the current element directly."); break; }
                        await Task.Delay(60, ct);
                    }
                }
            }
            else
            {
                // Inside a frame (above all one from another website, which runs in its own process), pointer travel
                // can stall; it is bounded, and the browser's own click then scrolls and checks the target itself.
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bounded.CancelAfter(TimeSpan.FromSeconds(4));
                try { await MovePointerToTargetAsync(page, target, step, speed, bounded.Token); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or System.TimeoutException or PlaywrightException)
                { _aims.Remove(target); Log?.Invoke($"'{step.Label}': pointer travel inside the frame was skipped; the browser clicks the element directly."); }
            }
        }
        _stepStage = "browser action";
        switch (step.Kind)
        {
            case "click":
                if (!await TryClickChoiceOverlayAsync(target!, step, ct))
                    await ClickGuardedAsync(target!, step);
                break;
            case "doubleClick": await target!.DblClickAsync(new() { Delay = _rhythm.PressHold(), Position = AimOf(target) }); break;
            case "rightClick": await target!.ClickAsync(new() { Button = MouseButton.Right, Delay = _rhythm.PressHold(), Position = AimOf(target) }); break;
            case "move": await target!.HoverAsync(); break;
            case "drag": await DragAsync(page, target!, step, value, speed, ct); break;   // PlaywrightWorkflowRunner.Pointer.cs
            case "fill":
                if (apiInput != null) { await PopulateApiAsync(page, target!, apiInput, false, timeout, speed, ct); _stepInput = apiInput.Expected; break; }
                await FillAndVerifyAsync(page, target!, value, timeout, step.IsApiValue, ct, speed); break;
            case "type":
                if (apiInput != null) { await PopulateApiAsync(page, target ?? page.Locator(":focus"), apiInput, true, timeout, speed, ct); break; }
                await TypeTextAsync(page, target, value, speed, ct); break;
            case "key": if (target != null) await target.PressAsync(value); else await page.Keyboard.PressAsync(value); break;
            case "check": case "uncheck":
                await target!.SetCheckedAsync(step.Kind == "check");
                await WaitAsync(async () => await target.IsCheckedAsync() == (step.Kind == "check"), timeout, ct); break;
            case "select":
                var selectValue = await target!.EvaluateAsync<string?>("(e,v) => {const o=[...e.options];const byValue=o.filter(x=>x.value===v);const matches=byValue.length?byValue:o.filter(x=>x.label===v);return matches.length===1?matches[0].value:null;}", value);
                if (selectValue == null) throw new InvalidOperationException("The option was missing or ambiguous.");
                await target.SelectOptionAsync(selectValue);
                await WaitAsync(async () => await target.InputValueAsync() == selectValue, timeout, ct); break;
            case "scroll": await WheelScrollAsync(page, target, step, speed, ct); break;
            case "waitFor": await target!.WaitForAsync(new() { State = WaitForSelectorState.Visible }); break;
            case "waitText": case "assertText": await WaitAsync(async () => (await target!.InnerTextAsync()).Contains(value, StringComparison.Ordinal), timeout, ct); break;
            case "extract":
                var name = WorkflowVariables.ExtractName(value);   // the same name as the Studio reads (0.20.5)
                if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$")) throw new InvalidOperationException("Invalid extraction variable.");
                if (await target!.GetAttributeAsync("type") == "password") throw new InvalidOperationException("Cannot extract a password field.");
                _variables[name] = (await target.InnerTextAsync()).Trim(); break;
            case "upload":
                var upload = AbsoluteFile(value);
                if (!File.Exists(upload)) throw new InvalidOperationException($"The file to upload was not found: {Path.GetFileName(upload)}. Check the step's file path (or the variable that supplies it).");
                await target!.SetInputFilesAsync(upload); break;
            default: throw new InvalidOperationException("This action is not supported by the background browser.");
        }
    }

    private async Task FillAndVerifyAsync(IPage page, ILocator target, string value, int timeout, bool apiInput, CancellationToken ct, double speed = 1)
    {
        var navigated = false;
        var navigationSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<IFrame> navigation = (_, frame) => { if (frame == page.MainFrame) { navigated = true; navigationSignal.TrySetResult(); } };
        async Task VerifyTransition()
        {
            _stepStage = "auto-submit navigation verification";
            if (apiInput || _followingCheckpoint == null)
                throw new InvalidOperationException("The page navigated before input verification. A literal fill needs a following recorded navigation checkpoint; API fills require field verification. The input was not repeated.");
            await VerifyRecordedNavigationAsync(page, _followingCheckpoint, _checkpointAnchor, timeout, ct);
            Log?.Invoke("Input auto-submitted; its recorded destination was verified. The removed field was not filled again.");
        }
        page.FrameNavigated += navigation;
        FieldValueObservation? lastRead = null;   // the field as last read, for a privacy-safe description when it never matches
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (navigated) throw new InvalidOperationException("The page navigated before the API fill could be verified. The fill was not repeated on the new page.");
                _stepStage = "fill action";
                try
                {
                    // Clear, then type in this run's rhythm. The first try types; a retry sets the value directly.
                    await target.FillAsync("").WaitAsync(ct);
                    if (attempt == 1 && value.Length > 0)
                    {
                        await TypeTextAsync(page, target, value, speed, ct, () => navigated);
                        // Input masks and formatters can rewrite typed text; fall back to setting the value directly.
                        if (!navigated && !(await target.EvaluateAsync<FieldValueObservation>(FieldValueScript, value).WaitAsync(ct)).Matches && !navigated)
                        {
                            Log?.Invoke("The field changed the typed text (input mask or formatter). Setting the value directly instead.");
                            await target.FillAsync(value).WaitAsync(ct);
                        }
                    }
                    else await target.FillAsync(value).WaitAsync(ct);
                }
                catch (Exception ex) when (navigated && !ct.IsCancellationRequested && ex is PlaywrightException or System.TimeoutException)
                { await VerifyTransition(); return; }
                try
                {
                    _stepStage = "fill value verification";
                    long? matchedAt = null;
                    await WaitAsync(async () =>
                    {
                        if (navigated) { await VerifyTransition(); return true; }
                        var read = target.EvaluateAsync<FieldValueObservation>(FieldValueScript, value);
                        // A locator may wait for the old field on the new page. Race that read against navigation.
                        if (await Task.WhenAny(read, navigationSignal.Task).WaitAsync(ct) != read || navigated)
                        {
                            _ = read.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                            await VerifyTransition(); return true;
                        }
                        lastRead = await read;
                        var matches = lastRead.Matches;
                        if (!matches) { matchedAt = null; return false; }
                        matchedAt ??= Environment.TickCount64;
                        return Environment.TickCount64 - matchedAt >= Math.Min(250, timeout / 4);
                    }, timeout, ct);
                    if (apiInput) Log?.Invoke("API fill verified against the field value. Continuing to the next step.");
                    return;
                }
                catch (System.TimeoutException) when (apiInput && attempt < 3 && !navigated && !ct.IsCancellationRequested)
                {
                    Log?.Invoke($"API field did not retain its value. Replacing it with the same cached value (attempt {attempt + 1}/3); endpoint will not be fetched again.");
                }
                catch (System.TimeoutException) when (apiInput)
                {
                    throw new InvalidOperationException("API fill verification failed after three attempts using the same fetched value. " + FillMismatch.Describe(lastRead?.Actual, lastRead?.Expected ?? value, lastRead?.MaxLength ?? -1) + " The workflow stopped before the next action.");
                }
            }
        }
        finally { page.FrameNavigated -= navigation; }
    }

    private async Task<ILocator> FindAsync(IPage page, WorkflowStep step, CancellationToken ct, double speed = 1)
    {
        // Steps with recorded hints: element identity and multi-signal matching (PlaywrightWorkflowRunner.Targets.cs).
        if (step.Hints != null && TargetMatch.IdentityKind(step)) return await FindByIdentityAsync(page, step, ct, speed);
        var primary = step.Selector.Length > 0 ? Locator(page, step.Context, Resolve(step.Selector)) : null;
        var alternatives = step.Candidates.Select(Resolve).Distinct().Select(s => Locator(page, step.Context, s)).ToArray();
        var watch = Stopwatch.StartNew();
        // A missing target is looked for by scrolling down after a short wait (a deleted scroll step); that time is
        // not taken from the step's own timeout, up to DiscoveryBudgetMs.
        var discovery = new Discovery { NextAt = Math.Clamp(step.TimeoutMs / 4, 750, 2500) };
        long excluded = 0;
        ILocator? hiddenPrimary = null;
        while (watch.ElapsedMilliseconds - excluded < step.TimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (primary != null && await SingleAsync(primary, "The target is ambiguous; narrow its selector or frame context.", ct) is { } match)
            {
                // A hidden recorded element (a responsive layout showing its twin at this size) gives way to a recorded
                // alternative that names one visible element; otherwise it is used (it may still appear).
                if (alternatives.Length == 0 || await match.IsVisibleAsync()) return match;
                hiddenPrimary = match;
            }
            ILocator? fallback = null;
            foreach (var candidate in alternatives)
            {
                var locator = await SingleAsync(candidate, "A fallback target is ambiguous; narrow its selector or frame context.", ct);
                if (locator == null) continue;
                if (fallback != null)
                {
                    var first = await fallback.ElementHandleAsync();
                    if (first == null) throw new InvalidOperationException("Fallback target detached while verifying identity.");
                    try
                    {
                        if (!await locator.EvaluateAsync<bool>("(element, first) => element === first", first))
                            throw new TargetAmbiguousException("Fallback candidates identify different elements. Retarget the step before replay.");
                    }
                    finally { await first.DisposeAsync(); }
                }
                else fallback = locator;
            }
            if (fallback != null && hiddenPrimary != null && !await fallback.IsVisibleAsync()) fallback = null;
            if (fallback != null) { Log?.Invoke(hiddenPrimary != null ? "The recorded target is hidden at this window size; its visible twin (a recorded alternative) was used." : "Resolved the target with recorded fallback selectors."); return fallback; }
            if (hiddenPrimary != null) return hiddenPrimary;
            var spent = await DiscoverAsync(page, step, discovery, watch.ElapsedMilliseconds - excluded, speed, ct);
            excluded += spent;
            if (spent == 0) await Task.Delay(100, ct);
        }
        if (_useAiRecovery && !step.Sensitive && step.Outcome != null && step.Kind is not ("waitFor" or "waitHidden" or "waitText" or "assertText" or "extract"))
            return await RecoverWithAiAsync(page, step, ct);
        throw new System.TimeoutException("Target unavailable: no saved way to find it matched the page.");
    }

    private async Task VerifyOutcomeAsync(WorkflowStep step, CancellationToken ct)
    {
        var outcome = step.Outcome!; var page = Page(step);
        var expected = Variables.Replace(outcome.Expected, m => m.Groups[1].Value == "input"
            ? _stepInput ?? throw new InvalidOperationException("This outcome uses {{input}} but the step did not resolve an input value.")
            : Resolve(m.Value));
        if (outcome.Kind == "url") { await WaitAsync(() => Task.FromResult(page.Url.Contains(expected, StringComparison.Ordinal)), outcome.TimeoutMs, ct); return; }
        if (outcome.Kind == "response") { await Services.Observation.NetworkExpectations.VerifyAsync(Observations, outcome.Network ?? new NetworkExpectation(), _actionStarted, outcome.TimeoutMs, ct); return; }
        var selector = Resolve(outcome.Selector.Length > 0 ? outcome.Selector : step.Selector);
        await WaitAsync(async () =>
        {
            var target = outcome.Selector.Length == 0 && _resolvedTargets.TryGetValue(step.Id, out var resolved) ? resolved : Locator(page, step.Context, selector);
            var count = await target.CountAsync();
            if (count > 1) throw new InvalidOperationException("The outcome target is ambiguous.");
            if (count == 0) return outcome.Kind == "hidden";
            return outcome.Kind switch
            {
                "visible" => await target.IsVisibleAsync(), "hidden" => !await target.IsVisibleAsync(),
                "text" => (await target.InnerTextAsync()).Contains(expected, StringComparison.Ordinal),
                "value" => step.IsApiValue
                    ? (await target.EvaluateAsync<ApiFieldSnapshot>(ApiFieldDom.Script, new { action = "read" })).Actual == expected
                    : (await target.EvaluateAsync<FieldValueObservation>(FieldValueScript, expected)).Matches,
                "checked" => await target.IsCheckedAsync(), "unchecked" => !await target.IsCheckedAsync(),
                _ => false
            };
        }, outcome.TimeoutMs, ct);
    }

    private ILocator Locator(IPage page, BrowserStepContext context, string selector)
    {
        IFrameLocator? frame = null;
        foreach (var f in context.Frames) frame = frame == null ? page.FrameLocator(Resolve(f)) : frame.FrameLocator(Resolve(f));
        ILocator? current = null;
        foreach (var segment in SplitSelector(selector))
        {
            var role = Regex.Match(segment, "^role=([a-z][a-z0-9-]*)\\[name=(.+)\\]$");
            if (TargetMatch.ItemCss(segment) is { } item) current = ItemLocator(page, frame, current, item);   // item= (TargetMatch.cs)
            else if (role.Success && Enum.TryParse<AriaRole>(role.Groups[1].Value, true, out var ariaRole))
            {
                var name = JsonSerializer.Deserialize<string>(role.Groups[2].Value)!;
                current = current != null ? current.GetByRole(ariaRole, new() { Name = name, Exact = true }) : frame != null ? frame.GetByRole(ariaRole, new() { Name = name, Exact = true }) : page.GetByRole(ariaRole, new() { Name = name, Exact = true });
            }
            else current = current != null ? current.Locator(segment) : frame != null ? frame.Locator(segment) : page.Locator(segment);
        }
        return current ?? throw new InvalidOperationException("Empty target selector.");
    }
    internal static IEnumerable<string> SplitSelector(string selector)
    {
        var start = 0; var quote = '\0'; var escaped = false;
        for (var i = 0; i < selector.Length; i++)
        {
            var c = selector[i]; if (escaped) { escaped = false; continue; } if (c == '\\') { escaped = true; continue; }
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; } if (c is '\'' or '"') { quote = c; continue; }
            if (!selector.AsSpan(i).StartsWith(" >>> ", StringComparison.Ordinal)) continue;
            yield return selector[start..i]; i += 4; start = i + 1;
        }
        yield return selector[start..];
    }
    private static string AbsoluteFile(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : throw new InvalidOperationException("File path must be absolute after resolving variables.");
    /// <summary>The element went away while being used (the page re-rendered it): worth retrying with a fresh lookup.</summary>
    private static bool Detached(PlaywrightException ex) =>
        ex.Message.Contains("not attached", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("detached", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("Element is not connected", StringComparison.OrdinalIgnoreCase);

    private static void CheckNavigation(IResponse? response)
    {
        if (response is { Status: >= 400 }) throw new InvalidOperationException($"Navigation returned HTTP {response.Status}. Check the website and browser connection.");
    }
    private static async Task WaitAsync(Func<Task<bool>> condition, int timeout, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeout)
        {
            ct.ThrowIfCancellationRequested();
            // A check still being answered when the time runs out (a slow or busy page) is the same outcome, with the same reason
            // (0.20.4: it was reported as a generic "Timed out", depending on how busy the computer was).
            bool met;
            try { met = await condition().WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, timeout - watch.ElapsedMilliseconds)), ct); }
            catch (System.TimeoutException) when (!ct.IsCancellationRequested) { break; }
            if (met) return;
            await Task.Delay(100, ct);
        }
        throw new System.TimeoutException("Required outcome was not observed.");
    }
}

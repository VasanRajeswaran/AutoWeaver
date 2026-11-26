using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>A browser download captured to a temporary file by an engine.</summary>
public sealed record DownloadCapture(string TempPath, string SuggestedName, string Url);

/// <summary>
/// What the shared step executor needs from a browser engine. Implemented by the Background engine (Patchright) and
/// the Studio (WebView2), so monitoring, data, download, API and logic steps behave the same in both. An engine that
/// cannot do something throws <see cref="NotSupportedException"/> with the reason; it is never silently skipped.
/// </summary>
public interface IStepSurface
{
    /// <summary>"Background (Patchright)" or "Studio (WebView2)", for logs and history.</summary>
    string Engine { get; }
    /// <summary>The run's loopback gateway for API calls (the verified VPN route in protected runs). Null: no API route.</summary>
    Uri? ApiProxy { get; }
    Task<string> UrlAsync(CancellationToken ct);
    Task<ElementProbe> ProbeAsync(string selector, BrowserStepContext context, CancellationToken ct);
    /// <summary>Reads the step's own target through the engine's self-healing resolution; null when it is not on the page.</summary>
    Task<string?> ReadTargetAsync(WorkflowStep step, string read, int timeoutMs, CancellationToken ct);
    /// <summary>Runs <see cref="StepScripts.Read"/> in the page's top document with a JSON argument; returns its JSON result.</summary>
    Task<string> ReadPageAsync(string argumentJson, CancellationToken ct);
    /// <summary>The frame chain of the step being executed (whole-page reads and discovery clicks happen in that frame).</summary>
    IReadOnlyList<string> Frames { get; set; }
    Task<byte[]> MhtmlAsync(CancellationToken ct);
    Task<byte[]> PdfAsync(CancellationToken ct);
    Task<byte[]> ScreenshotAsync(CancellationToken ct);
    /// <summary>Visual Change Detection: a PNG of the page (or the step's frame) or of the step's element, with the
    /// excluded regions painted over and animations frozen. Null when the element is not on the page.</summary>
    Task<byte[]?> CaptureVisualAsync(WorkflowStep step, ChangeDetectionOptions options, IReadOnlyList<string> exclude, CancellationToken ct);
    /// <summary>Clicks the step's target (self-healing, validated, never ambiguous) with download capture armed first.</summary>
    Task<DownloadCapture> ClickAndCaptureDownloadAsync(WorkflowStep step, string temporaryFolder, int startTimeoutMs, int completeTimeoutMs, CancellationToken ct);
    /// <summary>Clicks a CSS-selected control (Next, Load More). False when it is not on the page or not enabled.</summary>
    Task<bool> ClickSelectorAsync(string selector, int timeoutMs, CancellationToken ct);
    /// <summary>Runs a normal recorded-style action (fill, upload) through the engine's own input path.</summary>
    Task RunStepAsync(WorkflowStep step, CancellationToken ct);
    /// <summary>Information Mapping from an API response: the latest matching JSON response this run's page received.</summary>
    Task<(string Url, string Body)?> ObservedJsonAsync(string urlContains, int timeoutMs, CancellationToken ct) => Task.FromResult<(string, string)?>(null);
}

/// <summary>The page-reading script shared by both engines (top document; CSS selectors).</summary>
public static class StepScripts
{
    public const string Read = """
        (arg) => {
          const readEl = (e, read) => {
            if (!e) return null;
            if (read === 'html') return e.outerHTML;
            if (read === 'value') return ('value' in e) ? String(e.value) : (e.textContent || '').trim();
            if (read === 'href') return e.href || e.getAttribute('href');
            if (read === 'src') return e.currentSrc || e.src || e.getAttribute('src');
            if (read.startsWith('attr:')) return e.getAttribute(read.slice(5));
            return (e.innerText ?? e.textContent ?? '').replace(/ /g, ' ').trim();
          };
          const all = (root, sel) => sel === ':scope' ? [root] : [...root.querySelectorAll(sel)];
          switch (arg.mode) {
            case 'formFields': {
              // Visible form fields with stable selectors; password, card, one-time-code and file fields are left out.
              const clean = t => (t || '').replace(/\s+/g, ' ').trim(); const out = [];
              for (const e of document.querySelectorAll('input,select,textarea')) {
                const type = (e.getAttribute('type') || e.localName).toLowerCase();
                if (['password', 'hidden', 'file', 'submit', 'button', 'reset', 'image'].includes(type)) continue;
                const auto = (e.getAttribute('autocomplete') || '').toLowerCase();
                if (auto.startsWith('cc-') || auto === 'one-time-code' || auto.includes('password')) continue;
                const b = e.getBoundingClientRect(); if (b.width === 0 && b.height === 0) continue;
                const sel = e.id && !/^\d|[^\w-]/.test(e.id) ? '#' + e.id : e.name ? e.localName + '[name="' + e.name.replace(/"/g, '') + '"]' : '';
                if (!sel || document.querySelectorAll(sel).length !== 1) continue;
                out.push({ selector: sel, label: clean(e.getAttribute('aria-label') || Array.from(e.labels || []).map(l => l.textContent).join(' ') || e.placeholder || e.name || '').slice(0, 120), type,
                  required: !!e.required, options: e.localName === 'select' ? Array.from(e.options).map(o => clean(o.label)).filter(Boolean).slice(0, 40) : [],
                  filled: type === 'checkbox' || type === 'radio' ? e.checked : !!(e.value || '').length });
                if (out.length >= 80) break;
              }
              return out;
            }
            case 'page': {
              const clone = document.documentElement.cloneNode(true);
              clone.querySelectorAll('script,style,noscript,template').forEach(n => n.remove());
              for (const s of arg.exclude || []) clone.querySelectorAll(s).forEach(n => n.remove());
              const body = clone.querySelector('body') || clone;
              const text = (body.textContent || '').replace(/ /g, ' ').replace(/[ \t]+/g, ' ').replace(/\s*\n\s*/g, '\n').trim();
              return { text, html: '<!doctype html>\n' + clone.outerHTML, title: document.title, url: location.href };
            }
            case 'fields': {
              const out = {};
              for (const f of arg.fields) { const els = all(document, f.selector); out[f.name] = { count: els.length, values: (f.multiple ? els : els.slice(0, 2)).map(e => readEl(e, f.read)) }; }
              return out;
            }
            case 'rows':
              return [...document.querySelectorAll(arg.rowSelector)].map(r => {
                const rec = {};
                for (const f of arg.fields) { const els = all(r, f.selector); rec[f.name] = f.multiple ? els.map(e => readEl(e, f.read)) : (els.length ? readEl(els[0], f.read) : null); }
                return rec;
              });
            case 'table': {
              const t = document.querySelector(arg.selector);
              if (!t || !t.rows) return null;
              const rows = [...t.rows], head = (t.tHead && t.tHead.rows[0]) || rows[0];
              const names = [...head.cells].map((c, i) => (c.innerText || '').trim() || ('column' + (i + 1)));
              return rows.filter(r => r !== head).map(r => Object.fromEntries([...r.cells].map((c, i) => [names[i] || ('column' + (i + 1)), (c.innerText || '').trim()])));
            }
            case 'count': return document.querySelectorAll(arg.selector).length;
            case 'height': return (document.scrollingElement || document.documentElement).scrollHeight;
            case 'scroll': { const e = document.scrollingElement || document.documentElement; e.scrollTo(0, e.scrollHeight); return e.scrollHeight; }
            case 'scrollStep': { const e = document.scrollingElement || document.documentElement; const before = e.scrollTop; e.scrollTop = Math.min(e.scrollHeight - e.clientHeight, before + e.clientHeight * 0.8); return e.scrollTop - before; }
          }
          return null;
        }
        """;
}

/// <summary>
/// Executes the schema-3 steps (condition, setVariable, changeDetect, dataFetch, downloadFile, apiRequest) for either
/// engine. Branch decisions are handed to the engine's <see cref="WorkflowFlow"/> through <see cref="TakeBranch"/>.
/// Everything is written to the data folder (UTC timestamps); data leaves the computer only to API destinations the
/// user configured, through the run's own network route.
/// </summary>
public sealed partial class WorkflowStepExecutor
{
    private readonly Workflow _workflow;
    private readonly WorkflowVariables _vars;
    private readonly IStepSurface _surface;
    private readonly string _executionId;
    private readonly Action<string> _log;
    private readonly Func<DateTimeOffset> _clock;
    private BranchAction? _branch;
    /// <summary>Tests replace the HTTP layer (loopback servers need no handler; this is for unit tests only).</summary>
    public System.Net.Http.HttpMessageHandler? HandlerForTests { get; set; }

    public WorkflowStepExecutor(Workflow workflow, WorkflowVariables variables, IStepSurface surface, string executionId, Action<string> log, Func<DateTimeOffset>? clock = null)
    {
        _workflow = workflow; _vars = variables; _surface = surface; _executionId = executionId; _log = log; _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _vars.SetDynamic("workflow.id", () => WorkflowValue.Of(_workflow.Id));
        _vars.SetDynamic("workflow.name", () => WorkflowValue.Of(_workflow.Name));
        _vars.SetDynamic("workflow.executionId", () => WorkflowValue.Of(_executionId));
        _vars.SetDynamic("now", () => WorkflowValue.Of(_clock()));
    }

    public static string NewExecutionId() => Guid.NewGuid().ToString("N");
    public static bool Handles(WorkflowStep step) => WorkflowLogic.IsNewKind(step.Kind);

    /// <summary>The branch action chosen by the last condition or change step (null: continue normally). Cleared on read.</summary>
    public BranchAction? TakeBranch() { var b = _branch; _branch = null; return b; }

    // ------------------------------------------------------------------ condition diagnostics
    /// <summary>One evaluated condition: which branch, why (the comparison trace), and where the run went.</summary>
    public sealed record ConditionRecord(string Step, string Branch, IReadOnlyList<string> Trace, IReadOnlyList<string> Variables) { public string Outcome { get; set; } = ""; }
    private readonly List<ConditionRecord> _conditions = new();
    public IReadOnlyList<ConditionRecord> Conditions => _conditions;

    /// <summary>
    /// Follows a condition's branch. A deliberate "fail" or a loop limit keeps its own message; anything unexpected
    /// becomes a plain explanation naming the condition and branch, and nothing after the condition runs.
    /// </summary>
    public string ApplyBranch(WorkflowFlow flow, BranchAction branch, WorkflowStep step)
    {
        var record = _conditions.LastOrDefault(c => c.Step == step.Label);
        try
        {
            var outcome = flow.Apply(branch, step);
            if (record != null) record.Outcome = outcome;
            return outcome;
        }
        catch (Exception ex) when (ex is not (ConditionException or FlowLimitException or OperationCanceledException))
        {
            if (record != null) record.Outcome = "could not be followed: " + ex.Message;
            throw new ConditionException($"Condition '{step.Label}' chose its {record?.Branch ?? "chosen"} branch, but AutoWeaver could not follow it ({ex.Message}). Nothing after the condition ran. Open the condition and check where that branch goes.");
        }
    }

    /// <summary>The end-of-run summary: every condition evaluated, its branch and destination, and the values it used.</summary>
    public List<string> ConditionSummary()
    {
        var lines = new List<string>();
        if (_conditions.Count == 0) return lines;
        lines.Add($"Conditions in this run ({_conditions.Count} evaluated):");
        foreach (var c in _conditions.TakeLast(50))
            lines.Add($"  '{c.Step}': {c.Branch} branch" + (c.Outcome.Length > 0 ? " → " + c.Outcome : ""));
        var names = _conditions.SelectMany(c => c.Variables).Distinct().Take(40).ToList();
        if (names.Count > 0)
            lines.Add("  Values they used (now): " + string.Join("; ", names.Select(n => n + " = " + (_vars.IsProtected(n) ? "(protected)" : _vars.TryGet(n, out var v) ? "'" + WorkflowVariables.Trim(v.Text) + "'" : "(not set)"))));
        return lines;
    }

    public async Task ExecuteAsync(WorkflowStep step, CancellationToken ct)
    {
        _branch = null;
        _surface.Frames = step.Context.Frames.ToList();
        try
        {
            switch (step.Kind)
            {
                case "condition": await ConditionAsync(step, ct); break;
                case "setVariable": foreach (var a in step.Assign ?? []) Assign(a); break;
                case "changeDetect": await ChangeAsync(step, ct); break;
                case "dataFetch": await FetchAsync(step, ct); break;
                case "downloadFile": await DownloadAsync(step, ct); break;
                case "apiRequest": await ApiAsync(step, ct); break;
                case "aiAgent": await AiAgentAsync(step, ct); break;
                default: throw new InvalidOperationException($"'{step.Kind}' is not a logic, monitoring, data or API step.");
            }
            _vars.Set("last.succeeded", true); _vars.Remove("last.error");
        }
        catch (Exception ex) when (step.ContinueOnError && !ct.IsCancellationRequested && ex is not (ConditionException or FlowLimitException))
        {
            var message = ex is NotSupportedException or InvalidOperationException or InvalidDataException or IOException ? ex.Message : ex.GetType().Name;
            _vars.Set("last.succeeded", false); _vars.Set("last.error", message);
            var prefix = Prefix(step.Kind);
            if (prefix != null) { _vars.Set(prefix + ".error", message); if (step.Kind == "downloadFile") _vars.Set("download.completed", false); }
            _log($"'{step.Label}' failed and the workflow continues (continue on error is on): {message}");
        }
    }

    private static string? Prefix(string kind) => kind switch { "changeDetect" => "change", "dataFetch" => "fetch", "downloadFile" => "download", "apiRequest" => "api", _ => null };

    private void Assign(VariableAssignment assignment)
    {
        var value = _vars.Evaluate(assignment.Value, assignment.Type);
        _vars.Set(assignment.Name, value);
        _log($"Variable {assignment.Name} = {(_vars.IsProtected(assignment.Name) ? "(protected)" : WorkflowVariables.Trim(value.Text))}");
    }

    // ------------------------------------------------------------------ Workflow Conditions
    private async Task ConditionAsync(WorkflowStep step, CancellationToken ct)
    {
        var condition = step.Condition ?? throw new InvalidDataException("The condition has no rules.");
        var decision = await ConditionEvaluator.DecideAsync(condition, _vars, (selector, token) => _surface.ProbeAsync(_vars.Resolve(selector), step.Context, token), ct, _clock);
        foreach (var line in decision.Trace) _log("  " + line);
        _log($"Condition '{step.Label}': {decision.BranchName} branch chosen.");
        static IEnumerable<ConditionNode> Rules(ConditionNode n) => n.Type == "group" ? n.Children.SelectMany(Rules) : [n];
        _conditions.Add(new(step.Label, decision.BranchName, decision.Trace.ToList(),
            condition.Branches.SelectMany(b => Rules(b.When)).SelectMany(r => WorkflowVariables.ReferencedNames(r.Left + " " + r.Right + " " + r.Right2 + " " + r.Selector)).Distinct().ToList()));
        foreach (var a in decision.Action.Set) Assign(a);
        _vars.Set("condition.result", decision.IsTrue);
        _vars.Set("condition.branch", decision.BranchName);
        _branch = decision.Action;
    }

    // ------------------------------------------------------------------ Change Detection
    private async Task ChangeAsync(WorkflowStep step, CancellationToken ct)
    {
        var options = step.Change ?? throw new InvalidDataException("Change Detection has no settings.");
        var api = options.Alert != null ? NewCaller() : null;
        try
        {
            // Alerts recorded but not yet stored (a crash in between) are rebuilt from history; then everything still
            // undelivered is retried (durable outbox; the same event IDs, so a receiver never sees a second event).
            if (api != null)
            {
                RecoverQueuedAlerts(step, options);
                await AlertOutbox.Default.DeliverPendingAsync(_workflow.Id, step.Id, api, _vars, _log, ct);
            }
            var url = await _surface.UrlAsync(ct);
            bool present; string raw;
            if (options.Detect == "visual")
            {
                byte[]? png;
                try { png = await _surface.CaptureVisualAsync(step, options, options.ExcludeSelectors.Select(_vars.Resolve).ToList(), ct); }
                catch (TimeoutException) { png = null; }
                present = png != null; raw = "";
                if (png != null) { var (hash, width, height) = VisualChange.Store(_workflow.Id, step.Id, png); raw = VisualChange.Describe(hash, width, height); }
            }
            else if (options.Target == "page")
            {
                using var page = JsonDocument.Parse(await _surface.ReadPageAsync(JsonSerializer.Serialize(new { mode = "page", exclude = options.ExcludeSelectors.Select(_vars.Resolve) }), ct));
                raw = page.RootElement.GetProperty(options.Detect == "html" ? "html" : "text").GetString() ?? ""; present = true;
            }
            else
            {
                var read = options.Detect switch { "html" => "html", "attribute" => "attr:" + options.Attribute, _ => "text" };
                var value = await _surface.ReadTargetAsync(step, read, options.Detect is "appeared" or "disappeared" ? Math.Min(step.TimeoutMs, 5000) : step.TimeoutMs, ct);
                present = value != null; raw = value ?? "";
            }
            ClearChangeVariables();
            if (!present && options.Detect is not ("appeared" or "disappeared"))
            {
                if (options.WhenMissing == "fail") throw new InvalidOperationException("The monitored element is not on the page. Check the page, or choose what a missing target means in the step.");
                if (options.WhenMissing == "ignore")
                {
                    _vars.Set("change.detected", false); _vars.Set("change.changeType", "missing");
                    _log($"Change Detection '{step.Label}': the target is missing; ignored as configured (no comparison).");
                    Choose(options.WhenUnchanged); return;
                }
            }
            var now = _clock();
            var observation = ChangeComparer.Observe(options, present, raw, now, _executionId);
            var store = new ChangeDetectionStore();
            var outcome = store.Update(_workflow.Id, step.Id, existing =>
            {
                var record = existing ?? new ChangeRecord { WorkflowId = _workflow.Id, StepId = step.Id, Detect = options.Detect };
                record.WorkflowName = _workflow.Name; record.StepLabel = step.Label; record.Detect = options.Detect; record.TargetIdentity = ChangeDetectionStore.TargetIdentity(step);
                var firstRun = record.Baseline == null;
                var engine = _surface.Engine;
                var visual = options.Detect == "visual";
                ChangeObservation? reference = visual ? options.CompareWith switch
                {
                    // Screenshots are compared within one engine only: its own baseline, last capture or a version it took.
                    "baseline" => record.VisualBaselines.GetValueOrDefault(engine),
                    "version" => record.History.FirstOrDefault(h => h.Id == options.VersionId) is { } chosenShot
                        ? chosenShot.Engine == engine ? ChangeComparer.Observe(options, chosenShot.Current.Length > 0, chosenShot.Current, chosenShot.At, chosenShot.ExecutionId)
                            : throw new InvalidOperationException($"The chosen version was taken by the {chosenShot.Engine} engine; screenshots from different engines are never compared. Choose a version taken by the {engine} engine.")
                        : throw new InvalidOperationException("The chosen history version no longer exists. Choose another version to compare with."),
                    _ => record.VisualLast.GetValueOrDefault(engine) ?? record.VisualBaselines.GetValueOrDefault(engine),
                } : options.CompareWith switch
                {
                    "baseline" => record.Baseline,
                    "version" => record.History.FirstOrDefault(h => h.Id == options.VersionId) is { } chosen
                        ? ChangeComparer.Observe(options, chosen.Current.Length > 0 || chosen.ChangeType != "disappeared", chosen.Current, chosen.At, chosen.ExecutionId)
                        : throw new InvalidOperationException("The chosen history version no longer exists. Choose another version to compare with."),
                    _ => record.Last ?? record.Baseline,
                };
                var result = ChangeComparer.Compare(options, reference, observation, (before, after) =>
                {
                    // Pixel comparison of the two stored captures; the difference image is kept for Version History.
                    var a = VisualChange.HashOf(before); var b = VisualChange.HashOf(after);
                    if (a == null || b == null || !File.Exists(VisualChange.PathFor(_workflow.Id, step.Id, a))) return 100;
                    var (percent, diff) = VisualChange.Compare(File.ReadAllBytes(VisualChange.PathFor(_workflow.Id, step.Id, a)), File.ReadAllBytes(VisualChange.PathFor(_workflow.Id, step.Id, b)), options.VisualTolerance);
                    if (percent > 0) File.WriteAllBytes(Path.Combine(VisualChange.FolderFor(_workflow.Id, step.Id), $"diff-{a}-{b}.png"), diff);
                    return percent;
                });
                var sinceLast = record.Last != null && record.Last.Hash != observation.Hash;
                if (record.Baseline == null) { observation.Source = "first run"; record.Baseline = observation; }
                var engineFirstRun = false;
                if (visual)
                {
                    if (!record.VisualBaselines.ContainsKey(engine) && observation.Present)
                    {
                        // Another engine already watched this region: its baseline cannot be compared with this engine's
                        // rendering, so a change made since then is NOT detected by this run. Said plainly, every time.
                        var other = record.VisualBaselines.Where(b => b.Key != engine).OrderBy(b => b.Value.ObservedAt).FirstOrDefault();
                        record.VisualBaselines[engine] = observation;
                        engineFirstRun = true;
                        if (reference == null && other.Value != null)
                            result = result with { Note = $"First screenshot in the {engine} engine: it becomes this engine's baseline. A change made since the {other.Key} baseline ({other.Value.ObservedAt.ToLocalTime():d MMM yyyy HH:mm}) cannot be detected by this run: screenshots from different engines are never compared (they render differently)." };
                    }
                    if (observation.Present) record.VisualLast[engine] = observation;
                    if (result.Compared && reference != null && VisualChange.SizeOf(reference.Value) is { } was && VisualChange.SizeOf(observation.Value) is { } now && was != now)
                        result = result with { Note = result.Note + $" The screenshot size changed from {was} to {now}: if the window or page width changed rather than the content, reset the baseline." };
                }
                var entry = new ChangeHistoryEntry
                {
                    At = now, ExecutionId = _executionId, Previous = reference?.Value ?? "", Current = observation.Value, ChangeType = result.ChangeType, Detected = result.Detected,
                    Difference = result.Difference is { } d ? Signed(d, observation.Currency) : "", Percent = result.Percent is { } p ? p.ToString("0.##", CultureInfo.InvariantCulture) + "%" : "",
                    CurrentNumber = observation.Number, Note = result.Note, Engine = _surface.Engine,
                };
                // Every detected change is its own event (a sequence number makes a value seen again later a new event).
                // Only a run that sees the same value as the previous run, which already matched, is not alerted again
                // (for example comparing with the baseline while nothing moves).
                var unchangedSinceLastRun = record.Last != null && record.Last.Hash == observation.Hash;
                if (result.Detected && options.Alert != null && !(record.LastDetected && unchangedSinceLastRun))
                {
                    record.ChangeSequence++;
                    entry.AlertEventId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_workflow.Id}|{step.Id}|{record.ChangeSequence}|{observation.Hash}")))[..32].ToLowerInvariant();
                    entry.AlertStatus = "queued";
                }
                record.LastDetected = result.Detected;
                entry.Url = url; entry.Baseline = ChangeDetectionStore.Shorten(record.Baseline?.Value ?? observation.Value);
                record.Last = observation; record.Observations++; record.LastObservedAt = now;
                entry.Previous = ChangeDetectionStore.Shorten(entry.Previous); entry.Current = ChangeDetectionStore.Shorten(entry.Current);
                record.History.Add(entry);
                if (record.History.Count > ChangeDetectionStore.MaximumHistory) record.History.RemoveRange(0, record.History.Count - ChangeDetectionStore.MaximumHistory);
                if (options.Detect == "visual")
                    VisualChange.Prune(_workflow.Id, step.Id, record.History.SelectMany(h => new[] { h.Current, h.Previous, h.Baseline })
                        .Append(record.Baseline?.Value ?? "").Append(observation.Value).Append(reference?.Value ?? "")
                        .Concat(record.VisualBaselines.Values.Select(v => v.Value)).Concat(record.VisualLast.Values.Select(v => v.Value)));
                return (record, (result, entry, firstRun, sinceLast, baseline: record.Baseline, engineFirstRun));
            });
            var (res, logged, first, changedSinceLast, baselineObservation, engineFirst) = outcome;
            _vars.Set("change.engineFirstRun", engineFirst);
            if (engineFirst && !first) _log($"WARNING: visual monitor '{step.Label}': {res.Note}");
            _vars.Set("change.detected", res.Detected);
            _vars.Set("change.changeType", res.ChangeType);
            _vars.Set("change.currentValue", observation.Number is { } n && options.Detect is "number" or "price" ? WorkflowValue.Of(n) : WorkflowValue.Of(observation.Value));
            _vars.Set("change.previousValue", res.Reference is { } r ? (r.Number is { } rn && options.Detect is "number" or "price" ? WorkflowValue.Of(rn) : WorkflowValue.Of(r.Value)) : WorkflowValue.NullValue);
            _vars.Set("change.baselineValue", baselineObservation?.Value ?? "");
            // Always defined after the step (null when not applicable, e.g. the first run or text), so templates never break.
            _vars.Set("change.difference", res.Difference is { } diff ? WorkflowValue.Of(diff) : WorkflowValue.NullValue);
            _vars.Set("change.percentChange", res.Percent is { } pct ? WorkflowValue.Of(pct) : WorkflowValue.NullValue);
            _vars.Set("change.currency", observation.Currency);
            _vars.Set("change.changedSinceLastRun", changedSinceLast);
            _vars.Set("change.firstRun", first);
            _vars.Set("change.historyId", logged.Id);
            _log($"Change Detection '{step.Label}' ({_surface.Engine}): {(first ? "first observation, stored as the baseline" : res.ChangeType)}"
                + (res.Reference != null ? $" · was '{WorkflowVariables.Trim(res.Reference.Value)}', now '{WorkflowVariables.Trim(observation.Value)}'" : $" · '{WorkflowVariables.Trim(observation.Value)}'")
                + (logged.Difference.Length > 0 ? $" · {logged.Difference} ({logged.Percent})" : "") + (res.Detected ? " · RULE MATCHED" : "") + (res.Note.Length > 0 ? " · " + res.Note : ""));
            if (logged.AlertEventId.Length > 0 && api != null)
            {
                if (TestIsolation.Active && Environment.GetEnvironmentVariable("AW_TEST_FAIL_AFTER_RECORD") == "1")
                    throw new InvalidOperationException("injected test failure after the change was recorded and before its alert was stored");
                AlertOutbox.Default.Enqueue(new AlertEvent { Id = logged.AlertEventId, WorkflowId = _workflow.Id, StepId = step.Id, HistoryId = logged.Id, CreatedAt = now, Target = options.Alert!, Body = AlertBody(options.Alert!, step, logged, _vars, observation.Currency) });
                await AlertOutbox.Default.DeliverAsync(logged.AlertEventId, api, _vars, _log, ct);
            }
            if (res.Detected && options.SnapshotOnChange)
            {
                var version = DataArchive.Begin(_workflow, "", "changes", _clock());
                await version.AddAsync("snapshot.mhtml", "multipart/related", await _surface.MhtmlAsync(ct), long.MaxValue, ct);
                await version.FinishAsync(new() { ["stepId"] = step.Id, ["executionId"] = _executionId, ["url"] = await _surface.UrlAsync(ct), ["engine"] = _surface.Engine, ["reason"] = "change detected" }, ct);
                _vars.Set("change.snapshotPath", WorkflowValue.OfFile(Path.Combine(version.Directory, "snapshot.mhtml")));
                _log("  Snapshot saved: " + version.Directory);
            }
            Choose(res.Detected ? options.WhenChanged : options.WhenUnchanged);
        }
        finally { api?.Dispose(); }
    }

    private void ClearChangeVariables() => _vars.ClearPrefix("change");

    /// <summary>The alert's body: the user's template (variables inserted JSON-safely) or the standard payload.</summary>
    private string AlertBody(ApiTarget alert, WorkflowStep step, ChangeHistoryEntry e, WorkflowVariables vars, string currency) =>
        alert.Body.Length > 0 ? vars.ResolveJson(alert.Body) : JsonSerializer.Serialize(new
        {
            @event = "change_detected", event_id = e.AlertEventId, workflow = _workflow.Name, workflow_id = _workflow.Id, step_id = step.Id, target = step.Label,
            target_url = e.Url, original_value = e.Baseline, previous_value = e.Previous, current_value = e.Current, difference = e.Difference, percent_change = e.Percent,
            currency, change_type = e.ChangeType, changed_at = e.At.ToString("O", CultureInfo.InvariantCulture), execution_id = e.ExecutionId,
        });

    /// <summary>
    /// A change recorded as "alert queued" whose alert never reached the outbox (AutoWeaver stopped in between) is rebuilt
    /// from its history entry, with the same event ID, and then delivered with the others.
    /// </summary>
    private void RecoverQueuedAlerts(WorkflowStep step, ChangeDetectionOptions options)
    {
        var record = new ChangeDetectionStore().Load(_workflow.Id, step.Id);
        foreach (var e in record?.History.Where(h => h.AlertStatus == "queued" && h.AlertEventId.Length == 32) ?? [])
        {
            if (AlertOutbox.Default.Load(e.AlertEventId) != null) continue;
            var vars = new WorkflowVariables();
            vars.Set("change.currentValue", e.Current); vars.Set("change.previousValue", e.Previous); vars.Set("change.baselineValue", e.Baseline);
            vars.Set("change.difference", e.Difference); vars.Set("change.percentChange", e.Percent); vars.Set("change.changeType", e.ChangeType); vars.Set("change.detected", true);
            vars.SetDynamic("workflow.name", () => WorkflowValue.Of(_workflow.Name)); vars.SetDynamic("workflow.id", () => WorkflowValue.Of(_workflow.Id));
            vars.SetDynamic("workflow.executionId", () => WorkflowValue.Of(e.ExecutionId)); vars.SetDynamic("now", () => WorkflowValue.Of(e.At));
            string body;
            try { body = AlertBody(options.Alert!, step, e, vars, ""); }
            catch (InvalidOperationException) { body = AlertBody(new ApiTarget(), step, e, vars, ""); }   // a template naming other variables: the standard payload
            if (AlertOutbox.Default.Enqueue(new AlertEvent { Id = e.AlertEventId, WorkflowId = _workflow.Id, StepId = step.Id, HistoryId = e.Id, CreatedAt = e.At, Target = options.Alert!, Body = body }))
                _log($"  Alert {e.AlertEventId[..8]} (change at {e.At.ToLocalTime():HH:mm}) was recorded but not stored before; it is queued now.");
        }
    }
    /// <summary>The chosen branch's variables are set first, then the branch is handed to the flow.</summary>
    private void Choose(BranchAction action) { foreach (var a in action.Set) Assign(a); _branch = action; }
    private static string Signed(decimal value, string currency) =>
        (value > 0 ? "+" : value < 0 ? "-" : "") + (currency.Length > 0 ? PriceParser.Format(Math.Abs(value), currency) : Math.Abs(value).ToString("0.##", CultureInfo.InvariantCulture));

    // ------------------------------------------------------------------ Data Fetch (Page Archiving, Information Mapping, Content Discovery)
    private async Task FetchAsync(WorkflowStep step, CancellationToken ct)
    {
        var options = step.Fetch ?? throw new InvalidDataException("Data Fetch has no settings.");
        _vars.ClearPrefix("fetch");
        var version = DataArchive.Begin(_workflow, options.Folder, "data", _clock());
        long budget = options.MaxBytes;
        var records = new List<Dictionary<string, object?>>();
        var texts = new List<string>(); var urls = new List<string>();
        var discovery = options.Discovery;
        var pages = discovery == null ? 1 : discovery.MaxPages;
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(discovery?.TimeoutMs ?? 600000);
        var seenRows = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (options.Source == "response")
            {
                // Information Mapping from an API response the page received (no page reading, no discovery moves).
                var observed = await _surface.ObservedJsonAsync(_vars.Resolve(options.ResponseUrlContains ?? ""), step.TimeoutMs, ct)
                    ?? throw new InvalidOperationException($"No JSON response matching '{options.ResponseUrlContains}' was received by the page. Open or refresh the page that loads it, or check the address part.");
                urls.Add(observed.Url);
                records.AddRange(Mapping.RecordMapper.FromJson(observed.Body, options.ItemsPath, options.Fields, discovery?.MaxItems ?? 5000));
                pages = 0;
            }
            if (options.Source != "response" && discovery is { Mode: "loadMore" or "infiniteScroll" })
            {
                // Load More / infinite scroll: make the moves (until nothing new loads or a limit is reached). A list of items
                // is also read after every move: virtualised lists keep only the visible rows in the page, so reading once
                // at the end lost everything scrolled past (found by the information lifecycle audit). Each distinct record
                // is kept once.
                var readEachMove = options.Target == "fields" && options.RowSelector.Length > 0;
                if (readEachMove) await ReadIntoAsync(step, options, records, texts, seenRows, version, "", ct);
                var moves = 0;
                while (moves < discovery.MaxPages - 1)
                {
                    ct.ThrowIfCancellationRequested();
                    if (DateTimeOffset.UtcNow > deadline) { _log("  Content Discovery stopped at its time limit."); break; }
                    if (discovery.Mode == "loadMore" && JsonSerializer.Deserialize<int>(await _surface.ReadPageAsync(JsonSerializer.Serialize(new { mode = "count", selector = _vars.Resolve(options.RowSelector.Length > 0 ? options.RowSelector : "*") }), ct)) >= discovery.MaxItems) break;
                    if (!await NextAsync(discovery, ct, readEachMove)) { _log($"  Content Discovery: nothing more to load after {moves} move(s)."); break; }
                    moves++;
                    if (discovery.WaitMs > 0) await Task.Delay(discovery.WaitMs, ct);
                    if (readEachMove) await ReadIntoAsync(step, options, records, texts, seenRows, version, "", ct);
                    if (records.Count >= discovery.MaxItems) break;
                }
                pages = 1;
            }
            for (var page = 1; page <= pages; page++)
            {
                ct.ThrowIfCancellationRequested();
                urls.Add(await _surface.UrlAsync(ct));
                var suffix = pages == 1 ? "" : $"-{page:000}";
                var recordsBefore = records.Count;
                {
                    await ReadIntoAsync(step, options, records, texts, seenRows, version, suffix, ct);
                    // After a move, a page that adds nothing new means the next page did not load (or the list ended):
                    // say so and stop, rather than rereading the same page up to the page limit.
                    if (page > 1 && options.RowSelector.Length > 0 && records.Count == recordsBefore)
                    {
                        _log($"  Content Discovery: page {page} added no new records (the next page may not have loaded, or the list has ended); stopping with {records.Count} record(s).");
                        _vars.Set("fetch.stoppedEarly", true);
                        break;
                    }
                    budget = version.Remaining(options.MaxBytes);
                    foreach (var format in options.Formats.Where(f => f is "html" or "screenshot" or "mhtml" or "pdf"))
                    {
                        var (name, type, bytes) = format switch
                        {
                            "html" => ($"page{suffix}.html", "text/html", Encoding.UTF8.GetBytes(await PageHtmlAsync(ct))),
                            "screenshot" => ($"screenshot{suffix}.png", "image/png", await _surface.ScreenshotAsync(ct)),
                            "mhtml" => ($"snapshot{suffix}.mhtml", "multipart/related", await _surface.MhtmlAsync(ct)),
                            _ => ($"page{suffix}.pdf", "application/pdf", await _surface.PdfAsync(ct)),
                        };
                        if (format == "mhtml") RequireMhtml(bytes);
                        await version.AddAsync(name, type, bytes, options.MaxBytes, ct);
                    }
                }
                if (discovery is not { Mode: "nextPage" } || page == pages || records.Count >= discovery.MaxItems) break;
                if (DateTimeOffset.UtcNow > deadline) { _log($"  Content Discovery stopped at its time limit after {page} page(s)."); break; }
                if (!await NextAsync(discovery, ct)) { _log($"  Content Discovery: no more {(discovery.Mode == "infiniteScroll" ? "content" : "pages")} after {page}."); break; }
                if (discovery.WaitMs > 0) await Task.Delay(discovery.WaitMs, ct);
            }
            if (discovery != null && records.Count > discovery.MaxItems) records.RemoveRange(discovery.MaxItems, records.Count - discovery.MaxItems);
            var mappingState = UsesMapping(options) ? ApplyMapping(step, options, records, urls.LastOrDefault()) : null;
            if (FailAfterMappingForChecks) throw new IOException("Simulated failure after reading (checks only).");
            var text = string.Join("\n\n", texts);
            if (options.Formats.Contains("text")) await version.AddAsync("content.txt", "text/plain", Encoding.UTF8.GetBytes(text), options.MaxBytes, ct);
            if (options.Formats.Contains("json")) await version.AddAsync("data.json", "application/json", JsonSerializer.SerializeToUtf8Bytes(records.Count > 0 ? (object)records : new { text }, new JsonSerializerOptions { WriteIndented = true }), options.MaxBytes, ct);
            if (options.Formats.Contains("csv")) await version.AddAsync("data.csv", "text/csv", Encoding.UTF8.GetBytes(Csv(records.Count > 0 ? records : [new() { ["text"] = text }])), options.MaxBytes, ct);
            var metadata = new Dictionary<string, object?>
            {
                ["stepId"] = step.Id, ["step"] = step.Label, ["executionId"] = _executionId, ["engine"] = _surface.Engine, ["target"] = options.Target,
                ["sourceUrls"] = urls.Distinct().ToList(), ["records"] = records.Count, ["contentDiscovery"] = discovery?.Mode,
            };
            await version.FinishAsync(metadata, ct);
            if (options.SaveRecord && records.Count > 0) DataArchive.AppendRecords(_workflow, options.Folder, version, records, urls.LastOrDefault() ?? "");
            // Only now that the records are saved: the next incremental capture compares with this one. Written earlier, a
            // failure in between would have marked records as seen that were never saved (lost for good).
            mappingState?.Commit();
            _vars.Set("fetch.directory", WorkflowValue.OfFile(version.Directory));
            _vars.Set("fetch.versionId", version.Id);
            _vars.Set("fetch.text", text.Length > 100000 ? text[..100000] : text);
            _vars.Set("fetch.count", (decimal)records.Count);
            _vars.Set("fetch.records", new WorkflowValue(WorkflowValue.Array, JsonSerializer.Serialize(records)));
            foreach (var file in version.Files)
                switch (Path.GetExtension(file.Name))
                {
                    case ".mhtml" when !_vars.TryGet("fetch.mhtmlPath", out _): _vars.Set("fetch.mhtmlPath", WorkflowValue.OfFile(file.Path)); break;
                    case ".png" when !_vars.TryGet("fetch.screenshotPath", out _): _vars.Set("fetch.screenshotPath", WorkflowValue.OfFile(file.Path)); break;
                    case ".pdf" when !_vars.TryGet("fetch.pdfPath", out _): _vars.Set("fetch.pdfPath", WorkflowValue.OfFile(file.Path)); break;
                }
            if (records.Count == 1 && options.Target == "fields" && options.RowSelector.Length == 0)
                foreach (var (name, value) in records[0]) _vars.Set("fetch.fields." + name, value is List<string?> list ? new WorkflowValue(WorkflowValue.Array, JsonSerializer.Serialize(list)) : WorkflowValue.Of(value?.ToString()));
            _log($"Data Fetch '{step.Label}' ({_surface.Engine}): {version.Files.Count} file(s), {records.Count} record(s), {urls.Distinct().Count()} page(s) → {version.Directory}");
            if (options.Upload != null)
            {
                var uploaded = await UploadFilesAsync(options.Upload, version.Files.Select(f => (f.Path, f.ContentType)).ToList(), new { version = version.Id, workflow = _workflow.Name, step = step.Label, executionId = _executionId, sourceUrls = urls.Distinct() }, version.Id, ct);
                _vars.Set("fetch.uploaded", uploaded);
                if (uploaded && options.DeleteAfterUpload) { DataArchive.Recycle(version.Directory); _log("  Removed the local copy after the confirmed upload (Recycle Bin)."); }
            }
            DataArchive.ApplyRetention(_workflow, options.Folder, "data", options.RetentionDays, _log);
        }
        catch { version.Abandon(); throw; }
    }

    /// <summary>Steps saved before 0.18 (no types, transformations, keys or response source) keep their exact record shape.</summary>
    private static bool UsesMapping(DataFetchOptions o) => o.Source == "response" || o.KeyFields is { Count: > 0 } || o.Incremental || o.OnInvalid != null
        || o.Fields.Any(f => f.Type != null || f.Transforms is { Count: > 0 } || f.Pattern != null);

    /// <summary>
    /// Information Mapping after reading: transformations and validation, duplicates by key, and comparison with this
    /// step's previous capture (a small state file of record keys and content fingerprints beside its data).
    /// </summary>
    /// <summary>Checks only: fail a capture right after its records were read and mapped (before they are saved).</summary>
    internal static bool FailAfterMappingForChecks { get; set; }

    /// <summary>The comparison state of a capture, written once its records are saved.</summary>
    private sealed record MappingState(string Path, Dictionary<string, string> Keys)
    {
        public void Commit()
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Keys));
            File.Move(temporary, Path, overwrite: true);
        }
    }

    private MappingState ApplyMapping(WorkflowStep step, DataFetchOptions options, List<Dictionary<string, object?>> records, string? baseUrl)
    {
        var (clean, invalid, problems) = Mapping.RecordMapper.Clean(records, options.Fields, options.OnInvalid ?? "skip", baseUrl);
        var statePath = Path.Combine(DataArchive.FolderFor(_workflow, options.Folder, "data"), $"mapping-state-{step.Id}.json");
        Dictionary<string, string>? previous = null;
        try { if (File.Exists(statePath)) previous = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(statePath)); }
        catch (JsonException) { _log("  The previous capture's state could not be read; every record counts as new this time."); }
        // Identity is per website: the same key at another site is another record (never "unchanged" because a different
        // shop happens to have it at the same price).
        var site = Uri.TryCreate(baseUrl, UriKind.Absolute, out var siteUri) ? siteUri.Host.ToLowerInvariant() : "";
        var result = Mapping.RecordMapper.Reconcile(clean, options.KeyFields, previous, options.Incremental, invalid, problems, site);
        // The new state: every record seen now (also the unchanged ones an incremental capture does not save).
        var state = clean.Where(r => r.ContainsKey(Mapping.RecordMapper.KeyField)).GroupBy(r => Mapping.RecordMapper.Scoped(site, (string)r[Mapping.RecordMapper.KeyField]!))
            .ToDictionary(g => g.Key, g => Mapping.RecordMapper.ContentOf(g.First()));
        records.Clear(); records.AddRange(result.Records);
        // An incremental capture holds only changes; the dataset view must know (a full capture also marks changes).
        if (options.Incremental) foreach (var record in records) record[Mapping.RecordMapper.IncrementalField] = "1";
        _vars.Set("fetch.invalid", (decimal)result.Invalid); _vars.Set("fetch.duplicates", (decimal)result.Duplicates);
        _vars.Set("fetch.added", (decimal)result.Added); _vars.Set("fetch.changed", (decimal)result.Changed);
        _vars.Set("fetch.unchanged", (decimal)result.Unchanged); _vars.Set("fetch.removed", (decimal)result.Removed);
        _log($"  Information Mapping: {result.Records.Count} record(s) kept · {result.Invalid} invalid · {result.Duplicates} duplicate(s)"
            + (previous != null ? $" · since the previous capture: {result.Added} added, {result.Changed} changed, {result.Unchanged} unchanged, {result.Removed} removed" : " · first capture")
            + (result.Problems.Count > 0 ? " · e.g. " + result.Problems[0] : ""));
        return new MappingState(statePath, state);
    }

    private async Task ReadIntoAsync(WorkflowStep step, DataFetchOptions options, List<Dictionary<string, object?>> records, List<string> texts, HashSet<string> seen, DataArchive.Version version, string suffix, CancellationToken ct)
    {
        switch (options.Target)
        {
            case "element":
            {
                var text = await _surface.ReadTargetAsync(step, "text", step.TimeoutMs, ct) ?? throw new InvalidOperationException("The element to fetch is not on the page.");
                texts.Add(text);
                if (options.Formats.Contains("html")) { var html = await _surface.ReadTargetAsync(step, "html", step.TimeoutMs, ct) ?? ""; await version.AddAsync($"element{suffix}.html", "text/html", Encoding.UTF8.GetBytes(html), options.MaxBytes, ct); }
                records.Add(new() { ["text"] = text });
                return;
            }
            case "page":
            {
                using var page = JsonDocument.Parse(await _surface.ReadPageAsync(JsonSerializer.Serialize(new { mode = "page", exclude = Array.Empty<string>() }), ct));
                texts.Add(page.RootElement.GetProperty("text").GetString() ?? "");
                return;
            }
            case "table":
            {
                using var table = JsonDocument.Parse(await _surface.ReadPageAsync(JsonSerializer.Serialize(new { mode = "table", selector = _vars.Resolve(step.Selector) }), ct));
                if (table.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("The table to fetch is not on the page.");
                foreach (var row in table.RootElement.EnumerateArray()) Add(row.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.GetString()));
                return;
            }
        }
        var fields = options.Fields.Select(f => new { name = f.Name, selector = _vars.Resolve(f.Selector), read = f.Read, multiple = f.Multiple }).ToList();
        if (options.RowSelector.Length > 0)
        {
            using var rows = JsonDocument.Parse(await _surface.ReadPageAsync(JsonSerializer.Serialize(new { mode = "rows", rowSelector = _vars.Resolve(options.RowSelector), fields }), ct));
            var count = 0;
            foreach (var row in rows.RootElement.EnumerateArray())
            {
                var record = new Dictionary<string, object?>();
                foreach (var f in options.Fields)
                {
                    var v = row.GetProperty(f.Name);
                    record[f.Name] = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? null : x.ToString()).ToList() : v.ValueKind == JsonValueKind.Null ? null : v.ToString();
                }
                if (options.Fields.Where(f => f.Required).Any(f => record[f.Name] is null)) continue;   // a row without a required field is not a record
                Add(record); count++;
            }
            if (count == 0 && options.Fields.Any(f => f.Required)) _log("  No complete records on this page (every record needs its required fields).");
            return;
        }
        using var result = JsonDocument.Parse(await _surface.ReadPageAsync(JsonSerializer.Serialize(new { mode = "fields", fields }), ct));
        var single = new Dictionary<string, object?>();
        foreach (var f in options.Fields)
        {
            var info = result.RootElement.GetProperty(f.Name);
            var n = info.GetProperty("count").GetInt32();
            var values = info.GetProperty("values").EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? null : x.ToString()).ToList();
            if (n == 0 && f.Required) throw new InvalidOperationException($"Field '{f.Name}' was not found on the page ({f.Selector}).");
            if (n > 1 && !f.Multiple) throw new InvalidOperationException($"Field '{f.Name}' matches {n} elements. Make the selector specific, or mark the field as a repeated list.");
            single[f.Name] = f.Multiple ? values : values.FirstOrDefault();
        }
        Add(single);

        void Add(Dictionary<string, object?> record)
        {
            // Load More and infinite scroll re-read items already seen: each distinct record is kept once.
            if (seen.Add(JsonSerializer.Serialize(record))) records.Add(record);
        }
    }

    private async Task<bool> NextAsync(ContentDiscovery discovery, CancellationToken ct, bool screenByScreen = false)
    {
        if (discovery.Mode == "infiniteScroll" && screenByScreen)
        {
            // A list read after every move: about one screen at a time (a virtualised list renders only what is in view,
            // so jumping to the end skipped everything in between). More to come while the page still scrolls or grows.
            var heightBefore = JsonSerializer.Deserialize<double>(await _surface.ReadPageAsync("""{"mode":"height"}""", ct));
            var moved = JsonSerializer.Deserialize<double>(await _surface.ReadPageAsync("""{"mode":"scrollStep"}""", ct));
            await Task.Delay(Math.Max(150, discovery.WaitMs), ct);
            if (moved >= 1) return true;
            var heightAfter = JsonSerializer.Deserialize<double>(await _surface.ReadPageAsync("""{"mode":"height"}""", ct));
            return heightAfter > heightBefore + 1;
        }
        if (discovery.Mode == "infiniteScroll")
        {
            var before = JsonSerializer.Deserialize<double>(await _surface.ReadPageAsync("""{"mode":"height"}""", ct));
            await _surface.ReadPageAsync("""{"mode":"scroll"}""", ct);
            await Task.Delay(Math.Max(500, discovery.WaitMs), ct);
            var after = JsonSerializer.Deserialize<double>(await _surface.ReadPageAsync("""{"mode":"height"}""", ct));
            return after > before + 1;
        }
        var selector = _vars.Resolve(discovery.Selector);
        var urlBefore = await _surface.UrlAsync(ct);
        if (!await _surface.ClickSelectorAsync(selector, 5000, ct)) return false;
        if (discovery.Mode == "nextPage")
        {
            // Wait for the next page: a new address, or new content (single-page sites).
            var until = DateTimeOffset.UtcNow.AddSeconds(15);
            while (DateTimeOffset.UtcNow < until && await _surface.UrlAsync(ct) == urlBefore) await Task.Delay(250, ct);
        }
        return true;
    }

    private async Task<string> PageHtmlAsync(CancellationToken ct)
    {
        using var page = JsonDocument.Parse(await _surface.ReadPageAsync(JsonSerializer.Serialize(new { mode = "page", exclude = Array.Empty<string>() }), ct));
        return page.RootElement.GetProperty("html").GetString() ?? "";
    }

    private static void RequireMhtml(byte[] bytes)
    {
        // A real MHTML archive is a MIME multipart document with the page and its resources, not bare HTML.
        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        if (!head.Contains("MIME-Version", StringComparison.OrdinalIgnoreCase) || !head.Contains("multipart/related", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The browser did not return a valid MHTML archive.");
    }

    private static string Csv(List<Dictionary<string, object?>> records)
    {
        var columns = records.SelectMany(r => r.Keys).Distinct().ToList();
        static string Cell(object? v)
        {
            var s = v is List<string?> list ? string.Join("; ", list) : v?.ToString() ?? "";
            // Cells that a spreadsheet would treat as formulas are prefixed (CSV injection).
            if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;
            return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
        var text = new StringBuilder(string.Join(",", columns.Select(Cell))).Append("\r\n");
        foreach (var r in records) text.Append(string.Join(",", columns.Select(c => Cell(r.GetValueOrDefault(c))))).Append("\r\n");
        return text.ToString();
    }

    // ------------------------------------------------------------------ Report Automation (Download File)
    private async Task DownloadAsync(WorkflowStep step, CancellationToken ct)
    {
        var options = step.Download ?? throw new InvalidDataException("Download File has no settings.");
        _vars.ClearPrefix("download");
        _vars.Set("download.completed", false);
        var folder = DataArchive.FolderFor(_workflow, options.Folder, "downloads");
        var partial = Path.Combine(folder, ".partial");
        Directory.CreateDirectory(partial);
        var capture = await _surface.ClickAndCaptureDownloadAsync(step, partial, options.StartTimeoutMs, options.CompleteTimeoutMs, ct);
        try
        {
            var info = new FileInfo(capture.TempPath);
            if (!info.Exists) throw new InvalidOperationException("The browser reported a download, but no file was saved.");
            if (info.Length > options.MaxBytes) throw new InvalidOperationException($"The downloaded file is {info.Length:N0} bytes, over the step's limit of {options.MaxBytes:N0}. It was not kept.");
            var suggested = DataArchive.SafeFileName(capture.SuggestedName.Length > 0 ? capture.SuggestedName : "download");
            var ext = Path.GetExtension(suggested).TrimStart('.').ToLowerInvariant();
            if (options.AllowedExtensions.Count > 0 && !options.AllowedExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"The download is a .{(ext.Length > 0 ? ext : "?")} file; this step accepts {string.Join(", ", options.AllowedExtensions)}. It was not kept.");
            var now = _clock().ToLocalTime();
            var name = options.FileName.Replace("{name}", Path.GetFileNameWithoutExtension(suggested)).Replace("{ext}", ext.Length > 0 ? ext : "bin")
                .Replace("{date}", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Replace("{time}", now.ToString("HH-mm", CultureInfo.InvariantCulture))
                .Replace("{timestamp}", now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)).Replace("{workflow}", DataArchive.SafeFileName(_workflow.Name));
            var counter = Directory.GetFiles(folder).Length + 1;
            name = DataArchive.SafeFileName(name.Replace("{counter}", counter.ToString(CultureInfo.InvariantCulture)));
            var path = Path.GetFullPath(Path.Combine(folder, name));
            if (!path.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The file name would leave the download folder.");
            if (File.Exists(path))
                switch (options.Overwrite)
                {
                    case "fail": throw new InvalidOperationException($"{name} already exists, and this step never overwrites.");
                    case "overwrite": DataArchive.Recycle(path); break;
                    default:
                        for (var i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                        break;
                }
            File.Move(capture.TempPath, path);
            DataArchive.MarkFromInternet(path, capture.Url);
            var sha = Convert.ToHexString(await SHA256.HashDataAsync(File.OpenRead(path), ct)).ToLowerInvariant();
            var type = DataArchive.ContentType(path);
            _vars.Set("download.completed", true);
            _vars.Set("download.filePath", WorkflowValue.OfFile(path));
            _vars.Set("download.fileName", Path.GetFileName(path));
            _vars.Set("download.size", (decimal)new FileInfo(path).Length);
            _vars.Set("download.contentType", type);
            _vars.Set("download.sha256", sha);
            _log($"Download File '{step.Label}' ({_surface.Engine}): saved {Path.GetFileName(path)} ({new FileInfo(path).Length:N0} bytes, SHA-256 {sha[..12]}…) in {folder}. Downloaded files are never opened or run.");
            if (options.Upload != null)
            {
                var uploaded = await UploadFilesAsync(options.Upload, [(path, type)], new { fileName = Path.GetFileName(path), size = new FileInfo(path).Length, sha256 = sha, workflow = _workflow.Name, step = step.Label, executionId = _executionId }, sha, ct);
                _vars.Set("download.uploaded", uploaded);
                if (uploaded && options.DeleteAfterUpload) { DataArchive.Recycle(path); _log("  Removed the local file after the confirmed upload (Recycle Bin)."); }
            }
            DataArchive.ApplyRetention(_workflow, options.Folder, "downloads", options.RetentionDays, _log);
        }
        finally { try { if (File.Exists(capture.TempPath)) File.Delete(capture.TempPath); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------ API Integration
    private async Task ApiAsync(WorkflowStep step, CancellationToken ct)
    {
        var options = step.Api ?? throw new InvalidDataException("API Request has no settings.");
        var prefix = options.ResultVariable;
        _vars.ClearPrefix(prefix);
        using var caller = NewCaller();
        var body = options.Target.Method is "GET" or "DELETE" || options.Target.Body.Length == 0 ? null : _vars.ResolveJson(options.Target.Body);
        // POST and PATCH are repeated only when the request never reached the server (or the server said "not now"),
        // unless the user marked this endpoint as ignoring duplicates.
        var result = await caller.SendAsync(options.Target, _vars, body, NewExecutionId(), ct,
            uncertainRetry: ApiCaller.IsIdempotent(options.Target.Method) || options.Target.RetryUncertain);
        _vars.Set(prefix + ".statusCode", (decimal)result.StatusCode);
        _vars.Set(prefix + ".succeeded", result.Succeeded);
        try { using var json = JsonDocument.Parse(result.Body); _vars.Set(prefix + ".body", WorkflowValue.OfJson(json.RootElement.Clone())); }
        catch (JsonException) { _vars.Set(prefix + ".body", result.Body); }
        _log($"API Request '{step.Label}': {options.Target.Method} {new Uri(_vars.Resolve(options.Target.Url)).GetLeftPart(UriPartial.Path)} → {(result.StatusCode == 0 ? result.Error : "HTTP " + result.StatusCode)} after {result.Attempts} attempt(s).");
        if (result.StatusCode == 0) throw new InvalidOperationException("The API request got no response: " + result.Error + ".");
    }

    private ApiCaller NewCaller() => new(_surface.ApiProxy ?? throw new InvalidOperationException("This run has no protected network route for API calls; nothing was sent."), null, HandlerForTests);

    private async Task<bool> UploadFilesAsync(ApiTarget target, List<(string Path, string ContentType)> files, object metadata, string key, CancellationToken ct)
    {
        using var caller = NewCaller();
        var all = true;
        foreach (var (path, type) in files)
        {
            var result = await caller.UploadAsync(target, _vars, path, type, JsonSerializer.Serialize(metadata), key + "-" + Path.GetFileName(path), ct);
            _log($"  Upload of {Path.GetFileName(path)}: {(result.Succeeded ? "confirmed (HTTP " + result.StatusCode + ")" : "FAILED (" + result.Error + "); the local file is kept")}");
            all &= result.Succeeded;
            if (!result.Succeeded) break;
        }
        return all;
    }
}

/// <summary>
/// The versioned archive under the data folder (or a folder the user chose):
/// Data\&lt;workflow&gt;\data\&lt;yyyy-MM-dd_HH-mm-ss&gt;_&lt;id&gt;\ with the captured files and metadata.json
/// (UTC time, source URLs, SHA-256 and content type of every file, execution ID). Records are appended to
/// records.jsonl beside the versions (one JSON object per line).
/// </summary>
public static class DataArchive
{
    public sealed record FileEntry(string Name, string Path, string ContentType, long Bytes, string Sha256);

    public sealed class Version
    {
        public string Id { get; init; } = "";
        public string Directory { get; init; } = "";
        public DateTimeOffset CapturedAt { get; init; }
        public List<FileEntry> Files { get; } = new();
        public long Remaining(long limit) => limit - Files.Sum(f => f.Bytes);
        public async Task AddAsync(string name, string contentType, byte[] bytes, long limit, CancellationToken ct)
        {
            if (Files.Sum(f => f.Bytes) + bytes.LongLength > limit) throw new InvalidOperationException($"The capture exceeds the step's size limit of {limit:N0} bytes. Nothing was kept.");
            System.IO.Directory.CreateDirectory(Directory);
            var path = System.IO.Path.Combine(Directory, SafeFileName(name));
            await File.WriteAllBytesAsync(path, bytes, ct);
            Files.Add(new(System.IO.Path.GetFileName(path), path, contentType, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
        }
        public async Task FinishAsync(Dictionary<string, object?> metadata, CancellationToken ct)
        {
            System.IO.Directory.CreateDirectory(Directory);
            metadata["versionId"] = Id; metadata["capturedAt"] = CapturedAt.ToString("O", CultureInfo.InvariantCulture);
            metadata["files"] = Files.Select(f => new { name = f.Name, contentType = f.ContentType, bytes = f.Bytes, sha256 = f.Sha256 }).ToList();
            await File.WriteAllTextAsync(System.IO.Path.Combine(Directory, "metadata.json"), JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), ct);
        }
        /// <summary>A failed capture leaves nothing half-written behind (only files this capture created).</summary>
        public void Abandon() { try { if (System.IO.Directory.Exists(Directory) && !File.Exists(System.IO.Path.Combine(Directory, "metadata.json"))) System.IO.Directory.Delete(Directory, true); } catch (IOException) { } }
    }

    public static string Root => System.IO.Path.Combine(AppPaths.DataRoot, "Monitoring");

    /// <summary>The workflow's folder for a kind of output ("data", "changes", "downloads"): managed, or the user's absolute folder.</summary>
    public static string FolderFor(Workflow workflow, string chosen, string kind)
    {
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            if (!System.IO.Path.IsPathFullyQualified(chosen)) throw new InvalidOperationException("The save folder must be a full path.");
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(chosen, kind == "downloads" ? "" : kind));
        }
        return System.IO.Path.Combine(Root, SafeFileName(workflow.Name).Trim() + "-" + workflow.Id[..Math.Min(8, workflow.Id.Length)], kind);
    }

    public static Version Begin(Workflow workflow, string chosen, string kind, DateTimeOffset at)
    {
        var id = Guid.NewGuid().ToString("N");
        var folder = System.IO.Path.Combine(FolderFor(workflow, chosen, kind), at.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + "_" + id[..6]);
        return new Version { Id = id, Directory = folder, CapturedAt = at.ToUniversalTime() };
    }

    public static string RecordsFile(Workflow workflow, string chosen) => System.IO.Path.Combine(FolderFor(workflow, chosen, "data"), "records.jsonl");

    public static void AppendRecords(Workflow workflow, string chosen, Version version, List<Dictionary<string, object?>> records, string url)
    {
        // Beside the versions, in the data folder: where the records database reads them. (0.11-0.13 wrote one folder up,
        // where the database never looked; RecordsDatabase still reads that legacy file, so those records are not lost.)
        var file = RecordsFile(workflow, chosen);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        using var mutex = CrossProcessLock.Create("records-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.ToLowerInvariant())))[..16]);
        if (!CrossProcessLock.Wait(mutex, TimeSpan.FromSeconds(30))) throw new TimeoutException("Another run is writing this workflow's records; nothing was added. Try again.");
        try
        {
            var text = new StringBuilder();
            foreach (var r in records) text.Append(JsonSerializer.Serialize(new { versionId = version.Id, capturedAt = version.CapturedAt.ToString("O", CultureInfo.InvariantCulture), url, fields = r })).Append(Environment.NewLine);
            AppendWholeLines(file, text.ToString());
        }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>
    /// Appends complete lines in one write, flushed to disk. If an earlier write was cut off (power loss, a killed process)
    /// the file ends mid-line: a line break is written first, so only that damaged line is lost (and skipped by the
    /// reader), never the first new record glued onto it.
    /// </summary>
    internal static void AppendWholeLines(string file, string lines)
    {
        using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var prefix = "";
        if (stream.Length > 0) { stream.Seek(-1, SeekOrigin.End); if (stream.ReadByte() != 10 /* \n */) prefix = Environment.NewLine; }
        stream.Seek(0, SeekOrigin.End);
        var bytes = new UTF8Encoding(false).GetBytes(prefix + lines);
        stream.Write(bytes);
        stream.Flush(true);
    }

    /// <summary>Removes versions (folders with metadata.json) or files of this step's kind older than the retention, inside the step's own folder only.</summary>
    public static void ApplyRetention(Workflow workflow, string chosen, string kind, int days, Action<string> log)
    {
        if (days <= 0) return;
        var folder = FolderFor(workflow, chosen, kind);
        if (!System.IO.Directory.Exists(folder)) return;
        var limit = DateTime.UtcNow.AddDays(-days);
        var removed = 0;
        if (kind == "downloads")
            foreach (var file in System.IO.Directory.GetFiles(folder).Where(f => File.GetCreationTimeUtc(f) < limit)) { Recycle(file); removed++; }
        else
            foreach (var dir in System.IO.Directory.GetDirectories(folder).Where(d => File.Exists(System.IO.Path.Combine(d, "metadata.json")) && System.IO.Directory.GetCreationTimeUtc(d) < limit)) { Recycle(dir); removed++; }
        if (removed > 0) log($"  Retention: {removed} item(s) older than {days} day(s) moved to the Recycle Bin.");
    }

    public static void Recycle(string path)
    {
        if (System.IO.Directory.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        else if (File.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    public static string SafeFileName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (clean.Length == 0 || Regex.IsMatch(clean, @"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\..*)?$", RegexOptions.IgnoreCase)) clean = "_" + clean;
        return clean.Length > 150 ? clean[..150] : clean;
    }

    /// <summary>Windows' mark of a file from the internet (Zone 3): Windows and Office then treat it as untrusted.</summary>
    public static void MarkFromInternet(string path, string url)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n" + (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? "HostUrl=" + u.GetLeftPart(UriPartial.Authority) + "/\r\n" : "")); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static string ContentType(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".csv" => "text/csv", ".txt" => "text/plain", ".json" => "application/json", ".zip" => "application/zip",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xls" => "application/vnd.ms-excel",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".doc" => "application/msword",
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".html" or ".htm" => "text/html",
        ".mhtml" or ".mht" => "multipart/related", ".xml" => "application/xml", _ => "application/octet-stream",
    };
}

/// <summary>A change alert waiting for (or after) delivery. Stored before the first attempt, so a crash cannot lose it.</summary>
public sealed class AlertEvent
{
    public string Id { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public string StepId { get; set; } = "";
    public string HistoryId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public ApiTarget Target { get; set; } = new();
    public string Body { get; set; } = "";
    /// <summary>pending, sent or failed (gave up after <see cref="AlertOutbox.MaximumAttempts"/>).</summary>
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public int LastStatusCode { get; set; }
    public string LastError { get; set; } = "";
}

/// <summary>
/// Durable, idempotent alert delivery: one file per event (event ID = hash of workflow, step, previous and current
/// value), written before delivery. The same event is never stored twice; the API receives the event ID in the body
/// and as the Idempotency-Key header, so a retry after an uncertain failure cannot create a duplicate on a receiver that
/// honours it. Undelivered events are retried on the step's next runs (through that run's network route).
/// </summary>
public sealed class AlertOutbox
{
    public const int MaximumAttempts = 20;
    public static AlertOutbox Default => new();
    public string DirectoryPath { get; }
    public AlertOutbox(string? directory = null) => DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(AppPaths.DataRoot, "AlertOutbox"));
    private string PathFor(string id) => Regex.IsMatch(id, "^[a-f0-9]{32}$") ? Path.Combine(DirectoryPath, id + ".json") : throw new InvalidDataException("Invalid alert event ID.");
    /// <summary>Delivered events move here, so the pending scan stays small however long the history grows.</summary>
    private string SentPathFor(string id) => Path.Combine(DirectoryPath, "sent", Path.GetFileName(PathFor(id)));

    public bool Enqueue(AlertEvent alert)
    {
        Directory.CreateDirectory(DirectoryPath);
        var path = PathFor(alert.Id);
        if (File.Exists(SentPathFor(alert.Id))) return false;   // already delivered: idempotent
        try { using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); JsonSerializer.Serialize(stream, alert); return true; }
        catch (IOException) when (File.Exists(path)) { return false; }   // already recorded: idempotent
    }
    public AlertEvent? Load(string id)
    {
        foreach (var path in new[] { PathFor(id), SentPathFor(id) })
            if (File.Exists(path)) return JsonSerializer.Deserialize<AlertEvent>(File.ReadAllText(path));
        return null;
    }
    public IEnumerable<AlertEvent> Sent() => Directory.Exists(Path.Combine(DirectoryPath, "sent"))
        ? Directory.GetFiles(Path.Combine(DirectoryPath, "sent"), "*.json").Select(f => { try { return JsonSerializer.Deserialize<AlertEvent>(File.ReadAllText(f)); } catch (JsonException) { return null; } }).Where(a => a != null)!
        : [];
    private void Save(AlertEvent alert)
    {
        var path = PathFor(alert.Id); var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(alert)); File.Move(temp, path, true);
    }
    public IEnumerable<AlertEvent> All() => Directory.Exists(DirectoryPath)
        ? Directory.GetFiles(DirectoryPath, "*.json").Select(f => { try { return JsonSerializer.Deserialize<AlertEvent>(File.ReadAllText(f)); } catch (JsonException) { return null; } }).Where(a => a != null)!
        : [];

    public async Task DeliverPendingAsync(string workflowId, string stepId, ApiCaller caller, WorkflowVariables vars, Action<string> log, CancellationToken ct)
    {
        foreach (var alert in All().Where(a => a.Status == "pending" && a.WorkflowId == workflowId && a.StepId == stepId).OrderBy(a => a.CreatedAt).Take(20))
            await DeliverAsync(alert.Id, caller, vars, log, ct);
    }

    public async Task<bool> DeliverAsync(string id, ApiCaller caller, WorkflowVariables vars, Action<string> log, CancellationToken ct)
    {
        // A lock FILE, not a mutex: delivery awaits the network, and the run may resume on another thread, which a mutex
        // (owned by one thread) cannot be released from. The file is released by whichever thread disposes it.
        await using var gate = await LockAsync(id, ct);
        if (gate == null) return false;   // another worker is delivering this alert right now
        {
            var alert = Load(id);
            if (alert == null || alert.Status != "pending") return alert?.Status == "sent";
            var result = await caller.SendAsync(alert.Target, vars, alert.Body, alert.Id, ct);
            alert.Attempts += result.Attempts; alert.LastAttemptAt = DateTimeOffset.UtcNow; alert.LastStatusCode = result.StatusCode; alert.LastError = result.Error;
            alert.Status = result.Succeeded ? "sent" : alert.Attempts >= MaximumAttempts || result.StatusCode is >= 400 and < 500 and not (408 or 425 or 429) ? "failed" : "pending";
            Save(alert);
            if (alert.Status == "sent") { Directory.CreateDirectory(Path.GetDirectoryName(SentPathFor(id))!); File.Move(PathFor(id), SentPathFor(id), true); }
            new ChangeDetectionStore().Update(alert.WorkflowId, alert.StepId, record =>
            {
                if (record?.History.FirstOrDefault(h => h.Id == alert.HistoryId) is { } entry) entry.AlertStatus = alert.Status;
                return (record, 0);
            });
            log($"  Alert {alert.Id[..8]}: {(result.Succeeded ? "delivered (HTTP " + result.StatusCode + ")" : alert.Status == "failed" ? "NOT delivered, given up (" + result.Error + ")" : "not delivered yet (" + result.Error + "); it will be retried on the next run")}");
            return result.Succeeded;
        }
    }

    /// <summary>A cross-process, thread-independent lock for one alert (null when another holder keeps it for 30 s).</summary>
    private async Task<FileStream?> LockAsync(string id, CancellationToken ct)
    {
        var folder = Path.Combine(DirectoryPath, "locks");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileNameWithoutExtension(PathFor(id)) + ".lock");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (DateTime.UtcNow < deadline) { await Task.Delay(25, ct); }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline) { await Task.Delay(25, ct); }   // a lock file being deleted
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }
}

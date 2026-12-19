using System.IO;
using System.Text.Json;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// AI Recovery Mode in the Background engine: the one place where a recorded step that failed because the website
/// changed (target missing or ambiguous, navigation checkpoint not reached) is handed to the central
/// <see cref="AiRecoveryOrchestrator"/>. VPN, firewall, dialog, authentication and other hard stops never reach it.
/// </summary>
public sealed partial class PlaywrightWorkflowRunner
{
    private AiRecoveryOrchestrator? _aiRecovery;
    private IAiProvider? _aiRecoveryProvider;
    private string _aiRecoveryExecution = "";
    private readonly List<WorkflowStep> _completedForRecovery = new();
    /// <summary>Later recorded steps whose work an AI recovery already did (skipped with that status, never silently).</summary>
    private readonly HashSet<WorkflowStep> _replacedByRecovery = new(ReferenceEqualityComparer.Instance);

    private void ReleaseRecovery()
    {
        // Injected providers belong to their caller and can span repetitions.
        var owned = ReferenceEquals(_aiRecoveryProvider, _aiStepProviderForTests) ? null : _aiRecoveryProvider;
        _aiRecovery = null;
        _aiRecoveryProvider = _aiStepProviderForTests = null;
        _aiRecoveryExecution = "";
        _recoverySettings = null;
        _completedForRecovery.Clear();
        _replacedByRecovery.Clear();
        try { owned?.Dispose(); }
        catch (Exception ex) { BrowserCrashGuard.Trace("bg: recovery cleanup failed " + ex.GetType().Name); }
    }

    private void PrepareAiRecovery(BackgroundBrowserOptions settings, string proxy)
    {
        _aiStepProviderForTests = settings.AiProviderForTests;
        _unattendedRun = settings.ReportMetadata?.RunMode?.StartsWith("scheduled", StringComparison.Ordinal) == true || settings.ReportMetadata?.RunMode == JobReporting.ForceRunMode || settings.AiRecovery is { Enabled: true };
        if (settings.AiRecovery is not { Enabled: true } recovery || settings.AiAgent is not { } agent) return;
        _recoverySettings = recovery;
        try
        {
            if (settings.AiProviderForTests == null) ChatGptSignIn.RequireAllowed(agent, unattended: true);
            // A local model drives recovery only after it proved reliable at choosing page elements (not merely fast).
            if (settings.AiProviderForTests == null && agent.Provider == "local-ai" && LocalAi.LocalAiReliability.RecoveryRefusal(agent.EffectiveModel) is { } refusal)
                throw new InvalidDataException("AI Recovery needs a reliable model: " + refusal);
            _aiRecoveryProvider = settings.AiProviderForTests ?? AiProviders.Create(agent, TestIsolation.AiRouteForLiveChecks ?? new Uri(proxy));
            _aiRecoveryExecution = WorkflowStepExecutor.NewExecutionId();
            _aiRecovery = new AiRecoveryOrchestrator(recovery, agent, _aiRecoveryProvider, line => Log?.Invoke(line), System.IO.Path.Combine(settings.ArtifactsDirectory, "ai-recovery"),
                name => _vars != null && _vars.TryGet(name, out var v) && !_vars.IsProtected(name) ? v : _variables.TryGetValue(name, out var s) ? WorkflowValue.Of(s) : null,
                step => { try { return Resolve(step.Value); } catch (Exception) { return null; } });
            Log?.Invoke($"AI Recovery Mode is on for this scheduled run ({agent.Name}, {agent.EffectiveModel}; up to {recovery.MaxIncidentsPerRun} recoveries).");
        }
        catch (Exception ex) when (ex is AiProviderException or InvalidDataException or UriFormatException)
        {
            Log?.Invoke("AI Recovery Mode is on but cannot be used in this run: " + ex.Message + " The run continues without it.");
        }
    }

    /// <summary>Runs a recorded step; a website-change failure in a scheduled run with AI Recovery Mode gets recovered, then the same step is retried.</summary>
    private async Task ExecuteWithRecoveryAsync(Workflow workflow, IPage page, WorkflowStep step, IReadOnlyList<WorkflowStep> following, ApiValueProvider api, CancellationToken ct, double speed,
        Func<Task<bool>>? matchBeforeAi)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await ExecuteAsync(step, api, ct, speed).WaitAsync(ct); _completedForRecovery.Add(step); return; }
            catch (Exception ex) when (_aiRecovery != null && attempt < 3 && !ct.IsCancellationRequested && Recoverable(_stepStage, ex) && _aiRecovery.CanStartIncident
                && step.Kind is not ("manual" or "agent") && !step.Sensitive)
            {
                // Scheduled AI recovery can act, skip or replace a step. Give a
                // verified recording first refusal before any such intervention.
                if (matchBeforeAi != null && Recipes.RecipeRecoveryCoordinator.IsMismatch(ex, _stepStage)
                    && await matchBeforeAi()) throw;
                _scheduledErrorObserved?.Invoke(step.Id);
                var failure = _stepStage switch
                {
                    "browser action" => "the element is there but cannot be used (covered by a dialog or popup, hidden or disabled)",
                    "navigation checkpoint" or "auto-submit navigation verification" => "the expected page did not appear (unexpected navigation or a new intermediate page)",
                    _ when ex.Message.Contains("ambiguous", StringComparison.OrdinalIgnoreCase) => "the recorded element now matches several elements",
                    _ => "the recorded element was not found (changed button, new field, new question, modal or layout change)",
                };
                var stage = _stepStage;
                _stepStage = "AI recovery";
                var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
                var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { origin };
                foreach (var extra in _recoverySettings?.ExtraOrigins ?? []) if (Uri.TryCreate(extra, UriKind.Absolute, out var u)) allowed.Add(u.GetLeftPart(UriPartial.Authority));
                // Top-level navigation to any other website is blocked while the AI acts.
                Func<IRoute, Task> guard = route => route.Request.IsNavigationRequest && route.Request.Frame.ParentFrame == null
                    && Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var target) && !allowed.Contains(target.GetLeftPart(UriPartial.Authority)) ? route.AbortAsync() : route.FallbackAsync();
                await page.Context.RouteAsync("**/*", guard);
                RecoveryOutcome outcome;
                try { outcome = await _aiRecovery.RecoverAsync(new RecoveryBrowser(this, page, api, speed), workflow, _aiRecoveryExecution, step, _completedForRecovery, following, failure, ct); }
                finally { try { await page.Context.UnrouteAsync("**/*", guard); } catch (PlaywrightException) { } _stepStage = stage; }
                _evidence.Add(new { aiRecovery = _aiRecovery.Incidents, step.Id, outcome.Resumed, outcome.Reason, outcome.Actions });
                if (outcome.Resumed && ReferenceEquals(outcome.ResumeAt, step)) { Log?.Invoke($"Retrying '{step.Label}' after AI Recovery."); continue; }
                if (outcome.Resumed)
                {
                    // The AI's actions did the work of these navigation steps: they are recorded as replaced, not passed.
                    foreach (var replaced in outcome.Replaced ?? []) _replacedByRecovery.Add(replaced);
                    step.Status = "Replaced by AI Recovery";
                    _completedForRecovery.Add(step);
                    return;
                }
                if (_recoverySettings?.WhenUnrecovered == "skip" && step.Outcome == null)
                {
                    Log?.Invoke($"AI Recovery could not recover '{step.Label}'; skipping only this step as configured ({outcome.Reason}).");
                    step.Status = "Skipped after AI Recovery";
                    return;
                }
                throw new InvalidOperationException($"{ex.Message} AI Recovery could not recover: {outcome.Reason}", ex);
            }
        }
    }

    /// <summary>
    /// The step's action ran but its required outcome did not appear (for example the form now shows a validation
    /// message, or the website went to an unexpected page). In a scheduled run with AI Recovery Mode the AI looks at the
    /// page; it hands back only when the outcome is verified.
    /// </summary>
    private async Task VerifyOutcomeWithRecoveryAsync(Workflow workflow, IPage page, WorkflowStep step, IReadOnlyList<WorkflowStep> following, ApiValueProvider api, CancellationToken ct, double speed)
    {
        _stepStage = "required outcome";
        try { await VerifyOutcomeAsync(step, ct); }
        catch (Exception ex) when (_aiRecovery != null && !ct.IsCancellationRequested && ex is TimeoutException or InvalidOperationException && _aiRecovery.CanStartIncident
            && step.Kind is not ("manual" or "agent") && !step.Sensitive
            // The step already sent an order-like request (or is marked never to repeat): recovery could do it again.
            && step.Repeat != ActionSafety.Never && !ActionSafety.MayHaveCommitted(step, Observations.RequestsForLatest(step.Id)))
        {
            _scheduledErrorObserved?.Invoke(step.Id);
            Log?.Invoke($"'{step.Label}' ran but its expected result did not appear ({AiProviders.Trim(ex.Message, 140)}). AI Recovery looks at the page.");
            _stepStage = "AI recovery";
            var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { origin };
            foreach (var extra in _recoverySettings?.ExtraOrigins ?? []) if (Uri.TryCreate(extra, UriKind.Absolute, out var u)) allowed.Add(u.GetLeftPart(UriPartial.Authority));
            Func<IRoute, Task> guard = route => route.Request.IsNavigationRequest && route.Request.Frame.ParentFrame == null
                && Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var target) && !allowed.Contains(target.GetLeftPart(UriPartial.Authority)) ? route.AbortAsync() : route.FallbackAsync();
            await page.Context.RouteAsync("**/*", guard);
            RecoveryOutcome outcome;
            try
            {
                outcome = await _aiRecovery.RecoverAsync(new RecoveryBrowser(this, page, api, speed), workflow, _aiRecoveryExecution, step, _completedForRecovery, following,
                    "the action ran but its expected result did not appear (a validation message, a changed form rule or an unexpected page)", ct,
                    satisfied: async c => { try { await VerifyOutcomeAsync(step, c); return true; } catch (Exception) when (!c.IsCancellationRequested) { return false; } });
            }
            finally { try { await page.Context.UnrouteAsync("**/*", guard); } catch (PlaywrightException) { } _stepStage = "required outcome"; }
            _evidence.Add(new { aiRecovery = _aiRecovery.Incidents, step.Id, outcome.Resumed, outcome.Reason, outcome.Actions, kind = "outcome" });
            if (!outcome.Resumed) throw new InvalidOperationException($"{ex.Message} AI Recovery could not recover: {outcome.Reason}", ex);
            Log?.Invoke($"'{step.Label}': the expected result appeared after AI Recovery.");
        }
    }

    private AiRecoverySettings? _recoverySettings;
    private IAiProvider? _aiStepProviderForTests;
    private bool _unattendedRun;

    /// <summary>
    /// Failures AI Recovery may handle: the website changed (RepairPlanner's rule), or the recorded element exists but
    /// the action timed out on it (a modal, overlay or newly hidden control). Network, VPN, firewall, dialog and other
    /// failures never qualify.
    /// </summary>
    private static bool Recoverable(string stage, Exception error) =>
        error is not Navigation.NavigationMismatchException   // a different record or account is never "repaired"
        && (RepairPlanner.IsWebsiteChange(stage, error) || stage == "browser action" && error is System.TimeoutException);

    /// <summary>The Background engine's side of a recovery: observation, validated actions, the hand-back check.</summary>
    private sealed class RecoveryBrowser(PlaywrightWorkflowRunner runner, IPage page, ApiValueProvider api, double speed) : IRecoveryBrowser
    {
        public async Task<RecoveryObservation> ObserveAsync(bool screenshot, IReadOnlyList<string> exclude, CancellationToken ct)
        {
            var nonce = Guid.NewGuid().ToString("N");
            var json = await page.EvaluateAsync<string>("(args) => JSON.stringify((" + ObservationScript + ")(args.nonce, args.exclude))", new { nonce, exclude }).WaitAsync(ct);
            var observation = JsonSerializer.Deserialize<RecoveryObservation>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            observation.Url = page.Url;
            try { observation.Title = await page.TitleAsync(); } catch (PlaywrightException) { }
            if (screenshot)
            {
                // The visible part only, compressed; excluded regions are hidden for the capture.
                try
                {
                    if (exclude.Count > 0) await page.EvaluateAsync("(sel) => { for (const s of sel) { try { document.querySelectorAll(s).forEach(e => { e.dataset.awHidden = e.style.visibility || '-'; e.style.visibility = 'hidden'; }); } catch (_) {} } }", exclude);
                    observation.Screenshot = await page.ScreenshotAsync(new() { Type = ScreenshotType.Jpeg, Quality = 70, Timeout = 15000, Animations = ScreenshotAnimations.Disabled }).WaitAsync(ct);
                }
                catch (PlaywrightException) { observation.Screenshot = null; }
                finally { try { await page.EvaluateAsync("() => document.querySelectorAll('[data-aw-hidden]').forEach(e => { e.style.visibility = e.dataset.awHidden === '-' ? '' : e.dataset.awHidden; delete e.dataset.awHidden; })"); } catch (PlaywrightException) { } }
            }
            return observation;
        }

        public async Task<bool> StepReadyAsync(WorkflowStep failed, CancellationToken ct)
        {
            if (failed is { Kind: "navigate", Value: "checkpoint" })
                return Uri.TryCreate(runner.Resolve(failed.Url), UriKind.Absolute, out var expected) && Uri.TryCreate(page.Url, UriKind.Absolute, out var now)
                    && now.GetLeftPart(UriPartial.Authority).Equals(expected.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) && now.AbsolutePath.TrimEnd('/') == expected.AbsolutePath.TrimEnd('/');
            if (string.IsNullOrWhiteSpace(failed.Selector)) return false;
            var probe = new WorkflowStep { Id = failed.Id, Kind = "extract", Label = failed.Label, Selector = failed.Selector, Candidates = failed.Candidates, Context = failed.Context, TimeoutMs = 1500, DelayMs = 0 };
            try { var target = await runner.FindAsync(page, probe, ct, speed); return await target.IsVisibleAsync() && await target.IsEnabledAsync(); }
            catch (Exception ex) when (ex is System.TimeoutException or InvalidOperationException or PlaywrightException) { return false; }
        }

        public async Task ExecuteAsync(string actionType, RecoveryElement? element, string? value, CancellationToken ct)
        {
            var selector = element?.Key ?? "";
            switch (actionType)
            {
                case "wait": await Task.Delay(1500, ct); return;
                case "scroll_page": await page.Mouse.WheelAsync(0, 700); await Task.Delay(400, ct); return;
                case "scroll_to": await page.Locator(selector).ScrollIntoViewIfNeededAsync(new() { Timeout = 5000 }); return;
            }
            var kind = actionType == "press_key" ? "key" : actionType;
            var step = new WorkflowStep { Kind = kind, Label = "AI Recovery · " + (element?.Label ?? kind), Selector = selector, Value = value ?? "", TimeoutMs = 10000, DelayMs = 0 };
            await runner.ExecuteAsync(step, api, ct, speed);
        }

        public async Task SettleAsync(CancellationToken ct)
        {
            try { await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 8000 }); } catch (PlaywrightException) { } catch (System.TimeoutException) { }
            await Task.Delay(600, ct);
        }
    }

    /// <summary>
    /// The page as numbered elements (E001…) with roles, labels, states and options, plus the visible text, headings,
    /// messages and dialogs. Passwords, hidden and file inputs are never listed; excluded regions are left out.
    /// </summary>
    private const string ObservationScript = """
    (nonce, exclude) => {
      const excluded = [];
      for (const s of exclude || []) { try { excluded.push(...document.querySelectorAll(s)); } catch (_) {} }
      const isExcluded = e => excluded.some(x => x === e || x.contains(e));
      const visible = e => { const b = e.getBoundingClientRect(), s = getComputedStyle(e); return b.width > 0 && b.height > 0 && s.display !== 'none' && s.visibility !== 'hidden' && !e.closest('[inert]'); };
      const clean = t => (t || '').replace(/\s+/g, ' ').trim();
      const labelOf = e => {
        const editable = e.matches('input,textarea,select,[contenteditable="true"]');
        const referenced = (e.getAttribute('aria-labelledby') || '').split(/\s+/).map(id => document.getElementById(id)?.textContent || '').join(' ');
        return clean(e.getAttribute('aria-label') || referenced || Array.from(e.labels || []).map(l => l.textContent).join(' ') || e.getAttribute('placeholder') || e.getAttribute('title') || (!editable ? e.innerText : '') || e.getAttribute('name') || e.getAttribute('value') || '').slice(0, 160);
      };
      const result = { elements: [], text: '', headings: [], messages: [], dialogs: [] };
      const roots = [document]; let id = 0;
      while (roots.length && result.elements.length < 150) {
        const scope = roots.shift();
        for (const e of scope.querySelectorAll('*')) {
          if (e.shadowRoot) roots.push(e.shadowRoot);
          if (!e.matches('a[href],button,input,textarea,select,summary,[role="button"],[role="link"],[role="checkbox"],[role="radio"],[role="combobox"],[role="option"],[role="tab"],[role="menuitem"],[role="switch"],[contenteditable="true"]')) continue;
          if (!visible(e) || isExcluded(e)) continue;
          const type = (e.getAttribute('type') || '').toLowerCase();
          if (['password', 'hidden', 'file'].includes(type)) continue;
          const auto = (e.getAttribute('autocomplete') || '').toLowerCase();
          if (auto.startsWith('cc-') || auto === 'one-time-code' || auto.includes('password')) continue;
          const editable = e.matches('textarea,[contenteditable="true"]') || (e.localName === 'input' && !['checkbox', 'radio', 'button', 'submit', 'reset', 'image', 'range', 'color'].includes(type));
          const key = nonce + '-' + id; e.setAttribute('data-autoweaver-recovery', key);
          const checkable = type === 'checkbox' || type === 'radio' || ['checkbox', 'radio', 'switch'].includes(e.getAttribute('role'));
          result.elements.push({
            Id: 'E' + String(id + 1).padStart(3, '0'), Key: '[data-autoweaver-recovery="' + key + '"]',
            Role: e.getAttribute('role') || (e.localName === 'a' ? 'link' : e.localName === 'select' ? 'listbox' : checkable ? type : editable ? 'textbox' : e.localName === 'button' || type === 'submit' ? 'button' : e.localName),
            Tag: e.localName, Type: type, Label: labelOf(e),
            Value: e.localName === 'select' ? clean(e.selectedOptions?.[0]?.label || '') : editable ? String(e.value ?? e.innerText ?? '').slice(0, 80) : '',
            Required: e.required === true || e.getAttribute('aria-required') === 'true',
            Checked: checkable ? (e.checked === true || e.getAttribute('aria-checked') === 'true') : null,
            Disabled: !!e.disabled || e.getAttribute('aria-disabled') === 'true',
            Options: e.localName === 'select' ? Array.from(e.options).slice(0, 40).map(o => clean(o.label).slice(0, 80)) : [],
            Editable: editable,
            Stable: e.id && !/^\d|[^\w-]/.test(e.id) && document.querySelectorAll('#' + e.id).length === 1 ? '#' + e.id
              : e.getAttribute('name') && document.querySelectorAll(e.localName + '[name="' + e.getAttribute('name') + '"]').length === 1 ? e.localName + '[name="' + e.getAttribute('name') + '"]' : '',
          });
          id++;
          if (result.elements.length >= 150) break;
        }
      }
      const textRoot = document.body;
      const hidden = excluded.map(e => [e, e.style.display]); hidden.forEach(([e]) => e.style.display = 'none');
      result.text = clean(textRoot?.innerText || '').slice(0, 12000);
      hidden.forEach(([e, d]) => { e.style.display = d; });
      result.headings = Array.from(document.querySelectorAll('h1,h2,h3')).filter(visible).map(h => clean(h.innerText).slice(0, 120)).slice(0, 15);
      result.messages = Array.from(document.querySelectorAll('[role="alert"],[aria-live="assertive"],[aria-live="polite"]')).filter(visible).map(m => clean(m.innerText).slice(0, 200)).filter(Boolean).slice(0, 10)
        .concat(Array.from(document.querySelectorAll('input:invalid,textarea:invalid,select:invalid')).filter(visible).map(i => clean(labelOf(i) + ': ' + i.validationMessage).slice(0, 200)).slice(0, 10));
      result.dialogs = Array.from(document.querySelectorAll('[role="dialog"],[role="alertdialog"],dialog[open]')).filter(visible).map(d => clean(d.getAttribute('aria-label') || d.querySelector('h1,h2,h3')?.innerText || d.innerText).slice(0, 160)).slice(0, 5);
      return result;
    }
    """;
}

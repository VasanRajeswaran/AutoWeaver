using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed partial class PlaywrightWorkflowRunner
{
    private HostedModelClient? _model;
    private int _aiCallsRemaining, _aiMaxActions;
    private bool _useAiRecovery;
    private sealed class AiControl
    {
        public AiControl() { }
        public string Selector { get; set; } = "";
        public string Label { get; set; } = "";
        public string Tag { get; set; } = "";
        public string Type { get; set; } = "";
        public bool Disabled { get; set; }
        public string[] Options { get; set; } = [];
    }
    private async Task<List<AiControl>> ObserveAiAsync(IPage page, BrowserStepContext context, CancellationToken ct)
    {
        var root = Locator(page, context, "body");
        var json = await root.EvaluateAsync<string>("(root, nonce) => JSON.stringify((" + InventoryScript + ")(root, nonce))", Guid.NewGuid().ToString("N")).WaitAsync(ct);
        return JsonSerializer.Deserialize<List<AiControl>>(json) ?? throw new InvalidOperationException("The page observation was unavailable.");
    }
    private async Task<ModelProposal> AskAiAsync(string goal, List<AiControl> controls, bool discoverOnly, CancellationToken ct)
    {
        if (_model == null) throw new InvalidOperationException("Configure a hosted model in AI settings before using AI features.");
        if (_aiCallsRemaining-- <= 0) throw new InvalidOperationException("This run reached its configured model-call limit.");
        var response = await _model.ProposeAsync(goal, JsonSerializer.Serialize(controls), discoverOnly, ct);
        if (response.Action is not ("done" or "wait" or "stop") && !controls.Any(c => c.Selector == response.Selector && !c.Disabled))
            throw new InvalidOperationException("AI proposed a target outside the current visible inventory. No action was performed.");
        return response;
    }
    private async Task<ILocator> RecoverWithAiAsync(IPage page, WorkflowStep step, CancellationToken ct)
    {
        var controls = await ObserveAiAsync(page, step.Context, ct);
        var proposal = await AskAiAsync("Find exactly the target for this recorded action; do not execute it. Action: " + step.Kind + ". Recorded intent: " + step.Label + ". If identity is uncertain, stop.", controls, true, ct);
        if (proposal.Action != "target") throw new InvalidOperationException("AI could not identify the recorded target confidently. Retarget this step in the inspector.");
        var target = Locator(page, step.Context, proposal.Selector);
        if (await target.CountAsync() != 1) throw new InvalidOperationException("The AI target is no longer unique.");
        Log?.Invoke("AI proposed a current target. Executing once and checking the required outcome.");
        return target;
    }

    private async Task RunAgentAsync(IPage page, WorkflowStep step, ApiValueProvider api, CancellationToken ct)
    {
        if (step.Outcome == null) throw new InvalidOperationException("Autonomous steps require an explicit result check.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(step.TimeoutMs);
        var token = deadline.Token;
        using var cancelBrowser = token.Register(() => { _ = CloseQuietly(page.Context); });
        var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var history = new List<string>();
        var recovery = _useAiRecovery; _useAiRecovery = false;
        Func<IRoute, Task> navigationGuard = route => route.Request.IsNavigationRequest && route.Request.Frame.ParentFrame == null
            && new Uri(route.Request.Url).GetLeftPart(UriPartial.Authority) != origin ? route.AbortAsync() : route.FallbackAsync();
        await page.Context.RouteAsync("**/*", navigationGuard);
        try
        {
            for (var index = 0; index < _aiMaxActions; index++)
            {
                token.ThrowIfCancellationRequested(); CheckDialogs();
                if (new Uri(page.Url).GetLeftPart(UriPartial.Authority) != origin) throw new InvalidOperationException("The autonomous step left its allowed page origin.");
                var controls = await ObserveAiAsync(page, step.Context, token);
                var goal = step.Value + "\nPrevious completed actions: " + string.Join(", ", history.TakeLast(10));
                var proposal = await AskAiAsync(goal, controls, false, token);
                if (proposal.Action == "done") return; // The caller must still verify the configured outcome.
                if (proposal.Action == "stop") throw new InvalidOperationException("AI stopped because it could not confidently complete this task.");
                if (proposal.Action == "wait") { await Task.Delay(750, token); continue; }
                var control = controls.Single(c => c.Selector == proposal.Selector);
                if (proposal.Action == "key" && !new[] { "Enter", "Tab", "Escape", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Space", "Home", "End", "Control+A" }.Contains(proposal.Value))
                    throw new InvalidOperationException("AI proposed a keyboard command outside the allowed set.");
                var signature = proposal.Action + "|" + new Uri(page.Url).GetLeftPart(UriPartial.Path) + "|" + control.Tag + "|" + control.Label + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(proposal.Value)));
                if (!seen.Add(signature)) throw new InvalidOperationException("AI attempted to repeat a completed action. The task stopped for review.");
                if (proposal.Action == "click")
                {
                    var href = await Locator(page, step.Context, proposal.Selector).GetAttributeAsync("href");
                    if (href != null && Uri.TryCreate(new Uri(page.Url), href, out var next) && next.GetLeftPart(UriPartial.Authority) != origin)
                        throw new InvalidOperationException("Autonomous navigation is limited to the current origin. Add an explicit navigation step for another site.");
                }
                var action = new WorkflowStep { Kind = proposal.Action, Selector = proposal.Selector, Value = proposal.Value, Context = step.Context, TimeoutMs = Math.Min(step.TimeoutMs, 10000), DelayMs = 0 };
                Log?.Invoke($"Autonomous action {index + 1}/{_aiMaxActions}: {proposal.Action}.");
                await ExecuteAsync(action, api, token).WaitAsync(token);
                history.Add(proposal.Action + " " + control.Label);
            }
            throw new InvalidOperationException("Autonomous task reached its action limit before completion.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new System.TimeoutException("Autonomous task exceeded its time limit."); }
        finally { _useAiRecovery = recovery; try { await page.Context.UnrouteAsync("**/*", navigationGuard); } catch (PlaywrightException) { } }
    }

    private const string InventoryScript = """
    (root, nonce) => {
      const result = [], roots = [root]; let id = 0;
      while (roots.length && result.length < 100) {
        const scope = roots.shift();
        for (const e of scope.querySelectorAll('*')) {
          if (e.shadowRoot) roots.push(e.shadowRoot);
          if (!e.matches('a[href],button,input,textarea,select,[role="button"],[role="checkbox"],[role="combobox"],[contenteditable="true"]')) continue;
          const style = getComputedStyle(e), box = e.getBoundingClientRect();
          if (!box.width || !box.height || style.display === 'none' || style.visibility === 'hidden' || e.closest('[inert]')) continue;
          const type = (e.getAttribute('type') || '').toLowerCase();
          if (['password','hidden','file'].includes(type)) continue;
          const editable = e.matches('input,textarea,select,[contenteditable="true"]');
          const referenced = (e.getAttribute('aria-labelledby') || '').split(/\s+/).map(id => e.getRootNode().getElementById?.(id)?.textContent || '').join(' ');
          const label = (e.getAttribute('aria-label') || referenced.trim() || Array.from(e.labels || []).map(l => l.textContent).join(' ') || e.getAttribute('placeholder') || (!editable ? e.innerText : '') || e.getAttribute('name') || '').replace(/\s+/g,' ').trim().slice(0,160);
          const key = nonce + '-' + id++; e.setAttribute('data-autoweaver-ai', key);
          result.push({Selector:'[data-autoweaver-ai="'+key+'"]',Label:label,Tag:e.localName,Type:type,Disabled:!!e.disabled || e.getAttribute('aria-disabled')==='true',Options:e.localName==='select' ? Array.from(e.options).slice(0,30).map(o=>o.label.slice(0,80)) : []});
          if (result.length >= 100) break;
        }
      }
      return result;
    }
    """;
}

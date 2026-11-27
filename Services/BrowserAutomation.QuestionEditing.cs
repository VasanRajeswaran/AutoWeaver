using System.Text.Json;
using AutoWeaver.Models;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services;

public sealed partial class BrowserAutomation
{
    private readonly Dictionary<(string Url, string Original), QuestionMatch> _recordedQuestionRules = new();
    private readonly List<WorkflowStep> _questionRecordingSteps = new();
    private void PrepareQuestionRecording() { _recordedQuestionRules.Clear(); _questionRecordingSteps.Clear(); }
    private void ApplyRecordedQuestion(WorkflowStep step)
    {
        if (step.Sensitive || step.Context.Frames.Count > 0 || !TargetMatch.IdentityKind(step)) return;
        var original = QuestionMatching.Recorded(step);
        if (!original.Prefix && _recordedQuestionRules.TryGetValue((step.Url, original.Text), out var rule))
        {
            step.Question = new() { Pattern = rule.Pattern, Prefix = rule.Prefix };
            try { QuestionMatching.Validate(step); }
            catch (System.IO.InvalidDataException) { step.Question = null; }
        }
    }
    internal int SaveRecordedQuestionRule(string page, string original, QuestionMatch rule)
    {
        if (!IsRecording || CurrentUrl != page) throw new InvalidOperationException("Recording moved to another page.");
        if (QuestionMatching.Error(rule) is { } error) throw new InvalidOperationException(error);
        _recordedQuestionRules[(page, original)] = rule;
        var updated = 0;
        foreach (var step in _questionRecordingSteps)
        {
            if (step.Url != page || QuestionMatching.Recorded(step) != (original, false)) continue;
            ApplyRecordedQuestion(step);
            if (step.Question != null) { step.Refresh(); StepAmended?.Invoke(step); updated++; }
        }
        return updated;
    }
    private async Task AddQuestionContextMenuAsync(CoreWebView2ContextMenuRequestedEventArgs args)
    {
        if (args.ContextMenuTarget.FrameUri != CurrentUrl) return;
        using var deferral = args.GetDeferral();
        try
        {
            var raw = await ExecuteScriptAsync("window.__autoweaver?.questionContextInfo() ?? null").WaitAsync(TimeSpan.FromSeconds(3));
            using var data = JsonDocument.Parse(raw);
            if (!IsRecording || data.RootElement.ValueKind != JsonValueKind.Object) return;
            var id = data.RootElement.GetProperty("id").GetInt32();
            var original = data.RootElement.GetProperty("original").GetString() ?? "";
            var pattern = data.RootElement.GetProperty("pattern").GetString() ?? "";
            var page = CurrentUrl;
            var rule = new QuestionMatch { Pattern = pattern };
            if (QuestionMatching.Error(rule) != null) return;
            var item = _browser.LiveCore().Environment.CreateContextMenuItem("Ignore this wording in the question ($IGNORE$)", null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += async (_, _) =>
            {
                if (_disposed || !IsRecording || CurrentUrl != page) return;
                try
                {
                    var current = await ExecuteScriptAsync($"window.__autoweaver?.questionContextInfo({id}) ?? null").WaitAsync(TimeSpan.FromSeconds(3));
                    using var check = JsonDocument.Parse(current);
                    if (!IsRecording || CurrentUrl != page || check.RootElement.ValueKind != JsonValueKind.Object
                        || check.RootElement.GetProperty("original").GetString() != original || check.RootElement.GetProperty("pattern").GetString() != pattern) return;
                    var updated = SaveRecordedQuestionRule(page, original, rule);
                    Log?.Invoke($"Question wording marked with $IGNORE$: updated {updated} step(s) from this recording session. Subsequent steps for this question will use the same rule. Review it in Edit question / ignore wording.");
                }
                catch (Exception ex) when (ex is InvalidOperationException or JsonException or TimeoutException or System.Runtime.InteropServices.COMException)
                { if (!_disposed) Log?.Invoke("That question is no longer available. Select its wording again or use the step editor."); }
            };
            if (args.MenuItems.Count > 0) args.MenuItems.Insert(0, _browser.LiveCore().Environment.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
            args.MenuItems.Insert(0, item);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or TimeoutException or System.Runtime.InteropServices.COMException)
        { if (!_disposed) Log?.Invoke("Question editing is unavailable here. Use Edit question / ignore wording in the step editor."); }
    }
}

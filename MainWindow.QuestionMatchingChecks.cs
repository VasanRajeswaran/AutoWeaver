using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.FaultMatrix;

namespace AutoWeaver;

public partial class MainWindow
{
    internal static async Task CheckQuestionMatchingAsync(string file, bool editorOnly = false, bool sourceOnly = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var site = new FaultFixtureSite();
        using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
        var lines = new List<string>(); var failed = 0;
        void Result(string name, bool passed, string detail = "") { if (!passed) failed++; lines.Add($"{(passed ? "PASS" : "FAIL")} {name}: {detail}"); File.WriteAllLines(file, lines); }
        const string recorded = "Apart from Asda, which other retailers do you use to buy groceries?";
        const string itemPath = "#content > div > fieldset > div > div > ul > li:nth-of-type(8) > div > div > div > div";
        Workflow Flow(string mode)
        {
            var hint = new TargetHints { Tag = "div", Text = "Tesco", Classes = ["cell_cell", "option_captionContainer"], Regions = [new TargetRegion { Role = "fieldset", Name = recorded[..60] }],
                Item = new TargetItem { Item = itemPath, Text = "Tesco" } };
            var step = new WorkflowStep { Kind = "click", Label = "Click Tesco", Selector = "item=" + JsonSerializer.Serialize(new { item = itemPath, key = "", text = "Tesco", target = "" }), Hints = hint,
                Question = new() { Pattern = recorded[..60].Replace("Asda", "$IGNORE$"), Prefix = true }, TimeoutMs = 1100, DelayMs = 0,
                Outcome = new() { Kind = "text", Selector = "#result", Expected = "clicked", TimeoutMs = 600 } };
            if (mode == "modern")
            {
                hint.Group = new() { Role = "fieldset", Name = recorded }; hint.Question = recorded;
                hint.Item = new() { Item = "ul > li > div > div > div > div", Text = "Tesco", Within = new() { Item = "fieldset", Key = "legend", Text = recorded } };
                step.Selector = "item=" + JsonSerializer.Serialize(new { item = hint.Item.Item, key = "", text = "Tesco", target = "", within = new { item = "fieldset", key = "legend", text = recorded } });
                step.Question = new() { Pattern = recorded.Replace("Asda", "$IGNORE$") };
            }
            if (mode == "exact") step.Question = new() { Pattern = recorded };
            if (mode == "strict") step.Question = null;
            if (mode == "alternative-wrong") { step.Question = null; step.Selector = "#missing"; step.Candidates = ["#answer"]; }
            if (mode.Contains("required", StringComparison.Ordinal) || mode == "legacy-inline")
            {
                var decorated = "\ue802Required" + recorded;
                hint.Regions[0].Name = decorated[..60];
                step.Question = new() { Pattern = decorated[..60].Replace("Asda", "$IGNORE$"), Prefix = true };
                if (mode == "modern-required") { hint.Group = new() { Role = "fieldset", Name = recorded }; hint.Question = recorded; step.Question = new() { Pattern = recorded.Replace("Asda", "$IGNORE$") }; }
                if (mode == "scope-required")
                {
                    hint.Group = new() { Role = "fieldset", Name = recorded };
                    hint.Item = new() { Item = "ul > li > div > div > div > div", Text = "Tesco", Within = new() { Item = "fieldset", Key = "legend", Text = decorated } };
                    step.Selector = "item=" + JsonSerializer.Serialize(new { item = hint.Item.Item, key = "", text = "Tesco", target = "", within = new { item = "fieldset", key = "legend", text = decorated } });
                    step.Question = new() { Pattern = decorated.Replace("Asda", "$IGNORE$") };
                }
            }
            if (mode is "aria-group" or "aria-label")
            {
                hint.Question = recorded; hint.QuestionSource = "accessible"; hint.Group = new() { Role = mode == "aria-group" ? "group" : "fieldset", Name = recorded };
                hint.Item = null; step.Selector = "#answer"; step.Question = new() { Pattern = recorded.Replace("Asda", "$IGNORE$") };
            }
            if (mode is "control-label" or "control-label-wrong")
            {
                hint.Question = "Contact name for Meridian account"; hint.QuestionSource = "control-name"; hint.Group = null; hint.Regions = []; hint.Item = null;
                hint.Tag = "input"; hint.Role = "textbox"; hint.Text = ""; hint.Name = hint.Question;
                step.Kind = "fill"; step.Selector = "#notes"; step.Value = "Verified input";
                step.Question = new() { Pattern = "Contact name for $IGNORE$ account" }; step.Outcome = new() { Kind = "value", Expected = step.Value };
            }
            if (mode == "shadow-boundary") { hint.Item = null; step.Selector = "#shadowHost >>> #answer"; }
            if (mode == "nested-frame")
            {
                hint.Regions[0].Name = ("\ue802Required" + recorded)[..60];
                step.Question = new() { Pattern = hint.Regions[0].Name.Replace("Asda", "$IGNORE$"), Prefix = true }; step.Context.Frames = ["#questionFrame"];
            }
            if (mode == "question-label")
            {
                step.Kind = "fill"; step.Selector = "#notes"; step.Value = "exact text"; hint.Item = null; hint.Tag = "input"; hint.Role = "textbox";
                hint.Name = recorded; hint.Text = ""; hint.Question = recorded; step.Question = new() { Pattern = recorded.Replace("Asda", "$IGNORE$") };
                step.Outcome = new() { Kind = "value", Expected = step.Value };
            }
            if (mode is "check" or "uncheck" or "fill" or "type" or "select" or "waitFor" or "assertText" or "extract" or "key")
            {
                step.Kind = mode; step.Label = mode; hint.Item = null; hint.Classes = []; hint.Text = "";
                if (mode is "check" or "uncheck") { step.Selector = "#box"; hint.Tag = "input"; hint.Type = "checkbox"; hint.Role = "checkbox"; hint.Name = "Tesco"; step.Outcome = new() { Kind = mode == "check" ? "checked" : "unchecked" }; }
                else if (mode is "fill" or "type" or "key") { step.Selector = "#notes"; hint.Tag = "input"; hint.Role = "textbox"; hint.Name = "Notes"; step.Value = mode == "key" ? "A" : "kept  spacing"; step.Outcome = new() { Kind = "value", Expected = step.Value }; }
                else if (mode == "select") { step.Selector = "#retailer"; hint.Tag = "select"; hint.Role = "combobox"; hint.Name = "Retailer"; step.Value = "Tesco"; step.Outcome = new() { Kind = "value", Expected = "Tesco" }; }
                else { step.Selector = "#receipt"; hint.Tag = "span"; hint.Text = "Receipt text"; step.Value = mode == "extract" ? "receipt" : "Receipt text"; step.Outcome = new() { Kind = "text", Expected = "Receipt text" }; }
            }
            return new() { Name = "Question check " + mode, StartUrl = site.Url + "question-matching?mode=" + mode, ExecutionMode = "background", Steps = new([step]) };
        }
        var editorStep = Flow("legacy").Steps[0]; editorStep.Question = null;
        var editor = new QuestionEditor(editorStep);
        var text = editor.Children.OfType<TextBox>().Last(); text.Select(text.Text.IndexOf("Asda", StringComparison.Ordinal), 4);
        editor.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        editorStep.Question = editor.Read();
        Result("editor button preserves surrounding question", editorStep.Question?.Pattern == recorded[..60].Replace("Asda", "$IGNORE$") && editorStep.Question.Prefix);
        var saved = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(editorStep))!;
        Result("save/reload preserves template and original hints", saved.Question?.Pattern == editorStep.Question?.Pattern && saved.Hints?.Regions[0].Name == recorded[..60]);
        var baseline = Flow("strict").Steps[0]; var live = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(baseline))!;
        var edited = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(baseline))!; edited.Question = saved.Question;
        Result("live edit copies explicit question rule", CopyStepFields(edited, baseline, live).Contains(nameof(WorkflowStep.Question)) && live.Question?.Pattern == saved.Question?.Pattern);
        var related = Flow("strict").Steps[0]; var unrelated = Flow("strict").Steps[0]; unrelated.Context.Frames = ["iframe"];
        Result("related-step editing stays within the same question and frame", QuestionMatching.RelatedSteps(baseline, [baseline, related, unrelated]).SequenceEqual([related]));
        Result("reject unanchored or repeated markers", QuestionMatching.Error(new() { Pattern = "$IGNORE$" }) != null && QuestionMatching.Error(new() { Pattern = "Apart from $IGNORE$, which $IGNORE$ stores?" }) != null);
        var sourceCases = new[] { "legacy-required", "legacy-required-same", "legacy-inline", "modern-required", "scope-required", "different-required", "ambiguous-required", "aria-group", "aria-label", "control-label", "control-label-wrong", "shadow-boundary", "nested-frame" };
        var cases = editorOnly ? [] : sourceOnly ? sourceCases : new[] { "legacy", "modern", "exact", "strict", "different", "wrong-answer", "ambiguous", "alternative-wrong", "check", "uncheck", "fill", "type", "select", "waitFor", "assertText", "extract", "key", "question-label" }.Concat(sourceCases).ToArray();
        async Task Check(string engine, string mode, Func<Workflow, Task> run)
        {
            site.Reset(); var success = true; var error = "";
            try { await run(Flow(mode)); } catch (Exception ex) { success = false; error = ex.Message; }
            var wanted = mode is not ("strict" or "different" or "wrong-answer" or "ambiguous" or "alternative-wrong" or "different-required" or "ambiguous-required" or "control-label-wrong");
            Result(engine + " " + mode, success == wanted && (wanted || site.Submits == 0), error);
        }
        foreach (var mode in cases)
            await Check("Patchright", mode, w => new PlaywrightWorkflowRunner().RunAsync(w, new() { UseWindowsCursor = false, Speed = 3 }, new()
            { ProfileDirectory = Path.Combine(TestIsolation.Root!, "question-" + mode), ArtifactsDirectory = Path.Combine(TestIsolation.Root!, "question-evidence-" + mode), ProxyServer = gateway.ProxyUri, Headless = true }, ct));
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show(); var watch = Stopwatch.StartNew();
            while (!window._ready && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30, ct);
            if (!window._ready) throw new InvalidOperationException("Studio did not initialize.");
            window._engine.Proxy.UseDirect(); window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            foreach (var mode in cases)
                await Check("WebView2", mode, async w => { await window._engine.NavigateAsync(w.StartUrl); await window._engine.ReplayAsync(w, new() { UseWindowsCursor = false, Speed = 3 }, ct); });
            if (!sourceOnly) await CheckQuestionRecordingUiAsync(window, site.Url + "question-matching?mode=legacy", Result, ct);
            var dialog = new StepTargetWindow(editorStep, relatedQuestions: 6) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, Top = -18000 };
            dialog.Show(); dialog.UpdateLayout();
            var picture = new System.Windows.Media.Imaging.RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            picture.Render(dialog);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(picture));
            using (var output = File.Create(Path.Combine(Path.GetDirectoryName(file)!, "question-editor.png"))) png.Save(output);
            dialog.Close();
        }
        finally { window._checksLease?.Dispose(); window._checksLease = null; await window.ClosePageAsync(); window.Close(); }
        lines.Add($"{(failed == 0 ? "ALL PASSED" : "SOME FAILED")} · {lines.Count - failed}/{lines.Count}");
        await File.WriteAllLinesAsync(file, lines);
    }

    private static async Task CheckQuestionRecordingUiAsync(MainWindow window, string url, Action<string, bool, string> result, CancellationToken ct)
    {
        var engine = window._engine; var core = window.Browser.CoreWebView2;
        await engine.NavigateAsync(url);
        for (var wait = 0; wait < 80; wait++)
        {
            if (await engine.ExecuteScriptAsync("!!window.__autoweaver && !!document.querySelector('#answer') && document.readyState === 'complete'") == "true") break;
            await Task.Delay(50, ct);
        }
        await engine.StartRecordingAsync(includeStartingPage: false);
        var recorded = new List<WorkflowStep>(); engine.StepRecorded += recorded.Add;
        async Task Click(string selector, string button = "left", bool clearSelection = false)
        {
            using var point = JsonDocument.Parse(await engine.ExecuteScriptAsync($"(() => {{ const s=getSelection();const r={(button == "right" ? "s && !s.isCollapsed ? s.getRangeAt(0).getBoundingClientRect() : " : "")}document.querySelector({JsonSerializer.Serialize(selector)}).getBoundingClientRect();return [r.x+r.width/2,r.y+r.height/2]; }})()"));
            var x = point.RootElement[0].GetDouble(); var y = point.RootElement[1].GetDouble();
            if (clearSelection) await engine.ExecuteScriptAsync("getSelection().removeAllRanges()");
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseMoved", x, y, button = "none" }));
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mousePressed", x, y, button, clickCount = 1 }));
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseReleased", x, y, button, clickCount = 1 }));
            await Task.Delay(250, ct);
        }
        try
        {
            await Click("#answer"); await engine.FlushRecordingAsync();
            result("recording captures the full question", recorded.Any(s => s.Hints?.Question == "Apart from M&S, which other retailers do you use to buy groceries?"), string.Join("; ", recorded.Select(s => s.Kind + ":" + s.Hints?.Question)));
            var menuSeen = new TaskCompletionSource<bool>();
            async void Menu(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2ContextMenuRequestedEventArgs args)
            {
                using var deferral = args.GetDeferral(); args.Handled = true;
                for (var wait = 0; wait < 20 && !args.MenuItems.Any(i => i.Label.Contains("$IGNORE$")); wait++) await Task.Delay(25, ct);
                menuSeen.TrySetResult(args.MenuItems.Any(i => i.Label.Contains("$IGNORE$")));
            }
            core.ContextMenuRequested += Menu;
            try
            {
                await engine.ExecuteScriptAsync("(() => {const n=document.querySelector('legend').firstChild;const r=document.createRange();const at=n.textContent.indexOf('M&S');r.setStart(n,at);r.setEnd(n,at+3);const s=getSelection();s.removeAllRanges();s.addRange(r);})()");
                await Click("legend", "right");
                result("native recording menu offers Ignore wording", await menuSeen.Task.WaitAsync(TimeSpan.FromSeconds(3), ct), "");
                using var context = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.questionContextInfo()"));
                var q = context.RootElement;
                var pattern = q.GetProperty("pattern").GetString()!;
                result("selected wording becomes one explicit marker", pattern == "Apart from $IGNORE$, which other retailers do you use to buy groceries?", "");
                menuSeen = new TaskCompletionSource<bool>();
                await Click("legend", "right", clearSelection: true);
                result("right-clicking a word also offers Ignore wording", await menuSeen.Task.WaitAsync(TimeSpan.FromSeconds(3), ct), "");
                using var wordContext = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.questionContextInfo()"));
                result("word under pointer is marked without a selection", wordContext.RootElement.GetProperty("pattern").GetString() == pattern, "");
                var count = engine.SaveRecordedQuestionRule(url, q.GetProperty("original").GetString()!, new() { Pattern = pattern });
                result("recording rule updates the existing related step", count > 0 && recorded.Any(s => s.Question?.Pattern == pattern), "");
                result("question editing records no right-click action", !recorded.Any(s => s.Kind == "rightClick"), "");
                await engine.ExecuteScriptAsync("getSelection().removeAllRanges()");
                await Click("#notes");
                await core.CallDevToolsProtocolMethodAsync("Input.insertText", "{\"text\":\"notes\"}");
                await engine.FlushRecordingAsync();
                result("future actions inherit only the approved question rule", recorded.Any(s => s.Kind == "fill" && s.Question?.Pattern == pattern), "");
                await engine.ExecuteScriptAsync("document.querySelector('legend').textContent='A different question altogether?'");
                result("stale website selection is rejected", await engine.ExecuteScriptAsync("window.__autoweaver.questionContextInfo()") == "null", "");
                string? inspected = null; void Picked(string value) => inspected = value;
                engine.ElementInspected += Picked;
                try
                {
                    await engine.StopRecordingAsync();
                    await engine.SetInspectingAsync(true); await Click("#notes");
                    using var picked = JsonDocument.Parse(inspected ?? "null");
                    result("picking a new target captures fresh question hints", picked.RootElement.ValueKind == JsonValueKind.Object
                        && picked.RootElement.GetProperty("hints").GetProperty("question").GetString() == "A different question altogether?", "");
                }
                finally { engine.ElementInspected -= Picked; }
            }
            finally { core.ContextMenuRequested -= Menu; }
        }
        finally { engine.StepRecorded -= recorded.Add; await engine.StopRecordingAsync(); }
    }
}

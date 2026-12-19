using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.FaultMatrix;

namespace AutoWeaver;
public partial class MainWindow
{
    internal static async Task CheckAvailableNestsAsync(string file, bool appearanceOnly = false)
    {
        var lines = new List<string>(); var failures = 0;
        void Check(string name, bool ok, string detail = "") { if (!ok) failures++; lines.Add((ok ? "PASS " : "FAIL ") + name + " " + detail); File.WriteAllLines(file, lines); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3)); var ct = deadline.Token;
        await using var site = new FaultFixtureSite();
        using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
        const string question = "Apart from Alpine, which shops do you use?";
        Workflow Make(string mode)
        {
            var nest = new StepNest { Name = "Available shops", ChooseAvailable = true };
            var url = site.Url + "available-nest?mode=" + (mode is "condition" or "repeat" ? "normal" : mode);
            var flow = new Workflow { Name = "Available nest check", StartUrl = url, Nests = [nest] };
            if (mode == "repeat") flow.Steps.Add(new WorkflowStep { Kind = "navigate", Url = url, DelayMs = 0, TimeoutMs = 5000 });
            foreach (var text in new[] { "Alpine", "Birch", "Cedar" }) flow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Choose " + text, Selector = "#missingRecordedPosition", NestId = nest.Id, Url = url, DelayMs = 0, TimeoutMs = mode == "delayed" ? 4000 : 2200,
                Hints = new() { Tag = "button", Role = "checkbox", Name = text, Text = text, Question = question, QuestionSource = "accessible", Group = new() { Role = "fieldset", Name = question } },
                Question = new() { Pattern = question.Replace("Alpine", "$IGNORE$") }, Context = new() { Frames = mode == "frame" ? ["#choices"] : [] } });
            flow.Steps.Add(new WorkflowStep { Kind = "assertText", Selector = "#result", Value = "Cedar", Url = url, DelayMs = 0, TimeoutMs = 1500, Context = new() { Frames = mode == "frame" ? ["#choices"] : [] } });
            flow.Steps.Add(new WorkflowStep { Kind = "assertText", Selector = "#count", Value = "1", Url = url, DelayMs = 0, TimeoutMs = 1500, Context = new() { Frames = mode == "frame" ? ["#choices"] : [] } });
            if (mode == "condition")
            {
                var called = new StepGroup { Name = "Never called", Run = GroupRunModes.OnCall }; flow.Groups.Add(called);
                flow.Steps.Add(new WorkflowStep { Kind = "assertText", Selector = "#result", Value = "must not run", Url = url, GroupId = called.Id, DelayMs = 0 });
            }
            return flow;
        }
        var sample = Make("normal"); var pickedEarly = 0;
        StepNests.Plan(sample, sample.Steps, (_, _, _) => { pickedEarly++; return 0; });
        Check("available nests do not choose or consume rotation during planning", pickedEarly == 0);
        var reloaded = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(sample))!;
        Check("available setting survives serialization", reloaded.Nests.Single().ChooseAvailable);
        Check("Variable nesting alias loads", JsonSerializer.Deserialize<StepNest>("{\"VariableNesting\":true}")!.ChooseAvailable);
        var individual = Make("normal"); individual.Nests[0].ChooseAvailable = false;
        individual.Steps[0].VariableNesting = true;
        Check("individual setting survives serialization", JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(individual))!.Steps[0].VariableNesting);
        var fallback = await new AvailableNestSelection().ResolveAsync(individual, individual.Steps[0],
            (_, _) => Task.FromResult(new AvailableNestSelection.Probe[] { new("none", "", false), new("none", "", false), new("unique", "#cedar", true) }),
            (_, _, _) => 0, null, ct);
        Check("individual missing option falls back", fallback == individual.Steps[2] && individual.Steps[0].Status == "Skipped: option unavailable");
        var preserved = await new AvailableNestSelection().ResolveAsync(individual, individual.Steps[0],
            (_, _) => Task.FromResult(new AvailableNestSelection.Probe[] { new("unique", "#alpine", true), new("none", "", false), new("unique", "#cedar", true) }),
            (_, _, _) => throw new Exception("An available individual choice must be preserved"), null, ct);
        Check("individual available choice is retained", preserved == individual.Steps[0]);
        individual.Steps[0].VariableNesting = false;
        Check("unmarked steps do not probe or change selection", await new AvailableNestSelection().ResolveAsync(individual, individual.Steps[0],
            (_, _) => throw new Exception("Unmarked steps must not probe"), (_, _, _) => 0, null, ct) == individual.Steps[0]);
        var session = new AvailableNestSelection(); var probes = 0; var choices = 0;
        Task<AvailableNestSelection.Probe[]> Probe(IReadOnlyList<WorkflowStep> _, CancellationToken token)
        { probes++; return Task.FromResult(new[] { new AvailableNestSelection.Probe("none", "", false), new("unique", "#disabled", false), new("unique", "#cedar", true) }); }
        var selected = await session.ResolveAsync(sample, sample.Steps[0], Probe, (_, _, count) => { choices++; return 0; }, null, ct);
        var before = probes;
        var retry = await session.ResolveAsync(sample, sample.Steps[0], (_, _) => throw new Exception("Retry must not reselect"), (_, _, _) => throw new Exception("Retry must not reroll"), null, ct);
        Check("retry pins the chosen option without probing or rerolling", selected == sample.Steps[2] && retry == selected && before == probes && choices == 1);
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show(); var clock = Stopwatch.StartNew();
            while (!window._ready && clock.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30, ct);
            if (!window._ready) throw new Exception("Studio did not initialize");
            window._engine.Proxy.UseDirect(); window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            var group = new StepGroup { Name = "UI check", Color = "#60A5FA" }; sample.Groups.Add(group);
            foreach (var step in sample.Steps) step.GroupId = group.Id;
            sample.Steps.Add(new WorkflowStep { Kind = "fill", Label = "API badge example", ApiEndpoint = "https://example.invalid/value", Status = "Passed", GroupId = group.Id });
            window.SetWorkflow(sample); window.RefreshGroups(); window.RefreshNests();
            await Task.Delay(150, ct); window.UpdateLayout();
            var header = FindVisuals<System.Windows.Controls.Button>(window.StepsList).FirstOrDefault(b => b.Name == "NestHeaderRow" && b.IsVisible);
            Check("nest header retains current compact layout", header != null && header.ActualHeight is >= 23 and <= 25,
                $"height {header?.ActualHeight} logical pixels");
            var nestPill = FindVisuals<System.Windows.Controls.Border>(header!).Single(b=>b.Name=="NestHeaderBadge");
            var inset = nestPill.TranslatePoint(new Point(),header!).Y;
            Check("nest badge fits inside the compact header",inset>=0 && inset+nestPill.ActualHeight<=header!.ActualHeight);
            window.PrepareVariableNestingMenu(header!);
            window.VariableNestingMenu_Opened(window.StepsList.ContextMenu, new RoutedEventArgs());
            Check("header menu reflects inherited setting", window.VariableNestingMenu.IsEnabled && window.VariableNestingMenu.IsChecked);
            window.VariableNestingMenu.IsChecked = false;
            window.VariableNesting_Click(window.VariableNestingMenu, new RoutedEventArgs());
            Check("header menu changes entire nest", !sample.Nests[0].ChooseAvailable && window._dirty);
            sample.Nests[0].ChooseAvailable = true;
            var badge = FindVisuals<System.Windows.Controls.Border>(window.StepsList).FirstOrDefault(b => b.Name == "ApiBadge" && b.IsVisible);
            var status = FindVisuals<System.Windows.Controls.TextBlock>(window.StepsList).FirstOrDefault(b => b.Text == "Passed" && b.IsVisible);
            Check("API badge precedes status text", badge != null && status != null && badge.TransformToAncestor(window.StepsList).Transform(new()).X < status.TransformToAncestor(window.StepsList).Transform(new()).X);
            Check("browser placeholder slogan removed", !window.PlaceholderTitle.Text.Contains("playground", StringComparison.OrdinalIgnoreCase));
            var picture = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.StepsList.ActualWidth, (int)window.StepsList.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            picture.Render(window.StepsList); var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(picture));
            using (var stream = File.Create(Path.Combine(Path.GetDirectoryName(file)!, "nest-list-preview.png"))) encoder.Save(stream);
            window.ShowStudioBrowserState(BrowserLifecycleState.Stopping);
            Check("browser release shows no text under the logo", window.PlaceholderTitle.Text.Length == 0);
            var preferences = BrowserSettingsStore.CreateDefaults(window._engine.DefaultUserAgent);
            preferences.AutoGroupStepsByPage = true; preferences.ReleaseUnusedBrowser = false;
            var preferencesStore = new BrowserSettingsStore(Path.Combine(TestIsolation.Root!, "appearance-settings.json"));
            BrowserSettings? appliedPreferences = null;
            var settingsWindow = new BrowserSettingsWindow(window._engine, preferencesStore, preferences, value => appliedPreferences = value);
            try
            {
                ((System.Windows.Controls.CheckBox)settingsWindow.FindName("RunShortcutHintBox")).IsChecked = false;
                ((System.Windows.Controls.Button)settingsWindow.FindName("SaveAppearanceButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var saved = preferencesStore.Load(window._engine.DefaultUserAgent);
                Check("appearance preference persists without changing other settings", appliedPreferences?.ShowRunShortcutHint == false && !saved.ShowRunShortcutHint && saved.AutoGroupStepsByPage && !saved.ReleaseUnusedBrowser);
                ((System.Windows.Controls.CheckBox)settingsWindow.FindName("RunShortcutHintBox")).IsChecked = true;
                ((System.Windows.Controls.Button)settingsWindow.FindName("SaveAppearanceButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check("shortcut hint can be enabled again", preferencesStore.Load(window._engine.DefaultUserAgent).ShowRunShortcutHint);
            }
            finally { settingsWindow.Close(); }
            foreach (var step in sample.Steps.Where(s => s.Hints != null)) { step.Hints!.ViewportWidth = 1150; step.Hints.ViewportHeight = 834; }
            var adaptMenu = window.BuildStepToolsMenu().Items.OfType<System.Windows.Controls.MenuItem>().Single(i => i.Header as string == "Adapt Viewport");
            Check("Adapt Viewport menu shows recorded size", adaptMenu.IsEnabled && adaptMenu.InputGestureText == "1150 × 834" && !adaptMenu.IsChecked);
            adaptMenu.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            var adapted = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(window._workflow))!;
            Check("Adapt Viewport setting saves and marks workflow changed", adapted.AdaptedViewport == new RecordedViewport(1150,834) && window._dirty);
            window.BuildStepToolsMenu().Items.OfType<System.Windows.Controls.MenuItem>().Single(i => i.Header as string == "Adapt Viewport").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            Check("Adapt Viewport can be disabled", window._workflow.AdaptedViewport == null);
            if (appearanceOnly) return;
            var rhythms = Enumerable.Range(0, 32).Select(_ => new InputRhythm()).ToArray();
            Check("fresh per-run input styles", rhythms.Select(r => r.Describe()).Distinct().Count() == rhythms.Length);
            var rhythm = new InputRhythm(new Random(7301));
            var aims = Enumerable.Range(0, 100).Select(_ => rhythm.Aim(100, 40)).ToArray();
            Check("click aims vary within safe central bounds", aims.Distinct().Count() > 90 && aims.All(p => p.X >= 25 && p.X <= 75 && p.Y >= 10 && p.Y <= 30));
            Check("individual press, key, action and wheel timing varies",
                Enumerable.Range(0, 30).Select(_ => rhythm.PressHold()).Distinct().Count() > 3 &&
                Enumerable.Range(0, 30).Select(_ => rhythm.KeyDelay("a", "b")).Distinct().Count() > 3 &&
                Enumerable.Range(0, 30).Select(_ => rhythm.BeforeAction(100)).Distinct().Count() > 3 &&
                Enumerable.Range(0, 30).Select(_ => rhythm.WheelPause()).Distinct().Count() > 3);
            var slow = new InputRhythm(new Random(7301)); var fast = new InputRhythm(new Random(7301));
            Check("wheel timing respects playback speed", Enumerable.Range(0, 20).All(_ => fast.WheelPause(2, 500) <= slow.WheelPause(1, 500)));
            var paths = Enumerable.Range(0, 8).Select(_ => rhythm.Path(10, 10, 300, 200, 1)).ToArray();
            Check("pointer curves vary and retain exact destination", paths.All(p => p[^1].X == 300 && p[^1].Y == 200) && paths.Select(p => JsonSerializer.Serialize(p)).Distinct().Count() == 8);
            await window._engine.NavigateAsync(site.Url + "available-nest?mode=normal");
            var aimCheck = await window._engine.ExecuteScriptAsync("""
                (() => {
                  const b = document.createElement('button'); b.id='aim-check'; b.style='position:fixed;left:100px;top:100px;width:200px;height:80px;z-index:999999'; document.body.append(b);
                  const a=window.__autoweaver.resolve('#aim-check',true,false,{x:.3,y:.3});
                  const c=window.__autoweaver.resolve('#aim-check',true,false,{x:.7,y:.7});
                  const cover=document.createElement('div'); cover.style='position:fixed;left:145px;top:115px;width:30px;height:30px;z-index:1000000'; document.body.append(cover);
                  const d=window.__autoweaver.resolve('#aim-check',true,false,{x:.3,y:.3});
                  const good=a.x!==c.x && a.y!==c.y && !d.obscured && b.contains(document.elementFromPoint(d.x,d.y));
                  b.remove(); cover.remove(); return good;
                })()
                """);
            Check("Studio varies landing points and rejects an obstructed aim", aimCheck == "true");
            foreach (var engine in new[] { "WebView2", "Patchright" })
                foreach (var mode in new[] { "normal", "delayed", "none", "ambiguous", "wrong-question", "frame", "condition", "repeat", "individual", "paced" })
                {
                    var flow = Make(mode is "individual" or "paced" ? "normal" : mode); var fail = mode is "none" or "ambiguous" or "wrong-question";
                    if (mode == "individual") { flow.Nests[0].ChooseAvailable = false; foreach (var s in flow.Steps.Where(s => s.NestId != "")) s.VariableNesting = true; }
                    Exception? error = null;
                    var messages = new List<string>();
                    if (mode == "normal") flow.Steps[2].Label = "Submit";
                    var runtime = Stopwatch.StartNew();
                    try
                    {
                        var options = new ReplayOptions { UseWindowsCursor = false, Speed = 5, TargetRuntimeSeconds = mode == "paced" ? 3 : 0, RepeatCount = mode == "repeat" ? 2 : 1 };
                        if (engine == "WebView2") { await window._engine.NavigateAsync(flow.StartUrl); await window._engine.ReplayAsync(flow, options, ct); }
                        else
                        {
                            var runner = new PlaywrightWorkflowRunner();
                            runner.Log += messages.Add;
                            await runner.RunAsync(flow, options, new() { ProfileDirectory = Path.Combine(TestIsolation.Root!, "available-" + mode), ArtifactsDirectory = Path.Combine(TestIsolation.Root!, "available-evidence-" + mode), ProxyServer = gateway.ProxyUri, Headless = true }, ct);
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { error = ex; }
                    if (engine == "Patchright" && mode == "normal")
                        Check("Background safety log uses the actual chosen step number", messages.Any(m => m.Contains("Step 3 pressed")));
                    if (mode == "wrong-question")
                        Check(engine + " distinguishes an unrecorded question", error?.Message.Contains("None of the 3 recorded options") == true, error?.Message ?? "");
                    if (mode == "none")
                        Check(engine + " identifies a disabled option", error?.Message.Contains("disabled throughout") == true, error?.Message ?? "");
                    if (mode == "paced") Check(engine + " pacing is applied independently of playback speed", runtime.Elapsed.TotalSeconds >= 3 && error == null);
                    Check(engine + " " + mode, fail ? error != null && (error.Message.Contains("nest", StringComparison.OrdinalIgnoreCase) || error.Message.Contains("question", StringComparison.OrdinalIgnoreCase)) : error == null, error?.Message ?? "strictly selected Cedar; one click per repetition");
                }
        }
        finally { window.Close(); lines.Add(failures == 0 ? "ALL PASSED" : $"FAILED {failures}"); File.WriteAllLines(file, lines); }
    }
}

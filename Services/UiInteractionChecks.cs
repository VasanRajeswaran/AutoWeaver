using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// --ui-interaction-check: drives the real windows like a person would (buttons clicked, lists chosen, text typed), in
/// an isolated test data folder: the plain-language Condition editor, Browser &amp; VPN › Proxies, and Browser &amp;
/// engine updates. Nothing is downloaded and no real profile or engine is touched.
/// </summary>
public static class UiInteractionChecks
{
    public static async Task<bool> RunCleanupOnlyAsync(string file)
    {
        var (ok, detail) = await CleanupDialogAsync();
        File.WriteAllText(file, $"{(ok ? "PASS" : "FAIL")} cleanup selection, exhaustive scroll removal and undo: {detail}");
        return ok;
    }

    public static async Task<bool> RunAsync(string resultFile)
    {
        var lines = new List<string>(); var passed = true;
        void Result(string name, bool ok, string detail) { passed &= ok; lines.Add($"{(ok ? "PASS" : "FAIL")} · {name} · {detail}"); File.WriteAllLines(resultFile, lines); }
        async Task Check(string name, Func<Task<(bool, string)>> body)
        {
            try { var (ok, detail) = await body(); Result(name, ok, detail); }
            catch (Exception ex) { Result(name, false, ex.GetType().Name + ": " + ex.Message + (ex is NullReferenceException ? " at " + string.Join(" < ", (ex.StackTrace ?? "").Split('\n').Take(3).Select(l => l.Trim())) : "")); }
        }
        await Check("Page errors during runs: choose 'Fail the step', add an exception rule in the table, Save; the workflow keeps it through a save and reload", ConsolePolicyWindowAsync);
        await Check("Network panel › Export: the timeline and the HAR are written from the real menu; the HAR has no headers, cookies or bodies and the address token is masked", NetworkExportAsync);
        await Check("Condition editor: a quick start, an \"Otherwise, if\" chosen from the list, the summary in words, then Save", ConditionEditorAsync);
        await Check("Condition editor: an incomplete check is refused with a message; nothing is saved", IncompleteConditionAsync);
        await Check("Proxies: add, save (password encrypted, never in the file), test through an authenticated SOCKS5 proxy, delete", ProxiesAsync);
        await Check("Proxies: \"Allow while the kill switch is on\" needs an IP address (a name, or loopback, cannot be allowed)", ProxyKillSwitchOptionAsync);
        await Check("Browser & engine updates: the rejected version, its reason, \"Try again\" (forced) and the live state", UpdatesWindowAsync);
        await Check("Browser & engine updates: with the installed Edge chosen, a warning that it can bypass the VPN, and one click back to the private browser", EdgeWarningAsync);
        await Check("AI Completion Agents: add an OpenAI agent (key typed, models read), save; the key is encrypted and masked; the staged connection test runs and its results are listed", AiAgentsAddAndTestAsync);
        await Check("AI Completion Agents: with no protected connection (VPN off, no saved connection) a test is refused with a message; nothing is sent", AiAgentsNoRouteAsync);
        await Check("Address bar › right-click: Cut, Copy, Paste, Select all and \"Paste and go\" (a link), \"Paste and search\" (text); a javascript: link is never opened; no clipboard text, no item", PasteAndGoAsync);
        await Check("Steps editor › Step tools (gear): Auto Group Steps by Page makes Page 1/Page 2 in different colours; F2 renames in place (Enter saves, empty refused, Escape cancels); an edit withdraws Undo auto-grouping; Clean Up Steps… removes only the High suggestions, Undo clean-up restores the exact list, and a later step edit withdraws it", StepToolsAsync);
        await Check("Steps editor › Steps tab header: at every side-panel width (720 down to the 280 minimum) a three-digit step count stays fully visible (the icon goes first, then the label, kept as the tooltip); while a workflow runs the selected step is green and the status bar shows a turning spinner instead of the play icon", StepsTabAndRunLookAsync);
        await Check("Steps editor › right-click Expand / Collapse: \"This Group\" folds only the selected step's group and \"All Groups\" every group; items that would change nothing are disabled with the reason; switching workflows and back restores the selection (format 4)", GroupFoldMenuAsync);
        await Check("Steps editor › Step tools with no steps: step-dependent tools disabled with the reason; workflow manager remains available; the setting groups only the steps a finished recording made", StepToolsDisabledAndAutoAfterRecordingAsync);
        await Check("Clean up workflow dialog: High suggestions pre-ticked, Medium not; Select none disables Remove; selecting a row highlights the step; Cancel changes nothing; an empty result says \"No unnecessary steps found.\"", CleanupDialogAsync);
        await Check("Legacy export handler remains hidden beside the simplified File menu and confirms what is left out, writes format 2 that the rules of 0.20.1 and earlier open, and leaves the library file as it was", ExportEarlierVersionAsync);
        lines.Add(passed ? "ALL PASSED" : "SOME FAILED");
        File.WriteAllLines(resultFile, lines);
        return passed;
    }

    // ---------------------------------------------------------------- AI Completion Agents

    private static async Task<(bool, string)> AiAgentsAddAndTestAsync()
    {
        var store = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "ui-ai-agents.json");
        if (File.Exists(store)) File.Delete(store);
        var fake = new AiUnitChecks.FakeProvider();
        AiCompletionAgentsWindow.HandlerForTests = fake;
        var editorNotes = "";
        AiCompletionAgentsWindow.EditorOpenedForTests = async editor =>
        {
            try
            {
                await Settle(200);
                All<PasswordBox>(editor).First().Password = "sk-ui-check-key-4321";
                Click(ButtonNamed(editor, "Read Models"));
                for (var i = 0; i < 40 && !All<TextBlock>(editor).Any(t => t.Text.Contains("models found")); i++) await Settle(100);
                var model = All<ComboBox>(editor).First(c => c.IsEditable);
                editorNotes = $"model list read: {All<TextBlock>(editor).Any(t => t.Text.Contains("models found"))}, model '{model.Text}'";
                Click(ButtonNamed(editor, "Save And Test"));
            }
            catch (Exception ex) { editorNotes = "editor script failed: " + ex.Message; editor.Close(); }
        };
        try
        {
            var window = new AiCompletionAgentsWindow(() => (null, "not connected (blocked)"), "Agents", store);
            var (_, value) = await WithDialog(window, async () =>
            {
                Click(ButtonNamed(window, "OpenAI"));   // opens the editor; the hook fills it in and saves
                var status = Field<TextBlock>(window, "_status");
                for (var i = 0; i < 60 && !status.Text.Contains("passed"); i++) await Settle(100);
                await Settle(300);
                var listed = All<TextBlock>(window).Count(t => t.Text.StartsWith("✓  "));
                return (status.Text, listed);
            });
            var file = File.ReadAllText(store);
            var saved = new AiAgentStore(store).Load();
            var agent = saved.Agents.Single();
            var ok = value.Text.Contains("passed 7 checks") && value.listed >= 7 && !file.Contains("sk-ui-check") && AiAgentStore.MaskedKey(agent) == "••••4321"
                && agent.VerifiedModel == "gpt-test-1" && saved.DefaultAgentId == agent.Id && fake.Requests.All(r => r.Headers.GetValueOrDefault("Authorization") == "Bearer sk-ui-check-key-4321");
            return (ok, $"{editorNotes}; status '{value.Text}'; {value.listed} passed checks listed; key in file {file.Contains("sk-ui-check")}; shown {AiAgentStore.MaskedKey(agent)}; {fake.Requests.Count} requests to the fake provider");
        }
        finally { AiCompletionAgentsWindow.HandlerForTests = null; AiCompletionAgentsWindow.EditorOpenedForTests = null; }
    }

    private static async Task<(bool, string)> AiAgentsNoRouteAsync()
    {
        var store = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "ui-ai-agents-noroute.json");
        var agent = new AiAgent { Name = "No route", Provider = "openai", Model = "gpt-test-1" };
        AiAgentStore.SetKey(agent, "sk-ui-check-noroute");
        new AiAgentStore(store).Save(new AiAgentSettings { Agents = { agent }, DefaultAgentId = agent.Id });
        AiCompletionAgentsWindow.HandlerForTests = null;
        var window = new AiCompletionAgentsWindow(() => (null, "not connected (blocked)"), "Agents", store);
        var (_, value) = await WithDialog(window, async () =>
        {
            var warning = All<TextBlock>(window).Any(t => t.Text.StartsWith("No protected connection is available"));
            Click(ButtonNamed(window, "Test Connection"));
            await Settle(400);
            return (Field<TextBlock>(window, "_status").Text, warning);
        });
        var after = new AiAgentStore(store).Load().Agents.Single();
        var ok = value.warning && value.Text.Contains("did not run") && after.LastTestedAt == null;
        return (ok, $"warning shown {value.warning}; status '{value.Text}'; agent untouched {after.LastTestedAt == null}");
    }

    private static async Task<(bool, string)> ConsolePolicyWindowAsync()
    {
        var window = new ConsolePolicyWindow(null);
        var (result, _) = await WithDialog(window, async () =>
        {
            All<RadioButton>(window).First(r => TextOf(r.Content) == "Fail the step").IsChecked = true;
            Click(ButtonNamed(window, "Add Rule")); await Settle();
            var rules = Field<System.Collections.ObjectModel.ObservableCollection<ConsolePolicyWindow.RuleRow>>(window, "_rules");
            rules[^1].Contains = "ResizeObserver loop"; rules[^1].Action = "ignore";
            Click(ButtonNamed(window, "Save")); await Settle();
            return true;
        });
        var policy = window.Result;
        var flow = new Workflow { Name = "Policy round trip", StartUrl = "https://shop.example/", ConsolePolicy = policy };
        flow.Steps.Add(new WorkflowStep { Kind = "wait", Label = "w", DelayMs = 1 });
        WorkflowStore.Validate(flow);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<Workflow>(System.Text.Json.JsonSerializer.Serialize(flow))!;
        var ok = result == true && policy is { Default: "fail" } && policy.Rules.Count == 1 && policy.Rules[0] is { Contains: "ResizeObserver loop", Action: "ignore" }
            && reloaded.ConsolePolicy?.Rules.Single().Contains == "ResizeObserver loop" && reloaded.ConsolePolicy.ActionFor("ResizeObserver loop limit exceeded") == "ignore" && reloaded.ConsolePolicy.ActionFor("TypeError") == "fail";
        return (ok, $"dialog result {result}; policy {policy?.Default} with {policy?.Rules.Count} rule(s); after reload: {reloaded.ConsolePolicy?.Default}, '{reloaded.ConsolePolicy?.Rules.FirstOrDefault()?.Contains}'");
    }

    private static async Task<(bool, string)> NetworkExportAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "aw-export-check-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true };
        Offscreen(window);
        MainWindow.SavePathForChecks = name => Path.Combine(folder, name + (name == "requests" ? ".har" : ".txt"));
        try
        {
            window.Show(); await Settle(1500);
            window.PreviewNetwork(timeline: true); await Settle();
            var export = (Button)window.FindName("NetworkExportButton");
            Click(export); await Settle();
            var items = export.ContextMenu!.Items.OfType<MenuItem>().ToList();
            foreach (var item in items) item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            export.ContextMenu.IsOpen = false;
            var har = File.ReadAllText(Path.Combine(folder, "requests.har"));
            var timeline = File.ReadAllText(Path.Combine(folder, "timeline.txt"));
            using var doc = System.Text.Json.JsonDocument.Parse(har);
            var entries = doc.RootElement.GetProperty("log").GetProperty("entries");
            var clean = entries.EnumerateArray().All(e => e.GetProperty("request").GetProperty("headers").GetArrayLength() == 0 && e.GetProperty("response").GetProperty("cookies").GetArrayLength() == 0
                && !e.GetProperty("response").GetProperty("content").TryGetProperty("text", out _));
            var masked = !har.Contains("abc123", StringComparison.Ordinal) && har.Contains("save?token=", StringComparison.Ordinal);
            var timelineOk = timeline.Contains("Save order (click) failed", StringComparison.Ordinal) && timeline.Contains("navigation", StringComparison.Ordinal);
            return (items.Count == 2 && entries.GetArrayLength() >= 7 && clean && masked && timelineOk,
                $"menu items {items.Count}; HAR entries {entries.GetArrayLength()}, sanitised {clean}, token masked {masked}; timeline lines {timeline.Split('\n').Length}, complete {timelineOk}");
        }
        finally { MainWindow.SavePathForChecks = null; window.Close(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    // ---------------------------------------------------------------- Studio tools (address bar, Step tools menu)

    private static async Task<MainWindow> StudioWindowAsync(Workflow? workflow)
    {
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true };
        Offscreen(window);
        window.Show();
        // Start-up is asynchronous; the step tools are disabled until the Studio is ready, so wait for that (not a fixed delay).
        if (!await WaitUntil(() => Field<bool>(window, "_ready"), 60000)) { window.Close(); throw new InvalidOperationException("The Studio did not become ready within 60 s."); }
        if (workflow != null)
        {
            typeof(MainWindow).GetMethod("SetWorkflow", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [workflow]);
            var list = (ListBox)window.FindName("StepsList");
            await WaitUntil(() => list.Items.Count == workflow.Steps.Count && (workflow.Steps.Count == 0 || list.ItemContainerGenerator.ContainerFromIndex(0) != null));
        }
        return window;
    }

    private static void Press(UIElement target, Key key, RoutedEvent routed) =>
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, Environment.TickCount, key) { RoutedEvent = routed });

    private static MenuItem MenuItemNamed(ItemsControl menu, string header) =>
        menu.Items.OfType<MenuItem>().FirstOrDefault(i => (i.Header as string)?.Replace("_", "") == header) ?? throw new InvalidOperationException($"No menu item '{header}'.");

    private static async Task<(bool, string)> PasteAndGoAsync()
    {
        var window = await StudioWindowAsync(null);
        try
        {
            var box = (TextBox)window.FindName("AddressBox");
            var menu = box.ContextMenu!;
            string clipboard = "example.com/shop";
            window.ClipboardForChecks = () => clipboard;
            window.FillAddressMenu(menu);
            var go = MenuItemNamed(menu, "Paste and go");
            var standard = new[] { "Cut", "Copy", "Paste", "Select all" }.All(h => menu.Items.OfType<MenuItem>().Any(i => (i.Header as string)?.Replace("_", "") == h));
            var goOk = go.IsEnabled && (go.ToolTip as string) == "Open https://example.com/shop" && AutomationProperties.GetName(go) == "Paste and go";
            clipboard = "best running shoes";
            window.FillAddressMenu(menu);
            var searchOk = MenuItemNamed(menu, "Paste and search").IsEnabled;
            clipboard = "javascript:alert(document.cookie)";
            window.FillAddressMenu(menu);
            var unsafeItem = MenuItemNamed(menu, "Paste and go");
            var before = box.Text;
            unsafeItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));   // even a forced click opens nothing
            await Settle();
            var refused = !unsafeItem.IsEnabled && box.Text == before;
            clipboard = "";
            window.FillAddressMenu(menu);
            var hidden = !menu.Items.OfType<MenuItem>().Any(i => (i.Header as string)?.Contains("Paste and", StringComparison.Ordinal) == true);
            return (standard && goOk && searchOk && refused && hidden, $"standard items {standard}; paste and go {goOk} ({go.ToolTip}); search {searchOk}; javascript: refused {refused}; no clipboard text, no item {hidden}");
        }
        finally { window.Close(); }
    }

    private static Workflow TwoPageWorkflow()
    {
        var flow = new Workflow { Name = "Two pages", StartUrl = "https://shop.example/" };
        flow.Steps.Add(new WorkflowStep { Kind = "navigate", Label = "Open starting page", Url = "https://shop.example/", DelayMs = 0, TimeoutMs = 30000 });
        flow.Steps.Add(new WorkflowStep { Kind = "scroll", Label = "Scroll page", Url = "https://shop.example/", Y = 800 });
        flow.Steps.Add(new WorkflowStep { Kind = "scroll", Label = "Scroll page", Url = "https://shop.example/", Y = 200 });
        flow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Click Search", Selector = "#q", Url = "https://shop.example/", Fingerprint = new PageFingerprint { TargetKind = "text" } });
        flow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Click Basket", Selector = "#basket", Url = "https://shop.example/", Fingerprint = new PageFingerprint { TargetKind = "link" } });
        flow.Steps.Add(new WorkflowStep { Kind = "navigate", Label = "Wait for page navigation", Value = "checkpoint", Url = "https://shop.example/basket", DelayMs = 0, TimeoutMs = 30000 });
        flow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Click Checkout", Selector = "#checkout", Url = "https://shop.example/basket", Fingerprint = new PageFingerprint { TargetKind = "button" } });
        return flow;
    }

    private static async Task<(bool, string)> StepToolsAsync()
    {
        var flow = TwoPageWorkflow();
        var window = await StudioWindowAsync(flow);
        try
        {
            var gear = (Button)window.FindName("StepToolsButton");
            var list = (ListBox)window.FindName("StepsList");
            bool Offers(string header) { Click(gear); var found = gear.ContextMenu!.Items.OfType<MenuItem>().Any(i => (i.Header as string)?.Replace("_", "") == header); gear.ContextMenu.IsOpen = false; return found; }
            var named = AutomationProperties.GetName(gear) == "Step Tools" && gear.ToolTip is string tip && tip.Contains("Clean Up Steps", StringComparison.Ordinal);
            // Every step below waits for the condition it then asserts (polling every 50 ms, up to 5 s), never a fixed delay.
            bool MenuOpen() => gear.ContextMenu?.IsOpen == true;
            Click(gear); var open = await WaitUntil(MenuOpen);
            var menu = gear.ContextMenu!;
            MenuItemNamed(menu, "Auto Group Steps By Page").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            bool Grouped() => flow.Groups.Select(g => g.Name).SequenceEqual(["Page 1", "Page 2"]) && flow.Steps.All(s => s.GroupId.Length > 0) && flow.Groups[0].Color != flow.Groups[1].Color;
            await WaitUntil(Grouped);
            var grouped = Grouped();
            var undoOffered = await WaitUntil(() => Offers("Undo Auto-Grouping"));
            // Rename through the steps list: F2 on a selected grouped step opens the name box; Enter saves; empty is refused; Escape cancels.
            list.SelectedItem = flow.Steps[6];
            await WaitUntil(() => list.SelectedItem == flow.Steps[6] && list.ItemContainerGenerator.ContainerFromItem(flow.Steps[6]) != null);
            Press(list, Key.F2, Keyboard.PreviewKeyDownEvent);
            TextBox? RenameBox() => All<TextBox>(list).FirstOrDefault(t => t.Name == "GroupRenameBox" && t.Visibility == Visibility.Visible);
            await WaitUntil(() => RenameBox() != null);
            var box = RenameBox();
            var boxOk = box != null && box.Text == "Page 2" && AutomationProperties.GetName(box) == "Group Name";
            if (box == null) return (false, "F2 on a grouped step did not show the group name box within 5 s");
            box.Text = "Checkout"; Press(box, Key.Enter, Keyboard.KeyDownEvent);
            bool Renamed() => flow.Groups[1].Name == "Checkout" && box.Visibility == Visibility.Collapsed && flow.Steps[5].GroupHeader.StartsWith("Checkout", StringComparison.Ordinal);
            await WaitUntil(Renamed);
            var renamed = Renamed();
            // An edit after auto grouping (here the rename) makes its undo inexact, so it is no longer offered.
            var undoForgotten = await WaitUntil(() => !Offers("Undo Auto-Grouping"));
            var again = window.BeginGroupRename(flow.Steps[6]);
            if (again == null) return (false, "BeginGroupRename did not show the group name box a second time");
            again.Text = "   "; Press(again, Key.Enter, Keyboard.KeyDownEvent);
            await WaitUntil(() => again.ToolTip is string refusal && refusal.StartsWith("Enter a name for the group", StringComparison.Ordinal));   // the refusal message
            var emptyRefused = again.Visibility == Visibility.Visible && flow.Groups[1].Name == "Checkout";
            Press(again, Key.Escape, Keyboard.KeyDownEvent);
            bool Cancelled() => again.Visibility == Visibility.Collapsed && flow.Groups[1].Name == "Checkout";
            await WaitUntil(Cancelled);
            var cancelled = Cancelled();
            // Clicking away ends a rename and saves the name (0.20.1). A press inside the box keeps it open; a press on
            // empty space, or keyboard focus moving to another window (the web page is one), saves it and closes the box.
            var away = window.BeginGroupRename(flow.Steps[6]);
            if (away == null) return (false, "BeginGroupRename did not show the group name box for the click-away check");
            away.Text = "Basket";
            MouseDownOn(away);
            var insideKeeps = away.Visibility == Visibility.Visible && flow.Groups[1].Name == "Checkout";
            MouseDownOn((UIElement)window.Content);
            bool SavedOnClickAway() => flow.Groups[1].Name == "Basket" && away.Visibility == Visibility.Collapsed;
            await WaitUntil(SavedOnClickAway);
            var clickAway = SavedOnClickAway();
            var toPage = window.BeginGroupRename(flow.Steps[6]);
            if (toPage == null) return (false, "BeginGroupRename did not show the group name box for the focus-away check");
            toPage.Text = "Checkout";
            SendMessage(new System.Windows.Interop.WindowInteropHelper(window).Handle, 0x0008 /* WM_KILLFOCUS */, IntPtr.Zero, IntPtr.Zero);
            bool SavedOnFocusAway() => flow.Groups[1].Name == "Checkout" && toPage.Visibility == Visibility.Collapsed;
            await WaitUntil(SavedOnFocusAway);
            var focusAway = SavedOnFocusAway();
            cancelled = cancelled && insideKeeps && clickAway && focusAway;
            var awayText = $"; click inside keeps it open {insideKeeps}, click on empty space saves {clickAway}, focus to the web page saves {focusAway}";
            // Clean Up Steps…: the High suggestions are applied (as the dialog pre-ticks them), then undone exactly.
            var original = flow.Steps.ToList();
            IReadOnlyList<CleanupSuggestion>? offered = null;
            window.CleanupChooserForChecks = s => { offered = s; return s.Where(x => x.StepId == original[1].Id).ToList(); };
            Click(gear); await WaitUntil(MenuOpen);
            MenuItemNamed(gear.ContextMenu!, "Clean Up Steps").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            gear.ContextMenu!.IsOpen = false;
            // The field click before a link click is only Medium (focus may open a panel the click uses), so one step goes.
            bool Removed() => flow.Steps.Count == original.Count - 1 && !flow.Steps.Contains(original[1]) && flow.Steps.Contains(original[3])
                && offered?.Any(o => o.StepId == original[3].Id && o.Confidence == CleanupConfidence.Medium) == true;
            await WaitUntil(Removed);
            var removed = Removed();
            Click(gear); await WaitUntil(MenuOpen);
            MenuItemNamed(gear.ContextMenu!, "Undo Clean-Up").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            gear.ContextMenu!.IsOpen = false;
            bool Restored() => flow.Steps.SequenceEqual(original) && flow.Groups.Count == 2;
            await WaitUntil(Restored);
            var restored = Restored();
            // Clean up again, then edit a step: Undo clean-up is no longer offered (it would overwrite the edit).
            Click(gear); await WaitUntil(MenuOpen);
            MenuItemNamed(gear.ContextMenu!, "Clean Up Steps").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            gear.ContextMenu!.IsOpen = false;
            await WaitUntil(() => flow.Steps.Count == original.Count - 1);
            var cleanupUndoOffered = await WaitUntil(() => Offers("Undo Clean-Up"));
            flow.Steps[2].DelayMs = 1234;
            var cleanupUndoForgotten = await WaitUntil(() => !Offers("Undo Clean-Up"));
            return (named && open && grouped && undoOffered && boxOk && renamed && undoForgotten && emptyRefused && cancelled && removed && restored && cleanupUndoOffered && cleanupUndoForgotten,
                $"gear named {named}, menu opened {open}; auto groups ok {grouped}; undo offered {undoOffered}; F2 name box {boxOk}; Enter renamed {renamed}; undo forgotten after the rename {undoForgotten}; empty refused {emptyRefused}; Escape {cancelled}{awayText}; "
                + $"clean-up offered {offered?.Count} ({string.Join(", ", offered?.Select(o => o.Rule + "/" + o.Confidence) ?? [])}), removed only High {removed}; undo clean-up restored {restored}; "
                + $"undo offered again {cleanupUndoOffered}, forgotten after a step edit {cleanupUndoForgotten}");
        }
        finally { window.Close(); }
    }

    private static async Task<(bool, string)> StepsTabAndRunLookAsync()
    {
        var flow = TwoPageWorkflow();
        for (var i = 0; i < 130; i++) flow.Steps.Add(new WorkflowStep { Kind = "wait", Label = "Wait " + i, DelayMs = 0 });
        var window = await StudioWindowAsync(flow);
        try
        {
            var column = (ColumnDefinition)window.FindName("SideColumn");
            var tabs = (TabControl)window.FindName("SideTabs");
            var count = (TextBlock)window.FindName("StepCount");
            var stepsTab = (TabItem)tabs.Items[0];
            var header = (Panel)stepsTab.Header;
            var label = header.Children.OfType<TextBlock>().First();
            var detail = new List<string>(); var fitsEverywhere = true; var labelHiddenSomewhere = false; var labelShownWide = false;
            await WaitUntil(() => count.Text == flow.Steps.Count.ToString());
            foreach (var width in new[] { 720.0, 480, 400, 360, 320, 300, 280 })
            {
                column.Width = new GridLength(width);
                await Settle(120);
                var badge = (FrameworkElement)count.Parent;
                var right = badge.TranslatePoint(new Point(badge.ActualWidth, 0), stepsTab).X;
                var fits = count.IsVisible && count.ActualWidth > 0 && right <= stepsTab.ActualWidth + 0.5;
                fitsEverywhere &= fits;
                if (width >= 720) labelShownWide = label.Visibility == Visibility.Visible;
                if (label.Visibility != Visibility.Visible) labelHiddenSomewhere = labelHiddenSomewhere || stepsTab.ToolTip as string == "Steps";
                detail.Add($"{width}: count '{count.Text}' {(fits ? "visible" : "CUT OFF")} (edge {right:0}/{stepsTab.ActualWidth:0}), label {(label.Visibility == Visibility.Visible ? "shown" : "tooltip")}");
            }
            // Running look: green selection (paused or stopped: the normal blue), and the status bar spinner.
            var list = (ListBox)window.FindName("StepsList");
            void SetRunning(bool value) => typeof(MainWindow).GetField("_running", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, value);
            void Invoke(string method, params object[] args) => typeof(MainWindow).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, args);
            SetRunning(true); Invoke("UpdateRunAccent");
            var green = ReferenceEquals(list.Resources["Face.ItemSelected"], window.FindResource("Face.ItemRunning"));
            SetRunning(false); Invoke("UpdateRunAccent");
            var blueAgain = !list.Resources.Contains("Face.ItemSelected");
            var spinner = (FrameworkElement)window.FindName("RunSpinner"); var icon = (FrameworkElement)window.FindName("StateIcon");
            Invoke("ShowState", "▶  Running");
            await Settle(300);
            var angle = ((System.Windows.Media.RotateTransform)window.FindName("RunSpinnerAngle")).Angle;
            await Settle(250);
            var turned = !SystemParameters.ClientAreaAnimation || Math.Abs(((System.Windows.Media.RotateTransform)window.FindName("RunSpinnerAngle")).Angle - angle) > 1;
            var spinning = spinner.Visibility == Visibility.Visible && icon.Visibility == Visibility.Collapsed && turned;
            Invoke("ShowState", "●  Ready");
            var restored = spinner.Visibility == Visibility.Collapsed && icon.Visibility == Visibility.Visible;
            return (fitsEverywhere && labelShownWide && labelHiddenSomewhere && green && blueAgain && spinning && restored,
                string.Join("; ", detail) + $"; label shown when wide {labelShownWide}, label kept as tooltip when narrow {labelHiddenSomewhere}; green while running {green}, blue when stopped {blueAgain}; spinner turning while running {spinning}, play/ready icon back after {restored}");
        }
        finally { window.Close(); }
    }

    private static async Task<(bool, string)> GroupFoldMenuAsync()
    {
        var flow = TwoPageWorkflow();
        var first = new StepGroup { Name = "First" }; var second = new StepGroup { Name = "Second", Color = "#7ED8C0" };
        flow.Groups.Add(first); flow.Groups.Add(second);
        for (var i = 0; i < flow.Steps.Count; i++) flow.Steps[i].GroupId = i < 4 ? first.Id : second.Id;
        var window = await StudioWindowAsync(flow);
        try
        {
            var list = (ListBox)window.FindName("StepsList");
            MenuItem Menu(string header) => list.ContextMenu!.Items.OfType<MenuItem>().First(m => (m.Header as string)?.Replace("_", "") == header);
            MenuItem Open(string header) { var m = Menu(header); m.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, m)); return m; }
            MenuItem Item(MenuItem parent, string header) => parent.Items.OfType<MenuItem>().First(m => (m.Header as string) == header);
            list.SelectedItem = flow.Steps[5];
            await WaitUntil(() => list.SelectedItem == flow.Steps[5]);
            var collapse = Open("Collapse");
            var thisEnabled = Item(collapse, "Collapse This Group").IsEnabled && Item(collapse, "Collapse All Groups").IsEnabled;
            var expandMenu = Open("Expand");
            var expandDisabled = !Item(expandMenu, "Expand This Group").IsEnabled && Item(expandMenu, "Expand This Group").ToolTip as string == "This group is already expanded.";
            Item(collapse, "Collapse This Group").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var onlySecond = await WaitUntil(() => second.Collapsed && !first.Collapsed);
            collapse = Open("Collapse");
            Item(collapse, "Collapse All Groups").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var allFolded = await WaitUntil(() => first.Collapsed && second.Collapsed);
            collapse = Open("Collapse");
            var allDisabled = !Item(collapse, "Collapse All Groups").IsEnabled && Item(collapse, "Collapse All Groups").ToolTip as string == "Every group is already collapsed.";
            expandMenu = Open("Expand");
            Item(expandMenu, "Expand All Groups").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var allOpen = await WaitUntil(() => !first.Collapsed && !second.Collapsed);
            // Format 4 editor state: the selection comes back when the workflow is opened again.
            second.Collapsed = true;
            list.SelectedItems.Clear(); list.SelectedItems.Add(flow.Steps[1]); list.SelectedItems.Add(flow.Steps[2]);
            typeof(MainWindow).GetMethod("CaptureEditorState", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
            var setWorkflow = typeof(MainWindow).GetMethod("SetWorkflow", BindingFlags.NonPublic | BindingFlags.Instance)!;
            setWorkflow.Invoke(window, [new Workflow { Name = "Other", Steps = new() { new WorkflowStep { Kind = "wait", Label = "Other", DelayMs = 0 } } }]);
            await Settle();
            setWorkflow.Invoke(window, [flow]);
            var restored = await WaitUntil(() => list.SelectedItems.Count == 2 && list.SelectedItems.Contains(flow.Steps[1]) && list.SelectedItems.Contains(flow.Steps[2]));
            var foldedKept = second.Collapsed && flow.Steps[6].GroupHidden;
            return (thisEnabled && expandDisabled && onlySecond && allFolded && allDisabled && allOpen && restored && foldedKept,
                $"collapse items enabled {thisEnabled}; expand-this disabled with reason {expandDisabled}; Collapse This Group folded only its group {onlySecond}; Collapse All {allFolded}; then disabled with reason {allDisabled}; Expand All {allOpen}; selection restored after switching workflows {restored}; folding kept {foldedKept}");
        }
        finally { window.Close(); }
    }

    private static async Task<(bool, string)> StepToolsDisabledAndAutoAfterRecordingAsync()
    {
        var empty = await StudioWindowAsync(new Workflow { Name = "Empty" });
        bool disabledOk; string tipText;
        try
        {
            var gear = (Button)empty.FindName("StepToolsButton");
            Click(gear); await WaitUntil(() => gear.ContextMenu?.IsOpen == true);
            var items = gear.ContextMenu!.Items.OfType<MenuItem>().ToList();
            gear.ContextMenu.IsOpen = false;
            disabledOk = gear.IsEnabled && items.Count >= 6 && items.Single(i => TextOf(i.Header).StartsWith("Workflow Manager")).IsEnabled && items.Where(i => !TextOf(i.Header).StartsWith("Workflow Manager")).All(i => !i.IsEnabled && i.ToolTip is string t && t.Contains("no steps", StringComparison.Ordinal) && ToolTipService.GetShowOnDisabled(i));
            tipText = items.FirstOrDefault(i=>TextOf(i.Header).Contains("Clean Up"))?.ToolTip as string ?? "";
        }
        finally { empty.Close(); }
        // The setting: after a recording finishes, only the steps it recorded are grouped.
        var flow = TwoPageWorkflow();
        var earlier = new WorkflowStep { Kind = "click", Label = "Earlier", Selector = "#old", Url = "https://shop.example/" };
        flow.Steps.Insert(0, earlier);
        var window = await StudioWindowAsync(flow);
        try
        {
            var settings = Field<BrowserSettings>(window, "_browserSettings");
            settings.AutoGroupStepsByPage = true;
            var recorded = Field<HashSet<string>>(window, "_recordedThisSession");
            foreach (var step in flow.Steps.Skip(1)) recorded.Add(step.Id);
            typeof(MainWindow).GetField("_toolsWasRecording", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
            typeof(MainWindow).GetMethod("SyncStudioTools", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [false]);
            bool AutoOk() => earlier.GroupId == "" && flow.Groups.Count == 2 && flow.Steps.Skip(1).All(s => s.GroupId.Length > 0) && settings.AutoGroupStepsByPage;
            await WaitUntil(AutoOk);
            var autoOk = AutoOk();
            return (disabledOk && autoOk, $"empty workflow: step-dependent tools disabled with a reason ({tipText}) {disabledOk}; auto-group after recording (earlier step untouched, setting ticked) {autoOk}");
        }
        finally { window.Close(); }
    }

    // ---------------------------------------------------------------- Export For Earlier Version (0.20.4)

    private static async Task<(bool, string)> ExportEarlierVersionAsync()
    {
        var flow = TwoPageWorkflow();
        var group = new StepGroup { Name = "Basket", Collapsed = true };
        flow.Groups.Add(group); flow.Steps[4].GroupId = flow.Steps[5].GroupId = group.Id;
        flow.Editor = new WorkflowEditorState { SelectedStepIds = { flow.Steps[1].Id } };
        flow.LastRun = new WorkflowRunSummary { At = DateTimeOffset.UtcNow, Outcome = "succeeded", Runs = 1, Succeeded = 1 };
        var window = await StudioWindowAsync(flow);
        var suppressed = UiDialog.SuppressForChecks;
        try
        {
            var item = (MenuItem)window.FindName("ExportEarlierMenuItem");
            var header = (item.Header as string ?? "").Replace("_", "");
            var file = item.Parent as MenuItem;
            var placed = file != null && (file.Header as string) == "_File" && item.Visibility == Visibility.Collapsed
                && file.Items.OfType<MenuItem>().Any(m=>TextOf(m.Header).Replace("_","")=="Save Workflow As…" && m.Visibility==Visibility.Visible);
            var wording = header == "Export For Earlier Version…";
            var path = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "ui-earlier-export", "earlier.json");
            if (File.Exists(path)) File.Delete(path);
            window.ExportPathForChecks = () => path;
            UiDialog.SuppressForChecks = true;
            lock (UiDialog.SuppressedForChecks) UiDialog.SuppressedForChecks.Clear();
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Settle();
            var confirmation = window.LastEarlierExportConfirmation ?? "";
            var says = confirmation.Contains("0.20.1 and earlier") && confirmation.Contains("format 2") && confirmation.Contains("which group is collapsed") && confirmation.Contains("selected steps") && confirmation.Contains("last-run summary");
            var asked = UiDialog.SuppressedForChecks.Any(text => text.StartsWith("Export For Earlier Version: ", StringComparison.Ordinal));
            var written = File.Exists(path);
            var earlier = written ? WorkflowStore.ReadAsEarlierVersion(File.ReadAllBytes(path)) : null;
            var kept = earlier != null && earlier.Version == 2 && earlier.Steps.Select(s => s.Id).SequenceEqual(flow.Steps.Select(s => s.Id)) && earlier.Groups.Single().Name == "Basket";
            var library = group.Collapsed && flow.Editor != null && flow.LastRun != null && flow.Version == WorkflowStore.FileVersion;
            return (placed && wording && asked && says && written && kept && library,
                $"hidden legacy handler and visible Save Workflow As {placed}; wording '{header}' {wording}; confirmation shown {asked} and says what is left out {says}; written {written}; read by the earlier rules as format {earlier?.Version} with every step and the group {kept}; open workflow unchanged {library}");
        }
        finally { UiDialog.SuppressForChecks = suppressed; window.Close(); }
    }

    private static async Task<(bool, string)> CleanupDialogAsync()
    {
        var flow = TwoPageWorkflow();
        flow.Steps.Insert(4, new WorkflowStep { Kind = "move", Label = "Hover Menu", Selector = "#menu", Url = "https://shop.example/" });
        flow.Steps.Insert(5, new WorkflowStep { Kind = "fill", Label = "Fill Name", Selector = "#name", Value = "x", Url = "https://shop.example/" });
        // Explicit scroll removal must be complete in one pass, including first, last, disabled and nested steps.
        var nest = new StepNest { Name = "Scroll nest" };
        var group = new StepGroup { Name = "Scroll group" };
        var scrolls = new Workflow { Nests = [nest], Groups = [group], Steps = new()
        {
            new() { Kind = "scroll", GroupId = group.Id },
            new() { Kind = "scroll", GroupId = group.Id, NestId = nest.Id, Enabled = false },
            new() { Kind = "click", Selector = "#target" },
            new() { Kind = "scroll" }
        }};
        var ids = scrolls.Steps.Select(s => s.Id).ToArray();
        var review = WorkflowCleanup.Review(scrolls);
        if (review.Count(s => s.Rule == WorkflowCleanup.RecordedScroll) != 3) throw new Exception("Scroll review omitted a step.");
        var snapshot = WorkflowCleanup.Apply(scrolls, review);
        if (snapshot.Removed != 3 || scrolls.Steps.Any(s => s.Kind == "scroll") || WorkflowCleanup.Review(scrolls).Any(s => s.Rule == WorkflowCleanup.RecordedScroll)) throw new Exception("Explicit scroll removal needs another pass.");
        scrolls.Nests.Clear();
        WorkflowCleanup.Undo(scrolls, snapshot);
        if (!scrolls.Steps.Select(s => s.Id).SequenceEqual(ids) || scrolls.Nests.Single() != nest) throw new Exception("Cleanup undo lost order or nest.");
        var suggestions = WorkflowCleanup.Analyze(flow);
        var highlighted = new List<WorkflowStep>();
        var dialog = new CleanupWindow(flow, suggestions, highlighted.Add) { Height = 900 };
        var (result, detail) = await WithDialog(dialog, async () =>
        {
            var boxes = All<CheckBox>(dialog).ToList();
            var apply = ButtonNamed(dialog, "Remove");
            var ticks = string.Join("", boxes.Select(b => b.IsChecked == true ? "x" : "-"));
            var preTicked = boxes.Count == suggestions.Count && suggestions.GroupBy(s => s.Rule).SelectMany(g => g).Select((s, i) => (s.Confidence == CleanupConfidence.High) == (boxes[i].IsChecked == true)).All(x => x);
            var label = TextOf(apply.Content);
            Click(ButtonNamed(dialog, "Select _None")); await Settle();
            var none = !apply.IsEnabled;
            Click(ButtonNamed(dialog, "Select _All")); await Settle();
            var all = TextOf(apply.Content) == $"Remove {suggestions.Count} steps";
            var list = All<ListBox>(dialog).Single();
            list.SelectedItem = list.Items.Cast<ListBoxItem>().First(i => i.Tag is WorkflowStep); await Settle();
            var highlight = highlighted.Count == 1 && highlighted[0].Id == suggestions[0].StepId;
            var named = boxes.All(b => AutomationProperties.GetName(b).StartsWith("Remove step", StringComparison.Ordinal) || AutomationProperties.GetName(b).StartsWith("Merge step", StringComparison.Ordinal));
            Click(ButtonNamed(dialog, "Cancel"));
            return (preTicked && none && all && highlight && named, $"{suggestions.Count} suggestions, ticks {ticks}, button '{label}'; High pre-ticked {preTicked}; none disables Remove {none}; all {all}; selecting highlights the step {highlight}; accessible names {named}");
        });
        var emptyDialog = new CleanupWindow(new Workflow(), [], _ => { });
        var (_, emptyText) = await WithDialog(emptyDialog, async () => { await Task.CompletedTask; var t = All<TextBlock>(emptyDialog).Any(b => b.Text == "No unnecessary steps found."); Click(ButtonNamed(emptyDialog, "Close")); return t; });
        return (result != true && detail.Item1 && emptyText && flow.Steps.Count == 9, detail.Item2 + $"; cancel changed nothing {flow.Steps.Count == 9}; empty: 'No unnecessary steps found.' {emptyText}");
    }

    // ---------------------------------------------------------------- helpers

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>([root]);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is T match) yield return match;
            var count = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetChildrenCount(node) : 0;
            for (var i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(node, i));
            if (count == 0) foreach (var logical in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()) queue.Enqueue(logical);
        }
    }
    private static string TextOf(object? content) => content switch { string s => s, TextBlock t => t.Text, Panel p => string.Join(" ", p.Children.OfType<object>().Select(TextOf)), _ => content?.ToString() ?? "" };
    private static Button ButtonNamed(DependencyObject root, string text) =>
        All<Button>(root).FirstOrDefault(b => TextOf(b.Content).StartsWith(text, StringComparison.Ordinal)) ?? throw new InvalidOperationException($"No button '{text}'.");
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static void MouseDownOn(UIElement target) =>
        target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseDownEvent });
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;
    private static async Task Settle(int ms = 150) { await Task.Delay(ms); await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle); }
    /// <summary>Waits for <paramref name="condition"/> instead of a fixed delay: lets the dispatcher go idle and checks it
    /// every 50 ms, up to <paramref name="timeoutMs"/>. Returns whether it held; callers still assert the full condition
    /// afterwards. Checks run at idle priority on the efficiency cores, where a fixed delay is sometimes too short.</summary>
    private static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await Application.Current.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (condition()) return true;
            if (clock.ElapsedMilliseconds >= timeoutMs) return false;
            await Task.Delay(50);
        }
    }
    private static void Offscreen(Window w) { w.ShowActivated = false; w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -20000; w.Top = -20000; }

    /// <summary>Shows a dialog and runs the script while it is open (Save sets the dialog result, which needs a real dialog).</summary>
    private static async Task<(bool? Result, T Value)> WithDialog<T>(Window window, Func<Task<T>> script)
    {
        Offscreen(window);
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += async (_, _) =>
        {
            try { await Settle(300); done.TrySetResult(await script()); }
            catch (Exception ex) { done.TrySetException(ex); }
            finally { if (window.IsVisible) try { window.Close(); } catch (InvalidOperationException) { } }
        };
        var result = window.ShowDialog();
        var value = await done.Task;   // the script may still be finishing after Save closed the dialog
        return (result, value);
    }

    private sealed class Host : IStepEditorHost
    {
        public Task<string> RunScriptAsync(string script) => Task.FromResult("null");
        public string CurrentUrl => "https://shop.example/product";
        public Uri? Gateway => null;
        public IReadOnlyDictionary<string, string> SessionVariables => new Dictionary<string, string>();
    }

    private static Workflow PriceWorkflow(out WorkflowStep condition)
    {
        var workflow = new Workflow { Name = "UI check", ExecutionMode = "background", StartUrl = "https://shop.example/product" };
        var watch = new WorkflowStep { Kind = "changeDetect", Label = "Watch the price", Selector = "#price", Change = new() { Detect = "price" } };
        condition = new WorkflowStep { Kind = "condition", Label = "Good deal?" };
        AutoWeaver.MonitoringStepWindow.EnsureDefaults(condition);
        workflow.Steps.Add(watch); workflow.Steps.Add(condition);
        workflow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Open the basket", Selector = "#basket" });
        return workflow;
    }

    // ---------------------------------------------------------------- the checks

    private static async Task<(bool, string)> ConditionEditorAsync()
    {
        var workflow = PriceWorkflow(out var condition);
        var window = new AutoWeaver.MonitoringStepWindow(workflow, condition, new Host());
        var (result, summary) = await WithDialog(window, async () =>
        {
            Click(ButtonNamed(window, "The price went down")); await Settle();
            Click(ButtonNamed(window, "＋ Add \"Otherwise, if\"")); await Settle();
            // In the new branch: "What to check" → "A change was found" (chosen by its everyday name, from the list).
            var pickers = All<ComboBox>(window).Where(c => c.Items.OfType<ComboBoxItem>().Any(i => TextOf(i.Content) == "Choose what to check")).ToList();
            var second = pickers.Last();
            second.SelectedItem = second.Items.OfType<ComboBoxItem>().First(i => (i.Tag as string) == "change.detected"); await Settle();
            var text = Field<TextBlock>(window, "_summary");
            var words = new System.Windows.Documents.TextRange(text.ContentStart, text.ContentEnd).Text;
            Click(ButtonNamed(window, "Save")); await Settle();
            return words;
        });
        var c = condition.Condition!;
        var first = c.Branches[0].When.Children[0]; var other = c.Branches.Count > 1 ? c.Branches[1].When.Children[0] : null;
        var vars = new WorkflowVariables(); vars.Set("change.currentValue", "£90.00"); vars.Set("change.previousValue", "£100.00"); vars.Set("change.detected", true);
        var down = await ConditionEvaluator.DecideAsync(c, vars, null, CancellationToken.None);
        vars.Set("change.currentValue", "£100.00");
        var same = await ConditionEvaluator.DecideAsync(c, vars, null, CancellationToken.None);
        vars.Set("change.detected", false);
        var none = await ConditionEvaluator.DecideAsync(c, vars, null, CancellationToken.None);
        var ok = result == true && first.Left == "{{change.currentValue}}" && first.Operator == "lt" && first.Right == "{{change.previousValue}}" && first.ValueType == "price"
            && other is { Left: "{{change.detected}}", Operator: "isTrue" }
            && summary.Contains("If the value now is less than the value before") && summary.Contains("Otherwise, if a change was found") && summary.Contains("continue with step 3 'Open the basket'")
            && down.Branch == 0 && same.Branch == 1 && none.Branch < 0;
        return (ok, $"saved: {result}; summary: \"{summary.Replace(Environment.NewLine, " | ").Trim()}\"; £90 vs £100 → branch {down.BranchName}, unchanged but detected → {same.BranchName}, neither → {none.BranchName}");
    }

    private static async Task<(bool, string)> IncompleteConditionAsync()
    {
        var workflow = PriceWorkflow(out var condition);
        var before = System.Text.Json.JsonSerializer.Serialize(condition.Condition);
        var window = new AutoWeaver.MonitoringStepWindow(workflow, condition, new Host());
        var (result, message) = await WithDialog(window, async () =>
        {
            Click(ButtonNamed(window, "Save")); await Settle();
            var error = Field<TextBlock>(window, "_error").Text;
            return error;
        });
        var after = System.Text.Json.JsonSerializer.Serialize(condition.Condition);
        return (result != true && message.Length > 0 && before == after, $"message: \"{message}\"; step unchanged: {before == after}");
    }

    private static async Task<(bool, string)> ProxiesAsync()
    {
        await using var site = new MonitoringChecks.TestSite();
        var sitePort = new Uri(site.Url).Port;
        using var proxy = new NetworkProfileChecks.TestProxy("socks5", "bob", "pa55-word!", sitePort);
        Environment.SetEnvironmentVariable("AW_TEST_IPCHECK_URL", $"http://{NetworkProfileChecks.TargetName}:{sitePort}/ip");
        try
        {
            var panel = new AutoWeaver.ProxySettingsPanel();
            var window = new Window { Width = 900, Height = 700, Content = panel }; Offscreen(window);
            window.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));
            window.Show(); await Settle(300);
            try
            {
                Click(ButtonNamed(panel, "Add a proxy")); await Settle();
                Field<TextBox>(panel, "_name").Text = "Office proxy";
                var type = Field<ComboBox>(panel, "_type"); type.SelectedItem = type.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "socks5");
                Field<TextBox>(panel, "_host").Text = "127.0.0.1"; Field<TextBox>(panel, "_port").Text = proxy.Port.ToString();
                Field<TextBox>(panel, "_user").Text = "bob"; Field<PasswordBox>(panel, "_password").Password = "pa55-word!";
                Click(ButtonNamed(panel, "Save")); await Settle();
                var store = new NetworkProfileStore();
                var saved = store.Load().Profiles.SingleOrDefault(p => p.Name == "Office proxy");
                var fileHasPassword = File.ReadAllText(store.FilePath).Contains("pa55-word!");
                var encrypted = saved != null && store.HasPassword(saved) && store.Password(saved) == "pa55-word!";
                Click(ButtonNamed(panel, "Test"));
                var status = Field<TextBlock>(panel, "_status");
                for (var i = 0; i < 300 && (status.Text.StartsWith("Testing") || status.Text.StartsWith("Saved")); i++) await Task.Delay(100);
                var tested = status.Text;
                var through = proxy.Connections > 0;
                panel.ConfirmDelete = _ => true;
                Click(ButtonNamed(panel, "Delete")); await Settle();
                var gone = new NetworkProfileStore().Load().Profiles.All(p => p.Name != "Office proxy") && saved != null && !store.HasPassword(saved);
                var ok = saved != null && !fileHasPassword && encrypted && tested.Contains("203.0.113.7") && through && gone;
                return (ok, $"saved {saved != null}; password in the profile file: {fileHasPassword}; in the protected store: {encrypted}; test: \"{tested}\"; proxy connections {proxy.Connections}; deleted with its password: {gone}");
            }
            finally { window.Close(); }
        }
        finally { Environment.SetEnvironmentVariable("AW_TEST_IPCHECK_URL", null); }
    }

    private static async Task<(bool, string)> ProxyKillSwitchOptionAsync()
    {
        var panel = new AutoWeaver.ProxySettingsPanel();
        var window = new Window { Width = 900, Height = 700, Content = panel }; Offscreen(window);
        window.Show(); await Settle(300);
        try
        {
            var host = Field<TextBox>(panel, "_host"); var port = Field<TextBox>(panel, "_port");
            var option = Field<CheckBox>(panel, "_underKillSwitch"); var dns = Field<TextBlock>(panel, "_dnsNote"); var note = Field<TextBlock>(panel, "_killSwitchNote");
            port.Text = "1080";
            host.Text = "proxy.example.com"; await Settle(); var name = (option.IsEnabled, dns.Text.Length > 0);
            host.Text = "127.0.0.1"; await Settle(); var loop = option.IsEnabled;
            host.Text = "203.0.113.7"; await Settle(); var ip = (option.IsEnabled, dns.Text.Length > 0, note.Text);
            var ok = !name.IsEnabled && name.Item2 && !loop && ip.IsEnabled && !ip.Item2 && ip.Text.Contains("203.0.113.7:1080") && ip.Text.Contains("not the browsers");
            return (ok, $"a name: option {(name.IsEnabled ? "on" : "off")}, lookup warning {name.Item2}; loopback: option {(loop ? "on" : "off")}; an IP: option {(ip.IsEnabled ? "on" : "off")}, \"{ip.Text}\"");
        }
        finally { window.Close(); }
    }

    private static async Task<(bool, string)> EdgeWarningAsync()
    {
        if (!TestIsolation.Active || string.Equals(Path.GetFullPath(EngineStore.Root), Path.GetFullPath(EngineStore.RealRoot), StringComparison.OrdinalIgnoreCase))
            return (false, "not an isolated test engines folder: refused");
        var sample = EngineStore.Load(); sample.BackgroundBrowser = "edge"; EngineStore.Save(sample);
        var window = new AutoWeaver.EngineUpdatesWindow(); Offscreen(window);
        try
        {
            window.Show(); await Settle(400);
            var texts = string.Join(" | ", All<TextBlock>(window).Select(t => t.Text));
            var warned = texts.Contains("installed Microsoft Edge (not isolated)") && texts.Contains("bypassing the VPN or proxy");
            Click(ButtonNamed(window, "Use the private browser")); await Settle(300);
            var after = EngineStore.Load().BackgroundBrowser;
            var gone = !string.Join(" | ", All<TextBlock>(window).Select(t => t.Text)).Contains("(not isolated).");
            return (warned && after == "private" && gone, $"warning shown: {warned}; after the click the setting is '{after}'; warning gone: {gone}");
        }
        finally { window.Close(); }
    }

    private static async Task<(bool, string)> UpdatesWindowAsync()
    {
        if (!TestIsolation.Active || string.Equals(Path.GetFullPath(EngineStore.Root), Path.GetFullPath(EngineStore.RealRoot), StringComparison.OrdinalIgnoreCase))
            return (false, "not an isolated test engines folder: refused");
        var installs=0; var previousInstall=EngineUpdatesWindow.StartInstall;
        EngineStore.Save(new EngineManifest());
        EngineUpdatesWindow.StartInstall=()=>installs++;
        var missing=new EngineUpdatesWindow();Offscreen(missing);
        try {missing.Show();await Settle(200);Click(ButtonNamed(missing,"Install"));await Settle(100);}
        finally {missing.Close();EngineUpdatesWindow.StartInstall=previousInstall;}
        var installedBrowser=Path.Combine(EngineStore.Root,"ui-browser.stub");var installedStudio=Path.Combine(EngineStore.Root,"ui-studio.stub");
        File.WriteAllText(installedBrowser,"UI fixture only; never executed");File.WriteAllText(installedStudio,"UI fixture only; never executed");
        var rejectedVersion=(Version.Parse(EngineInstaller.BrowserVersion).Major+1)+".0.0.0";
        var sample = new EngineManifest { LastCheck = DateTimeOffset.UtcNow.AddMinutes(-5), TestNewerVersions = true };
        sample.Component(EngineStore.Patchright).Active = new() { Version = "1.64.1" }; sample.Component(EngineStore.Patchright).LatestSeen = "1.64.1";
        sample.Component(EngineStore.Browser).Active = new() { Version = EngineInstaller.BrowserVersion, Path=installedBrowser, Source = "Chrome for Testing" };
        sample.Component(EngineStore.Browser).Previous = new() { Version = "155.0.7990.12", Source = "Chrome for Testing" };
        sample.Component(EngineStore.Browser).LatestSeen = rejectedVersion;
        sample.Component(EngineStore.WebView2).Active = new() { Version = EngineInstaller.StudioVersion, Path=installedStudio }; sample.Component(EngineStore.WebView2).LatestSeen = EngineInstaller.StudioVersion;
        sample.History.Add(new() { At = DateTimeOffset.UtcNow.AddHours(-1), Component = EngineStore.Browser, Version = rejectedVersion, Result = "rejected", Reason = "Compatibility tests failed: engine: passed; worker: failed" });
        EngineStore.Save(sample);
        var calls = new List<bool>();
        var previous = AutoWeaver.EngineUpdatesWindow.StartUpdate;
        AutoWeaver.EngineUpdatesWindow.StartUpdate = force => calls.Add(force);
        var window = new AutoWeaver.EngineUpdatesWindow(); Offscreen(window);
        try
        {
            window.Show(); await Settle(400);
            string Texts() => string.Join(" | ", All<TextBlock>(window).Select(t => t.Text).Where(t => t.Length > 0));
            var before = Texts();
            var retry = ButtonNamed(window, "Try again");
            var back = All<Button>(window).Any(b => TextOf(b.Content) == "Go back to 155.0.7990.12");
            Click(retry); await Settle(300);
            var after = Texts();
            var ok = installs==1 && before.Contains(rejectedVersion+" was not installed") && before.Contains("Why: The server worker test failed.") && back
                && calls.SequenceEqual([true]) && after.Contains("Checking for updates");
            return (ok, $"install clicked once without downloading: {installs==1}; banner shows the rejection: {before.Contains("was not installed")}; reason in words: {before.Contains("server worker test failed")}; go-back button: {back}; Try again → update started {calls.Count}× (forced: {calls.FirstOrDefault()}); then shows \"Checking for updates…\": {after.Contains("Checking for updates")}");
        }
        finally { window.Close(); AutoWeaver.EngineUpdatesWindow.StartUpdate = previous; }
    }
}

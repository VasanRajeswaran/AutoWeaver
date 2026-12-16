using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public static class UiLayoutChecks
{
    /// <summary>Logical work areas of a 1920x1080 screen (48 px taskbar) at each display scaling the DPI check covers.</summary>
    public static readonly double[] Scales = [1.0, 1.25, 1.5, 1.75, 2.0];
    private static List<string>? _dpiReport;
    private static readonly List<string> _a11yReport = [];
    private static readonly List<string> ButtonReport = [];

    // Check the actual rendered content, including commands built in C# and
    // template-generated labels. Nested buttons own their own foreground.
    internal static int CheckButtonColors(DependencyObject root, List<string> errors)
    {
        int compared = 0;
        static IEnumerable<FrameworkElement> Children(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                if (VisualTreeHelper.GetChild(parent, i) is not FrameworkElement child || !child.IsVisible) continue;
                yield return child;
                if (child is ButtonBase) continue;
                foreach (var nested in Children(child)) yield return nested;
            }
        }
        foreach (var button in Children(root).OfType<ButtonBase>())
        {
            if (button is CheckBox or RadioButton or RepeatButton) continue;
            var controls = Children(button).ToArray();
            var icons = controls.OfType<FluentIcon>().Select(icon => icon.Foreground)
                .Concat(controls.OfType<System.Windows.Shapes.Path>().Select(path => path.Fill)).ToArray();
            if (icons.Length == 0) continue;
            foreach (var caption in controls.OfType<TextBlock>().Where(t => !string.IsNullOrWhiteSpace(t.Text)))
            {
                compared++;
                if (icons.Any(brush => !Equals(brush, caption.Foreground) &&
                    !(brush is SolidColorBrush a && caption.Foreground is SolidColorBrush b && a.Color == b.Color && a.Opacity == b.Opacity)))
                    errors.Add($"FAIL button icon and label differ on {button.Name} ({caption.Text})");
            }
        }
        return compared;
    }

    public static async Task RunAsync(string directory, bool dpi = false)
    {
        Directory.CreateDirectory(directory);
        // Windows here are rendered off-screen and deliberately tall to capture all content: no fitting to the real screen.
        WindowChrome.FitToScreen = false;
        _dpiReport = dpi ? [] : null;
        ButtonReport.Clear();
        if (dpi) Directory.CreateDirectory(Path.Combine(directory, "dpi"));
        try { await RunCoreAsync(directory); }
        finally
        {
            if (_dpiReport != null)
            {
                var failed = _dpiReport.Count(l => l.StartsWith("FAIL", StringComparison.Ordinal));
                _dpiReport.Add($"{_dpiReport.Count - failed} passed · {failed} failed · scales {string.Join(", ", Scales.Select(s => $"{s:P0}"))} of a 1920x1080 screen");
                File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "ui-dpi-check.txt"), _dpiReport);
                var unnamed = _a11yReport.Count(l => l.StartsWith("FAIL", StringComparison.Ordinal));
                _a11yReport.Add($"{_a11yReport.Count - unnamed} windows passed · {unnamed} with unnamed controls (Narrator would read only the control type)");
                File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "ui-a11y-check.txt"), _a11yReport);
                File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "button-colors.txt"), ButtonReport);
            }
        }
    }

    private static async Task RunCoreAsync(string directory)
    {
        var logoAnchorWindow = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true };
        await Capture(logoAnchorWindow, "logo-stationary-starting.png", 2200, w =>
        {
            var logo = (System.Windows.Controls.Image)w.FindName("PlaceholderLogo");
            var title = (System.Windows.Controls.TextBlock)w.FindName("PlaceholderTitle");
            var detail = (System.Windows.Controls.TextBlock)w.FindName("PlaceholderDetail");
            var before = logo.TranslatePoint(new Point(), w);
            title.Text = "Starting the browser"; detail.Text = "Your page opens in a moment."; detail.Visibility = Visibility.Visible;
            w.UpdateLayout();
            var after = logo.TranslatePoint(new Point(), w);
            if ((after - before).Length > 0.01) throw new InvalidOperationException("Startup text moved the logo.");
            File.WriteAllText(Path.Combine(directory, "logo-anchor-check.txt"), $"PASS: logo stays at {after.X}, {after.Y} when startup text appears.");
        });
        var managerFlow=new Workflow { Name="Manager preview", Steps=new(){new(){Kind="wait",Value="1",Label="Wait for local fixture"}} };
        new WorkflowStore(Path.Combine(directory,"manager-library")).SaveAs(managerFlow,Path.Combine(directory,"Manager preview.awflow"));
        managerFlow.Steps[0].Value="2";new WorkflowStore(Path.Combine(directory,"manager-library")).Save(managerFlow);
        await Capture(new WorkflowManagerWindow(managerFlow,_=>{}),"workflow-manager.png");
        var recipeCatalog = WorkflowDatabase.InitializeRecipes(managerFlow.FilePath!);
        WorkflowDatabase.AddRecipe(managerFlow.FilePath!, recipeCatalog.Revision, "Seasonal test journey", Recipes.RecipeRecording.Capture(managerFlow));
        await Capture(new WorkflowManagerWindow(managerFlow, _ => { }), "workflow-recipes.png", 100, w =>
        {
            ((System.Windows.Controls.DockPanel)w.Content).Children.OfType<System.Windows.Controls.TabControl>().Single().SelectedIndex = 1;
        });
        await Capture(new NormalizeDelayWindow(42), "normalize-delays.png");
        await Capture(new WorkflowPasswordWindow(true),"workflow-encryption.png");
        await Capture(new WorkflowPasswordWindow(),"workflow-unlock.png");
        await Capture(new DeleteWorkflowsWindow("Example workflow", @"C:\Workflows\Example.awflow", 3), "delete-workflows.png");
        await Capture(new AutoWeaver.BrowserInstallWindow(), "browser-install.png");
        var workflow = new Workflow { Name = "Example background workflow", ExecutionMode = "background", Steps = new() { new() { Kind = "fill", Label = "Fill customer name", Selector = "#name", Value = "Ada", Outcome = new() { Kind = "value", Expected = "{{input}}" } } } };
        var queue = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        new BackgroundJobStore(queue).Enqueue(new() { Workflow = workflow });
        await Capture(new StepTargetWindow(workflow.Steps[0]), "target-outcome.png");
        var responseStep = new WorkflowStep { Kind = "click", Label = "Save order", Selector = "#save", Outcome = new StepOutcome { Kind = "response", TimeoutMs = 8000,
            Network = new NetworkExpectation { UrlContains = "/api/orders", Method = "POST", Status = "2xx", JsonPath = "data.order.state", JsonExpected = "submitted" } } };
        await Capture(new StepTargetWindow(responseStep) { Height = 1100 }, "target-outcome-response.png");
        var checkpointStep = new WorkflowStep { Kind = "navigate", Value = "checkpoint", Label = "Wait for page navigation", Url = "https://reports.example.com/reports/48291/view?id=48291&session=a8f3e1c9b2d47f6e0a9c&tenant=acme",
            Intent = new NavigationIntent { Title = "Monthly Sales · Reports", Heading = "Monthly Sales", LinkText = "Monthly Sales", Parts = { new UrlPartRule { Name = "tenant", Rule = "mustMatch" }, new UrlPartRule { Name = "session", Rule = "mayVary" } } } };
        await Capture(new StepTargetWindow(checkpointStep, () => Task.FromResult<(string, AutoWeaver.Services.Navigation.PageIdentity)?>(null)) { Height = 1500 }, "target-navigation.png", 300, w => ((System.Windows.Controls.ScrollViewer)((System.Windows.Controls.DockPanel)w.Content).Children[1]).ScrollToEnd());
        await Capture(new HostedModelWindow(Path.Combine(queue, "unused-ai-settings.json")), "hosted-ai.png");
        await Capture(new ServerWorkerWindow(), "server-worker.png");
        await Capture(new KillSwitchWindow(), "kill-switch.png", 600);
        // The Studio logo drawing itself on (start-up, and when a run ends): frames part-way through and once settled.
        foreach (var at in new[] { 350, 750, 1150, 2600 })
        {
            var logo = new System.Windows.Controls.Image { Width = 128, Height = 128, Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWeaver.png"))) };
            var logoWindow = new Window { Width = 220, Height = 220, Content = new System.Windows.Controls.Border { Padding = new Thickness(30), Child = logo } };
            logoWindow.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));
            logoWindow.Loaded += (_, _) => LogoAnimation.Play(logo);
            await Capture(logoWindow, $"logo-draw-{at}.png", at);
        }
        // The unified Settings window: navigation, hosted pages, the agents' sections and the footer.
        SettingsCommand[] packageCommands = [new("Export settings package", "", _ => { }), new("Import settings package", "", _ => { })];
        foreach (var at in new[] { 350, 750, 1150, 2600 })
        {
            var logo = new System.Windows.Controls.Image { Width = 128, Height = 128, Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWeaver.png"))) };
            var logoWindow = new Window { Width = 220, Height = 220, Content = new System.Windows.Controls.Border { Padding = new Thickness(30), Child = logo } };
            logoWindow.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));
            logoWindow.Loaded += (_, _) => _ = LogoAnimation.EraseAsync(logo);
            await Capture(logoWindow, $"logo-erase-{at}.png", at);
        }
        // The unified Settings window: navigation, hosted pages, the agents' sections and the footer.

        foreach (var page in new[] { "connections", "ai-agents", "jobs", "kill-switch", "updates" })
            await Capture(new SettingsWindow(MainWindow.SettingsCatalog(null), packageCommands, page), $"settings-{page}.png", 400);
        // Browser & engine updates with a rejected browser release (sample manifest in the TEST engines folder only).
        if (TestIsolation.Active && !string.Equals(Path.GetFullPath(EngineStore.Root), Path.GetFullPath(EngineStore.RealRoot), StringComparison.OrdinalIgnoreCase))
        {
            var sample = new EngineManifest { LastCheck = DateTimeOffset.UtcNow.AddMinutes(-12), LatestEdgeStable = "142.0.3595.53" };
            sample.Component(EngineStore.Patchright).Active = new() { Version = "1.64.1", BuildId = "1217", NodeVersion = "22.19.0", Commit = "4f1d2a9c7be1", Tests = "engine, worker, isolation" };
            sample.Component(EngineStore.Patchright).LatestSeen = "1.64.1";
            sample.Component(EngineStore.Browser).Active = new() { Version = "156.0.8078.4", Source = "Chrome for Testing (Google)" };
            sample.Component(EngineStore.Browser).Previous = new() { Version = "155.0.7990.12", Source = "Chrome for Testing (Google)" };
            sample.Component(EngineStore.Browser).LatestSeen = "157.0.8103.78";
            sample.Component(EngineStore.WebView2).Active = new() { Version = "157.0.4341.60", Source = "Microsoft" };
            sample.Component(EngineStore.WebView2).LatestSeen = "157.0.4341.60";
            sample.History.Add(new() { At = DateTimeOffset.UtcNow.AddHours(-2), Component = EngineStore.Browser, Version = "157.0.8103.78", Result = "rejected", Reason = "Compatibility tests failed: engine: passed; worker: failed" });
            sample.History.Add(new() { At = DateTimeOffset.UtcNow.AddHours(-2), Component = EngineStore.WebView2, Version = "157.0.4341.60", Result = "activated" });
            EngineStore.Save(sample);
            await Capture(new AutoWeaver.EngineUpdatesWindow { Height = 1300 }, "engine-updates.png", 500);
        }   // reads state only (test engines folder, test group)
        // Website Monitoring & Automation: the guided editor for every new step kind, Version History and the overview.
        var monitored = new Workflow { Name = "Product Price Monitor", ExecutionMode = "background", StartUrl = "https://shop.example/product" };
        var group = new StepGroup { Name = "Price changed", Run = GroupRunModes.OnCall }; monitored.Groups.Add(group);
        var editorHost = new PreviewEditorHost();
        foreach (var kind in new[] { "changeDetect", "dataFetch", "downloadFile", "condition", "setVariable", "apiRequest", "aiAgent" })
        {
            var step = new WorkflowStep { Kind = kind, Label = kind, Selector = kind is "changeDetect" or "downloadFile" ? "#price" : "" };
            AutoWeaver.MonitoringStepWindow.EnsureDefaults(step);
            if (kind == "condition") step.Condition!.Branches[0].Then = new() { Type = "runGroup", Target = group.Id };
            if (kind == "dataFetch") { step.Fetch!.Target = "fields"; step.Fetch.RowSelector = ".item"; step.Fetch.Fields.Add(new() { Name = "name", Selector = ".name" }); step.Fetch.Discovery = new() { Mode = "nextPage", Selector = "#next" }; }
            monitored.Steps.Add(step);
            await Capture(new AutoWeaver.MonitoringStepWindow(monitored, step, editorHost) { Height = 1100 }, $"editor-{kind}.png", 300);
        }
        // A filled-in condition: a price drop below a limit, or any drop with the element visible; otherwise stop.
        var watched = monitored.Steps[0]; watched.Label = "Watch the price"; watched.Change!.Detect = "price";
        var notify = new WorkflowStep { Kind = "click", Label = "Open the basket", Selector = "#basket" }; monitored.Steps.Add(notify);
        var filled = new WorkflowStep { Kind = "condition", Label = "Is it a good deal?" };
        filled.Condition = new()
        {
            Branches =
            {
                new() { When = new() { Type = "group", Op = "and", Children = { new() { Type = "rule", Left = "{{change.detected}}", Operator = "isTrue" }, new() { Type = "rule", Left = "{{change.currentValue}}", Operator = "lt", Right = "80", ValueType = "price" } } }, Then = new() { Type = "runGroup", Target = group.Id } },
                new() { When = new() { Type = "group", Op = "and", Children = { new() { Type = "rule", Left = "{{change.currentValue}}", Operator = "decreasedBy", Right = "5", Right2 = "{{change.previousValue}}", ValueType = "price" }, new() { Type = "rule", Operator = "visible", Selector = "#add-to-basket" } } }, Then = new() { Type = "goToStep", Target = notify.Id } },
            },
            Else = new() { Type = "stop", Message = "No deal today" },
        };
        monitored.Steps.Insert(1, filled);
        await Capture(new AutoWeaver.MonitoringStepWindow(monitored, filled, editorHost) { Height = 1200 }, "editor-condition-filled.png", 300);
        monitored.Steps.Remove(filled); monitored.Steps.Remove(notify);
        var history = monitored.Steps[0];
        var store = new ChangeDetectionStore();
        store.SetBaseline(monitored, history, ChangeComparer.Observe(new() { Detect = "price" }, true, "£129.99", DateTimeOffset.UtcNow.AddDays(-3), "preview"), true, "preview");
        await Capture(new AutoWeaver.VersionHistoryWindow(monitored, history), "version-history.png", 300);
        await Capture(new AutoWeaver.WebsiteMonitoringWindow([monitored]), "website-monitoring.png", 300);
        await Capture(new JobsServerWindow { Height = 1000 }, "jobs-server.png", 300);   // reads the saved settings; saves nothing
        await Capture(new AboutWindow(queue), "about.png", 2600);
        await Capture(new UserAgentCatalogWindow(UserAgentCatalog.Build("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/146.0.0.0 Safari/537.36 Edg/146.0.0.0"), [], 200), "ua-catalog.png");
        await Capture(new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true }, "studio.png", 1800);
        await CheckTaskbarIcon(directory);
        // The Run log, coloured.
        var logWindow = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true };
        logWindow.Loaded += async (_, _) =>
        {
            await Task.Delay(1000);
            logWindow.PreviewLog(
                "Browser VPN · connecting uk6052 · user agent: Chrome 146 · Windows.",
                "Connecting VPN · uk6052",
                "Browser VPN verified · uk6052 · IP 187.13.134.158.",
                "Running 12 steps, 1 repetition(s).",
                "Step 3 of 12 · fill 'Customer name' · passed in 1.4 s",
                "Scheduled attempt 2/4 failed: Timed out waiting for a target. Retrying from step 1.",
                "Browser VPN · uk2567 did not connect within 15 seconds.",
                "Saved current workflow.",
                "Navigated to https://shelflogic.org/survey/");
        };
        await Capture(logWindow, "run-log.png", 2200);
        // Step groups: each header shows a folder in the group's colour.
        var groupsWindow = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true };
        groupsWindow.Loaded += async (_, _) => { await Task.Delay(1000); groupsWindow.PreviewGroups(); };
        await Capture(groupsWindow, "step-groups.png", 2200);
        // Preferences › AI › Local AI with nothing installed (opening it downloads and loads nothing).
        await Capture(new LocalAiWindow { Height = 1150 }, "local-ai.png", 300);
        // Network & Console Intelligence: the Studio's Network tab (sample observations, no browser).
        foreach (var console in new[] { false, true })
        {
            var networkWindow = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true };
            networkWindow.Loaded += async (_, _) => { await Task.Delay(1000); networkWindow.PreviewNetwork(console); };
            await Capture(networkWindow, console ? "network-console.png" : "network-requests.png", 2200);
        }
        {
            var timelineWindow = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true };
            timelineWindow.Loaded += async (_, _) => { await Task.Delay(1000); timelineWindow.PreviewNetwork(timeline: true); };
            await Capture(timelineWindow, "network-timeline.png", 2200);
        }
        await Capture(new AutoWeaver.ConsolePolicyWindow(new AutoWeaver.Services.Observation.ConsolePolicy { Default = "fail", Rules = { new() { Contains = "ResizeObserver loop", Action = "ignore" }, new() { Contains = "analytics", Action = "warn" } } }), "console-policy.png", 300);
        // Information Mapping with a sample product-list mapping (no browser: the preview stays empty).
        var mapping = new DataFetchOptions
        {
            Target = "fields", RowSelector = ".product", Formats = { "json" }, KeyFields = ["sku"], Incremental = true, OnInvalid = "skip",
            Fields =
            {
                new() { Name = "sku", Selector = ".sku", Read = "text", Type = "text", Transforms = ["trim"] },
                new() { Name = "name", Selector = ".title", Transforms = ["trim", "collapse"] },
                new() { Name = "price", Selector = ".price", Type = "number", Transforms = ["number"] },
                new() { Name = "link", Selector = "a.more", Read = "href", Type = "url", Transforms = ["absoluteUrl"], Required = false }
            }
        };
        await Capture(new AutoWeaver.MappingWindow(editorHost, mapping, ".product", (_, _) => { }, "Use this mapping") { Height = 900 }, "information-mapping.png", 600);
        // A step's include tick, on and off.
        var ticks = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        foreach (var on in new[] { true, false, true })
        {
            var tick = new System.Windows.Controls.CheckBox { IsChecked = on, Margin = new Thickness(0, 0, 14, 0) };
            tick.SetResourceReference(FrameworkElement.StyleProperty, "StepTick");
            System.Windows.Automation.AutomationProperties.SetName(tick, "Include step: Fill customer name");   // as the bound step list names each tick
            ticks.Children.Add(tick);
        }
        var tickWindow = new Window { Width = 160, Height = 80, Content = new System.Windows.Controls.Border { Padding = new Thickness(12), Child = ticks } };
        tickWindow.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));
        await Capture(tickWindow, "step-ticks.png");
        // The scheduler and the schedule editor, with sample schedules and a running worker (never the real Task Scheduler).
        var host = new PreviewSchedulerHost();
        var previousWorker = SchedulerWindow.ReadWorkerState;
        SchedulerWindow.ReadWorkerState = () => new ServerWorkerState(true, true, true, true, true);
        try
        {
            await Capture(new SchedulerWindow(host), "scheduler.png", 900);
            await Capture(new ScheduleEditorWindow(host.Workflows(), host.Schedules[0], host.Schedules.Skip(1).ToList()) { Height = 1500 }, "schedule-editor.png", 600);
            var withAi = System.Text.Json.JsonSerializer.Deserialize<WorkflowSchedule>(System.Text.Json.JsonSerializer.Serialize(host.Schedules[0]))!;
            withAi.AiRecovery = new() { Enabled = true, Instructions = "This workflow fills in a survey about a library book. My real preferences: I liked the book; 4 out of 5." };
            await Capture(new ScheduleEditorWindow(host.Workflows(), withAi, host.Schedules.Skip(1).ToList()) { Height = 1500 }, "schedule-editor-ai.png", 600, ScrollToEnd);
        }
        finally { SchedulerWindow.ReadWorkerState = previousWorker; }
        // AI Completion Agents: every section with aiSample agents, usage and one recovery incident (test data folder only).
        var aiSample = new AiAgent
        {
            Name = "OpenAI", Provider = "openai", Model = "gpt-4.1", VerifiedModel = "gpt-4.1", ModelChoice = "latest", LastTestedAt = DateTimeOffset.UtcNow.AddHours(-3),
            Capabilities = new() { Text = true, StructuredOutput = true, Vision = true, ActionPlanning = true },
            LastChecks = [new("Credentials configured", "passed"), new("Authentication verified", "passed"), new("Model catalog available", "passed (2 models)"), new("Selected model accessible and test inference", "passed (gpt-4.1)"), new("Structured output", "passed"), new("Vision (reads an image)", "passed"), new("Action planning (picks a control from a list)", "passed"), new("Image generation", "not tested (no image model chosen)")],
            Catalog = [new() { Id = "gpt-4.1", Created = DateTimeOffset.UtcNow.AddDays(-200) }, new() { Id = "gpt-4.1-mini", Created = DateTimeOffset.UtcNow.AddDays(-200) }], CatalogFetchedAt = DateTimeOffset.UtcNow.AddHours(-3),
        };
        AiAgentStore.SetKey(aiSample, "sk-fixture-not-a-real-key-0000000000");
        var aiLocal = new AiAgent { Name = "Local model (Ollama)", Provider = "openai-compatible", Endpoint = "http://127.0.0.1:11434/v1", Model = "llama3.2", Capabilities = new() { Text = true, StructuredOutput = false } };
        new AiAgentStore().Save(new AiAgentSettings { Agents = { aiSample, aiLocal }, DefaultAgentId = aiSample.Id });
        AiUsageLedger.Record(aiSample, "gpt-4.1", "recovery", "Library survey", 1800, 120, true);
        AiUsageLedger.Record(aiSample, "gpt-4.1", "step:text", "Product descriptions", 400, 90, true);
        AiUsageLedger.Record(aiSample, "gpt-4.1", "step:json", "Product descriptions", 0, 0, false, "RateLimit: the provider asked to slow down");
        var incident = Path.Combine(new BackgroundJobStore().RootDirectory, "Artifacts", "fixture-job", "attempt-01", "ai-recovery");
        Directory.CreateDirectory(incident);
        File.WriteAllText(Path.Combine(incident, "ai-recovery-01.json"), System.Text.Json.JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow.AddHours(-2), workflowName = "Library survey", stepLabel = "Click 'Submit'", outcome = "resumed at 'Click Submit'; replaced: Fill e-mail", actions = new[] { new { type = "click" }, new { type = "fill" } }, agent = "OpenAI", model = "gpt-4.1" }));
        var aiModeWindow = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, Width = 1400, Height = 860 };
        aiModeWindow.Loaded += async (_, _) => { await Task.Delay(1200); aiModeWindow.PreviewAiMode(); };
        await Capture(aiModeWindow, "ai-mode.png", 2600);
        foreach (var section in AutoWeaver.AiCompletionAgentsWindow.Sections)
            await Capture(new AutoWeaver.AiCompletionAgentsWindow(() => (null, "not connected (blocked)"), section) { Height = 1400 }, $"ai-agents-{section.ToLowerInvariant()}.png", 300);
        // The themed message dialog (replaces the system MessageBox): a destructive confirmation and an error.
        await Capture(UiDialog.Create(null, "Delete the saved workflow Example?", "Delete workflow", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.None, out _), "dialog-confirm-delete.png", 200);
        await Capture(UiDialog.Create(null, "The workflow file could not be read: unexpected character at line 3.", "Cannot import workflow", MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.None, out _), "dialog-warning.png", 200);
        // The remaining windows and dialogs, so every screen gets layout, DPI and accessibility coverage.
        var recordsFlow = new Workflow { Name = "Shop prices" };
        foreach (var (name, price) in new[] { ("Kettle", "£27.50"), ("Toaster", "£25.00"), ("Lamp", "£12.99") })
            DataArchive.AppendRecords(recordsFlow, "", DataArchive.Begin(recordsFlow, "", "data", DateTimeOffset.UtcNow.AddHours(-1)), [new() { ["name"] = name, ["price"] = price }], "https://shop.example/list");
        await Capture(new AutoWeaver.RecordsWindow([new(recordsFlow.Id, recordsFlow.Name, [])]), "records.png", 500);
        await Capture(new AutoWeaver.NetworkConnectionsWindow(null, "Direct"), "network-connections.png", 400);
        await Capture(new AutoWeaver.DisplayDriverWindow(), "display-driver.png", 1500);   // read-only inspection
        await Capture(new AutoWeaver.ApiEndpointDialog(new WorkflowStep { Kind = "apiRequest", Label = "Send to CRM" }, new Uri("http://127.0.0.1:9/")), "api-endpoint.png", 300);
        await Capture(new AutoWeaver.VariableDialog(["password", "one-time code"]), "runtime-variables.png", 200);
        await Capture(new AutoWeaver.StepGroupWindow("Checkout", "#C084FC", "Edit group", true), "step-group-editor.png", 200);
        var cleanupFlow = new Workflow { Name = "Clean up", Steps = new()
        {
            new() { Kind = "navigate", Label = "Open starting page", Url = "https://shop.example/", DelayMs = 0, TimeoutMs = 30000 },
            new() { Kind = "scroll", Label = "Scroll page", Url = "https://shop.example/", Y = 900 }, new() { Kind = "scroll", Label = "Scroll page", Url = "https://shop.example/", Y = 300 },
            new() { Kind = "click", Label = "Click Search", Selector = "#q", Url = "https://shop.example/", Fingerprint = new PageFingerprint { TargetKind = "text" } },
            new() { Kind = "move", Label = "Hover Account", Selector = "#account", Url = "https://shop.example/" },
            new() { Kind = "fill", Label = "Fill Name", Selector = "#name", Value = "Ada", Url = "https://shop.example/" }
        } };
        await Capture(new AutoWeaver.CleanupWindow(cleanupFlow, WorkflowCleanup.Review(cleanupFlow), _ => { }), "cleanup-steps.png", 300);
        await Capture(new AutoWeaver.CleanupWindow(new Workflow(), [], _ => { }), "cleanup-steps-none.png", 200);
        await Capture(new AutoWeaver.WeaverExportWindow(3), "weaver-export.png", 200);
        await Capture(new AutoWeaver.WeaverPasswordWindow("This .weaver file is protected. Enter its password to import the schedules."), "weaver-password.png", 200);
        await Capture(new AutoWeaver.DebugReviewWindow(new DebugTraceSession(), null, (_, _) => { }), "debug-review.png", 300);
        // Browser settings needs a running Studio engine: one off-screen Studio (test data only) hosts it.
        var studioHost = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            studioHost.Show();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!studioHost.ReadyForChecks && waited.Elapsed < TimeSpan.FromSeconds(25)) await Task.Delay(50);
            if (studioHost.ReadyForChecks)
            {
                var engine = studioHost.EngineForChecks;
                await Capture(new AutoWeaver.BrowserSettingsWindow(engine, new BrowserSettingsStore(Path.Combine(directory, "browser-settings-fixture.json")), BrowserSettingsStore.CreateDefaults(engine.DefaultUserAgent), _ => { }) { Height = 1100 }, "browser-settings.png", 600);
            }
        }
        finally { studioHost.Close(); }
        await Capture(new AutoWeaver.AiAgentEditorWindow(aiSample, false, [], (_, _) => Task.FromResult(new List<AiModelInfo>())) { Height = 1250 }, "ai-agent-editor.png", 300);
        static void ScrollToEnd(Window w)
        {
            static IEnumerable<DependencyObject> All(DependencyObject root) { yield return root; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var d in All(VisualTreeHelper.GetChild(root, i))) yield return d; }
            foreach (var viewer in All(w).OfType<System.Windows.Controls.ScrollViewer>().Where(v => v.ScrollableHeight > 0)) viewer.ScrollToEnd();
        }
        async Task Capture(Window window, string name, int delay = 100, Action<Window>? before = null)
        {
            window.ShowActivated = false; window.ShowInTaskbar = false; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = -20000;
            try
            {
                window.Show(); await Task.Delay(delay); window.UpdateLayout();
                if (before != null) { before(window); window.UpdateLayout(); await Task.Delay(150); window.UpdateLayout(); }
                var visual = (FrameworkElement)window.Content;
                // The content's margin is part of what is on screen: include it, or content with a margin is cut at the right and bottom.
                var width = visual.ActualWidth + visual.Margin.Left + visual.Margin.Right; var height = visual.ActualHeight + visual.Margin.Top + visual.Margin.Bottom;
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
                // The window's own background sits behind its content: paint it first, as on screen.
                var backdrop = new DrawingVisual();
                using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
                bitmap.Render(backdrop);
                bitmap.Render(visual); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(Path.Combine(directory, name))) encoder.Save(output);
                if (_dpiReport != null) { CheckNames(window, name); await CheckDpi(window, name, directory); }
            }
            finally { window.Close(); }
        }
    }

    /// <summary>
    /// Fits the window into the logical work area of a 1080p screen at 100-200% scaling, exactly as WindowChrome does for a
    /// real screen, and fails when any visible text or control lies outside the window without a scroll viewer to reach it.
    /// Renders 150% and 200% at their real pixel density for the visual review.
    /// </summary>
    private static async Task CheckDpi(Window window, string name, string directory)
    {
        foreach (var scale in Scales)
        {
            var work = new Rect(0, 0, Math.Floor(1920 / scale), Math.Floor((1080 - 48) / scale));
            WindowChrome.Fit(window, work, move: false);
            window.UpdateLayout(); await Task.Delay(120); window.UpdateLayout();
            var root = (FrameworkElement)window.Content;
            var client = new Rect(0, 0, root.ActualWidth + root.Margin.Left + root.Margin.Right, root.ActualHeight + root.Margin.Top + root.Margin.Bottom);
            var clipped = new List<string>();
            var colorErrors = new List<string>();
            var comparisons = CheckButtonColors(root, colorErrors);
            ButtonReport.Add($"{name} @{scale:P0} {comparisons} comparisons, {colorErrors.Count} mismatches");
            if (root is not System.Windows.Controls.ScrollViewer) Walk(root, window, client, clipped);   // a scrolling root reaches everything
            var label = $"{Path.GetFileNameWithoutExtension(name)} @{scale:P0} ({client.Width:0}x{client.Height:0} of {work.Width:0}x{work.Height:0})";
            var tooBig = window.ActualWidth > work.Width + 1 || window.ActualHeight > work.Height + 1;
            _dpiReport!.Add(clipped.Count == 0 && !tooBig && colorErrors.Count == 0 ? "PASS · " + label
                : "FAIL · " + label + (tooBig ? $" · window {window.ActualWidth:0}x{window.ActualHeight:0} exceeds the work area" : "")
                + (clipped.Count > 0 ? " · unreachable: " + string.Join("; ", clipped.Take(6)) : "")
                + (colorErrors.Count > 0 ? " · " + string.Join("; ", colorErrors.Take(6)) : ""));
            if (scale is 1.5 or 2.0)
            {
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(client.Width * scale), (int)Math.Ceiling(client.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                var backdrop = new DrawingVisual();
                using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(window.Background, null, client);
                bitmap.Render(backdrop); bitmap.Render(root);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(directory, "dpi", $"{Path.GetFileNameWithoutExtension(name)}-{scale * 100:0}.png")); encoder.Save(output);
            }
        }
    }

    /// <summary>
    /// Every visible interactive control must have an accessible name (its text, AutomationProperties.Name or, for a field,
    /// a labelled-by/name): what UI Automation (Narrator, test tools) reads. Counts keyboard-focusable controls too.
    /// </summary>
    private static void CheckNames(Window window, string name)
    {
        var unnamed = new List<string>(); int controls = 0, focusable = 0;
        void Visit(DependencyObject node)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                if (VisualTreeHelper.GetChild(node, i) is not FrameworkElement e || !e.IsVisible) continue;
                if (e is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.ComboBox or System.Windows.Controls.TextBox or System.Windows.Controls.PasswordBox or System.Windows.Controls.Slider or System.Windows.Controls.ListBox or System.Windows.Controls.Expander)
                {
                    // Parts of another control's template (a combo's toggle, a scrollbar's buttons) are named by their owner.
                    if (e.TemplatedParent is System.Windows.Controls.Control) { Visit(e); continue; }
                    controls++; if (e.Focusable && ((UIElement)e).IsEnabled) focusable++;
                    var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(e);
                    var label = peer?.GetName();
                    if (string.IsNullOrWhiteSpace(label) && e is System.Windows.Controls.Primitives.ButtonBase { ToolTip: string tip } && tip.Length > 0) label = null; // a tooltip is not a name
                    if (string.IsNullOrWhiteSpace(label)) unnamed.Add($"{e.GetType().Name}{(e.ToolTip is string t ? " (tooltip: " + (t.Length > 40 ? t[..40] + "…" : t) + ")" : "")}");
                    if (e is System.Windows.Controls.ComboBox or System.Windows.Controls.ListBox or System.Windows.Controls.Expander) continue;
                }
                Visit(e);
            }
        }
        Visit(window);
        var label2 = Path.GetFileNameWithoutExtension(name);
        _a11yReport.Add(unnamed.Count == 0 ? $"PASS · {label2} · {controls} controls named · {focusable} keyboard-focusable"
            : $"FAIL · {label2} · {unnamed.Count} of {controls} unnamed: " + string.Join("; ", unnamed.GroupBy(u => u).Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key).Take(12)));
    }

    /// <summary>Visible text and controls outside the client area; anything inside a scroll viewer is reachable by scrolling.</summary>
    private static void Walk(DependencyObject node, Window window, Rect client, List<string> clipped)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (VisualTreeHelper.GetChild(node, i) is not FrameworkElement e || !e.IsVisible || e.Opacity == 0 || e.ActualWidth < 1 || e.ActualHeight < 1) continue;
            if (e is System.Windows.Controls.TextBlock or System.Windows.Controls.Control or System.Windows.Controls.Image)
            {
                var bounds = e.TransformToAncestor(window).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));
                if (bounds.Right > client.Right + 1 || bounds.Bottom > client.Bottom + 1 || bounds.Left < -1 || bounds.Top < -1)
                {
                    var text = e switch { System.Windows.Controls.TextBlock t => t.Text, System.Windows.Controls.ContentControl { Content: string c } => c, _ => System.Windows.Automation.AutomationProperties.GetName(e) };
                    clipped.Add($"{e.GetType().Name} '{(text?.Length > 30 ? text[..30] + "…" : text)}' at {bounds.Left:0},{bounds.Top:0} {bounds.Width:0}x{bounds.Height:0}");
                    continue;
                }
                if (e is System.Windows.Controls.ScrollViewer) continue;
            }
            Walk(e, window, client, clipped);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern int GetObject(IntPtr bitmap, int size, out BitmapHeader header);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    private struct IconInfo { public bool IsIcon; public int X, Y; public IntPtr Mask, Color; }
    private struct BitmapHeader { public int Type, Width, Height, WidthBytes; public ushort Planes, BitsPerPixel; public IntPtr Bits; }

    /// <summary>
    /// The icons a window hands Windows (big: taskbar and Alt+Tab; small: title bar) must be real sizes from the
    /// multi-size icon, never a small picture that Windows stretches. Fails when the big icon is under 32 px.
    /// </summary>
    private static async Task CheckTaskbarIcon(string directory)
    {
        var window = new Window { Width = 200, Height = 120, Content = new System.Windows.Controls.Grid(), ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            for (var i = 0; i < 100 && !window.IsLoaded; i++) await Task.Delay(20);   // the icon is applied when the window has loaded
            await Task.Delay(50);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            int Size(int which)
            {
                var icon = SendMessage(handle, 0x007F /* WM_GETICON */, (IntPtr)which, IntPtr.Zero);
                if (icon == IntPtr.Zero || !GetIconInfo(icon, out var info)) return 0;
                try { return GetObject(info.Color, System.Runtime.InteropServices.Marshal.SizeOf<BitmapHeader>(), out var header) != 0 ? header.Width : 0; }
                finally { DeleteObject(info.Color); DeleteObject(info.Mask); }
            }
            int big = Size(1), small = Size(0);
            await File.WriteAllTextAsync(Path.Combine(directory, "window-icon.txt"), $"loaded {window.IsLoaded}; big {big} px, small {small} px, system DPI {VisualTreeHelper.GetDpi(window).PixelsPerInchX}");
            if (big < 64) throw new InvalidOperationException($"The window's taskbar icon is only {big} px; a large taskbar would stretch it.");
        }
        finally { window.Close(); }
    }

    /// <summary>Three sample schedules for the scheduler screenshots; changes are kept in memory only.</summary>
    private sealed class PreviewSchedulerHost : ISchedulerHost
    {
        private readonly List<WorkflowSchedule> _schedules;
        private readonly List<ScheduleWorkflow> _workflows;
        public PreviewSchedulerHost()
        {
            ScheduleDayRule Random(DayOfWeek day, int min, int max, string start, string end) => new() { Day = day, Mode = "random", RunsMin = min, RunsMax = max, StartTime = start, EndTime = end };
            ScheduleDayRule Fixed(DayOfWeek day, params string[] times) => new() { Day = day, Mode = "fixed", FixedTimes = times.ToList() };
            WorkflowSchedule Make(string name, bool enabled, int? retries, params ScheduleDayRule[] rules)
            {
                var schedule = new WorkflowSchedule { WorkflowId = Guid.NewGuid().ToString("N"), WorkflowName = name, Enabled = enabled, Recurrence = "weekly", Weekdays = rules.Select(r => r.Day).ToList(), Days = rules.ToList(), ReserveMinutes = 15, Retries = retries };
                ScheduleStore.ApplyRule(schedule, rules[0], rules[0].RunsMin);
                return schedule;
            }
            var week = Enum.GetValues<DayOfWeek>();
            _schedules =
            [
                Make("Customer survey", true, null, week.Select(d => Random(d, 3, 5, "09:00", "17:00")).ToArray()),
                Make("Daily order check", true, 5, week.Where(d => d is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Select(d => Fixed(d, "10:30", "15:45")).ToArray()),
                Make("Newsletter sign-up", false, 0, Fixed(DayOfWeek.Saturday, "12:00"), Fixed(DayOfWeek.Sunday, "12:00")),
            ];
            _schedules[2].PauseReason = "Run failed; review the run log before enabling again.";
            var planner = new RandomDailyScheduler(random: new Random(4));
            foreach (var schedule in _schedules.Where(s => s.Enabled)) planner.EnsurePlan(schedule, DateTimeOffset.Now.Date.AddHours(8));
            _workflows = _schedules.Select(s => new ScheduleWorkflow(s.WorkflowId, s.WorkflowName)).ToList();
        }
        public IReadOnlyList<WorkflowSchedule> Schedules => _schedules;
        public IReadOnlyList<ScheduleWorkflow> Workflows() => _workflows;
        public string? CurrentWorkflowId => _workflows[0].Id;
        public void Refresh() { }
        public void Save(WorkflowSchedule schedule) { }
        public void Delete(WorkflowSchedule schedule) { }
        public Workflow? LoadWorkflow(string workflowId) => null;
        public void ImportWorkflow(Workflow workflow) { }
        public void Log(string message) { }
    }

    /// <summary>A host for previewing the step editor without a browser.</summary>
    private sealed class PreviewEditorHost : AutoWeaver.IStepEditorHost
    {
        public Task<string> RunScriptAsync(string script) => Task.FromResult("null");
        public string CurrentUrl => "https://shop.example/product";
        public Uri? Gateway => null;
        public IReadOnlyDictionary<string, string> SessionVariables => new Dictionary<string, string>();
    }
}

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Services;
using AutoWeaver.Services.LocalAi;

namespace AutoWeaver;

/// <summary>
/// Agents › Local AI: the built-in Local AI runtime and models. Opening this window loads nothing; downloads happen only
/// when the user presses Install (through the protected update connection), and a model is loaded only when an AI
/// request needs it. Capabilities are shown as AutoWeaver measured them on this PC: Verified, Unsupported or Untested.
/// </summary>
public sealed class LocalAiWindow : Window
{
    private readonly StackPanel _models = new();
    private readonly TextBlock _runtime = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBox _output = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 12 };
    private readonly List<Button> _actions = new();
    private readonly Button _cancel = new() { Content = "Cancel", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), ToolTip = "Stops the install, import or test in progress; a partial download or copy is removed" };
    private readonly DispatcherTimer _usage = new() { Interval = TimeSpan.FromSeconds(2) };
    private CancellationTokenSource? _busy;
    private readonly HardwareReport _hardware = LocalAiHardware.Detect();
    private readonly TextBlock _acceleration = new() { TextWrapping = TextWrapping.Wrap };
    private readonly RadioButton _useCpu = new() { Content = "Processor (always available)", GroupName = "acceleration", Margin = new Thickness(0, 4, 0, 0) };
    private readonly RadioButton _useGpu = new() { Content = "GPU when available (falls back to the processor by itself)", GroupName = "acceleration", Margin = new Thickness(0, 2, 0, 0) };

    public LocalAiWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Local AI"; Width = 860; Height = 820; MinWidth = 640; MinHeight = 560; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 12) };
        body.Children.Add(new TextBlock { Text = "Local AI", FontSize = 22, FontWeight = FontWeights.SemiBold });
        body.Children.Add(Muted("Run a small AI model on this computer, for AI Mode, AI Agent steps and (where it proves reliable) AI Recovery. No Python or separate install is needed. "
            + "Requests stay on this PC (127.0.0.1). Downloading the runtime or a model needs your click, and uses the same protected connection as engine updates. "
            + "A model is loaded only when a request needs it, and unloaded again after the warm time below."));

        body.Children.Add(Section("This computer"));
        var free = _hardware.AvailableMemory;
        var disk = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(AppPaths.DataRoot))!).AvailableFreeSpace;
        var tier = free > 3L * 1073741824 ? "Balanced" : "Small & lightweight";
        body.Children.Add(Muted($"{_hardware.Summary} · {disk / 1073741824.0:0} GB free disk. Suggested: {tier}. Screenshots need a vision model; page text works with any model. "
            + "Detected by reading Windows' own records: nothing is installed or changed."));

        body.Children.Add(Section("Acceleration"));
        body.Children.Add(_acceleration);
        _useCpu.Checked += (_, _) => SetAcceleration("cpu"); _useGpu.Checked += (_, _) => SetAcceleration("gpu");
        body.Children.Add(_useCpu); body.Children.Add(_useGpu);
        var gpuButtons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        gpuButtons.Children.Add(Action("Install GPU acceleration (Vulkan build)", async ct => Log(await LocalAiInstaller.InstallRuntimeAsync(Log, ct, gpu: true))));
        body.Children.Add(gpuButtons);
        body.Children.Add(Muted("Optional. Uses llama.cpp's Vulkan build with the graphics driver already on this PC (about 40–80 MB). No driver is installed or updated. "
            + "If the GPU cannot load a model, AutoWeaver uses the processor instead and says so."));

        body.Children.Add(Section("Runtime"));
        body.Children.Add(_runtime); body.Children.Add(_state);
        var runtimeButtons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        runtimeButtons.Children.Add(Action("Install or update runtime", async ct => Log(await LocalAiInstaller.InstallRuntimeAsync(Log, ct)), primary: true));
        // Off the window's thread (0.20.5): stopping can wait for a model that is loading.
        runtimeButtons.Children.Add(Action("Stop runtime", async ct => { Log("Stopping the runtime."); await LocalAiRuntime.Shared.StopAsync(); Log("Stopped. The model's memory is released."); }, blocking: false));
        runtimeButtons.Children.Add(Action("Verify installed files", async ct =>
        {
            var results = await LocalAiInstaller.VerifyAsync(Log, ct);
            if (results.Count == 0) { Log("Nothing is installed yet."); return; }
            foreach (var r in results) Log($"{(r.Ok ? "OK" : "PROBLEM")} · {r.Item}: {r.Detail}");
            Log(results.All(r => r.Ok) ? "Everything matches what was verified at install time." : "Remove and install again what has a problem.");
        }));
        body.Children.Add(runtimeButtons);

        body.Children.Add(Section("Models"));
        body.Children.Add(_models);
        // A model file of several GB is copied and hashed off the window's thread, with progress; Cancel removes the partial copy.
        var import = Action("Import a GGUF file", async ct =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "GGUF models (*.gguf)|*.gguf" };
            if (dialog.ShowDialog(this) != true) return;
            var m = await LocalAiInstaller.ImportModelAsync(dialog.FileName, "", Log, ct);
            Log($"Imported {m.Name} ({m.Bytes / 1048576} MB). Its capabilities are untested until you run the test.");
        });
        import.HorizontalAlignment = HorizontalAlignment.Left; import.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(import);

        body.Children.Add(Section("Memory"));
        var manifest = LocalAiStore.Load();
        var warm = new ComboBox { ItemsSource = new[] { 1, 2, 5, 10, 30, 60 }, SelectedItem = new[] { 1, 2, 5, 10, 30, 60 }.Contains(manifest.WarmMinutes) ? manifest.WarmMinutes : 5, Width = 90, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(warm, "Minutes a model stays loaded after its last request");
        warm.SelectionChanged += (_, _) => { var m = LocalAiStore.Load(); m.WarmMinutes = (int)warm.SelectedItem; LocalAiStore.Save(m); };
        var warmRow = new StackPanel { Orientation = Orientation.Horizontal };
        warmRow.Children.Add(new TextBlock { Text = "Keep a model loaded for", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        warmRow.Children.Add(warm);
        warmRow.Children.Add(new TextBlock { Text = "minutes after its last request, then release its memory.", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        body.Children.Add(warmRow);

        body.Children.Add(Section("Activity"));
        body.Children.Add(_output);
        _cancel.SetResourceReference(StyleProperty, "Secondary");
        _cancel.Click += (_, _) => { _busy?.Cancel(); _cancel.IsEnabled = false; };
        AutomationProperties.SetName(_cancel, "Cancel the running Local AI operation");
        body.Children.Add(_cancel);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        LocalAiRuntime.Shared.Changed += OnRuntimeChanged;
        _usage.Tick += (_, _) => ShowState();
        Closed += (_, _) => { LocalAiRuntime.Shared.Changed -= OnRuntimeChanged; _usage.Stop(); _busy?.Cancel(); };
        Refresh();
    }

    private void OnRuntimeChanged() => Dispatcher.BeginInvoke(ShowState);

    private static TextBlock Section(string text) => new() { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 20, 0, 6) };
    private static TextBlock Muted(string text) { var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) }; t.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return t; }

    private Button Action(string text, Func<CancellationToken, Task> run, bool primary = false, bool danger = false, bool blocking = true)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) };
        b.SetResourceReference(StyleProperty, primary ? "Primary" : danger ? "Danger" : "Secondary");
        b.Click += async (_, _) =>
        {
            if (blocking && _busy != null) return;
            using var cts = new CancellationTokenSource();
            if (blocking) { _busy = cts; SetBusy(true); }
            else b.IsEnabled = false;   // a second press while it runs does nothing
            try { await run(cts.Token); }
            catch (OperationCanceledException) { Log("Cancelled."); }
            catch (Exception ex) { Log("Failed: " + ex.Message); }
            finally { if (blocking) { _busy = null; SetBusy(false); } else b.IsEnabled = true; if (IsLoaded) Refresh(); }
        };
        if (blocking) _actions.Add(b);
        return b;
    }

    private void SetBusy(bool busy) { foreach (var a in _actions) a.IsEnabled = !busy; _cancel.IsEnabled = busy; }

    private string _lastProgress = "";
    private void Log(string line)
    {
        Dispatcher.Invoke(() =>
        {
            // Download and import progress replaces its own line instead of adding one per chunk.
            var progress = line.StartsWith("Downloading ", StringComparison.Ordinal) || line.StartsWith("Importing ", StringComparison.Ordinal);
            if (progress && _lastProgress.Length > 0 && _output.Text.EndsWith(_lastProgress, StringComparison.Ordinal))
                _output.Text = _output.Text[..^_lastProgress.Length] + line;
            else _output.Text += (_output.Text.Length > 0 ? Environment.NewLine : "") + line;
            _lastProgress = progress ? line : "";
            _output.ScrollToEnd();
        });
    }

    private void SetAcceleration(string value)
    {
        var manifest = LocalAiStore.Load();
        if (manifest.Acceleration == value) return;
        manifest.Acceleration = value; LocalAiStore.Save(manifest);
        if (LocalAiRuntime.Shared.ProcessId != null) _ = ReleaseLoadedAsync(value);
        Refresh();
    }

    /// <summary>Releases the loaded model off the window's thread after the acceleration changed.</summary>
    private async Task ReleaseLoadedAsync(string value)
    {
        try
        {
            await LocalAiRuntime.Shared.StopAsync();
            Log("The loaded model was released; the next request loads it " + (value == "gpu" ? "on the GPU when possible." : "on the processor."));
        }
        catch (Exception ex) { Log("Failed: " + ex.Message); }
        if (IsLoaded) Refresh();
    }

    private void Refresh()
    {
        var manifest = LocalAiStore.Load();
        var gpuInstalled = LocalAiStore.ServerExecutable(manifest, gpu: true) != null;
        _acceleration.Text = !gpuInstalled
            ? (_hardware.Gpus.Count == 0 ? "No dedicated GPU was found: models run on the processor." : $"GPU acceleration is not installed. {(_hardware.VulkanLoader ? "This PC's graphics driver supports Vulkan." : "Vulkan was not found in the graphics driver; the GPU build may not find a GPU.")}")
            : manifest.GpuDevices.Count == 0 ? $"GPU build {manifest.GpuRuntimeVersion} is installed but found no usable GPU: models run on the processor."
            : $"GPU build {manifest.GpuRuntimeVersion} installed · {string.Join("; ", manifest.GpuDevices)}" + (LocalAiRuntime.Shared.Acceleration.Length > 0 ? $" · current model runs on: {LocalAiRuntime.Shared.Acceleration}" : "");
        _useGpu.IsEnabled = gpuInstalled && manifest.GpuDevices.Count > 0;
        _useCpu.IsChecked = manifest.Acceleration != "gpu" || !_useGpu.IsEnabled; _useGpu.IsChecked = !(_useCpu.IsChecked == true);
        _runtime.Text = LocalAiStore.ServerExecutable(manifest) is { } exe
            ? $"llama.cpp {manifest.RuntimeVersion} (Windows, processor build) · installed {manifest.RuntimeInstalledAt:d} · SHA-256 verified · {(manifest.RuntimeProbe.Length > 0 ? "runs on this PC" : "not yet checked on this PC")} · {LocalAiStore.UsedBytes() / 1048576} MB used in total"
            : "Not installed. Install it to use local models (about 30–60 MB from the official llama.cpp releases).";
        ShowState();
        _models.Children.Clear();
        foreach (var spec in LocalAiCatalog.Models)
        {
            var installed = manifest.Models.FirstOrDefault(m => m.Id == spec.Id);
            _models.Children.Add(ModelCard(spec.Name, spec.Description, installed, spec));
        }
        foreach (var other in manifest.Models.Where(m => LocalAiCatalog.Models.All(s => s.Id != m.Id)))
            _models.Children.Add(ModelCard(other.Name, "Imported model file.", other, null));
    }

    private Border ModelCard(string name, string description, InstalledModel? installed, LocalModelSpec? spec)
    {
        var card = new Border { Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 8) };
        card.SetResourceReference(StyleProperty, "Card");
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold });
        var facts = installed != null
            ? $"Installed · {installed.Bytes / 1048576} MB · licence {installed.License} · " + string.Join(" · ", installed.Capabilities.Select(c => $"{Label(c.Key)}: {State(c.Value)}"))
            : $"About {spec!.ApproxBytes / 1048576} MB · licence {spec.License} · {(spec.ClaimsVision ? "can read images (untested here)" : "text only")}";
        stack.Children.Add(Muted(description));
        stack.Children.Add(Muted(facts));
        var bytes = installed?.Bytes ?? spec?.ApproxBytes ?? 0;
        var manifestNow = LocalAiStore.Load();
        RuntimeDevice? device = null;
        if (manifestNow.Acceleration == "gpu" && manifestNow.GpuDevices.FirstOrDefault() is { } first
            && System.Text.RegularExpressions.Regex.Match(first, @"^(?<id>\S+): (?<name>.+) \((?<t>\d+) MiB, (?<f>\d+) MiB free\)$") is { Success: true } d)
            device = new RuntimeDevice(d.Groups["id"].Value, d.Groups["name"].Value, long.Parse(d.Groups["t"].Value) * 1048576, long.Parse(d.Groups["f"].Value) * 1048576);
        var fit = LocalAiHardware.Fit(bytes, _hardware, device);
        var fitText = Muted($"On this PC: {fit.Verdict} — {fit.Detail}.");
        if (fit.Verdict == "too large") fitText.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        else if (fit.Verdict == "tight") fitText.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        stack.Children.Add(fitText);
        if (installed?.Measurements is { Count: > 0 } measured)
            stack.Children.Add(Muted("Measured here: " + string.Join(" · ", measured.Select(m => $"{m.Key switch { "tokensPerSecond" => "speed", "loadSeconds" => "load time", "acceleration" => "ran on", "suitability" => "speed verdict", "elementChoiceReliability" => "reliability (AI Recovery needs 19/20)", "jsonValidity" => "valid JSON", _ => m.Key }} {m.Value}"))));
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (installed == null && spec != null)
            buttons.Children.Add(Action("Install", async ct => Log(await LocalAiInstaller.InstallModelAsync(spec, Log, ct)), primary: true));
        if (installed != null)
        {
            buttons.Children.Add(Action("Run Local AI Test", ct => TestAsync(installed, ct)));
            buttons.Children.Add(Action("Use in a new agent", ct =>
            {
                var store = new AiAgentStore(); var settings = store.Load();
                var agent = new AiAgent { Name = "Local · " + installed.Name, Provider = "local-ai", Model = installed.Id, ModelChoice = "specific", Description = "Runs on this computer (Built-in Local AI)." };
                AiAgentStore.Validate(agent); settings.Agents.Add(agent); store.Save(settings);
                Log($"Added the agent '{agent.Name}'. Choose it in AI Mode, an AI Agent step or AI Recovery (Recovery requires at least {LocalAiReliability.Required}/{LocalAiReliability.Trials} in the reliability trial of Run Local AI Test).");
                return Task.CompletedTask;
            }));
            buttons.Children.Add(Action("Remove", async ct =>
            {
                if (UiDialog.Show(this, $"Remove {installed.Name}? This frees {installed.Bytes / 1048576} MB. It can be downloaded again.", "Remove model", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                if (LocalAiRuntime.Shared.LoadedModel == installed.Id) await LocalAiRuntime.Shared.StopAsync();
                await Task.Run(() => LocalAiInstaller.RemoveModel(installed.Id));
                Log($"Removed {installed.Name}.");
            }, danger: true));
        }
        stack.Children.Add(buttons);
        card.Child = stack;
        return card;
    }

    private static string Label(string capability) => capability switch { "text" => "answers", "json" => "structured JSON", "elementChoice" => "choosing page elements", "vision" => "screenshots", _ => capability };
    private static string State(string value) => value switch { "verified" => "Verified", "unsupported" => "Unsupported", "untested" => "Untested", "unreliable" => "Unreliable", "failed" => "Failed", _ => value };

    /// <summary>Runs the model for real: a plain answer, JSON matching a schema, an element choice, and a screenshot when it has vision.</summary>
    private async Task TestAsync(InstalledModel model, CancellationToken ct)
    {
        using var provider = AiProviders.Create(new AiAgent { Name = "Local AI test", Provider = "local-ai", Model = model.Id, MaxOutputTokens = 200 }, new Uri("http://127.0.0.1:9"));
        void Mark(string key, string value) { var m = LocalAiStore.Load(); if (m.Models.FirstOrDefault(x => x.Id == model.Id) is { } x) { x.Capabilities[key] = value; LocalAiStore.Save(m); } }
        Log($"Testing {model.Name} on this computer (the first request loads it)…");
        var watch = Stopwatch.StartNew();
        var answer = await provider.CompleteAsync(model.Id, new AiRequest("Answer with one word.", "What is the capital of France?", MaxOutputTokens: 16), ct);
        var text = answer.Text.Contains("Paris", StringComparison.OrdinalIgnoreCase); Mark("text", text ? "verified" : "failed");
        Log($"Answer: '{answer.Text.Trim()}' · {(text ? "correct" : "wrong")} · {watch.Elapsed.TotalSeconds:0.0} s (load {LocalAiRuntime.Shared.LastLoadTime?.TotalSeconds:0.0} s)");
        var schema = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""")!.AsObject();
        var choice = await provider.CompleteAsync(model.Id, new AiRequest("You choose one element by id from the list. Never invent ids.",
            "e1: button 'Search'\ne2: link 'Sign in'\ne3: button 'Export report'\nTask: export the report. Which id?", SchemaName: "choice", Schema: schema, MaxOutputTokens: 30), ct);
        string chosen = "";
        try { chosen = System.Text.Json.JsonDocument.Parse(choice.Text).RootElement.GetProperty("id").GetString() ?? ""; Mark("json", "verified"); }
        catch (Exception) { Mark("json", "failed"); }
        Mark("elementChoice", chosen == "e3" ? "verified" : chosen is "e1" or "e2" ? "unreliable" : "failed");
        Log($"Element choice: '{chosen}' ({(chosen == "e3" ? "correct" : "not correct")})");
        // Speed: a longer answer, timed (the model is already loaded), so the figure reflects generation, not loading.
        var speedWatch = Stopwatch.StartNew();
        var essay = await provider.CompleteAsync(model.Id, new AiRequest("Write plainly.", "Describe a library in about eighty words.", MaxOutputTokens: 120), ct);
        var seconds = Math.Max(0.001, speedWatch.Elapsed.TotalSeconds);
        var rate = essay.OutputTokens > 0 ? essay.OutputTokens / seconds : 0;
        var measured = LocalAiStore.Load();
        if (measured.Models.FirstOrDefault(x => x.Id == model.Id) is { } entry)
        {
            entry.Measurements["tokensPerSecond"] = $"{rate:0.0} tokens/s";
            entry.Measurements["loadSeconds"] = $"{LocalAiRuntime.Shared.LastLoadTime?.TotalSeconds:0.0} s";
            entry.Measurements["acceleration"] = LocalAiRuntime.Shared.Acceleration;
            var suitable = rate >= 5 && entry.Capabilities.GetValueOrDefault("json") == "verified";
            // Speed only says whether it is usable interactively; reliability (the trial below) decides AI Recovery.
            entry.Measurements["suitability"] = suitable ? "fast enough for AI Mode and AI Agent steps" : rate < 5 ? "too slow here for interactive use" : "not suitable (structured answers failed)";
            LocalAiStore.Save(measured);
            Log($"Speed: {rate:0.0} tokens per second on the {LocalAiRuntime.Shared.Acceleration} · {entry.Measurements["suitability"]}.");
        }
        // Reliability, separately from speed: 20 varied element choices (AI Recovery needs at least 19).
        Log($"Reliability trial: {LocalAiReliability.Trials} element choices…");
        var (correct, validJson, total) = await LocalAiReliability.RunTrialAsync(provider, model.Id, ct);
        LocalAiReliability.Record(model.Id, correct, validJson, total);
        Log($"Reliability: {correct}/{total} correct choices, {validJson}/{total} valid structured answers. " + (correct >= LocalAiReliability.Required
            ? "Reliable enough for AI Recovery." : $"Not reliable enough for AI Recovery (needs {LocalAiReliability.Required}/{LocalAiReliability.Trials}); speed alone does not qualify a model."));
        if (model.Projector == null) { Mark("vision", "unsupported"); Log("Screenshots: unsupported (text-only model)."); }
        else Log("Screenshots: run the full check (--local-ai-check) to verify image understanding.");
        Log($"Done in {watch.Elapsed.TotalSeconds:0.0} s. The model stays loaded for the warm time, then its memory is released.");
    }

    private void ShowState()
    {
        var runtime = LocalAiRuntime.Shared;
        var usage = "";
        if (runtime.ProcessId is { } pid)
        {
            try { using var p = Process.GetProcessById(pid); usage = $" · memory {p.WorkingSet64 / 1048576} MB"; } catch (ArgumentException) { }
            if (!_usage.IsEnabled) _usage.Start();
        }
        else _usage.Stop();
        _state.Text = $"State: {runtime.Current switch { LocalAiRuntime.State.Stopped => "Idle (nothing loaded)", LocalAiRuntime.State.Ready => "Ready", LocalAiRuntime.State.Busy => "Busy", LocalAiRuntime.State.Starting => "Loading a model", LocalAiRuntime.State.Stopping => "Unloading", _ => "Error" }}"
            + (runtime.LoadedModel is { } m ? $" · model {m}" : "") + usage + (runtime.LastError.Length > 0 && runtime.Current == LocalAiRuntime.State.Faulted ? " · " + runtime.LastError : "");
    }
}

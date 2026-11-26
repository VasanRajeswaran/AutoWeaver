using System.Text.RegularExpressions;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>Website Monitoring &amp; Automation in the Studio: the guided step editor, Version History and the overview.</summary>
public partial class MainWindow : IStepEditorHost
{
    private WorkflowStep? _reopenEditorFor;

    Task<string> IStepEditorHost.RunScriptAsync(string script) => _engine.ExecuteScriptAsync(script);
    string IStepEditorHost.CurrentUrl => _engine.CurrentUrl;
    Services.Observation.ObservationHub? IStepEditorHost.Observations => _engine.Observations;
    Uri? IStepEditorHost.Gateway => Uri.TryCreate(_engine.Proxy.ProxyUri, UriKind.Absolute, out var uri) && uri.IsLoopback ? uri : null;
    IReadOnlyDictionary<string, string> IStepEditorHost.SessionVariables
    {
        get
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in VariablesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = line.Trim().Split('=', 2);
                if (pair.Length == 2 && Regex.IsMatch(pair[0].Trim(), "^[A-Za-z_][A-Za-z0-9_]*$")) values[pair[0].Trim()] = pair[1];
            }
            return values;
        }
    }

    private void NetworkConnections_Click(object sender, RoutedEventArgs e)
    {
        var proxy = _engine.Proxy;
        var route = proxy.Mode switch
        {
            BrowserProxyMode.Upstream => proxy.Upstream?.ToString() ?? "a proxy", BrowserProxyMode.Socks5 => "WireGuard VPN tunnel (" + (_engine.Vpn.ProfileName ?? "") + ")",
            BrowserProxyMode.Direct => "Direct Internet (no protection)", _ => "blocked (no connection until a VPN or connection is chosen)",
        };
        var window = new NetworkConnectionsWindow(_workflow, route) { Owner = this };
        window.ShowDialog();
        if (window.WorkflowChanged) _dirty = true;
    }

    /// <summary>Tools › Information Mapping: map the open page, then add a configured Data Fetch step.</summary>
    private void InformationMapping_Click(object sender, RoutedEventArgs e)
    {
        if (!StepsEditable) { Log("Stop the run or recording first."); return; }
        new MappingWindow(this, null, null, (options, selector) =>
        {
            var step = new WorkflowStep { Kind = "dataFetch", Label = options.MappingName is { Length: > 0 } name ? "Capture · " + name : "Capture information", Selector = selector, Fetch = options, Url = _engine.CurrentUrl, TimeoutMs = 15000 };
            AddStep(step);
            _dirty = true;
            Log($"Added a Data Fetch step with {options.Fields.Count} field(s). Run it to capture the records (Tools › Records to see them).");
        }, "Add a Data Fetch step") { Owner = this }.ShowDialog();
    }

    private void ConfigureStep_Click(object sender, RoutedEventArgs e) { if (CurrentEditStep is { } step && WorkflowLogic.IsNewKind(step.Kind)) OpenStepEditor(step); }   // a draft while it executes (0.20.6)
    private void StepHistory_Click(object sender, RoutedEventArgs e) { if (Selected is { Kind: "changeDetect" } step) new VersionHistoryWindow(_workflow, step) { Owner = this }.ShowDialog(); }
    private void Records_Click(object sender, RoutedEventArgs e)
    {
        var workflows = _store.LoadAll().Where(w => w.Id != _workflow.Id).Append(_workflow)
            .Select(w => new RecordsDatabase.Workflow(w.Id, w.Name, w.Steps.Where(s => s.Kind == "dataFetch" && !string.IsNullOrWhiteSpace(s.Fetch?.Folder)).Select(s => s.Fetch!.Folder).Distinct().ToList())).ToList();
        new RecordsWindow(workflows) { Owner = this }.ShowDialog();
    }

    private void WebsiteMonitoring_Click(object sender, RoutedEventArgs e)
    {
        var workflows = _store.LoadAll().Where(w => w.Id != _workflow.Id).Append(_workflow).ToList();
        new WebsiteMonitoringWindow(workflows) { Owner = this }.ShowDialog();
    }

    private void OpenStepEditor(WorkflowStep step, bool captureBaseline = false)
    {
        if (!StepsEditable) { Log("Stop the run or recording before editing steps."); return; }
        if (!WorkflowLogic.IsNewKind(step.Kind)) return;
        var editor = new MonitoringStepWindow(_workflow, step, this) { Owner = this, CaptureBaselineOnOpen = captureBaseline };
        if (editor.ShowDialog() != true) return;
        _dirty = true;
        RefreshLogicSummaries();
        if (editor.PickRequested)
        {
            // Select from page: the existing retarget mode picks the element, then the editor reopens.
            StepsList.SelectedItem = step;
            _reopenEditorFor = step;
            Retarget_Click(this, new RoutedEventArgs());
        }
    }

    /// <summary>The one-line description shown in the step list for logic and monitoring steps (IF … → … · ELSE …).</summary>
    private void RefreshLogicSummaries()
    {
        foreach (var step in _workflow.Steps.Where(s => WorkflowLogic.IsNewKind(s.Kind)))
            step.LogicSummary = WorkflowLogic.Describe(step, _workflow);
    }
}

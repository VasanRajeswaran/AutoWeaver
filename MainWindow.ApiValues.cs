using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AutoWeaver.Models;

namespace AutoWeaver;

public partial class MainWindow
{
    private void UpdateApiValueEditor()
    {
        if (ApiValueButton == null) return;
        var step = CurrentEditStep;   // the running step's draft while it executes (0.20.6)
        ApiValueButton.IsEnabled = step?.SupportsApiValue == true || step?.IsApiValue == true;
        ApiValueButton.Content = step?.IsApiValue == true ? "Edit API" : "API Value";
        StepValueBox.IsEnabled = step?.IsApiValue != true;
        ApiValueHint.Text = step?.IsApiValue == true ? "This step fetches its value from the API each time it runs."
            : step?.SupportsApiValue == true ? "Enter a value, use {{variable}}, or connect an API." : "";
        ApiValueHint.Visibility = ApiValueHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Steps_RightClick(object sender, MouseButtonEventArgs e)
    {
        PrepareVariableNestingMenu(e.OriginalSource);
        if (!StepsEditable && !_running) return;   // during a run the menu's Delete acts on the step right-clicked
        if (!string.IsNullOrEmpty(_contextGroupId))
        {
            StepsList.SelectedItems.Clear();
            foreach (var member in _workflow.Steps.Where(s => s.GroupId == _contextGroupId)) StepsList.SelectedItems.Add(member);
            return;
        }
        // Right-clicking inside a multi-selection keeps it (for Nest); elsewhere it selects just that step.
        if (ItemAt(StepsList, e.OriginalSource) is { IsSelected: false } item)
            StepsList.SelectedItem = item.DataContext;
    }

    private void ApiValue_Click(object sender, RoutedEventArgs e)
    {
        // Every execution state (0.20.6). The step that is executing is changed through its draft: the new value source
        // counts from its next run, never in the middle of the running action.
        if (!StepsEditable || CurrentEditStep is not { } step) return;
        if (!step.SupportsApiValue && !step.IsApiValue) { Log("API values can supply Fill, Type, Press key, Select option, Wait text and Assert text steps."); return; }
        EditApiValue(step);
    }

    private bool EditApiValue(WorkflowStep step)
    {
        Keyboard.ClearFocus();
        var dialog = new ApiEndpointDialog(step, new Uri(_engine.Proxy.ProxyUri)) { Owner = this };
        if (dialog.ShowDialog() != true) return false;
        if (!step.SupportsApiValue && dialog.Endpoint.Length != 0) { Log("Choose a text action before attaching an API endpoint."); return false; }
        step.ApiEndpoint = dialog.Endpoint;
        step.TrackApiValueOnJobs = dialog.TrackOnJobs;
        step.Value = "";
        step.Refresh(); _dirty = true; UpdateApiValueEditor();
        Log(step.IsApiValue ? "API endpoint connected. Each execution fetches a fresh value." : "API endpoint removed. Enter a fixed value or runtime variable.");
        return true;
    }

    private void OnApiElementRequested(string json)
    {
        if (RunSelfTestOnLoad || !Editable || _inspecting) return;
        try
        {
            using var data = JsonDocument.Parse(json);
            var root = data.RootElement;
            string Read(string name) => root.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
            var selector = Read("selector");
            if (selector.Length == 0) return;
            if (Selected is { SupportsApiValue: true } existing && existing.Selector == selector && existing.Url == Read("url"))
            { EditApiValue(existing); return; }
            var step = new WorkflowStep
            {
                Kind = Read("tag").Equals("select", StringComparison.OrdinalIgnoreCase) ? "select" : "fill",
                Label = "API input · " + Read("label"), Selector = selector, Url = Read("url"),
                Sensitive = Read("inputType") == "password" || root.TryGetProperty("sensitive", out var sensitive) && sensitive.ValueKind == JsonValueKind.True
            };
            if (!EditApiValue(step)) return;
            AddStep(step); UpdateControls();
        }
        catch (Exception) { Log("The input is no longer available. Right-click the field again to attach an endpoint."); }
    }
}


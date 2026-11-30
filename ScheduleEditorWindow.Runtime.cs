using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Models;

namespace AutoWeaver;

public sealed partial class ScheduleEditorWindow
{
    private readonly TextBox _runtimeGap = new() { Width = 65 };
    private readonly CheckBox _variableDelay = new() { Content = "Add variable delay" };
    private readonly TextBox _runtimeMin = new() { Width = 65 }, _runtimeMax = new() { Width = 65 }, _errorTimeout = new() { Width = 65 };

    private UIElement RuntimePanel()
    {
        var panel = new StackPanel();
        panel.Children.Add(UiTheme.SectionTitle("Runtime and error handling"));
        panel.Children.Add(_variableDelay);
        var range = new WrapPanel();
        range.Children.Add(UiTheme.Help("Delayed by how long? "));
        range.Children.Add(_runtimeMin); range.Children.Add(UiTheme.Help(" to "));
        range.Children.Add(_runtimeMax); range.Children.Add(UiTheme.Help(" minutes total runtime"));
        panel.Children.Add(range);
        var gap = new WrapPanel();
        gap.Children.Add(UiTheme.Help("Minimum difference between run durations ")); gap.Children.Add(_runtimeGap); gap.Children.Add(UiTheme.Help(" minutes (0 = spread randomly)"));
        panel.Children.Add(gap);
        panel.Children.Add(UiTheme.Help("With a difference set, durations increase through each day's runs, with randomized seconds where space allows. This does not change the gap between scheduled start times."));
        panel.Children.Add(UiTheme.Help("Each run gets a different target. Extra waits are spread before actions and adjusted as pages load. Slow pages can finish later; recorded waits and required checks are preserved."));
        var timeout = new WrapPanel();
        timeout.Children.Add(UiTheme.Help("End error recovery after ")); timeout.Children.Add(_errorTimeout);
        timeout.Children.Add(UiTheme.Help(" minutes")); panel.Children.Add(timeout);
        panel.Children.Add(UiTheme.Help("Starts only after an error, across retries and repair waits. Failed runs release the queue so later runs can continue. Healthy runs are not timed out."));
        void Refresh() { range.IsEnabled = gap.IsEnabled = _variableDelay.IsChecked == true; QueueRefresh(); }
        _variableDelay.Checked += (_, _) => Refresh(); _variableDelay.Unchecked += (_, _) => Refresh();
        foreach (var box in new[] { _runtimeMin, _runtimeMax, _runtimeGap, _errorTimeout }) box.TextChanged += (_, _) => QueueRefresh();
        System.Windows.Automation.AutomationProperties.SetName(_runtimeMin, "Minimum total runtime in minutes");
        System.Windows.Automation.AutomationProperties.SetName(_runtimeMax, "Maximum target runtime in minutes");
        System.Windows.Automation.AutomationProperties.SetName(_errorTimeout, "Error recovery timeout in minutes");
        System.Windows.Automation.AutomationProperties.SetName(_runtimeGap, "Minimum difference between run durations in minutes");
        _runtimeGap.Text = (_existing?.RuntimeGapMinutes ?? 0).ToString(CultureInfo.CurrentCulture);
        _runtimeMin.Text = (_existing?.MinimumRuntimeMinutes ?? 3).ToString(CultureInfo.InvariantCulture);
        _runtimeMax.Text = (_existing?.MaximumRuntimeMinutes ?? 10).ToString(CultureInfo.InvariantCulture);
        _errorTimeout.Text = (_existing?.ErrorTimeoutMinutes ?? 15).ToString(CultureInfo.InvariantCulture);
        _variableDelay.IsChecked = _existing?.AddVariableDelay == true;
        range.IsEnabled = gap.IsEnabled = _variableDelay.IsChecked == true;
        return UiTheme.Card(panel);
    }

    private void ReadRuntime(WorkflowSchedule draft)
    {
        draft.AddVariableDelay = _variableDelay.IsChecked == true;
        if (draft.AddVariableDelay)
        {
            if (!int.TryParse(_runtimeMin.Text, out var min) || !int.TryParse(_runtimeMax.Text, out var max) || min < 1 || max < min || max > 720)
                throw new InvalidDataException("Enter a total runtime from 1 to 720 minutes; maximum must be at least minimum.");
            draft.MinimumRuntimeMinutes = min; draft.MaximumRuntimeMinutes = max;
            if (!double.TryParse(_runtimeGap.Text, out var gap) || !double.IsFinite(gap) || gap < 0 || gap > 720) throw new InvalidDataException("Enter a duration difference from 0 to 720 minutes.");
            draft.RuntimeGapMinutes = gap;
        }
        if (!int.TryParse(_errorTimeout.Text, out var limit) || limit < 1 || limit > 120)
            throw new InvalidDataException("Error recovery timeout must be between 1 and 120 minutes.");
        draft.ErrorTimeoutMinutes = limit;
    }
}

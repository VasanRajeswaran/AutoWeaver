using System.ComponentModel;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>Randomized nests: several alternative steps, of which one runs per session.</summary>
public partial class MainWindow
{
    private List<WorkflowStep> SelectedSteps() =>
        StepsList.SelectedItems.Cast<WorkflowStep>().OrderBy(step => _workflow.Steps.IndexOf(step)).ToList();

    private void Nest_Click(object sender, RoutedEventArgs e)
    {
        if (!StepsEditable) return;   // also during a run (0.20.6): the run picks the nest up at its next step boundary
        var chosen = SelectedSteps();
        if (chosen.Count < 2)
        {
            Log("Ctrl+click (or Shift+click) two or more steps, then choose Nest. Each run will perform only one of them.");
            return;
        }
        // Keep the nest together at the position of its first selected step.
        var position = _workflow.Steps.IndexOf(chosen[0]);
        foreach (var step in chosen.Skip(1)) _workflow.Steps.Remove(step);
        for (var offset = 1; offset < chosen.Count; offset++) _workflow.Steps.Insert(position + offset, chosen[offset]);

        var used = new HashSet<string>(_workflow.Nests.Select(n => n.Name), StringComparer.OrdinalIgnoreCase);
        var number = 1;
        while (used.Contains($"Nest {number}")) number++;
        var nest = new StepNest { Name = $"Nest {number}", Mode = StepNests.RandomMode };
        _workflow.Nests.Add(nest);
        ObserveNest(nest);
        foreach (var step in chosen) step.NestId = nest.Id;
        PruneNests();
        _dirty = true;
        StepsList.SelectedItems.Clear();
        foreach (var step in chosen) StepsList.SelectedItems.Add(step);
        RefreshNests();
        Log($"{nest.Name}: {chosen.Count} steps nested. Each run performs one of them, picked at random. Change the mode in the step editor.");
    }

    private void NestHeader_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is WorkflowStep step && _workflow.Nests.FirstOrDefault(n => n.Id == step.NestId) is { } nest) nest.Collapsed = !nest.Collapsed;
        e.Handled = true;
    }

    private void Unnest_Click(object sender, RoutedEventArgs e)
    {
        if (!StepsEditable) return;
        var chosen = SelectedSteps().Where(step => step.IsNested).ToList();
        if (chosen.Count == 0) { Log("Select nested steps to remove them from their nest."); return; }
        foreach (var step in chosen) step.NestId = "";
        PruneNests();
        _dirty = true;
        RefreshNests();
        Log($"{chosen.Count} step(s) removed from their nest; they run on every session again.");
    }

    /// <summary>Removes nests without members and memberships of nests that no longer exist.</summary>
    private void PruneNests()
    {
        var ids = _workflow.Nests.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var step in _workflow.Steps.Where(s => s.IsNested && !ids.Contains(s.NestId))) step.NestId = "";
        var members = _workflow.Steps.Select(s => s.NestId).Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _workflow.Nests.RemoveAll(nest => !members.Contains(nest.Id));
    }

    private void ObserveNest(StepNest nest) => nest.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StepNest.Collapsed)) QueueViewStateSave(); else _dirty = true; RefreshNests(); };

    private void ObserveNests(Workflow workflow) { foreach (var nest in workflow.Nests) ObserveNest(nest); }

    /// <summary>Updates the nest captions on every step and the nest section of the editor.</summary>
    private void RefreshNests()
    {
        NestPresentation.Layout(_workflow);
        if (NestPanel == null) return;
        var byId = _workflow.Nests.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var groups = _workflow.Steps.Where(s => s.IsNested).GroupBy(s => s.NestId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var step in _workflow.Steps)
        {
            if (!step.IsNested || !byId.TryGetValue(step.NestId, out var nest)) { step.NestCaption = ""; continue; }
            var members = groups[step.NestId];
            var enabled = members.Count(m => m.Enabled);
            step.NestCaption = $"{nest.Name} · {StepNests.ModeName(nest.Mode)} · option {members.IndexOf(step) + 1} of {members.Count}" +
                (enabled < members.Count ? $" ({enabled} enabled)" : "");
        }
        var selectedNest = Selected is { IsNested: true } current && byId.TryGetValue(current.NestId, out var found) ? found : null;
        NestPanel.DataContext = selectedNest;
        NestPanel.Visibility = selectedNest == null ? Visibility.Collapsed : Visibility.Visible;
        if (selectedNest != null)
        {
            var count = groups[selectedNest.Id].Count(m => m.Enabled);
            NestHelp.Text = selectedNest.Mode == StepNests.RotateMode
                ? $"Each run performs the next of its {count} enabled steps, one after another, then starts over. The position is remembered between runs."
                : $"Each run performs one of its {count} enabled steps, chosen at random. Repeats choose again.";
            if (selectedNest.ChooseAvailable) NestHelp.Text += " Selection waits for this question and uses only strictly matched available answers. Retries keep the same answer.";
        }
        UpdateCounts();
    }
}

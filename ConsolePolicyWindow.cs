using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using AutoWeaver.Services.Observation;

namespace AutoWeaver;

/// <summary>
/// Run › Page errors during runs: what a workflow does when the page reports an error during a step (an uncaught script
/// error, an unhandled rejection, an error message). Ignore (as before), warn in the run log, or fail the step, with
/// optional rules for particular messages. Both engines apply it. No code or patterns are needed: plain text to look for.
/// </summary>
public sealed class ConsolePolicyWindow : Window
{
    public sealed class RuleRow { public string Contains { get; set; } = ""; public string Action { get; set; } = "ignore"; }
    private static readonly (string Value, string Label)[] Choices = [("ignore", "Ignore"), ("warn", "Warn in the run log"), ("fail", "Fail the step")];

    private readonly ObservableCollection<RuleRow> _rules = new();
    private readonly RadioButton[] _defaults;
    public ConsolePolicy? Result { get; private set; }

    public ConsolePolicyWindow(ConsolePolicy? current)
    {
        Title = "Page errors during runs";
        Width = 620; Height = 520; MinWidth = 480; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(StyleProperty, typeof(Window));
        var root = new DockPanel { Margin = new Thickness(20) };

        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
            Text = "When the page reports an error during a step (a script error, an unhandled rejection or an error message), this workflow:"
        };
        DockPanel.SetDock(intro, Dock.Top); root.Children.Add(intro);

        var defaults = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        _defaults = Choices.Select(c => new RadioButton { Content = c.Label, Tag = c.Value, GroupName = "default", Margin = new Thickness(0, 2, 0, 2), IsChecked = (current?.Default ?? "ignore") == c.Value }).ToArray();
        foreach (var r in _defaults) defaults.Children.Add(r);
        defaults.Children.Add(new TextBlock { Text = "A failed step has already done its action; it is never repeated. Page errors are always listed in the Network panel and the run's timeline.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        ((TextBlock)defaults.Children[^1]).SetResourceReference(StyleProperty, "CaptionText");
        DockPanel.SetDock(defaults, Dock.Top); root.Children.Add(defaults);

        var rulesTitle = new TextBlock { Text = "Exceptions for particular messages (the first matching rule decides):", Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(rulesTitle, Dock.Top); root.Children.Add(rulesTitle);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var save = new Button { Content = "Save", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) }; save.SetResourceReference(StyleProperty, "Primary");
        var cancel = new Button { Content = "Cancel", IsCancel = true }; cancel.SetResourceReference(StyleProperty, "Secondary");
        buttons.Children.Add(save); buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);

        var ruleTools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var add = new Button { Content = "Add rule", Margin = new Thickness(0, 0, 8, 0) }; add.SetResourceReference(StyleProperty, "Secondary");
        var remove = new Button { Content = "Remove selected" }; remove.SetResourceReference(StyleProperty, "Secondary");
        ruleTools.Children.Add(add); ruleTools.Children.Add(remove);
        DockPanel.SetDock(ruleTools, Dock.Bottom); root.Children.Add(ruleTools);

        foreach (var rule in current?.Rules ?? []) _rules.Add(new RuleRow { Contains = rule.Contains, Action = rule.Action });
        var grid = new DataGrid { ItemsSource = _rules, AutoGenerateColumns = false, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column, MinHeight = 120 };
        AutomationProperties.SetName(grid, "Rules for particular page errors");
        grid.Columns.Add(new DataGridTextColumn { Header = "When the message contains", Binding = new Binding(nameof(RuleRow.Contains)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = "Then", Width = new DataGridLength(170), ItemsSource = Choices.Select(c => new KeyValuePair<string, string>(c.Value, c.Label)).ToList(),
            SelectedValuePath = "Key", DisplayMemberPath = "Value", SelectedValueBinding = new Binding(nameof(RuleRow.Action))
        });
        MappingWindow.NameCells(grid.Columns[^1], "Then, for messages containing", nameof(RuleRow.Contains));
        root.Children.Add(grid);

        add.Click += (_, _) => { var row = new RuleRow { Contains = "", Action = "ignore" }; _rules.Add(row); grid.SelectedItem = row; grid.ScrollIntoView(row); grid.CurrentCell = new DataGridCellInfo(row, grid.Columns[0]); grid.BeginEdit(); };
        remove.Click += (_, _) => { foreach (var row in grid.SelectedItems.Cast<RuleRow>().ToList()) _rules.Remove(row); };
        save.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            var policy = new ConsolePolicy
            {
                Default = _defaults.First(r => r.IsChecked == true).Tag as string ?? "ignore",
                Rules = _rules.Where(r => r.Contains.Trim().Length > 0).Select(r => new ConsoleRule { Contains = r.Contains.Trim(), Action = r.Action }).ToList()
            };
            try { ConsolePolicy.Validate(policy, ""); }
            catch (System.IO.InvalidDataException ex) { MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            // The default with no rules is the same as having no policy (files stay as they were).
            Result = policy is { Default: "ignore", Rules.Count: 0 } ? null : policy;
            DialogResult = true;
        };
        Content = root;
    }
}

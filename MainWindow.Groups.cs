using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>True when the bound value is not null (or an empty string).</summary>
public sealed class IsSetConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string text ? text.Length > 0 : value != null;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Step groups in the step list: create and edit them, move steps in and out from the right-click menu,
/// fold them away, and reorder steps by dragging. Groups only organise the list; replay ignores them.
/// </summary>
public partial class MainWindow
{
    private void ObserveGroup(StepGroup group)
    {
        if (_observedGroups.Add(group)) group.PropertyChanged += ObservedGroupChanged;
    }
    private void ObservedGroupChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_closing || sender is not StepGroup group || !_workflow.Groups.Contains(group)) return;
        // Folding is a view preference, not a change to the workflow: kept in the file without making it unsaved (format 4).
        if (args.PropertyName != nameof(StepGroup.Collapsed)) _dirty = true;
        else QueueViewStateSave();
        RefreshGroups();
    }
    private void ObserveGroups(Workflow workflow) { foreach (var group in workflow.Groups) ObserveGroup(group); }

    private bool _groupsRefreshQueued;
    /// <summary>Updates headers, colours and folding. Coalesced, so a bulk change lays out once.</summary>
    private void RefreshGroups()
    {
        if (_groupsRefreshQueued) return;
        _groupsRefreshQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(() =>
        {
            _groupsRefreshQueued = false;
            if (_closing) return;
            VerifyGrouping();
            StepGrouping.Layout(_workflow); NestPresentation.Layout(_workflow);
        }));
    }

    // ---- Group integrity (0.20.6): every grouping change is checked (StepGrouping.Begin / Commit), and after every other
    // edit of the step list the automatic check below makes sure no step that was in a group was moved to another one.
    private GroupChange? _groupGuard;
    private Workflow? _groupGuardWorkflow;
    internal string? LastGroupIntegrityProblem { get; private set; }

    /// <summary>Commits a checked grouping change; on a problem it was rolled back, and the reason is logged. Re-arms the check.</summary>
    private bool CommitGroups(GroupChange change)
    {
        var problem = change.Commit();
        if (problem != null) { LastGroupIntegrityProblem = problem; Log(problem); }
        _groupGuard = StepGrouping.Begin(_workflow, GroupChangeKind.Edit); _groupGuardWorkflow = _workflow;
        RefreshGroups();
        return problem == null;
    }

    /// <summary>The automatic check after an edit made outside a grouping change (delete, insert, move up or down …).</summary>
    private void VerifyGrouping()
    {
        if (_groupGuard != null && ReferenceEquals(_groupGuardWorkflow, _workflow) && _groupGuard.Commit() is { } problem) { LastGroupIntegrityProblem = problem; Log(problem); }
        _groupGuard = StepGrouping.Begin(_workflow, GroupChangeKind.Edit); _groupGuardWorkflow = _workflow;
    }

    private System.Collections.ObjectModel.ObservableCollection<WorkflowStep>? _watchedSteps;
    /// <summary>Every change to the open workflow's step list runs the check (with the coalesced layout).</summary>
    private void WatchGrouping()
    {
        if (ReferenceEquals(_watchedSteps, _workflow.Steps)) return;
        if (_watchedSteps != null) _watchedSteps.CollectionChanged -= OnStepsChangedForGroups;
        _watchedSteps = _workflow.Steps;
        _watchedSteps.CollectionChanged += OnStepsChangedForGroups;
        VerifyGrouping();
    }
    private void OnStepsChangedForGroups(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RefreshGroups();

    private bool CanEditGroups()
    {
        if (StepsEditable) return true;
        Log("Finish recording or pause the run before changing groups.");
        return false;
    }

    /// <summary>Fills "Move to group" with the workflow's groups, plus "New group…".</summary>
    private void MoveToGroup_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu)) return;
        menu.Items.Clear();
        var selected = SelectedSteps();
        var create = new MenuItem { Header = "_New Group", IsEnabled = selected.Count > 0 };
        create.Click += (_, _) => NewGroup(selected);
        menu.Items.Add(create);
        if (_workflow.Groups.Count > 0) menu.Items.Add(new Separator());
        foreach (var group in _workflow.Groups)
        {
            var all = selected.Count > 0 && selected.All(step => step.GroupId == group.Id);
            var item = new MenuItem { Header = group.Name, Icon = GroupFolder(Swatch(group.Color)), IsEnabled = selected.Count > 0 && !all, IsChecked = all };
            item.Click += (_, _) => MoveIntoGroup(selected, group);
            menu.Items.Add(item);
        }
        if (selected.Count == 0) menu.Items.Add(new MenuItem { Header = "Select Steps First", IsEnabled = false });
    }

    /// <summary>A small folder in the group's colour (the same drawing as the group header in the steps list).</summary>
    private static FrameworkElement GroupFolder(Brush color)
    {
        var canvas = new System.Windows.Controls.Canvas { Width = 20, Height = 20 };
        canvas.Children.Add(new System.Windows.Shapes.Path { Fill = color, Opacity = 0.6, Data = Geometry.Parse("M 2 5.5 C 2 4.67 2.67 4 3.5 4 H 7.4 C 7.8 4 8.18 4.16 8.46 4.44 L 9.62 5.6 H 16.5 C 17.33 5.6 18 6.27 18 7.1 V 9 H 2 Z") });
        canvas.Children.Add(new System.Windows.Shapes.Path { Fill = color, Data = Geometry.Parse("M 2 8.5 C 2 7.67 2.67 7 3.5 7 H 16.5 C 17.33 7 18 7.67 18 8.5 V 14.5 C 18 15.33 17.33 16 16.5 16 H 3.5 C 2.67 16 2 15.33 2 14.5 Z") });
        return new Viewbox { Width = 14, Height = 14, Child = canvas };
    }

    private static Brush Swatch(string color)
    {
        try { var brush = (Brush)new BrushConverter().ConvertFromInvariantString(color)!; brush.Freeze(); return brush; }
        catch (FormatException) { return Brushes.Gray; }
    }

    private void NewGroup(IReadOnlyList<WorkflowStep> steps)
    {
        if (!CanEditGroups() || steps.Count == 0) return;
        var dialog = new StepGroupWindow(StepGrouping.NextName(_workflow), StepGrouping.NextColor(_workflow), "New group") { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var group = new StepGroup { Name = dialog.GroupName, Color = dialog.GroupColor };
        var change = StepGrouping.Begin(_workflow, GroupChangeKind.Assign, steps);
        _workflow.Groups.Add(group);
        StepGrouping.Assign(_workflow, steps, group.Id);
        if (!CommitGroups(change)) return;
        ObserveGroup(group);
        _dirty = true;
        Log($"Group '{group.Name}' created with {steps.Count} step(s). Their order is unchanged; drag steps to rearrange them.");
    }

    private void MoveIntoGroup(IReadOnlyList<WorkflowStep> steps, StepGroup group)
    {
        if (!CanEditGroups() || steps.Count == 0) return;
        var change = StepGrouping.Begin(_workflow, GroupChangeKind.Assign, steps);
        StepGrouping.Assign(_workflow, steps, group.Id);
        if (!CommitGroups(change)) return;
        group.Collapsed = false;
        _dirty = true;
        Log($"{steps.Count} step(s) moved into '{group.Name}'. Their order is unchanged.");
    }

    private void RemoveFromGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditGroups()) return;
        var chosen = SelectedSteps().Where(step => step.GroupId.Length > 0).ToList();
        if (chosen.Count == 0) { Log("Select grouped steps to take them out of their group."); return; }
        var change = StepGrouping.Begin(_workflow, GroupChangeKind.Assign, chosen);
        StepGrouping.Assign(_workflow, chosen, "");
        if (!CommitGroups(change)) return;
        _dirty = true;
        Log($"{chosen.Count} step(s) taken out of their group. Their order is unchanged.");
    }

    private void EditGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditGroups()) return;
        var group = Selected is { GroupId.Length: > 0 } step ? _workflow.Groups.FirstOrDefault(g => g.Id == step.GroupId) : null;
        if (group == null) { Log("Select a step in a group to rename or recolour that group."); return; }
        var dialog = new StepGroupWindow(group.Name, group.Color, "Edit group", allowDelete: true) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.DeleteRequested)
        {
            var name = group.Name;
            var members = _workflow.Steps.Where(s => s.GroupId == group.Id).ToList();
            var change = StepGrouping.Begin(_workflow, GroupChangeKind.Assign, members);
            StepGrouping.Assign(_workflow, members, "");
            if (!CommitGroups(change)) return;
            _dirty = true;
            Log($"Group '{name}' removed. Its steps are kept, in the same order.");
            return;
        }
        group.Name = dialog.GroupName; group.Color = dialog.GroupColor;
    }

    // ---- Expand / Collapse (0.20.2): the right-click and Step menus fold the selected step's group or every group.
    private StepGroup? SelectedStepGroup() =>
        Selected is { GroupId.Length: > 0 } step ? _workflow.Groups.FirstOrDefault(g => string.Equals(g.Id, step.GroupId, StringComparison.OrdinalIgnoreCase)) : null;

    /// <summary>Each item says whether it would change anything: "this group" needs a grouped step, "all" needs a group
    /// in the other state.</summary>
    private void FoldMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu) return;
        var group = SelectedStepGroup();
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            var (expand, all) = FoldAction(item.Tag as string);
            var enabled = all ? _workflow.Groups.Any(g => g.Collapsed == expand) : group != null && group.Collapsed == expand;
            item.IsEnabled = enabled;
            item.ToolTip = enabled ? null : all ? (_workflow.Groups.Count == 0 ? "This workflow has no groups." : expand ? "Every group is already expanded." : "Every group is already collapsed.")
                : group == null ? "Select a step in a group first." : expand ? "This group is already expanded." : "This group is already collapsed.";
            ToolTipService.SetShowOnDisabled(item, true);
        }
    }

    private static (bool Expand, bool All) FoldAction(string? tag) => (tag?.StartsWith("expand", StringComparison.Ordinal) == true, tag?.EndsWith("all", StringComparison.Ordinal) == true);

    private void FoldGroups_Click(object sender, RoutedEventArgs e)
    {
        var (expand, all) = FoldAction((sender as FrameworkElement)?.Tag as string);
        var targets = all ? _workflow.Groups.ToList() : SelectedStepGroup() is { } selectedGroup ? [selectedGroup] : new List<StepGroup>();
        if (targets.Count == 0) { Log(all ? "This workflow has no groups." : "Select a step in a group to expand or collapse it."); return; }
        foreach (var group in targets) group.Collapsed = !expand;
        // As with clicking a group's header, the selection is left alone (selecting a folded group's row would unfold it).
        StepGrouping.Layout(_workflow); NestPresentation.Layout(_workflow);
    }

    private void GroupHeader_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WorkflowStep step) return;
        var group = _workflow.Groups.FirstOrDefault(g => g.Id == step.GroupId);
        if (group == null) return;
        group.Collapsed = !group.Collapsed;
        e.Handled = true;
    }

    /// <summary>A step hidden in a folded group is about to be shown (selected, running, needs repair): unfold it.</summary>
    private void RevealStep(WorkflowStep? step)
    {
        if (step is not { GroupHidden: true } && step is not { GroupHeaderOnly: true }) return;
        if (_workflow.Groups.FirstOrDefault(g => g.Id == step.GroupId) is { } group) { group.Collapsed = false; StepGrouping.Layout(_workflow); NestPresentation.Layout(_workflow); }
    }

    // ---- Drag and drop ----

    private Point? _dragStart;
    private WorkflowStep? _dragPressed;
    private DropLineAdorner? _dropLine;
    private const string StepDragFormat = "AutoWeaver.Steps";

    /// <summary>
    /// The nearest visual element at or above <paramref name="source"/>. Mouse events on text report the text
    /// run itself (a content element, not a visual); VisualTreeHelper cannot walk from those.
    /// </summary>
    private static DependencyObject? NearestVisual(object? source)
    {
        var node = source as DependencyObject;
        while (node != null && node is not (Visual or System.Windows.Media.Media3D.Visual3D))
            node = node is FrameworkContentElement content ? content.Parent ?? LogicalTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        return node;
    }

    private static ListBoxItem? ItemAt(ItemsControl list, object? source) => NearestVisual(source) is { } visual ? ItemsControl.ContainerFromElement(list, visual) as ListBoxItem : null;

    private bool _dragWholeGroup, _draggingGroup;

    private void Steps_DragEnd(object sender, RoutedEventArgs e)
    {
        _dragStart = null; _dragPressed = null; _dragWholeGroup = false;
    }

    private void Steps_DragStart(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null; _dragPressed = null; _dragWholeGroup = false;
        // Checkboxes keep their own clicks. Pressing a group header may start dragging the whole group.
        for (var node = NearestVisual(e.OriginalSource); node != null && node != StepsList; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button { Name: "GroupHeaderRow" }) { _dragWholeGroup = true; break; }
            if (node is ToggleButton or ButtonBase or TextBox) return;
        }
        if (ItemAt(StepsList, e.OriginalSource)?.DataContext is not WorkflowStep step) return;
        _dragStart = e.GetPosition(StepsList); _dragPressed = step;
    }

    private void Steps_DragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { Steps_DragEnd(sender, e); return; }
        if (_dragStart is not { } start || _dragPressed == null || e.LeftButton != MouseButtonState.Pressed) return;
        var moved = e.GetPosition(StepsList) - start;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var pressed = _dragPressed; _dragStart = null; _dragPressed = null;
        if (!StepsEditable) return;
        // A header drags its whole run of the group. Otherwise drag the selection when the pressed step is in it, else just that step.
        var steps = _dragWholeGroup ? StepGrouping.RunFrom(_workflow, pressed) : StepsList.SelectedItems.Contains(pressed) ? SelectedSteps() : [pressed];
        _draggingGroup = _dragWholeGroup; _dragWholeGroup = false;
        try { DragDrop.DoDragDrop(StepsList, new DataObject(StepDragFormat, steps), DragDropEffects.Move); }
        finally { _draggingGroup = false; ClearDropLine(); }
    }

    private (ListBoxItem Item, WorkflowStep Target, bool After)? DropTarget(DragEventArgs e)
    {
        if (ItemAt(StepsList, e.OriginalSource) is not { DataContext: WorkflowStep target } item) return null;
        // A folded group's header row stands for the group: drop after its last hidden step joins the group at its end.
        var after = e.GetPosition(item).Y > item.ActualHeight / 2;
        return (item, target, after);
    }

    private void Steps_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        if (!StepsEditable || !e.Data.GetDataPresent(StepDragFormat) || DropTarget(e) is not { } drop) { ClearDropLine(); e.Handled = true; return; }
        e.Effects = DragDropEffects.Move;
        if (_dropLine?.AdornedElement != drop.Item || _dropLine.After != drop.After)
        {
            ClearDropLine();
            if (AdornerLayer.GetAdornerLayer(drop.Item) is { } layer)
            {
                var color = drop.Target.GroupColor is { } groupColor ? Swatch(groupColor) : (Brush)FindResource("Accent");
                _dropLine = new DropLineAdorner(drop.Item, drop.After, color);
                layer.Add(_dropLine);
            }
        }
        // Scroll while dragging near the list's edges.
        if (FindScroller(StepsList) is { } scroller)
        {
            var y = e.GetPosition(StepsList).Y;
            if (y < 24) scroller.ScrollToVerticalOffset(scroller.VerticalOffset - 12);
            else if (y > StepsList.ActualHeight - 24) scroller.ScrollToVerticalOffset(scroller.VerticalOffset + 12);
        }
        e.Handled = true;
    }

    private void Steps_DragLeave(object sender, DragEventArgs e)
    {
        if (!StepsList.IsMouseOver) ClearDropLine();
    }

    private void Steps_Drop(object sender, DragEventArgs e)
    {
        ClearDropLine();
        if (!StepsEditable || e.Data.GetData(StepDragFormat) is not List<WorkflowStep> steps || DropTarget(e) is not { } drop) return;
        var target = drop.Target; var after = drop.After;
        // Dropping below a folded group's header adds the steps at the end of that run of the group.
        if (after && target.GroupHeaderOnly)
        {
            var index = _workflow.Steps.IndexOf(target);
            while (index + 1 < _workflow.Steps.Count && _workflow.Steps[index + 1].GroupId == target.GroupId) index++;
            target = _workflow.Steps[index];
        }
        var present = steps.Where(_workflow.Steps.Contains).ToList();
        var change = StepGrouping.Begin(_workflow, GroupChangeKind.Move, present);
        if (_draggingGroup)
        {
            // A whole group keeps its own group and lands next to, never inside, another group.
            if (!StepGrouping.MoveGroup(_workflow, present, target, after)) return;
            var moved = _workflow.Groups.FirstOrDefault(g => g.Id == present[0].GroupId);
            Log($"Moved the group '{moved?.Name}'. Its {present.Count} step(s) now run at the new position.");
        }
        else
        {
            if (!StepGrouping.Move(_workflow, present, target, after)) return;
            var group = _workflow.Groups.FirstOrDefault(g => g.Id == target.GroupId);
            Log(group == null ? $"Moved {present.Count} step(s); they run at the new position." : $"Moved {present.Count} step(s) into '{group.Name}'; they run at the new position.");
        }
        CommitGroups(change);
        _dirty = true;
        PruneNests(); RefreshNests(); RefreshGroups();
        StepsList.SelectedItems.Clear();
        foreach (var step in present) StepsList.SelectedItems.Add(step);
        e.Handled = true;
    }

    private void ClearDropLine()
    {
        if (_dropLine == null) return;
        AdornerLayer.GetAdornerLayer(_dropLine.AdornedElement)?.Remove(_dropLine);
        _dropLine = null;
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroller) return scroller;
            if (FindScroller(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>The insertion line shown while dragging steps.</summary>
    private sealed class DropLineAdorner(UIElement element, bool after, Brush color) : Adorner(element)
    {
        private readonly Pen _pen = new(color, 2);
        public bool After { get; } = after;
        protected override void OnRender(DrawingContext dc)
        {
            var size = AdornedElement.RenderSize;
            var y = After ? size.Height - 1 : 1;
            dc.DrawLine(_pen, new Point(4, y), new Point(size.Width - 4, y));
            dc.DrawEllipse(_pen.Brush, null, new Point(4, y), 3, 3);
        }
    }
}

/// <summary>Name and colour for a step group.</summary>
public sealed class StepGroupWindow : Window
{
    private readonly TextBox _name = new() { Margin = new Thickness(0, 6, 0, 0), MaxLength = 200 };
    private readonly List<ToggleButton> _swatches = new();
    private readonly TextBlock _status = new() { Foreground = new SolidColorBrush(UiTheme.C("Error")), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
    public string GroupName { get; private set; } = "";
    public string GroupColor { get; private set; }
    public bool DeleteRequested { get; private set; }

    public StepGroupWindow(string name, string color, string title, bool allowDelete = false)
    {
        GroupColor = color;
        var muted = (Brush)Application.Current.Resources["Muted"];
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · " + title; Width = 420; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(UiTheme.PageTitle(title));
        panel.Children.Add(new TextBlock { Text = "Groups organise the step list. They never change which steps run or their order.", Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 14) });
        panel.Children.Add(new TextBlock { Text = "Name", FontSize = 11, Foreground = muted });
        _name.Text = name; panel.Children.Add(_name);
        panel.Children.Add(new TextBlock { Text = "Colour", FontSize = 11, Foreground = muted, Margin = new Thickness(0, 14, 0, 6) });
        var palette = new WrapPanel();
        foreach (var option in StepGrouping.Palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(option)); brush.Freeze();
            var swatch = new ToggleButton
            {
                Width = 30, Height = 30, Margin = new Thickness(0, 0, 8, 0), Tag = option, Cursor = Cursors.Hand, ToolTip = option,
                IsChecked = string.Equals(option, color, StringComparison.OrdinalIgnoreCase),
                Template = SwatchTemplate(brush)
            };
            swatch.Checked += (_, _) => { foreach (var other in _swatches.Where(s => s != swatch)) other.IsChecked = false; GroupColor = option; };
            swatch.Unchecked += (_, _) => { if (!_swatches.Any(s => s.IsChecked == true)) swatch.IsChecked = true; };
            _swatches.Add(swatch); palette.Children.Add(swatch);
        }
        if (!_swatches.Any(s => s.IsChecked == true)) _swatches[0].IsChecked = true;
        panel.Children.Add(palette);
        panel.Children.Add(_status);
        var buttons = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        var ok = new Button { Content = "Save", IsDefault = true }; ok.SetResourceReference(StyleProperty, "Primary");
        right.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) }); right.Children.Add(ok);
        DockPanel.SetDock(right, Dock.Right); buttons.Children.Add(right);
        if (allowDelete)
        {
            var delete = new Button { Content = "Remove group", HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Remove the group. Its steps are kept, in the same order." };
            delete.Click += (_, _) => { DeleteRequested = true; DialogResult = true; };
            buttons.Children.Add(delete);
        }
        panel.Children.Add(buttons); Content = panel;
        ok.Click += (_, _) =>
        {
            var text = _name.Text.Trim();
            if (text.Length == 0 || text.Any(char.IsControl)) { _status.Text = "Enter a name for the group."; return; }
            GroupName = text; DialogResult = true;
        };
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    private static ControlTemplate SwatchTemplate(Brush fill)
    {
        var template = new ControlTemplate(typeof(ToggleButton));
        var ring = new FrameworkElementFactory(typeof(Border), "Ring");
        ring.SetValue(Border.CornerRadiusProperty, new CornerRadius(15));
        ring.SetValue(Border.BorderThicknessProperty, new Thickness(2));
        ring.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        ring.SetValue(Border.PaddingProperty, new Thickness(3));
        var dot = new FrameworkElementFactory(typeof(Border));
        dot.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        dot.SetValue(Border.BackgroundProperty, fill);
        ring.AppendChild(dot);
        template.VisualTree = ring;
        var selected = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.White, "Ring"));
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, .85, "Ring"));
        template.Triggers.Add(selected); template.Triggers.Add(hover);
        return template;
    }
}

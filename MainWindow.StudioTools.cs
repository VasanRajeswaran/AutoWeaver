using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Studio tools: the address bar's "Paste and go", the steps editor's Step tools menu (Auto Group Steps by Page,
/// Clean Up Steps…), the "Auto-group recorded steps by page" setting, and renaming a group in place (double-click its
/// header, or F2).
/// </summary>
public partial class MainWindow
{
    private StepPageGrouping.Result? _autoGroupUndo;
    private Workflow? _autoGroupUndoWorkflow;
    private WorkflowCleanup.Snapshot? _cleanupUndo;
    private Workflow? _cleanupUndoWorkflow;
    // Each undo is forgotten at the first later edit of the steps or groups (see EditWatch).
    private EditWatch? _autoGroupWatch, _cleanupWatch;
    private readonly HashSet<string> _recordedThisSession = new(StringComparer.Ordinal);
    // Page grouping (0.20.6): this recording's steps in the order they were recorded (record-time page tracking), and the
    // steps a recording into a running workflow made, grouped by page once the run has ended (setting on).
    private readonly List<WorkflowStep> _recordedSession = new();
    private readonly HashSet<string> _pendingAutoGroup = new(StringComparer.Ordinal);
    private bool _toolsWasRecording, _trackQueued;
    /// <summary>Checks only: replaces the Clean Up Steps dialog (given the suggestions, returns the ticked ones, or null to cancel).</summary>
    internal Func<IReadOnlyList<CleanupSuggestion>, IReadOnlyList<CleanupSuggestion>?>? CleanupChooserForChecks { get; set; }
    /// <summary>Checks only: the clipboard text, instead of the real clipboard.</summary>
    internal Func<string?>? ClipboardForChecks { get; set; }

    private void InitializeStudioTools()
    {
        AddressBox.ContextMenu = new ContextMenu();
        AddressBox.ContextMenuOpening += (_, _) => FillAddressMenu(AddressBox.ContextMenu);
        _engine.StepRecorded += step => { RekeyRecorded(step); _recordedThisSession.Add(step.Id); _recordedSession.Add(step); QueuePageTracking(); };
        StepsList.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(GroupHeader_PreviewMouseDown), true);
        // A group rename ends wherever the person clicks next (0.20.1): anywhere else in the window (empty space,
        // toolbars, panels that never take focus) and in the web page, which is another window, so WPF never reports
        // that its text box lost focus. Clicking away saves the name, like renaming a file in Explorer.
        AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(RenameClickAway), true);
        SourceInitialized += (_, _) => System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(RenameFocusHook);
        StepsList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F2 || Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is TextBox) return;
            if (Selected is { GroupId.Length: > 0 } step) { BeginGroupRename(step); e.Handled = true; }
        };
    }

    /// <summary>Called from UpdateControls: auto grouping when a recording has just finished.</summary>
    private void SyncStudioTools(bool recording)
    {
        if (!ReferenceEquals(_autoGroupUndoWorkflow, _workflow)) ForgetAutoGroupUndo();
        if (!ReferenceEquals(_cleanupUndoWorkflow, _workflow)) ForgetCleanupUndo();
        WatchGrouping();
        if (_toolsWasRecording && !recording)
        {
            // The recording's pages are final now; recorded steps placed next to a group on their page join it, in a
            // checked change (a recording inserted while a run was paused included).
            StepPageGrouping.Track(_workflow.Steps, _recordedSession);
            JoinRecordedSteps(_recordedSession.Where(_workflow.Steps.Contains).ToList());
            if (_browserSettings?.AutoGroupStepsByPage == true) foreach (var id in _recordedThisSession) _pendingAutoGroup.Add(id);
            _recordedThisSession.Clear(); _recordedSession.Clear();
        }
        // Auto grouping waits until the workflow can be edited (a recording inserted into a run is grouped when it ends).
        if (_pendingAutoGroup.Count > 0 && Editable && !recording)
        {
            var recorded = _pendingAutoGroup.ToHashSet(StringComparer.Ordinal);
            _pendingAutoGroup.Clear();
            if (_workflow.Steps.Any(s => recorded.Contains(s.Id))) AutoGroupByPage(step => recorded.Contains(step.Id), " (after recording)");
        }
        _toolsWasRecording = recording;
    }

    /// <summary>Record-time page tracking (StepPageGrouping.Track) once the recorded step is in the list; coalesced.</summary>
    private void QueuePageTracking()
    {
        if (_trackQueued) return;
        _trackQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            _trackQueued = false;
            if (_closing || _recordedSession.Count == 0) return;
            StepPageGrouping.Track(_workflow.Steps, _recordedSession);
        }));
    }

    /// <summary>Recorded steps join the display group of their page next to them (StepGrouping.AfterStepsInserted), checked.</summary>
    private void JoinRecordedSteps(IReadOnlyList<WorkflowStep> recorded)
    {
        if (recorded.Count == 0 || _workflow.Groups.Count == 0) return;
        var change = StepGrouping.Begin(_workflow, GroupChangeKind.Insert, recorded);
        var joined = StepGrouping.AfterStepsInserted(_workflow, recorded);
        if (CommitGroups(change) && joined.Count > 0)
        {
            _dirty = true;
            var names = joined.Select(s => _workflow.Groups.FirstOrDefault(g => g.Id == s.GroupId)?.Name).OfType<string>().Distinct();
            Log($"{joined.Count} recorded step(s) joined the group of their page: {string.Join(", ", names)}. Other groups were not changed.");
        }
    }

    // ---------------------------------------------------------------- address bar: Paste and go

    internal void FillAddressMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        MenuItem Command(RoutedUICommand command, string header, string icon)
        {
            var item = new MenuItem { Command = command, CommandTarget = AddressBox, Header = header };
            MenuIcon.SetName(item, icon);
            return item;
        }
        menu.Items.Add(Command(ApplicationCommands.Undo, "_Undo", "arrow_previous_20_regular"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Command(ApplicationCommands.Cut, "Cu_t", "copy_20_regular"));
        menu.Items.Add(Command(ApplicationCommands.Copy, "_Copy", "copy_20_regular"));
        menu.Items.Add(Command(ApplicationCommands.Paste, "_Paste", "clipboard_text_ltr_20_regular"));
        var clipboard = ReadClipboardText();
        if (!string.IsNullOrWhiteSpace(clipboard))
        {
            var target = AddressInput.PasteTarget(clipboard);
            var header = target?.IsSearch == true ? "Paste and _search" : "Paste and _go";
            var go = new MenuItem { Header = header, IsEnabled = target != null && !_running, InputGestureText = "" };
            MenuIcon.SetName(go, target?.IsSearch == true ? "globe_20_regular" : "arrow_right_20_regular");
            AutomationProperties.SetName(go, header.Replace("_", ""));
            go.ToolTip = target == null ? "The copied text cannot be opened from the address bar (only web addresses and searches are)."
                : _running ? "Stop the run first." : target.IsSearch ? "Search Google for the copied text." : "Open " + target.Url;
            ToolTipService.SetShowOnDisabled(go, true);
            AutomationProperties.SetHelpText(go, go.ToolTip.ToString()!);
            go.Click += async (_, _) => await PasteAndGoAsync(clipboard);
            menu.Items.Add(go);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Command(ApplicationCommands.SelectAll, "Select _all", "checkmark_20_regular"));
    }

    private string? ReadClipboardText()
    {
        if (ClipboardForChecks != null) return ClipboardForChecks();
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (System.Runtime.InteropServices.ExternalException) { return null; }   // another app holds the clipboard
    }

    /// <summary>Opens the clipboard text the way the address bar opens typed text, but only an http/https address or a search.</summary>
    internal async Task PasteAndGoAsync(string? clipboard)
    {
        if (_running || AddressInput.PasteTarget(clipboard) is not { } target) { Log("The copied text cannot be opened from the address bar."); return; }
        AddressBox.Text = target.Url;
        await NavigateFromAddress();
    }

    // ---------------------------------------------------------------- the setting

    /// <summary>Preferences › General › Recording: turns auto grouping by page on or off and saves it.</summary>
    private void SetAutoGroupSetting(bool on)
    {
        if (_browserSettings == null) return;
        _browserSettings.AutoGroupStepsByPage = on;
        try { _browserSettingsStore.Save(_browserSettings); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Log("The setting could not be saved: " + ex.Message); }
        Log(_browserSettings.AutoGroupStepsByPage
            ? "Auto-group recorded steps by page is on: when you finish recording, the new steps are grouped by page (Page 1, Page 2, …). Existing groups are never changed."
            : "Auto-group recorded steps by page is off. Step tools › Auto Group Steps by Page still groups on demand.");
    }

    // ---------------------------------------------------------------- Step tools menu

    private void StepTools_Click(object sender, RoutedEventArgs e)
    {
        var menu = BuildStepToolsMenu();
        menu.PlacementTarget = StepToolsButton;
        menu.Placement = PlacementMode.Bottom;
        StepToolsButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>Why a step tool cannot be used now, or null when it can.</summary>
    private string? StepToolBlocked()
    {
        if (_closing) return "The app is closing.";
        if (!_ready) return "The Studio is still starting.";
        if (_workflow.Steps.Count == 0) return "There are no steps yet. Record or add steps first.";
        return null;
    }

    private void NormalizeStepDelays()
    {
        if (StepToolBlocked() is { } blocked) { Log(blocked); return; }
        var original = _workflow;
        var dialog = new NormalizeDelayWindow(_workflow.Steps.Count) { Owner = this };
        if (dialog.ShowDialog() != true || StepToolBlocked() != null || !ReferenceEquals(original, _workflow)) return;
        Keyboard.ClearFocus();
        ApplyNormalizedDelays(dialog.DelayMs);
        Log($"Set the delay of all {_workflow.Steps.Count} steps to {dialog.DelayMs:N0} ms. Save the workflow to keep this change.");
        UpdateControls();
    }

    internal void ApplyNormalizedDelays(int milliseconds)
    {
        if (milliseconds is < 0 or > 3600000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        // A draft of the executing step may contain a prior delay edit. Normalize that too, otherwise
        // the draft would put its older value back after the action finishes.
        Keyboard.ClearFocus();
        if (_draftFor != null && _workflow.Steps.Contains(_draftFor) && _draft != null) _draft.DelayMs = milliseconds;
        foreach (var step in _workflow.Steps) step.DelayMs = milliseconds;
        _dirty = true;
    }

    internal ContextMenu BuildStepToolsMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, string icon, string tip, Action click, string? blocked)
        {
            var item = new MenuItem { Header = header, IsEnabled = blocked == null, ToolTip = blocked ?? tip };
            MenuIcon.SetName(item, icon);
            ToolTipService.SetShowOnDisabled(item, true);
            AutomationProperties.SetName(item, header.Replace("_", "").TrimEnd('…'));
            AutomationProperties.SetHelpText(item, blocked ?? tip);
            item.Click += (_, _) => click();
            return item;
        }
        menu.Items.Add(Item("Workflow Manager…", "workflow_script", "Versions, rollback, export and encryption", () => WorkflowManager_Click(this,new RoutedEventArgs()), null));
        var blocked = StepToolBlocked();
        menu.Items.Add(Item("Normalize Delay In All Steps…", "timer_20_regular",
            "Set the delay of every step, including disabled and nested steps, to the same number of milliseconds.", NormalizeStepDelays, blocked));
        var groupBlocked = blocked;
        var recordedViewport = RecordedViewport.Infer(_workflow);
        var adapt = Item("Adapt Viewport", "settings_20_regular",
            "Use the recorded browser size in background and scheduled runs, independently of the server display. Save the workflow to keep this setting.",
            ToggleAdaptViewport, blocked ?? (_workflow.AdaptedViewport == null && recordedViewport == null ? "No usable recorded browser size was found. Record a target step first." : null));
        adapt.IsCheckable = true; adapt.IsChecked = _workflow.AdaptedViewport != null;
        if ((_workflow.AdaptedViewport ?? recordedViewport) is { } size) adapt.InputGestureText = $"{size.Width} × {size.Height}";
        menu.Items.Add(adapt);
        menu.Items.Add(Item("Enable Auto Rotate For All Nests", "arrow_shuffle_20_regular",
            "Enable Auto Rotate Nesting if not found for every nest. Save the workflow to keep it.",
            () => { foreach (var nest in _workflow.Nests) nest.ChooseAvailable = true; _dirty = true; RefreshNests(); Log("Auto Rotate enabled for every nest. Save the workflow to keep this change."); },
            blocked ?? (_workflow.Nests.Count == 0 ? "This workflow has no nests." : null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Auto _Group Steps By Page", "tabs_20_regular",
            "Rebuild page groups from the recorded page changes and refresh their colours, even when already grouped. Actions and nests stay in order; groups used by workflow logic are preserved.",
            () => AutoGroupByPage(null, ""), groupBlocked));
        if (_autoGroupUndo != null && ReferenceEquals(_autoGroupUndoWorkflow, _workflow))
            menu.Items.Add(Item("_Undo Auto-Grouping", "arrow_previous_20_regular", "Remove the page groups the last auto grouping created. The steps stay where they are.", UndoAutoGroup, blocked));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("_Clean Up Steps", "broom_20_regular",
            "Find recorded steps that do not affect the workflow (extra scrolls, a click into a field with nothing typed, exact repeats …) and choose which to remove. Nothing changes without your confirmation.",
            () => _ = CleanUpStepsAsync(), blocked));
        if (_cleanupUndo != null && ReferenceEquals(_cleanupUndoWorkflow, _workflow))
            menu.Items.Add(Item("Undo Clean-_Up", "arrow_previous_20_regular", $"Put back the {_cleanupUndo.Removed} step(s) the last clean-up removed, exactly where they were.", UndoCleanup, blocked));
        return menu;
    }

    private void ToggleAdaptViewport()
    {
        if (StepToolBlocked() != null) return;
        _workflow.AdaptedViewport = _workflow.AdaptedViewport == null ? RecordedViewport.Infer(_workflow) : null;
        _dirty = true;
        Log(_workflow.AdaptedViewport is { } size
            ? $"Adapt Viewport enabled: {size.Width} × {size.Height} (most frequently recorded browser size). Save the workflow, and update any existing schedule's workflow before running it."
            : "Adapt Viewport disabled. Background runs use their normal browser size.");
    }

    private void WarnUnadaptedViewport()
    {
        if (_workflow.AdaptedViewport != null || RecordedViewport.Infer(_workflow) is not { } size) return;
        var dialog = new Window { Owner = this, Title = "Adapt Recorded Viewport", Width = 490, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var content = new StackPanel { Margin = new Thickness(22) };
        content.Children.Add(new TextBlock { Text = $"This workflow was recorded mostly at {size.Width} × {size.Height}, but its viewport is not adapted. A smaller server display or closing RDP can change the page layout.\n\nUse the recorded size for background and scheduled runs? Save the workflow afterwards to keep the setting.", TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,18,0,0) };
        var keep = new Button { Content = "Keep Current Behaviour", Margin = new Thickness(0,0,8,0), IsCancel = true };
        var apply = new Button { Content = "Adapt Now", IsDefault = true };
        keep.Click += (_,_) => dialog.DialogResult = false;
        apply.Click += (_,_) => dialog.DialogResult = true;
        buttons.Children.Add(keep); buttons.Children.Add(apply); content.Children.Add(buttons); dialog.Content = content;
        if (dialog.ShowDialog() == true) { _workflow.AdaptedViewport = size; _dirty = true; Log($"Adapt Viewport set to {size.Width} × {size.Height}. Save the workflow to keep it."); }
    }

    // ---------------------------------------------------------------- Auto Group Steps by Page

    internal void AutoGroupByPage(Func<WorkflowStep, bool>? eligible, string trigger)
    {
        if (!CanEditGroups()) return;
        var rebuild = eligible == null;
        var change = StepGrouping.Begin(_workflow, rebuild ? GroupChangeKind.Assign : GroupChangeKind.AutoGroup, rebuild ? _workflow.Steps : null);
        var result = rebuild ? StepPageGrouping.Rebuild(_workflow) : StepPageGrouping.Apply(_workflow, eligible);
        if (result.StepsGrouped == 0) { Log("Auto Grouping" + trigger + ": no eligible display groups; groups used by workflow logic are kept."); return; }
        if (!CommitGroups(change)) return;
        foreach (var group in result.Created) ObserveGroup(group);
        ForgetAutoGroupUndo();
        _autoGroupUndo = result; _autoGroupUndoWorkflow = _workflow;
        _autoGroupWatch = new EditWatch(_workflow, ForgetAutoGroupUndo);
        _dirty = true;
        RefreshGroups();
        var names = string.Join(", ", result.Created.Select(g => g.Name));
        var joined = result.Joined.Count == 0 ? "" : $" Steps on the page of an existing group joined it: {string.Join(", ", result.Joined.Select(g => g.Name))}.";
        Log($"Auto grouping{trigger}: {result.StepsGrouped} step(s) put in {result.Created.Count} page group(s){(names.Length > 0 ? ": " + names : "")}.{joined} "
            + (rebuild ? "Page groups and colours were rebuilt; action order and executable groups were preserved. " : "Existing groups were preserved. ")
            + "Step tools › Undo auto-grouping restores the previous grouping.");
        if (result.Explanation.Count > 0) Log("Page changes found: " + string.Join("; ", result.Explanation.Take(40)) + (result.Explanation.Count > 40 ? $"; … {result.Explanation.Count - 40} more" : "") + ".");
    }

    internal void UndoAutoGroup()
    {
        if (_autoGroupUndo == null || !ReferenceEquals(_autoGroupUndoWorkflow, _workflow) || !CanEditGroups()) return;
        var result = _autoGroupUndo;
        ForgetAutoGroupUndo();
        var change = StepGrouping.Begin(_workflow, result.PreviousGroups != null ? GroupChangeKind.Assign : GroupChangeKind.Undo, _workflow.Steps.Where(s => result.Members.ContainsKey(s.Id)));
        var (removed, kept) = StepPageGrouping.Undo(_workflow, result);
        if (!CommitGroups(change)) return;
        _dirty = true;
        RefreshGroups();
        Log($"Auto grouping undone: {removed} page group(s) removed; the steps are unchanged and in the same order."
            + (kept > 0 ? $" {kept} group(s) were kept because they are now called by a condition or hold other steps." : ""));
    }

    // ---------------------------------------------------------------- Clean Up Steps

    internal async Task CleanUpStepsAsync()
    {
        if (StepToolBlocked() is { } blocked) { Log(blocked); return; }
        var suggestions = WorkflowCleanup.Review(_workflow);
        IReadOnlyList<CleanupSuggestion>? chosen;
        if (CleanupChooserForChecks != null) chosen = CleanupChooserForChecks(suggestions);
        else
        {
            var dialog = new CleanupWindow(_workflow, suggestions, step => { StepsList.SelectedItem = step; RevealStep(step); StepsList.ScrollIntoView(step); }) { Owner = this };
            chosen = dialog.ShowDialog() == true ? dialog.Chosen : null;
        }
        await Task.CompletedTask;
        if (suggestions.Count == 0) { Log("Clean up: no unnecessary steps found."); return; }
        if (chosen == null || chosen.Count == 0) { Log("Clean up cancelled; nothing was changed."); return; }
        if (StepToolBlocked() is { } late) { Log(late); return; }
        ForgetCleanupUndo();
        var snapshot = WorkflowCleanup.Apply(_workflow, chosen);
        _cleanupUndo = snapshot; _cleanupUndoWorkflow = _workflow;
        _dirty = true;   // saved only when the user saves, as usual
        PruneNests(); RefreshNests(); RefreshGroups(); UpdateCounts();
        _cleanupWatch = new EditWatch(_workflow, ForgetCleanupUndo);
        var message = $"Removed {snapshot.Removed} step{(snapshot.Removed == 1 ? "" : "s")}.";
        Log("Clean up: " + message + " Step tools › Undo clean-up puts them back until you change the step list. The workflow is saved when you save it.");
        StatusText.Text = message;
    }

    private void ForgetCleanupUndo()
    {
        _cleanupWatch?.Dispose(); _cleanupWatch = null;
        _cleanupUndo = null; _cleanupUndoWorkflow = null;
    }

    private void ForgetAutoGroupUndo()
    {
        _autoGroupWatch?.Dispose(); _autoGroupWatch = null;
        _autoGroupUndo = null; _autoGroupUndoWorkflow = null;
    }

    /// <summary>
    /// A recorded step's page outline holds plain hashes from the page script; they are re-keyed with this installation's
    /// secret before the step is kept (PageOutlineKey). If that fails, the outline is dropped: never stored unkeyed.
    /// </summary>
    private static void RekeyRecorded(WorkflowStep step)
    {
        if (step.Fingerprint is not { } fingerprint) return;
        try { PageOutlineKey.Rekey(fingerprint, PageOutlineKey.Load()); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { step.Fingerprint = null; }
    }

    internal void UndoCleanup()
    {
        if (_cleanupUndo is not { } snapshot || !ReferenceEquals(_cleanupUndoWorkflow, _workflow) || StepToolBlocked() != null) return;
        ForgetCleanupUndo();
        WorkflowCleanup.Undo(_workflow, snapshot);
        _dirty = true;
        PruneNests(); RefreshNests(); RefreshGroups(); UpdateCounts();
        Log($"Clean up undone: {snapshot.Removed} step(s) are back where they were.");
        StatusText.Text = "";
    }

    // ---------------------------------------------------------------- rename a group in place

    private void GroupHeader_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        Button? header = null;
        for (var node = NearestVisual(e.OriginalSource); node != null && node != StepsList; node = VisualTreeHelper.GetParent(node))
            if (node is Button { Name: "GroupHeaderRow" } button) { header = button; break; }
        if (header?.Tag is not WorkflowStep step) return;
        e.Handled = true;
        // The first click of the double-click folded or unfolded the group: put that back.
        if (_workflow.Groups.FirstOrDefault(g => g.Id == step.GroupId) is { } group) group.Collapsed = !group.Collapsed;
        BeginGroupRename(step, header);
    }

    /// <summary>Shows the name box over the header of <paramref name="step"/>'s group run. Enter saves, Escape cancels.</summary>
    internal TextBox? BeginGroupRename(WorkflowStep step, Button? header = null)
    {
        if (!CanEditGroups()) return null;
        var group = _workflow.Groups.FirstOrDefault(g => string.Equals(g.Id, step.GroupId, StringComparison.OrdinalIgnoreCase));
        if (group == null) return null;
        if (header == null)
        {
            var index = _workflow.Steps.IndexOf(step);
            while (index > 0 && string.Equals(_workflow.Steps[index - 1].GroupId, step.GroupId, StringComparison.OrdinalIgnoreCase)) index--;
            var first = _workflow.Steps[index];
            StepsList.ScrollIntoView(first); StepsList.UpdateLayout();
            if (StepsList.ItemContainerGenerator.ContainerFromItem(first) is not DependencyObject container) return null;
            header = Descendants<Button>(container).FirstOrDefault(b => b.Name == "GroupHeaderRow");
        }
        if (header?.Parent is not Grid host || host.Children.OfType<TextBox>().FirstOrDefault(t => t.Name == "GroupRenameBox") is not { } box) return null;
        box.Text = group.Name;
        box.Tag = group;
        box.ClearValue(Control.BorderBrushProperty);
        box.ToolTip = "Enter saves, Escape cancels";
        box.Visibility = Visibility.Visible;
        box.KeyDown -= RenameBox_KeyDown; box.KeyDown += RenameBox_KeyDown;
        box.LostKeyboardFocus -= RenameBox_LostFocus; box.LostKeyboardFocus += RenameBox_LostFocus;
        box.Focus(); Keyboard.Focus(box); box.SelectAll();
        _renameBox = box;
        return box;
    }

    private TextBox? _renameBox;

    /// <summary>A press anywhere outside the open name box saves the name; the press itself carries on as usual.</summary>
    private void RenameClickAway(object sender, MouseButtonEventArgs e)
    {
        if (_renameBox is not { Visibility: Visibility.Visible } box) return;
        var hit = NearestVisual(e.OriginalSource);
        if (hit != null && (ReferenceEquals(hit, box) || (hit is Visual visual && box.IsAncestorOf(visual)))) return;
        CommitGroupRename(box, keepOpenWhenInvalid: false);
    }

    /// <summary>The window lost keyboard focus to another window (the web page, another app): save the name.</summary>
    private IntPtr RenameFocusHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_KILLFOCUS = 0x0008;
        if (msg == WM_KILLFOCUS && _renameBox is { Visibility: Visibility.Visible } box)
            Dispatcher.BeginInvoke(() => { if (ReferenceEquals(_renameBox, box) && box.Visibility == Visibility.Visible) CommitGroupRename(box, keepOpenWhenInvalid: false); });
        return IntPtr.Zero;
    }

    private void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key == Key.Enter) { e.Handled = true; CommitGroupRename(box, keepOpenWhenInvalid: true); }
        else if (e.Key == Key.Escape) { e.Handled = true; EndGroupRename(box); Log("Group name unchanged."); }
    }

    private void RenameBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { Visibility: Visibility.Visible } box) CommitGroupRename(box, keepOpenWhenInvalid: false);
    }

    /// <summary>Saves the typed name. An empty (or unprintable) name is refused: the box stays open with a message, or
    /// (when focus moved away) the old name is kept.</summary>
    internal bool CommitGroupRename(TextBox box, bool keepOpenWhenInvalid)
    {
        if (box.Tag is not StepGroup group) { EndGroupRename(box); return false; }
        var name = StepPageGrouping.ValidGroupName(box.Text);
        if (name == null)
        {
            if (keepOpenWhenInvalid)
            {
                box.BorderBrush = (Brush)FindResource("Error");
                box.ToolTip = "Enter a name for the group (1–200 characters), or press Escape to keep the old name.";
                AutomationProperties.SetHelpText(box, box.ToolTip.ToString()!);
                Log("A group needs a name. Type one and press Enter, or press Escape to keep '" + group.Name + "'.");
                return false;
            }
            EndGroupRename(box);
            Log("The group name was empty, so '" + group.Name + "' was kept.");
            return false;
        }
        EndGroupRename(box);
        if (name == group.Name || !CanEditGroups()) return false;
        var old = group.Name;
        group.Name = name;   // ObserveGroup marks the workflow unsaved and refreshes the headers
        Log($"Group '{old}' renamed to '{name}'.");
        return true;
    }

    private void EndGroupRename(TextBox box)
    {
        box.LostKeyboardFocus -= RenameBox_LostFocus;
        box.KeyDown -= RenameBox_KeyDown;
        box.Visibility = Visibility.Collapsed;
        box.Tag = null;
        if (ReferenceEquals(_renameBox, box)) _renameBox = null;
        if (box.IsKeyboardFocusWithin) StepsList.Focus();
    }

    // The eight middle commands share the remaining space. At the minimum
    // panel width their targets still have at least 24 device-independent pixels.
    private void StepCommandBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        var width = e.NewSize.Width;
        var labelAdd = width >= 330;
        var labelTools = width >= 410;
        CreateSlot.Width = new GridLength(labelAdd ? 84 : 26);
        ToolsSlot.Width = new GridLength(labelTools ? 80 : 30);
        AddButton.Content = labelAdd ? "Add Step" : null;
        StepToolsButton.Content = labelTools ? "Tools" : null;
        var labelPlayback = width >= 520;
        var labelNests = width >= 630;
        PlaybackSlot.Width = labelPlayback ? new GridLength(168) : new GridLength(2, GridUnitType.Star);
        NestSlotWidth.Width = labelNests ? new GridLength(150) : new GridLength(2, GridUnitType.Star);
        RunSingleCommand.Content = labelPlayback ? "Run Step" : null;
        RunFromCommand.Content = labelPlayback ? "Run From" : null;
        NestButton.Content = labelNests ? "Nest" : null;
        UnnestButton.Content = labelNests ? "Unnest" : null;
        TestTarget.Width = PickTarget.Width = width < 330 ? 32 : double.NaN;
        TestTarget.Content = width < 330 ? null : "Test";
        PickTarget.Content = width < 330 ? null : "Pick";
    }

    // File controls remain visible when the Steps tab is inactive.
    private void EditorHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        SaveEditorButton.Content = e.NewSize.Width >= 310 ? "Save" : null;
        SaveEditorButton.Width = e.NewSize.Width >= 310 ? double.NaN : 32;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }
}

/// <summary>"Clean up workflow": the suggestions, each with a tick box (High ticked, Medium not), before anything is removed.</summary>
public sealed class CleanupWindow : Window
{
    private readonly List<(CheckBox Box, CleanupSuggestion Suggestion)> _rows = new();
    private readonly Button _apply = new() { IsDefault = true };
    public IReadOnlyList<CleanupSuggestion> Chosen => _rows.Where(r => r.Box.IsChecked == true).Select(r => r.Suggestion).ToList();

    public CleanupWindow(Workflow workflow, IReadOnlyList<CleanupSuggestion> suggestions, Action<WorkflowStep> highlight)
    {
        var muted = (Brush)Application.Current.Resources["Muted"];
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Clean Up Workflow"; Width = 640; Height = suggestions.Count == 0 ? double.NaN : 640; MinHeight = suggestions.Count == 0 ? 160 : 320;
        SizeToContent = suggestions.Count == 0 ? SizeToContent.Height : SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 20), LastChildFill = true };
        var top = new StackPanel();

        top.Children.Add(new TextBlock
        {
            Text = suggestions.Count == 0 ? "No unnecessary steps found." :
                "Review suggestions by category. All recorded scrolls are listed, including nested steps. Select the steps to remove, then apply once. Undo cleanup restores the original steps.",
            Foreground = suggestions.Count == 0 ? (Brush)Application.Current.Resources["Text"] : muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12)
        });
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);

        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = suggestions.Count == 0 ? "Close" : "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        right.Children.Add(cancel);
        if (suggestions.Count > 0)
        {
            _apply.SetResourceReference(StyleProperty, "Primary");
            _apply.Click += (_, _) => { if (Chosen.Count > 0) DialogResult = true; };
            right.Children.Add(_apply);
            var bulk = new StackPanel { Orientation = Orientation.Horizontal };
            var all = new Button { Content = "Select _All", Margin = new Thickness(0, 0, 8, 0) };
            var none = new Button { Content = "Select _None" };
            all.Click += (_, _) => { foreach (var row in _rows.Where(r => r.Box.IsEnabled)) row.Box.IsChecked = true; };
            none.Click += (_, _) => { foreach (var row in _rows) row.Box.IsChecked = false; };
            bulk.Children.Add(all); bulk.Children.Add(none);
            buttons.Children.Add(bulk);
        }
        DockPanel.SetDock(right, Dock.Right); buttons.Children.Insert(0, right);
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);

        if (suggestions.Count > 0)
        {
            var list = new ListBox { BorderThickness = new Thickness(1), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(list, "Steps that can be removed");
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            foreach (var section in suggestions.GroupBy(s => s.Rule))
            {
                var heading = new StackPanel { Margin = new Thickness(2, 10, 2, 5) };
                heading.Children.Add(UiTheme.SectionTitle($"{section.Key} · {section.Count()}"));
                var select = new Button { Content = section.Key == WorkflowCleanup.RecordedScroll ? "Select all scrolls" : "Select this category", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,4) };
                select.Click += (_, _) => { foreach (var row in _rows.Where(r => r.Suggestion.Rule == section.Key && r.Box.IsEnabled)) row.Box.IsChecked = true; };
                heading.Children.Add(select);
                list.Items.Add(new ListBoxItem { Content = heading, Focusable = false });
            foreach (var suggestion in section)
            {
                var step = workflow.Steps.FirstOrDefault(s => s.Id == suggestion.StepId);
                var number = workflow.Steps.IndexOf(step!) + 1;
                var what = suggestion.MergeIntoId != null ? "Merge" : "Remove";
                var box = new CheckBox { IsEnabled = suggestion.CanRemove, IsChecked = suggestion.CanRemove && suggestion.Confidence == CleanupConfidence.High, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 8, 0) };
                AutomationProperties.SetName(box, $"{what} step {number}: {step?.Label}");
                AutomationProperties.SetHelpText(box, suggestion.Rule + ". " + suggestion.Reason);
                box.Checked += (_, _) => Update(); box.Unchecked += (_, _) => Update();
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = $"Step {number} · {step?.Label}", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                text.Children.Add(new TextBlock
                {
                    Text = $"{suggestion.Rule}{(suggestion.Confidence == CleanupConfidence.Medium ? " · Check first" : "")}{(suggestion.MergeIntoId != null ? " · merged into the wait before it" : "")}",
                    FontSize = 11, Foreground = suggestion.Confidence == CleanupConfidence.Medium ? (Brush)Application.Current.Resources["Warning"] : (Brush)Application.Current.Resources["AccentText"]
                });
                text.Children.Add(new TextBlock { Text = suggestion.Reason, FontSize = 11, Foreground = muted, TextWrapping = TextWrapping.Wrap });
                var row = new DockPanel { Margin = new Thickness(2, 4, 2, 4), Tag = step };
                DockPanel.SetDock(box, Dock.Left); row.Children.Add(box); row.Children.Add(text);
                _rows.Add((box, suggestion));
                list.Items.Add(new ListBoxItem { Content = row, Tag = step });
            }
            }
            list.SelectionChanged += (_, _) => { if ((list.SelectedItem as ListBoxItem)?.Tag is WorkflowStep step) highlight(step); };
            root.Children.Add(list);
        }
        if (suggestions.Count == 0) root.Children.Add(new Border { Height = 1 });
        Content = root;
        Update();
        Loaded += (_, _) => { if (suggestions.Count > 0) _apply.Focus(); else cancel.Focus(); };
    }

    private void Update()
    {
        var count = _rows.Count(r => r.Box.IsChecked == true);
        _apply.Content = count == 0 ? "Remove" : $"Remove {count} step{(count == 1 ? "" : "s")}";
        _apply.IsEnabled = count > 0;
        _apply.ToolTip = count == 0 ? "Tick at least one step." : null;
        ToolTipService.SetShowOnDisabled(_apply, true);
    }
}

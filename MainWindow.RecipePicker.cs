using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AutoWeaver.Services;
namespace AutoWeaver;
public partial class MainWindow
{
    private void CommitEditorInputs()
    {
        static IEnumerable<DependencyObject> Children(DependencyObject root)
        {
            yield return root;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Children(System.Windows.Media.VisualTreeHelper.GetChild(root, i))) yield return child;
        }
        foreach (var text in Children(EditorPanel).OfType<TextBox>())
        {
            var binding = text.GetBindingExpression(TextBox.TextProperty);
            if (binding?.IsDirty == true) binding.UpdateSource();
            if (Validation.GetHasError(text)) throw new InvalidOperationException("Correct the invalid editor value before saving or switching recipes.");
        }
        Keyboard.ClearFocus();
    }
    private sealed record RecipeChoice(string Id, string Label);
    private bool _switchingRecipe;
    private void RefreshRecipePicker()
    {
        if (RecipeList == null || _switchingRecipe) return;
        _switchingRecipe = true;
        try
        {
            var catalog = _workflow.FilePath is { } path && WorkflowDatabase.IsDatabase(path) ? WorkflowDatabase.RecipeCatalogFor(path) : null;
            // The picker caption is independent of persisted names and recipe IDs.
            // If the user assigns another default, identify that recipe without labelling two entries Default.
            var choices = catalog == null ? new[] { new RecipeChoice("", "Default") } :
                catalog.Recipes.Select(r => new RecipeChoice(r.Id,
                    (r.Id == catalog.OriginalRecipe && r.Id == catalog.DefaultRecipe ? "Default" :
                        r.Name + (r.SideRecipe ? " · Side recipe" : "") + (r.Id == catalog.DefaultRecipe ? " · Default" : ""))
                    + (!r.Enabled ? " · Disabled" : ""))).ToArray();
            RecipeList.ItemsSource = choices;
            RecipeList.SelectedItem = choices.FirstOrDefault(r => r.Id == (_workflow.RecipeEdit?.RecipeId ?? catalog?.OriginalRecipe ?? ""));
            RecipeList.IsEnabled = !_running && !_engine.IsRecording && !_debugSession && !_closing && choices.Length > 1;
        }
        catch (Exception ex) { RecipeList.ItemsSource = new[] { new RecipeChoice("", "Recipes unavailable") }; RecipeList.SelectedIndex = 0; RecipeList.IsEnabled = false; Log("Could not load recipe list: " + ex.Message); }
        finally { _switchingRecipe = false; }
    }
    private void Recipe_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switchingRecipe || RecipeList.SelectedItem is not RecipeChoice choice || string.IsNullOrEmpty(choice.Id)) return;
        var id = choice.Id;
        Keyboard.ClearFocus();
        if (!SaveBeforeSwitch()) { RefreshRecipePicker(); return; }
        try
        {
            var editor = WorkflowDatabase.OpenRecipeEditor(_workflow.FilePath!, id);
            SetWorkflow(editor); RefreshLibrary();
            Log("Editing recipe: " + editor.RecipeEdit!.RecipeName + ". Default execution recipe unchanged.");
        }
        catch (Exception ex) { Log("Could not switch recipe: " + ex.Message); RefreshRecipePicker(); }
    }

    internal static async Task CheckEditorPickerAsync()
    {
        var report = System.IO.Path.Combine(AppContext.BaseDirectory, "editor-picker-check.txt");
        var checks = new List<string>();
        void Check(string name, bool ok) { if (!ok) throw new Exception(name); checks.Add("PASS " + name); }
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true };
        try
        {
            var path = System.IO.Path.Combine(TestIsolation.Root!, "picker.awflow");
            var flow = new Models.Workflow { Steps = new() { new() { Kind = "wait", Label = "Original", DelayMs = 1000 } } };
            window._store.SaveAs(flow, path);
            var catalog = WorkflowDatabase.InitializeRecipes(path);
            var alternate = new Models.Workflow { Steps = new() { new() { Kind = "fill", Label = "Alternative", Selector = "#local" } } };
            catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Alternative", Services.Recipes.RecipeRecording.Capture(alternate));
            window.SetWorkflow(WorkflowStore.ReadFile(path));
            Check("all recipes listed", window.RecipeList.Items.Count == 2);
            Check("original default has the short caption", window.RecipeList.SelectedItem is RecipeChoice { Label:"Default" } choice && choice.Id==catalog.OriginalRecipe);
            window.RecipeList.SelectedIndex = 1;
            Check("alternate steps opened", window._workflow.Steps[0].Label == "Alternative");
            window._workflow.Steps[0].Label = "Edited alternative"; window._dirty = true;
            window.RecipeList.SelectedIndex = 0;
            Check("original restored", window._workflow.Steps[0].Label == "Original");
            window.RecipeList.SelectedIndex = 1;
            Check("alternative edit persisted", window._workflow.Steps[0].Label == "Edited alternative");
            Check("default unchanged", WorkflowDatabase.RecipeCatalogFor(path)!.DefaultRecipe == catalog.DefaultRecipe);
            // Failed writes must leave both the selected draft and the previous disk revision intact.
            var selected = window._workflow;
            selected.Steps[0].Label = "Unsaved failure draft";
            Check("step edits mark the recipe dirty", window._dirty);
            WorkflowDatabase.BeforeCommitForTests = () => throw new System.IO.IOException("Injected disk failure");
            try { window.RecipeList.SelectedIndex = 0; }
            finally { WorkflowDatabase.BeforeCommitForTests = null; }
            Check("failed save keeps the selected draft", ReferenceEquals(window._workflow, selected) && window._dirty && ((RecipeChoice)window.RecipeList.SelectedItem).Id == selected.RecipeEdit!.RecipeId);
            Check("failed save leaves disk unchanged", WorkflowDatabase.OpenRecipeEditor(path, selected.RecipeEdit!.RecipeId).Steps[0].Label == "Edited alternative");
            window.RecipeList.SelectedIndex = 0; window.RecipeList.SelectedIndex = 1;
            Check("retry persists the unsaved draft", window._workflow.Steps[0].Label == "Unsaved failure draft");
            var originalSelection = window._workflow;
            window._running = true; window.RecipeList.SelectedIndex = 0; window._running = false;
            Check("active playback cannot switch recipes", ReferenceEquals(window._workflow, originalSelection));
            // A real LostFocus binding: no manual assignment to the model.
            var input = new TextBox { DataContext = window._workflow.Steps[0] };
            input.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding("DelayMs") { Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.LostFocus });
            window.EditorPanel.Children.Add(input);
            input.Text = "1432";
            window.RecipeList.SelectedIndex = 0;
            window.EditorPanel.Children.Remove(input);
            window.RecipeList.SelectedIndex = 1;
            Check("pending delay is committed before switching", window._workflow.Steps[0].DelayMs == 1432);
            input.DataContext = window._workflow.Steps[0]; window.EditorPanel.Children.Add(input); input.Text = "invalid";
            originalSelection = window._workflow; window.RecipeList.SelectedIndex = 0;
            Check("invalid delay prevents losing the draft", ReferenceEquals(window._workflow, originalSelection) && Validation.GetHasError(input));
            input.Text = "1432"; input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource(); window.EditorPanel.Children.Remove(input);
            // Competing writer: the editor refuses rather than overwriting someone else's revision.
            var external = WorkflowDatabase.OpenRecipeEditor(path, window._workflow.RecipeEdit!.RecipeId);
            external.Steps[0].Label = "External edit"; window._store.Save(external);
            window._workflow.Steps[0].Label = "Local conflicting edit";
            window.RecipeList.SelectedIndex = 0;
            Check("conflict retains local draft", window._workflow.Steps[0].Label == "Local conflicting edit" && window._dirty);
            Check("conflict preserves external revision", WorkflowDatabase.OpenRecipeEditor(path, external.RecipeEdit!.RecipeId).Steps[0].Label == "External edit");
            window.SetWorkflow(WorkflowDatabase.OpenRecipeEditor(path, external.RecipeEdit!.RecipeId));
            var side = Services.Recipes.RecipeRecording.Capture(window._workflow); side.SideRecipe = true; side.EntrySignature = new string('a', 64);
            side.Groups.Add(new Models.StepGroup { Id = "11111111111111111111111111111111", Name = "Group" });
            side.Nests.Add(new Models.StepNest { Id = "22222222222222222222222222222222", Name = "Nest", ChooseAvailable = false });
            side.Steps[0].GroupId = "11111111111111111111111111111111"; side.Steps[0].NestId = "22222222222222222222222222222222"; side.Steps[0].ApiEndpoint = "https://example.invalid/value";
            var current = WorkflowDatabase.RecipeCatalogFor(path)!;
            current = WorkflowDatabase.AddRecipe(path, current.Revision, "Side", side);
            window.SetWorkflow(WorkflowStore.ReadFile(path)); window.RecipeList.SelectedIndex = 2;
            Check("side recipe opens for editing", window._workflow.RecipeEdit!.SideRecipe && window._workflow.RecipeEdit.EntrySignature == new string('a', 64));
            window._workflow.Groups[0].Name = "Edited group"; window._workflow.Nests[0].Name = "Edited nest";
            window.RecipeList.SelectedIndex = 0; window.RecipeList.SelectedIndex = 2;
            Check("group nest API and side metadata survive switching", window._workflow.Groups[0].Name == "Edited group" && window._workflow.Nests[0].Name == "Edited nest" && !window._workflow.Nests[0].ChooseAvailable && window._workflow.Steps[0].ApiEndpoint == "https://example.invalid/value" && window._workflow.RecipeEdit!.SideRecipe);

            Check("worker stops by default", !new Models.BrowserSettings().KeepServerWorkerRunningAfterStudioCloses);
            var settings = new Models.BrowserSettings { KeepServerWorkerRunningAfterStudioCloses = true };
            Check("keep worker preference roundtrips", System.Text.Json.JsonSerializer.Deserialize<Models.BrowserSettings>(System.Text.Json.JsonSerializer.Serialize(settings))!.KeepServerWorkerRunningAfterStudioCloses);
            var step = new Models.WorkflowStep();
            var control = new CheckBox { DataContext = step, IsChecked = true, Style = (Style)window.FindResource("StepTick") };
            control.ApplyTemplate();
            var tick = (FrameworkElement)control.Template.FindName("PassedMark", control);
            var dots = (FrameworkElement)control.Template.FindName("RunningDots", control);
            async Task Bind() { await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle); }
            await Bind(); Check("enabled idle has no success tick", tick.Visibility == Visibility.Collapsed);
            step.Status = "Running"; await Bind(); Check("running dots only", dots.Visibility == Visibility.Visible && tick.Visibility == Visibility.Collapsed);
            step.Status = "Passed"; await Bind(); Check("passed tick only", tick.Visibility == Visibility.Visible && dots.Visibility == Visibility.Collapsed);
            step.Status = "Failed"; await Bind(); Check("failed has no tick", tick.Visibility == Visibility.Collapsed && dots.Visibility == Visibility.Collapsed);
            var worker = new BackgroundWorkerClient(System.IO.Path.Combine(TestIsolation.Root!, "close-worker"));
            await worker.StopWorkerAndWaitAsync();
            Check("stop request persisted", worker.GetStatus().StopRequested);
            Check("supervisor cannot restart explicitly stopped worker", await BackgroundWorkerHost.RunAsync(worker.RootDirectory) == 0 && worker.GetStatus().StopRequested);
            worker.StartWorker();
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!worker.GetStatus().IsRunning && DateTime.UtcNow < deadline) await Task.Delay(100);
                Check("worker starts after explicit request", worker.GetStatus().IsRunning);
                var pid = worker.GetStatus().ProcessId;
                await worker.StopWorkerAndWaitAsync();
                bool exited;
                try { using var process = System.Diagnostics.Process.GetProcessById(pid); exited = process.HasExited; } catch (ArgumentException) { exited = true; }
                Check("worker process exits on shutdown", exited);
            }
            finally { await worker.StopWorkerAndWaitAsync(); }
            System.IO.File.WriteAllLines(report, checks);
        }
        finally { window.Close(); }
    }
}

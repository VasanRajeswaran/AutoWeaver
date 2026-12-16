using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Services;
using AutoWeaver.Services.Recipes;
using Microsoft.Win32;

namespace AutoWeaver;
public sealed partial class WorkflowManagerWindow
{
    internal string? EditRecipeId { get; private set; }
    internal bool RecordRecipe { get; private set; }
    internal bool RecordSideRecipe { get; private set; }
    private readonly bool _canRecordSideRecipe;
    private RecipeCatalog? _catalog;
    private readonly ListBox _recipes = new();
    private readonly ListBox _recipeVersions = new();
    private readonly TextBox _recipeName = new() { MaxLength = 200 };
    private readonly TextBlock _recipeStatus = UiTheme.Help("");
    private readonly TextBlock _recipeDetails = UiTheme.Help("");
    private readonly CheckBox _recipeEnabled = new() { Content = "Enable This Recipe" };
    private readonly CheckBox _recipeMatching = new() { Content = "Use Recipe Matching On Workflow Run" };
    private readonly TextBox _recipeComparison = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalAlignment = VerticalAlignment.Stretch, MinHeight = 90 };
    private const int HistoryPageSize = 50;
    private Button _olderRecipes = null!, _newerRecipes = null!;
    private Button _makeDefault = null!, _deleteRecipe = null!, _saveProperties = null!, _restoreRecording = null!;
    private readonly Dictionary<string, (string Name, bool Enabled)> _recipeDrafts = new();
    private bool _showingRecipe;
    private int _historyOffset;
    private RecipeInfo? SelectedRecipe => _recipes.SelectedItem as RecipeInfo;

    private FrameworkElement BuildRecipes()
    {
        var root=new DockPanel{Margin=new Thickness(5,10,5,0)};
        Button Add(Panel panel,string label,string icon,Action action,string style="Secondary",bool mutation=true,bool iconOnly=false)
        {
            var button=UiTheme.Command(label,icon,()=>RecipeGuard(action),style,iconOnly);
            button.Margin=new Thickness(0,0,6,6);
            button.IsEnabled=!mutation||!_busy;
            panel.Children.Add(button);
            return button;
        }
        var footer=new DockPanel{Margin=new Thickness(0,12,0,0)};
        var close=UiTheme.Button("Close",Close);
        close.MinWidth=78;
        close.Margin=new Thickness(0);
        DockPanel.SetDock(close,Dock.Right);
        footer.Children.Add(close);
        footer.Children.Add(_recipeStatus);
        DockPanel.SetDock(footer,Dock.Bottom);
        root.Children.Add(footer);

        var columns=new Grid();
        columns.ColumnDefinitions.Add(new(){Width=new GridLength(294)});
        columns.ColumnDefinitions.Add(new(){Width=new GridLength(14)});
        columns.ColumnDefinitions.Add(new());
        root.Children.Add(columns);
        var library=new DockPanel();
        var libraryTop=new StackPanel();
        var heading=new DockPanel();
        DockPanel.SetDock(_libraryCount,Dock.Right);
        heading.Children.Add(_libraryCount);
        heading.Children.Add(Section("Recipe Library"));
        libraryTop.Children.Add(heading);
        var search=new DockPanel();
        var searchIcon=new FluentIcon { Data=System.Windows.Media.Geometry.Parse("F0 M8.3,1.5 A6.8,6.8 0 1 0 8.3,15.1 A6.8,6.8 0 1 0 8.3,1.5 M8.3,3.2 A5.1,5.1 0 1 0 8.3,13.4 A5.1,5.1 0 1 0 8.3,3.2 M13.7,12.45 L18.8,17.55 17.55,18.8 12.45,13.7 Z"),Size=15,Foreground=UiTheme.Muted };
        searchIcon.Margin=new Thickness(0,0,6,0);
        search.Children.Add(searchIcon);
        search.Children.Add(UiTheme.Caption("Search Recipes"));
        libraryTop.Children.Add(search);
        _recipeSearch.Margin=new Thickness(0,5,0,10);
        libraryTop.Children.Add(_recipeSearch);
        _recipeSearch.TextChanged+=(_,_)=>FilterRecipes();
        var create=new WrapPanel{Margin=new Thickness(0,0,0,6)};
        Add(create,"New Recipe","add_20_regular",()=>CreateRecipe(false),"SoftAction");
        Add(create,"Import…","arrow_import_20_regular",ImportRecipe);
        Add(create,"Refresh","arrow_clockwise_20_regular",()=>RefreshRecipes(),"Subtle",false,true);
        libraryTop.Children.Add(create);
        DockPanel.SetDock(libraryTop,Dock.Top);
        library.Children.Add(libraryTop);
        library.Children.Add(_recipes);
        columns.Children.Add(Card(library));
        var detail=new DockPanel();_recipeDetailPanel=detail;Grid.SetColumn(detail,2);columns.Children.Add(new ScrollViewer{Content=detail,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        Grid.SetColumn((UIElement)columns.Children[columns.Children.Count-1],2);
        var overview=new StackPanel();overview.Children.Add(_recipeBadge);overview.Children.Add(_recipeHeading);_recipeDetails.Margin=new Thickness(0,8,0,14);overview.Children.Add(_recipeDetails);
        var primary=new WrapPanel{Margin=new Thickness(0,0,0,8)};
        Add(primary,"Edit In Steps Editor","edit_20_regular",()=>OpenRecipe(false),"Primary");
        Add(primary,"Record New Recipe","record_20_regular",()=>CreateRecipe(true));
        var side=UiTheme.Command("Record Side Recipe","tab_add_20_regular",()=>{RecordSideRecipe=true;Close();});
        side.IsEnabled=_canRecordSideRecipe;
        side.ToolTip="Available while Studio is waiting for a missing target.";
        side.Margin=new Thickness(0,0,0,6);
        primary.Children.Add(side);
        overview.Children.Add(primary);
        overview.Children.Add(UiTheme.Caption("Recipe Name"));
        var settings=new Grid();settings.ColumnDefinitions.Add(new());settings.ColumnDefinitions.Add(new(){Width=GridLength.Auto});_recipeName.Margin=new Thickness(0,5,12,8);settings.Children.Add(_recipeName);_recipeEnabled.VerticalAlignment=VerticalAlignment.Center;Grid.SetColumn(_recipeEnabled,1);settings.Children.Add(_recipeEnabled);overview.Children.Add(settings);
        _recipeName.IsReadOnly=_busy;_recipeEnabled.IsEnabled=!_busy;
        var properties=new WrapPanel();
        _saveProperties=Add(properties,"Save Changes","save_20_regular",SaveRecipeProperties,"SoftAction");
        _makeDefault=Add(properties,"Set As Default","checkmark_circle_20_regular",SetDefaultRecipe);
        Add(properties,"Duplicate","copy_20_regular",DuplicateRecipe);
        _deleteRecipe=Add(properties,"Delete…","delete_20_regular",DeleteSelectedRecipe,"Danger");
        overview.Children.Add(properties);
        overview.Children.Add(new Border{Height=1,Background=UiTheme.Line,Margin=new Thickness(0,6,0,3)});
        _recipeMatching.Margin=new Thickness(0,8,0,6);_recipeMatching.IsEnabled=!_busy;
        _recipeMatching.Click+=(_,_)=>RecipeGuard(()=>
        {
            try
            {
                if(_busy)return;
                _catalog??=WorkflowDatabase.InitializeRecipes(_path);
                _catalog=WorkflowDatabase.SetRecipeMatching(_path,_catalog.Revision,_recipeMatching.IsChecked==true);
                RefreshRecipes();
            }
            finally { _recipeMatching.IsChecked=_catalog?.MatchingEnabled==true; }
        });
        overview.Children.Add(_recipeMatching);overview.Children.Add(UiTheme.Help("Use compatible recordings when the active recipe cannot find its target."));
        var overviewCard=Card(overview);overviewCard.Margin=new Thickness(0,0,0,14);DockPanel.SetDock(overviewCard,Dock.Top);detail.Children.Add(overviewCard);
        var history=new DockPanel();var historyTitle=new DockPanel();historyTitle.Children.Add(Section("Version History"));historyTitle.Children.Add(_versionCount);DockPanel.SetDock(historyTitle,Dock.Top);history.Children.Add(historyTitle);
        var historyActions=new WrapPanel{Margin=new Thickness(0,10,0,0)};
        _restoreRecording=Add(historyActions,"Restore Version…","history_20_regular",RestoreRecipeVersion,"SoftAction");
        Add(historyActions,"Export Version…","arrow_export_ltr_20_regular",ExportRecipeVersion,mutation:false);
        _newerRecipes=Add(historyActions,"Newer","arrow_left_20_regular",()=>LoadRecipeHistory(Math.Max(0,_historyOffset-HistoryPageSize)),"Subtle",false,true);
        _olderRecipes=Add(historyActions,"Older","arrow_right_20_regular",()=>LoadRecipeHistory(_historyOffset+HistoryPageSize),"Subtle",false,true);
        DockPanel.SetDock(historyActions,Dock.Bottom);
        history.Children.Add(historyActions);
        var historyColumns=new Grid();historyColumns.ColumnDefinitions.Add(new(){Width=new GridLength(205)});historyColumns.ColumnDefinitions.Add(new());_recipeVersions.Margin=new Thickness(0,0,12,0);historyColumns.Children.Add(_recipeVersions);Grid.SetColumn(_recipeComparison,1);historyColumns.Children.Add(_recipeComparison);history.Children.Add(historyColumns);var historyCard=Card(history);historyCard.Height=270;historyCard.VerticalAlignment=VerticalAlignment.Top;detail.Children.Add(historyCard);
        _recipes.SelectionChanged += (_, _) => RecipeGuard(SelectRecipe);
        _recipeVersions.SelectionChanged += (_, _) => RecipeGuard(CompareRecipeVersion);
        _recipeName.TextChanged += (_, _) => UpdateDraft();
        _recipeEnabled.Checked += (_, _) => UpdateDraft();
        _recipeEnabled.Unchecked += (_, _) => UpdateDraft();
        // WPF reloads the content on every tab change. Keep unsaved recipe edits
        // and the history selection when switching back from Workflow History.
        root.Loaded += (_, _) => { if (_catalog == null) RecipeGuard(() => RefreshRecipes()); };
        return root;
    }
    private void RecipeGuard(Action action) { try { action(); } catch (Exception ex) { _recipeStatus.Text = ex.Message; } }
    private void UpdateDraft()
    {
        if (_showingRecipe || SelectedRecipe is not { } recipe) return;
        var enabled = _recipeEnabled.IsChecked == true;
        var changed = _recipeName.Text != recipe.Name || enabled != recipe.Enabled;
        if (changed) _recipeDrafts[recipe.Id] = (_recipeName.Text, enabled);
        else _recipeDrafts.Remove(recipe.Id);
        _saveProperties.IsEnabled = !_busy && changed && !string.IsNullOrWhiteSpace(_recipeName.Text);
        _recipeBadge.Text = (recipe.SideRecipe ? "SIDE RECIPE" : "RECIPE")
            + (recipe.Id == _catalog?.DefaultRecipe ? "  /  DEFAULT" : "")
            + (recipe.Enabled ? "" : "  /  DISABLED") + (changed ? "  /  UNSAVED" : "");
    }
    private void RefreshRecipes(string? select = null)
    {
        var reveal = select != null;
        select ??= SelectedRecipe?.Id;
        _catalog = WorkflowDatabase.RecipeCatalogFor(_path);
        if (_catalog == null)
        {
            _recipes.ItemsSource = null;
            SelectRecipe();
            _recipeDetailPanel.IsEnabled=true; // Record New Recipe and the matching toggle can initialise the catalog.
            _libraryCount.Text="0 recipes";
            _recipeMatching.IsChecked=false;
            _recipeStatus.Text = "Create a recipe to add recipe storage. Your existing recording and history will be preserved as the original recipe.";
            return;
        }
        _recipeMatching.IsChecked = _catalog.MatchingEnabled;
        _recipes.ItemsSource = _catalog.Recipes;
        FilterRecipes();
        // Record New Recipe must open the newly created item even when its name
        // falls outside the active search. Ordinary refresh keeps the search.
        var selected=_catalog.Recipes.FirstOrDefault(r=>r.Id==select);
        if(reveal && selected!=null && !_recipes.Items.Contains(selected)) _recipeSearch.Clear();
        _recipes.SelectedItem = selected!=null && _recipes.Items.Contains(selected)
            ? selected : _recipes.Items.Cast<RecipeInfo>().FirstOrDefault();
        if(_recipes.SelectedItem is { } visible) _recipes.ScrollIntoView(visible);
        else SelectRecipe();
        _recipeStatus.Text = "Default recipe: " + _catalog.Recipes.Single(r => r.Id == _catalog.DefaultRecipe).Name;
    }
    private void SelectRecipe()
    {
        _historyOffset = 0;
        _saveProperties.IsEnabled=_deleteRecipe.IsEnabled=_makeDefault.IsEnabled=_restoreRecording.IsEnabled=false;
        if (SelectedRecipe is not { } recipe) {
            _olderRecipes.IsEnabled=_newerRecipes.IsEnabled=false;
            _recipeDetailPanel.IsEnabled=false;_recipeHeading.Text="Select A Recipe";_recipeBadge.Text="";_recipeDetails.Text="Choose a recording from the library to review its history.";
            _recipeName.Clear();_recipeEnabled.IsChecked=false;_recipeEnabled.IsEnabled=false;
            _recipeVersions.ItemsSource=null;_recipeComparison.Clear();_versionCount.Text="";return;
        }
        _recipeDetailPanel.IsEnabled=true;
        _recipeHeading.Text=recipe.Name;
        var isDefault=recipe.Id==_catalog?.DefaultRecipe;
        _makeDefault.IsEnabled=!_busy && !isDefault && !recipe.SideRecipe;
        _deleteRecipe.IsEnabled=_recipeEnabled.IsEnabled=!_busy && !isDefault;
        _showingRecipe=true;
        try
        {
            var hasDraft=_recipeDrafts.TryGetValue(recipe.Id,out var draft);
            _recipeName.Text=hasDraft ? draft.Name : recipe.Name;
            _recipeEnabled.IsChecked=isDefault || (hasDraft ? draft.Enabled : recipe.Enabled);
        }
        finally { _showingRecipe=false; }
        UpdateDraft();
        _recipeDetails.Text = $"Version {recipe.Version} · {recipe.Steps} {(recipe.Steps==1?"step":"steps")} · {recipe.Runs} {(recipe.Runs==1?"run":"runs")} · {recipe.Successes} successful\nLast success: {(recipe.LastSuccess?.ToLocalTime().ToString("g") ?? "Not recorded")}";
        LoadRecipeHistory();
    }
    private void LoadRecipeHistory(int offset=0)
    {
        if (SelectedRecipe is not { } recipe) return;
        // One extra metadata row distinguishes an exact multiple of 50 from a
        // page with more history. Avoid navigating onto an empty page.
        var rows=WorkflowDatabase.RecipeHistory(_path,recipe.Id,offset,HistoryPageSize+1);
        if(rows.Count==0 && offset>0) { LoadRecipeHistory(0); return; }
        _historyOffset=offset;
        _olderRecipes.IsEnabled=rows.Count>HistoryPageSize;
        _newerRecipes.IsEnabled=offset>0;
        _recipeVersions.ItemsSource=rows.Take(HistoryPageSize).ToList();
        _recipeVersions.SelectedIndex = 0;
        if(_recipeVersions.SelectedItem is { } top) _recipeVersions.ScrollIntoView(top);
        _versionCount.Text=_recipeVersions.Items.Count==1 ? "  ·  1 revision" : $"  ·  {_recipeVersions.Items.Count} revisions shown";
    }
    private void CompareRecipeVersion()
    {
        _restoreRecording.IsEnabled=false;
        if (SelectedRecipe is not { } recipe || _recipeVersions.SelectedItem is not RecipeVersionInfo version) { _recipeComparison.Clear(); return; }
        var heading=$"Version {version.Version} · {version.SavedAt.ToLocalTime():g} · {version.Steps} {(version.Steps==1?"step":"steps")}\n\n";
        _recipeComparison.Clear();
        // Verify the selected recording even for the latest version. Do not compare a
        // recording with itself or deserialize an unrelated original workflow twice.
        var recording=WorkflowDatabase.ReadRecipe(_path, recipe.Id, version.Id);
        if (version.Id == recipe.CurrentRevision)
        {
            _recipeComparison.Text = heading + "No workflow changes.";
            return;
        }
        var old = new AutoWeaver.Models.Workflow();
        var current = new AutoWeaver.Models.Workflow { Id=old.Id };
        recording.ApplyTo(old);
        WorkflowDatabase.ReadRecipe(_path, recipe.Id, recipe.CurrentRevision).ApplyTo(current);
        _recipeComparison.Text = heading + WorkflowHistory.Compare(old, current);
        _restoreRecording.IsEnabled=!_busy;
    }
    private void CreateRecipe(bool record)
    {
        if (_busy) return;
        _catalog ??= WorkflowDatabase.InitializeRecipes(_path);
        var name = string.IsNullOrWhiteSpace(_recipeName.Text) ? "New Recipe" : _recipeName.Text.Trim() + " — new";
        var before = _catalog.Recipes.Select(r => r.Id).ToHashSet();
        _catalog = WorkflowDatabase.AddRecipe(_path, _catalog.Revision, name, new RecipeRecording { StartUrl = WorkflowStore.ReadFile(_path).StartUrl });
        var id = _catalog.Recipes.Single(r => !before.Contains(r.Id)).Id;
        RefreshRecipes(id);
        if (record) OpenRecipe(true);
    }
    private void ImportRecipe()
    {
        if (_busy) return;
        var dialog = new OpenFileDialog { Filter = "Workflow files (*.awflow;*.json)|*.awflow;*.json|All files (*.*)|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        var imported = WorkflowAccess.Open(this, dialog.FileName);
        if (imported == null) return;
        _catalog ??= WorkflowDatabase.InitializeRecipes(_path);
        var existing = _catalog.Recipes.Select(r => r.Id).ToHashSet();
        _catalog = WorkflowDatabase.ImportRecipeFromFile(_path, _catalog.Revision, dialog.FileName);
        RefreshRecipes(_catalog.Recipes.Single(r => !existing.Contains(r.Id)).Id);
        _recipeStatus.Text = "Imported the workflow's current default recording as an independent recipe. The source file is unchanged.";
    }
    private void DuplicateRecipe()
    {
        if (_busy || SelectedRecipe is not { } recipe || _catalog == null) return;
        var before = _catalog.Recipes.Select(r => r.Id).ToHashSet();
        _catalog = WorkflowDatabase.AddRecipe(_path, _catalog.Revision, recipe.Name + " — copy", WorkflowDatabase.ReadRecipe(_path, recipe.Id, recipe.CurrentRevision));
        RefreshRecipes(_catalog.Recipes.Single(r => !before.Contains(r.Id)).Id);
    }
    private void OpenRecipe(bool record)
    {
        if (_busy || SelectedRecipe is not { } recipe) return;
        EditRecipeId = recipe.Id; RecordRecipe = record; Close();
    }
    private void SaveRecipeProperties()
    {
        if (_busy || SelectedRecipe is not { } recipe || _catalog == null) return;
        _catalog = WorkflowDatabase.ConfigureRecipe(_path, _catalog.Revision, recipe.Id, _recipeName.Text, _recipeEnabled.IsChecked == true);
        _recipeDrafts.Remove(recipe.Id);
        RefreshRecipes(recipe.Id);
    }
    private void SetDefaultRecipe()
    {
        if (_busy || SelectedRecipe is not { } recipe || _catalog == null) return;
        _catalog = WorkflowDatabase.ConfigureRecipe(_path, _catalog.Revision, recipe.Id, recipe.Name, true, true); RefreshRecipes(recipe.Id);
    }
    private void DeleteSelectedRecipe()
    {
        if (_busy || SelectedRecipe is not { } recipe || _catalog == null) return;
        if (UiDialog.Show(this, $"Delete '{recipe.Name}' and all its saved versions?", "Delete recipe", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _catalog = WorkflowDatabase.DeleteRecipe(_path, _catalog.Revision, recipe.Id);
        _recipeDrafts.Remove(recipe.Id);
        RefreshRecipes();
    }
    private void RestoreRecipeVersion()
    {
        if (_busy || SelectedRecipe is not { } recipe || _recipeVersions.SelectedItem is not RecipeVersionInfo version || _catalog == null) return;
        if (UiDialog.Show(this, "Restore this recording as a new version? Existing versions will remain in history.", "Restore recipe", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _catalog = WorkflowDatabase.SaveRecipe(_path, _catalog.Revision, recipe.Id, recipe.CurrentRevision, new(), version.Id); RefreshRecipes(recipe.Id);
    }
    private void ExportRecipeVersion()
    {
        if (SelectedRecipe is not { } recipe || _recipeVersions.SelectedItem is not RecipeVersionInfo version) return;
        var dialog = new SaveFileDialog { Filter = "AutoWeaver workflow (*.awflow)|*.awflow", DefaultExt = ".awflow", AddExtension = true, FileName = "Recipe-v" + version.Version + ".awflow" };
        if (dialog.ShowDialog(this) != true) return;
        if (Path.GetFullPath(dialog.FileName).Equals(Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Choose a separate file.");
        var flow = WorkflowStore.ReadFile(_path); WorkflowDatabase.ReadRecipe(_path, recipe.Id, version.Id).ApplyTo(flow);
        flow.Id = Guid.NewGuid().ToString("N"); flow.FilePath = null; flow.StorageRevisions.Clear();
        new WorkflowStore().SaveAs(flow, dialog.FileName); _recipeStatus.Text = "Exported the selected recording as an independent workflow.";
    }
}

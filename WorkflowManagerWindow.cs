using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using AutoWeaver.Models;
using AutoWeaver.Services;
namespace AutoWeaver;
public sealed partial class WorkflowManagerWindow : Window
{
    private readonly string _path;private readonly Action<Workflow> _restored;private readonly bool _busy;
    private readonly ListBox _versions=new(){SelectionMode=SelectionMode.Extended};private readonly TextBox _changes=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private IReadOnlyList<WorkflowHistoryRow> _history = [];
    private Workflow? _currentDocument;
    private Button _deleteSelected = null!, _keepCurrent = null!, _rollback = null!, _export = null!;
    private readonly TextBox _steps=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly TextBlock _status=UiTheme.Help("");
    public WorkflowManagerWindow(Workflow workflow,Action<Workflow> restored,bool busy=false,bool canRecordSideRecipe=false)
    {
        _path=workflow.FilePath!;_restored=restored;_busy=busy;_canRecordSideRecipe=canRecordSideRecipe;
        SetResourceReference(StyleProperty,typeof(Window));Title="Workflow Manager";Width=1000;Height=680;MinWidth=760;MinHeight=480;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(5,10,5,0) };
        var header = new DockPanel { Margin = new Thickness(0,0,0,12) };
        var security = new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Center };
        var encrypt=UiTheme.Command("Encrypt / Change Password…","lock_closed_20_regular",Encrypt,"SoftAction");
        encrypt.IsEnabled=!busy;
        var forget=UiTheme.Command("Forget Saved Keys","shield_lock_20_regular",()=>{WorkflowKeys.Forget(_path);_status.Text="Saved and session keys removed. Close and reopen the workflow to lock the editor.";});
        forget.IsEnabled=!busy && WorkflowKeys.IsEncrypted(_path);
        forget.Margin=new Thickness(0);
        security.Children.Add(encrypt);
        security.Children.Add(forget);
        DockPanel.SetDock(security,Dock.Right);
        header.Children.Add(security);
        var status = new StackPanel { Margin = new Thickness(0,0,10,0) };
        status.Children.Add(Section("Saved Versions"));
        _status.Margin = new Thickness(0);
        status.Children.Add(_status);
        header.Children.Add(status);
        DockPanel.SetDock(header,Dock.Top);
        root.Children.Add(header);

        _rollback=UiTheme.Command("Roll Back To Selected","history_20_regular",Restore,"Primary");
        _rollback.ToolTip=busy?"Stop the current run or recording before rolling back.":"Restore this version as a new current version.";
        _export=UiTheme.Command("Export Selected…","arrow_export_ltr_20_regular",Export);
        _deleteSelected=UiTheme.Command("Delete Selected Versions…","delete_20_regular",()=>DeleteVersions(false),"Danger");
        _keepCurrent=UiTheme.Command("Keep Current Only…","broom_20_regular",()=>DeleteVersions(true),"Danger");
        var bottom = new DockPanel { Margin = new Thickness(0,10,0,0) };
        var close=UiTheme.Button("Close",Close);
        close.MinWidth=78; close.Margin=new Thickness(0,0,0,4);
        DockPanel.SetDock(close,Dock.Right);
        bottom.Children.Add(close);
        var actions=new WrapPanel();
        foreach(var button in new[]{_rollback,_export,_deleteSelected,_keepCurrent})
        {
            button.Margin=new Thickness(0,0,6,4);
            actions.Children.Add(button);
        }
        bottom.Children.Add(actions);
        DockPanel.SetDock(bottom,Dock.Bottom);
        root.Children.Add(bottom);

        var columns=new Grid();
        columns.ColumnDefinitions.Add(new(){Width=new GridLength(290)});
        columns.ColumnDefinitions.Add(new());
        var list=new DockPanel();
        var tools=new DockPanel { Margin = new Thickness(0,0,0,10) };
        var refresh=UiTheme.Command("Refresh","arrow_clockwise_20_regular",Refresh,"Subtle",true);
        refresh.Margin=new Thickness(6,0,0,0);
        DockPanel.SetDock(refresh,Dock.Right);
        tools.Children.Add(refresh);
        tools.Children.Add(UiTheme.Caption("Use Ctrl or Shift to select versions. The current version is protected."));
        DockPanel.SetDock(tools,Dock.Top);
        list.Children.Add(tools);
        list.Children.Add(_versions);
        columns.Children.Add(Card(list));
        var tabs=new TabControl();
        tabs.Items.Add(new TabItem{Header="Changes",Content=_changes});
        tabs.Items.Add(new TabItem{Header="Steps",Content=_steps});
        StyleTabs(tabs,"list_20_regular","text_bullet_list_ltr_20_regular");
        var reviewCard=Card(tabs);
        reviewCard.Margin=new Thickness(14,0,0,0);
        Grid.SetColumn(reviewCard,1);
        columns.Children.Add(reviewCard);
        root.Children.Add(columns);
        var sections = new TabControl();
        sections.Items.Add(new TabItem { Header = "Workflow History", Content = root });
        sections.Items.Add(new TabItem { Header = "Recipes", Content = BuildRecipes() });
        ApplyManagerDesign(sections);
        _versions.SelectionChanged+=(_,_)=>UpdateSelection();Refresh();
    }
    private void Refresh()
    {
        try
        {
            (_currentDocument,_history)=WorkflowDatabase.HistoryIndex(_path);
            _versions.ItemsSource=_history;
            _status.Text=WorkflowKeys.IsEncrypted(_path)?"Encrypted workflow · all versions protected":"Unencrypted workflow";
            _versions.SelectedIndex=0;
        }
        catch(Exception ex)
        {
            _history=[];
            _currentDocument=null;
            _versions.ItemsSource=null;
            UpdateSelection();
            _status.Text=ex.Message;
        }
    }
    private void UpdateSelection()
    {
        var selected=_versions.SelectedItems.Cast<WorkflowHistoryRow>().ToArray();
        _rollback.IsEnabled=!_busy && selected.Length==1 && !selected[0].Current;
        _export.IsEnabled=selected.Length==1;
        _deleteSelected.IsEnabled=!_busy && selected.Any(v=>!v.Current);
        _keepCurrent.IsEnabled=!_busy && _history.Any(v=>!v.Current);
        if(selected.Length!=1)
        {
            _changes.Text=selected.Length==0?"Select a saved version.":$"{selected.Length} versions selected; {selected.Count(v=>!v.Current)} older versions can be deleted. The current version is protected.";
            _steps.Clear();return;
        }
        var version=selected[0];
        try
        {
            var current=_currentDocument ?? throw new InvalidOperationException("Refresh the workflow history.");
            var document=version.Current ? current : WorkflowDatabase.ReadHistorySelection(_path,_history[0].Id,version.Id);
            _changes.Text=WorkflowHistory.Compare(document,current);
            _steps.Text=string.Join("\n\n",document.Steps.Select((step,index)=>(index+1)+". "+step.Label+" · "+step.Kind+(step.Enabled?"":" · disabled")+"\nTarget: "+step.Selector+"\nValue: "+step.Value));
        }
        catch(Exception ex)
        {
            _changes.Clear();
            _steps.Clear();
            _rollback.IsEnabled=_export.IsEnabled=false;
            _status.Text=ex.Message;
        }
    }
    private void DeleteVersions(bool keepCurrentOnly)
    {
        if(_busy || _history.FirstOrDefault(v=>v.Current) is not { } current)return;
        var selected=(keepCurrentOnly?_history:_versions.SelectedItems.Cast<WorkflowHistoryRow>()).Where(v=>!v.Current).ToArray();
        if(selected.Length==0)return;
        var message=$"Delete {selected.Length} saved version(s) from this workflow?\n\nThe current workflow will not change. Deleted versions will no longer be available here for rollback or export. Existing recovery copies and exported files are not changed.";
        if(UiDialog.Show(this,message,keepCurrentOnly?"Keep current version only":"Delete saved versions",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        try
        {
            var count=WorkflowDatabase.DeleteHistory(_path,current.Id,selected.Select(v=>v.Id));
            Refresh();_status.Text=$"Deleted {count} saved version(s). The current workflow is unchanged.";
        }
        catch(Exception ex){_status.Text=ex.Message;}
    }
    private void Restore()
    {
        if(_busy || _versions.SelectedItems.Count!=1 || _versions.SelectedItem is not WorkflowHistoryRow selected || selected.Current)return;
        if(UiDialog.Show(this,"Restore the selected version? The current version remains in history.","Roll back workflow",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        try
        {
            var restored=WorkflowDatabase.PrepareHistoryRestore(_path,_history[0].Id,selected.Id);
            new WorkflowStore().Save(restored);
            _restored(restored);
            Refresh();
        }
        catch(Exception ex){_status.Text=ex.Message;}
    }
    private void Export()
    {
        if(_versions.SelectedItems.Count!=1 || _versions.SelectedItem is not WorkflowHistoryRow selected)return;
        var dialog=new SaveFileDialog{Filter="AutoWeaver workflow (*.awflow)|*.awflow",DefaultExt=".awflow",AddExtension=true,FileName=Path.GetFileNameWithoutExtension(_path)+"-version.awflow"};if(dialog.ShowDialog(this)!=true)return;
        if(Path.GetFullPath(dialog.FileName).Equals(Path.GetFullPath(_path),StringComparison.OrdinalIgnoreCase)){_status.Text="Choose a separate file.";return;}
        try{var copy=WorkflowDatabase.ReadHistorySelection(_path,_history[0].Id,selected.Id);copy.Id=Guid.NewGuid().ToString("N");copy.EncryptionIdentity=WorkflowStore.ReadFile(_path).EncryptionIdentity;new WorkflowStore().SaveAs(copy,dialog.FileName);_status.Text="Exported selected version"+(copy.EncryptionIdentity!=null?" with the same encryption password.":".");}catch(Exception ex){_status.Text=ex.Message;}
    }
    private void Encrypt()
    {
        if(_busy)return;var prompt=new WorkflowPasswordWindow(true){Owner=this};if(prompt.ShowDialog()!=true)return;
        try{WorkflowDatabase.Encrypt(_path,prompt.Password,prompt.SaveKey);_restored(WorkflowStore.ReadFile(_path));Refresh();}catch(Exception ex){_status.Text=ex.Message;}
    }
}

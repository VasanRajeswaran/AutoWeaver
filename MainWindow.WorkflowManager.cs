using System.Windows;
using AutoWeaver.Services;
namespace AutoWeaver;
public partial class MainWindow
{
    private async void WorkflowManager_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if(_workflow.FilePath==null || _dirty && !_running && !_engine.IsRecording)
            {
                if(_running || _engine.IsRecording){UiDialog.Show(this,"Save changes after stopping playback or recording, then open Workflow Manager.","Workflow manager");return;}
                Save_Click(sender,e);if(_workflow.FilePath==null || _dirty)return;
            }
            if(WorkflowAccess.Open(this,_workflow.FilePath)==null)return;
            var priorRecipe = _workflow.RecipeEdit?.RecipeId;
            var manager = new WorkflowManagerWindow(_workflow,flow=>{SetWorkflow(flow);RefreshLibrary();_dirty=false;},_running || _engine.IsRecording, _engine.RepairPhase == RepairPhase.AwaitingAcknowledgement){Owner=this};
            manager.ShowDialog();
            if (manager.RecordSideRecipe && PrepareRepairResume()) await _engine.AcknowledgeSideRecipeAsync();
            if (!_running && !_engine.IsRecording)
            {
                var path = _workflow.FilePath!;
                var catalog = WorkflowDatabase.RecipeCatalogFor(path);
                var selected = manager.EditRecipeId ?? priorRecipe;
                SetWorkflow(selected != null && catalog?.Recipes.Any(r => r.Id == selected) == true
                    ? WorkflowDatabase.OpenRecipeEditor(path, selected) : WorkflowStore.ReadFile(path));
                _dirty = false; RefreshLibrary();
                if (_workflow.RecipeEdit is { } edit) Log("Editing recipe: " + edit.RecipeName + ". The default recipe is unchanged.");
                if (manager.RecordRecipe) await BeginRecordingAsync(append: true);
            }
        }
        catch(Exception ex){UiDialog.Show(this,ex.Message,"Workflow manager");}
    }
}

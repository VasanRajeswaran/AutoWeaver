using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Recipes;
namespace AutoWeaver;
public sealed partial class WorkflowManagerWindow
{
    internal static async Task CheckDesignAsync(string report)
    {
        if(!TestIsolation.Active)throw new InvalidOperationException("Isolation required");
        File.WriteAllText(report,"");
        void Check(string name,bool ok){File.AppendAllText(report,(ok?"PASS ":"FAIL ")+name+"\n");if(!ok)throw new InvalidOperationException(name);}
        var path=Path.Combine(TestIsolation.Root!,"Operations workflow.awflow");
        var flow=new Workflow{Name="Operations workflow",StartUrl="https://example.test"};flow.Steps.Add(new(){Kind="wait",Value="1000",Label="Wait for content"});new WorkflowStore().SaveAs(flow,path);
        var cat=WorkflowDatabase.InitializeRecipes(path);
        cat=WorkflowDatabase.AddRecipe(path,cat.Revision,"Alternate account journey",RecipeRecording.Capture(flow));
        var repair=RecipeRecording.Capture(flow);repair.SideRecipe=true;repair.EntrySignature=new string('A',64);cat=WorkflowDatabase.AddRecipe(path,cat.Revision,"Account verification · conditional section",repair);
        var window=new WorkflowManagerWindow(WorkflowStore.ReadFile(path),_=>{}){ShowActivated=false,ShowInTaskbar=false,Left=-15000,Top=-15000,WindowStartupLocation=WindowStartupLocation.Manual};
        window.Show();
        try {
            var tabs=((DockPanel)window.Content).Children.OfType<TabControl>().Single();tabs.SelectedIndex=1;
            await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);window.UpdateLayout();
            Check("recipe library loads all recordings",window._recipes.Items.Count==3);
            Check("default recipe has a visible badge",window._recipeBadge.Text.Contains("DEFAULT"));
            Check("default cannot be deleted, disabled or made default again",
                !window._makeDefault.IsEnabled && !window._deleteRecipe.IsEnabled && !window._recipeEnabled.IsEnabled);
            Check("current recording cannot be restored over itself",!window._restoreRecording.IsEnabled);
            window._recipeSearch.Text="conditional";
            Check("search filters side recipes",window._recipes.Items.Count==1);
            window._recipes.SelectedIndex=0;
            Check("side recipe detail and version history load",window._recipeBadge.Text.Contains("SIDE RECIPE")&&window._recipeVersions.Items.Count>0);
            Check("side recipes can be enabled but cannot be defaults", window._recipeEnabled.IsEnabled && !window._makeDefault.IsEnabled);
            window._recipeSearch.Text="no matching recipe";
            Check("empty search clears stale recipe details",window._recipes.SelectedItem==null&&!window._recipeDetailPanel.IsEnabled&&window._recipeComparison.Text.Length==0);
            window._recipeSearch.Clear();window._recipes.SelectedIndex=0;
            foreach(var size in new[]{(1160d,900d),(880d,680d)}) {
                window.Width=size.Item1;window.Height=size.Item2;
                await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);window.UpdateLayout();
                Check("history has usable height at "+size.Item1,window._recipeVersions.ActualHeight>=80&&window._recipeComparison.ActualHeight>=80);
                var bitmap=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(window);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var file=File.Create(Path.Combine(AppContext.BaseDirectory,$"workflow-manager-{size.Item1}.png"));encoder.Save(file);
            }
            tabs.SelectedIndex=0;await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            window.Width=1160;window.Height=900;await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);window.UpdateLayout();
            var historyImage=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);historyImage.Render(window);var historyEncoder=new PngBitmapEncoder();historyEncoder.Frames.Add(BitmapFrame.Create(historyImage));using(var output=File.Create(Path.Combine(AppContext.BaseDirectory,"workflow-manager-history.png")))historyEncoder.Save(output);
            Check("workflow history remains available",window._versions.Items.Count>0);
            Check("layout does not mutate the recipe catalog",WorkflowDatabase.RecipeCatalogFor(path)!.Revision==cat.Revision);
            tabs.SelectedIndex=1;
            await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            window._recipeSearch.Text="conditional";
            window._recipes.SelectedIndex=0;
            window._recipeName.Text="Uncommitted name";
            tabs.SelectedIndex=0;
            await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            tabs.SelectedIndex=1;
            await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            Check("returning to the recipe tab preserves a draft and selection",window._recipeName.Text=="Uncommitted name" && window.SelectedRecipe?.SideRecipe==true);
            window._recipeEnabled.IsChecked=false;
            window._recipeSearch.Text="no results";window._recipeSearch.Text="conditional";
            window._recipes.SelectedIndex=0;
            Check("filtering and reselecting retains unsaved settings", window._recipeName.Text=="Uncommitted name" && window._recipeEnabled.IsChecked==false);
            window.RefreshRecipes();
            Check("refreshing keeps the draft without writing it",window._recipeName.Text=="Uncommitted name" && window.SelectedRecipe?.Name!="Uncommitted name");
            Check("unsaved settings are visible",window._recipeBadge.Text.Contains("UNSAVED") && window._saveProperties.IsEnabled);
            window._recipeName.Text=window.SelectedRecipe!.Name;
            window._recipeEnabled.IsChecked=true;
            Check("reverting settings clears unsaved badge",!window._recipeBadge.Text.Contains("UNSAVED") && !window._saveProperties.IsEnabled);
            window._recipeName.Text="Separate";
            window.CreateRecipe(false);
            Check("a new recipe is selected even outside a filter",window.SelectedRecipe?.Name=="Separate — new" && window._recipeSearch.Text.Length==0);
            var fresh=window.SelectedRecipe!.Id;
            cat=window._catalog!;
            for(int i=2;i<=51;i++)
            {
                var rec=RecipeRecording.Capture(flow);
                rec.Steps[0].Label="Revision "+i;
                cat=WorkflowDatabase.SaveRecipe(path,cat.Revision,fresh,cat.Recipes.Single(r=>r.Id==fresh).CurrentRevision,rec);
                if(i==50)
                {
                    window.RefreshRecipes(fresh);
                    Check("exactly 50 versions cannot page into an empty list",window._recipeVersions.Items.Count==50&&!window._olderRecipes.IsEnabled&&!window._newerRecipes.IsEnabled);
                }
            }
            window.RefreshRecipes(fresh);
            Check("51 versions enable the older page",window._olderRecipes.IsEnabled&&!window._newerRecipes.IsEnabled);
            window._recipeVersions.SelectedIndex=1;
            Check("earlier recording remains restorable",window._restoreRecording.IsEnabled);
            Check("revision comparison includes the actual edit",window._recipeComparison.Text.Contains("Revision 50")&&window._recipeComparison.Text.Contains("Revision 51"));
            window._olderRecipes.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Check("last history page can return but cannot advance",window._recipeVersions.Items.Count==1&&window._newerRecipes.IsEnabled&&!window._olderRecipes.IsEnabled);
            window._newerRecipes.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Check("newer restores current revision",window._recipeVersions.SelectedItem is RecipeVersionInfo {Version:51} && window._recipeComparison.Text.Contains("No workflow changes."));
            window._recipeSearch.Text="conditional";
            window.RefreshRecipes();
            Check("ordinary refresh selects a visible match",window._recipes.Items.Count==1&&window.SelectedRecipe?.SideRecipe==true);
            var historyPath=Path.Combine(TestIsolation.Root!,"History comparison.awflow");
            var example=new Workflow{Steps=new(Enumerable.Range(1,300).Select(i=>new WorkflowStep{Kind="wait",Label="Wait "+i,DelayMs=100}))};
            var store=new WorkflowStore();
            store.SaveAs(example,historyPath);
            for(int i=1;i<50;i++) { example.Steps[0].Label="Edit "+i;store.Save(example); }
            var start=System.Diagnostics.Stopwatch.StartNew();
            var bytes=GC.GetAllocatedBytesForCurrentThread();
            var baseline=WorkflowDatabase.History(historyPath);
            var eagerBytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
            var eagerTime=start.ElapsedMilliseconds;
            start.Restart();bytes=GC.GetAllocatedBytesForCurrentThread();
            var index=WorkflowDatabase.HistoryIndex(historyPath);
            var indexBytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
            File.AppendAllText(report,$"METRIC 50 versions x 300 steps: full {eagerBytes} bytes / {eagerTime} ms, index {indexBytes} bytes / {start.ElapsedMilliseconds} ms.\n");
            Check("history index reduces allocations and preserves order",indexBytes<eagerBytes && index.Rows.Select(r=>r.Id).SequenceEqual(baseline.Select(v=>v.Id)));
            var review=new WorkflowManagerWindow(example,_=>{}){ShowInTaskbar=false,ShowActivated=false,Left=-18000,Top=-18000,WindowStartupLocation=WindowStartupLocation.Manual};
            try
            {
                review.Show();await review.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                review._versions.SelectedIndex=49;
                Check("the oldest version is displayed on demand",review._steps.Text.Contains("Wait 1") && review._changes.Text.Contains("Edit 49") && review._rollback.IsEnabled);
                review._versions.SelectedIndex=0;
                example.Steps[0].Label="Later edit";store.Save(example);
                review._versions.SelectedIndex=48;
                Check("a stale version clears the preview and disables rollback and export",!review._rollback.IsEnabled && !review._export.IsEnabled && review._steps.Text.Length==0 && review._changes.Text.Length==0);
                review.Refresh();
                Check("refresh shows later work without mutating the history",review._versions.Items.Count==51 && review._steps.Text.Contains("Later edit"));
            }
            finally {review.Close();}
            File.AppendAllText(report,"ALL PASSED\n");
        } finally {window.Close();}
    }
}

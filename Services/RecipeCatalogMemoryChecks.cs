using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver.Services;

internal static partial class WorkflowDatabase
{
    // Fixture creation uses one transaction, not thousands of UI operations.
    // Reads below exercise the production catalog, history and run-pinning paths.
    internal static void CheckCatalogMemory(string report)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Isolation required.");
        File.WriteAllText(report,"SQLite catalog: 5,000 recipes, 12 steps each, 100 historical versions; local fixture only.\n");
        void Check(string name,bool ok) { File.AppendAllText(report,(ok?"PASS ":"FAIL ")+name+"\n");if(!ok)throw new InvalidOperationException(name); }
        var path=Path.Combine(TestIsolation.Root!,"catalog-memory.awflow");
        var flow=new Workflow {StartUrl="https://fixture.invalid/",Steps=new(Enumerable.Range(0,12).Select(i=>new WorkflowStep {
            Kind="fill",Selector="#detail"+i,Url="https://fixture.invalid/",Value="original",Hints=new(){Tag="input",Role="textbox",Label="Detail "+i},Page=new(){Id="page"}}))};
        new WorkflowStore(Path.Combine(TestIsolation.Root!,"library")).SaveAs(flow,path);
        var catalog=InitializeRecipes(path);var build=Stopwatch.StartNew();
        using(var db=Connect(path))using(var tx=db.BeginTransaction()) {
            for(var i=0;i<5000;i++) {
                var id=i==0?catalog.OriginalRecipe:"fixture-"+i;
                if(i!=0) {Exec(db,tx,"INSERT INTO recipes(id,name,enabled) VALUES($p0,$p1,1)",id,"Recipe "+i);CommitRecipe(db,tx,id,RecipeRecording.Capture(flow),DateTimeOffset.UtcNow.ToString("O"));}
                if(i>0 && i<=100) {var historical=RecipeRecording.Capture(flow);historical.Steps[0].Value="revision two";CommitRecipe(db,tx,id,historical,DateTimeOffset.UtcNow.ToString("O"));}
            }
            Exec(db,tx,"UPDATE recipe_settings SET matching=1");tx.Commit();
        }
        File.AppendAllText(report,$"Fixture created in {build.Elapsed.TotalSeconds:F2}s; database bytes {new FileInfo(path).Length}\n");
        Check("Catalog lists all 5,000 recipes with distinct IDs",RecipeCatalogFor(path) is {Recipes.Count:5000} all && all.Recipes.Select(r=>r.Id).Distinct().Count()==5000);
        Check("History paging returns current then original recording",RecipeHistory(path,"fixture-1",0,1).Single().Version==2 && RecipeHistory(path,"fixture-1",1,1).Single().Version==1);
        for(var iteration=0;iteration<12;iteration++) {
            var watch=Stopwatch.StartNew();var allocated=GC.GetTotalAllocatedBytes();
            var includeHistory=iteration%2==1;
            var reference=ReadCatalogMemoryFixture(path,includeHistory,includeHistory?5100:5000);
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
            using var process=Process.GetCurrentProcess();
            Check($"Load {iteration+1}: released manifest is collectible",!reference.IsAlive);
            File.AppendAllText(report,JsonSerializer.Serialize(new {iteration=iteration+1,includeHistory,seconds=watch.Elapsed.TotalSeconds,allocated=GC.GetTotalAllocatedBytes()-allocated,managed=GC.GetTotalMemory(false),privateBytes=process.PrivateMemorySize64,handles=process.HandleCount,threads=process.Threads.Count})+"\n");
        }
        catalog=RecipeCatalogFor(path)!;SetRecipeMatching(path,catalog.Revision,false);
        Check("Matching disabled pins only the default even when history is requested",PinRecipes(path,true) is {Versions.Count:1});
        Check("Repeated reads preserve the catalog and its historical versions",RecipeCatalogFor(path)!.Recipes.Count==5000 && RecipeHistory(path,"fixture-1").Count==2);
        File.AppendAllText(report,"ALL PASSED\n");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ReadCatalogMemoryFixture(string path,bool includeHistory,int expected)
    {
        var manifest=PinRecipes(path,includeHistory) ?? throw new InvalidOperationException("Missing manifest");
        if(manifest.Versions.Count!=expected || manifest.Versions.Count(v=>v.Latest)!=5000 || manifest.Versions.Any(v=>v.Recording.Steps.Count!=12)
            || manifest.Versions.Select(v=>v.RevisionId).Distinct().Count()!=expected)
            throw new InvalidOperationException("Pinned catalog lost, duplicated or expanded the wrong recordings");
        return new WeakReference(manifest);
    }
}

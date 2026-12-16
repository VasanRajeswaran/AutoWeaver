using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using AutoWeaver.Models;
using Microsoft.Data.Sqlite;
namespace AutoWeaver.Services;
internal static class RecipeDurabilityChecks
{
    internal static void Run(string root, Action<string,bool> check)
    {
        if(!TestIsolation.Active)throw new InvalidOperationException("Isolation required.");
        var store=new WorkflowStore(Path.Combine(root,"durability-library"));
        string Create(string name) {var path=Path.Combine(root,name+".awflow");store.SaveAs(new Workflow {Steps=new(){new(){Kind="wait",Value="original"}}},path);return path;}
        foreach(var migration in new[]{false,true}) foreach(var after in new[]{false,true}) {
            var path=Create($"crash-{migration}-{after}");
            if(!migration)WorkflowDatabase.InitializeRecipes(path);
            var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
            start.ArgumentList.Add("--awflow-crash-check");start.ArgumentList.Add(path);
            if(migration)start.ArgumentList.Add("--migration");if(after)start.ArgumentList.Add("--after-commit");
            using(var child=Process.Start(start)!) {
                if(!child.WaitForExit(30000)){child.Kill(entireProcessTree:true);throw new TimeoutException("Storage crash fixture did not reach barrier.");}
                check($"{(migration?"Migration":"Save")} {(after?"after":"before")} commit barrier reached",child.ExitCode==(after?88:87));
            }
            var saved=WorkflowStore.ReadFile(path);var catalog=WorkflowDatabase.RecipeCatalogFor(path);
            check($"{(migration?"Migration":"Save")} crash retains consistent application state", saved.Steps.Single().Value==(!migration&&after?"99":"original") && (migration ? (catalog!=null)==after : catalog!=null));
            catalog??=WorkflowDatabase.InitializeRecipes(path);
            check("Subsequent migration/save remains usable after crash",WorkflowDatabase.RecipeCatalogFor(path)!.Revision==catalog.Revision);
        }
        var concurrent=Create("Concurrent"); var initial=WorkflowDatabase.InitializeRecipes(concurrent);
        var a=WorkflowStore.ReadFile(concurrent);var b=WorkflowStore.ReadFile(concurrent);
        a.Steps[0].Value="writer A";b.Steps[0].Value="writer B";
        using(var gate=new Barrier(2)) {
            Task<bool> Save(Workflow flow)=>Task.Run(()=>{if(!gate.SignalAndWait(TimeSpan.FromSeconds(10)))throw new TimeoutException("Writer barrier");try{WorkflowDatabase.Write(concurrent,flow);return true;}catch(IOException){return false;}});
            var writers=new[]{Save(a),Save(b)};Task.WaitAll(writers);
            check("Concurrent editors commit exactly one revision and refuse the stale write",writers.Count(t=>t.Result)==1 && WorkflowDatabase.RecipeHistory(concurrent,initial.OriginalRecipe).Count==2);
        }
        var committed=WorkflowStore.ReadFile(concurrent).Steps[0].Value;
        var next=WorkflowStore.ReadFile(concurrent);next.Steps[0].Value="next committed";
        using(var reached=new ManualResetEventSlim()) using(var release=new ManualResetEventSlim()) {
            WorkflowDatabase.BeforeCommitForTests=()=>{reached.Set();if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("Reader barrier");};
            var writer=Task.Run(()=>WorkflowDatabase.Write(concurrent,next));
            try {
                if(!reached.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("Writer barrier not reached");
                check("Reader sees previous complete projection during uncommitted writer",WorkflowStore.ReadFile(concurrent).Steps[0].Value==committed);
            } finally {release.Set();writer.GetAwaiter().GetResult();WorkflowDatabase.BeforeCommitForTests=null;}
        }
        check("Reader sees new projection after commit",WorkflowStore.ReadFile(concurrent).Steps[0].Value=="next committed");

        foreach(var fault in new[]{"disk-full","write-failure"}) {
            WorkflowDatabase.BeforeCommitForTests=()=>{if(fault=="disk-full")throw new SqliteException("Injected SQLITE_FULL",13);throw new IOException("Injected write failure");};
            var refused=false;
            try {var edit=WorkflowStore.ReadFile(concurrent);edit.Steps[0].Value="must rollback";WorkflowDatabase.Write(concurrent,edit);}catch(IOException){refused=true;}finally{WorkflowDatabase.BeforeCommitForTests=null;}
            check(fault+" is reported and preserves committed data",refused&&WorkflowStore.ReadFile(concurrent).Steps[0].Value=="next committed");
        }
        File.SetAttributes(concurrent,File.GetAttributes(concurrent)|FileAttributes.ReadOnly);
        var denied=false;
        try {var edit=WorkflowStore.ReadFile(concurrent);edit.Steps[0].Value="denied";WorkflowDatabase.Write(concurrent,edit);}catch(IOException){denied=true;}finally{File.SetAttributes(concurrent,File.GetAttributes(concurrent)&~FileAttributes.ReadOnly);}
        check("Read-only database denies writes without losing the last save",denied&&WorkflowStore.ReadFile(concurrent).Steps[0].Value=="next committed");
        var info=new FileInfo(concurrent);var originalAcl=info.GetAccessControl();var deniedAcl=info.GetAccessControl();
        using(var user=WindowsIdentity.GetCurrent())deniedAcl.AddAccessRule(new FileSystemAccessRule(user.User!,FileSystemRights.Write,AccessControlType.Deny));
        denied=false;
        try {
            info.SetAccessControl(deniedAcl);
            var edit=WorkflowStore.ReadFile(concurrent);edit.Steps[0].Value="ACL denied";WorkflowDatabase.Write(concurrent,edit);
        }catch(IOException){denied=true;}catch(UnauthorizedAccessException){denied=true;}finally{info.SetAccessControl(originalAcl);}
        check("Actual file ACL denies database writes without losing committed data",denied&&WorkflowStore.ReadFile(concurrent).Steps[0].Value=="next committed");

    }
}

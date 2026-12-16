using System.IO;
using System.Text;
using AutoWeaver.Models;
namespace AutoWeaver.Services;
internal static class WorkflowManagerChecks
{
    internal static void Run(string report)
    {
        if(!TestIsolation.Active)throw new InvalidOperationException("Isolation required");File.WriteAllText(report,"");
        void Check(string name,bool ok){File.AppendAllText(report,(ok?"PASS ":"FAIL ")+name+"\n");if(!ok)throw new Exception(name);}
        bool Locked(Action action){try{action();return false;}catch(WorkflowLockedException){return true;}}
        // Match production's shared header reads: SQLCipher/Windows may still hold a read/write handle.
        byte[] ReadShared(string file)
        {
            using var source=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var bytes=new MemoryStream();source.CopyTo(bytes);return bytes.ToArray();
        }
        var root=Path.Combine(TestIsolation.Root!,"manager");Directory.CreateDirectory(root);var store=new WorkflowStore(Path.Combine(root,"library"));var path=Path.Combine(root,"Private.awflow");
        const string password="Fixture password 2026 !";const string secret="CONFIDENTIAL-WORKFLOW-CONTENT";
        var flow=new Workflow {Name="Private",Steps=new(){new(){Kind="fill",Selector="#local",Value=secret}}};store.SaveAs(flow,path);
        for(int i=0;i<14;i++){flow.Steps[0].Value=secret+i;store.Save(flow);}
        var history=WorkflowDatabase.History(path);Check("more than ten versions retained",history.Count==15);
        var index=WorkflowDatabase.HistoryIndex(path);
        Check("History index has the same order, dates and step counts as full history", index.Rows.Select(r=>(r.Id,r.Current,r.SavedAt,r.StepCount))
            .SequenceEqual(history.Select(r=>(r.Id,r.Current,r.SavedAt,r.Document.Steps.Count))));
        var staleRollback=WorkflowDatabase.PrepareHistoryRestore(path,index.Rows[0].Id,index.Rows[^1].Id);
        Check("Selected version retains the correct text and identity",staleRollback.Steps[0].Value==secret && staleRollback.Id==flow.Id);
        flow.Groups.Add(new StepGroup {Name="Fixture group"});store.Save(flow);
        bool Refused(Action a){try{a();return false;}catch(IOException){return true;}}
        Check("Rollback refuses a change made before confirmation",Refused(()=>WorkflowDatabase.PrepareHistoryRestore(path,index.Rows[0].Id,index.Rows[^1].Id)));
        Check("Rollback refuses a change between preview and commit",Refused(()=>store.Save(staleRollback)) && WorkflowStore.ReadFile(path).Groups.Count==1);
        var count=WorkflowDatabase.History(path).Count;flow.Groups[0].Collapsed=true;store.SaveViewState(flow);Check("view-state update does not create version",WorkflowDatabase.History(path).Count==count);
        Check("version comparison identifies changed field",WorkflowHistory.Compare(history.Last().Document,flow).Contains("Value"));
        var originalOrder=new Workflow {Steps=new(Enumerable.Range(1,500).Select(i=>new WorkflowStep {Label="Step "+i,Kind="wait"}))};
        var movedOrder=WorkflowStore.Snapshot(originalOrder);movedOrder.Steps.Move(499,0);
        var difference=WorkflowHistory.Compare(originalOrder,movedOrder);
        Check("large history comparison preserves movement positions",difference.Contains("Moved step: Step 500 (500 → 1)")&&difference.Contains("Moved step: Step 1 (1 → 2)")&&!difference.Contains("Added step:")&&!difference.Contains("Removed step:"));
        var rollback=WorkflowStore.Snapshot(history.Last().Document);rollback.FilePath=path;rollback.Id=flow.Id;foreach(var p in flow.StorageRevisions)rollback.StorageRevisions[p.Key]=p.Value;store.Save(rollback);
        Check("rollback preserves later revisions",WorkflowDatabase.History(path).Count==17 && WorkflowStore.ReadFile(path).Steps[0].Value==secret);
        WorkflowDatabase.Encrypt(path,password,false);
        Check("workflow encryption creates no recovery sidecar",WorkflowKeys.IsEncrypted(path)&&!File.Exists(path+".previous.awflow")&&!Encoding.UTF8.GetString(ReadShared(path)).Contains(secret));
        var wrong=false;try{WorkflowDatabase.Unlock(path,"wrong password",false);}catch(InvalidDataException){wrong=true;}Check("wrong password rejected",wrong);
        Check("all history survives encryption",WorkflowDatabase.History(path).Count==17);
        using(WorkflowKeys.Unattended(null)) Check("unattended run refuses session-only key",Locked(()=>WorkflowStore.ReadFile(path)));
        WorkflowKeys.ClearSessionForTests();Check("unsaved key absent after session ends",Locked(()=>WorkflowStore.ReadFile(path)));
        Check("locked library entry remains visible",store.LoadAll().Single().IsLocked);
        flow=WorkflowDatabase.Unlock(path,password,true);WorkflowKeys.ClearSessionForTests();Check("protected local key unlocks without session cache",WorkflowStore.ReadFile(path).Steps[0].Value==secret);
        flow.Steps[0].Value=secret+" saved encrypted";store.Save(flow);
        Check("encrypted save and embedded history readable without sidecar",WorkflowStore.ReadFile(path).Steps[0].Value.EndsWith("encrypted")&&WorkflowDatabase.Recover(path).Steps[0].Value==secret&&!File.Exists(path+".previous.awflow"));
        var attempted=WorkflowStore.ReadFile(path);attempted.Steps[0].Value="uncommitted value";WorkflowDatabase.BeforeCommitForTests=()=>throw new IOException("fixture interrupted write");
        try{store.Save(attempted);}catch(IOException){}finally{WorkflowDatabase.BeforeCommitForTests=null;}
        Check("interrupted encrypted save retains previous complete content",WorkflowStore.ReadFile(path).Steps[0].Value==flow.Steps[0].Value);
        var export=WorkflowStore.Snapshot(flow);export.Id=Guid.NewGuid().ToString("N");var target=Path.Combine(root,"Export.awflow");store.SaveAs(export,target);
        Check("export remains encrypted",WorkflowKeys.IsEncrypted(target)&&WorkflowDatabase.Unlock(target,password,false).Steps[0].Value==flow.Steps[0].Value);
        var replacedPath=Path.Combine(root,"Replaced.awflow");
        var unrelated=new Workflow {Steps=new(){new(){Kind="wait",Value="42"}}};
        store.SaveAs(unrelated,replacedPath);
        WorkflowDatabase.InitializeRecipes(replacedPath);
        var encryptedCopy=WorkflowStore.Snapshot(flow);
        encryptedCopy.Id=Guid.NewGuid().ToString("N");
        var originalBytes=File.ReadAllBytes(replacedPath);
        WorkflowDatabase.BeforeCommitForTests=()=>throw new IOException("fixture interrupted overwrite");
        try{store.SaveAs(encryptedCopy,replacedPath);}catch(IOException){}finally{WorkflowDatabase.BeforeCommitForTests=null;}
        Check("an interrupted replacement preserves the entire destination",File.ReadAllBytes(replacedPath).SequenceEqual(originalBytes));
        store.SaveAs(encryptedCopy,replacedPath);
        Check("encrypted export over a plain destination stays encrypted",WorkflowKeys.IsEncrypted(replacedPath)
            && !Encoding.UTF8.GetString(ReadShared(replacedPath)).Contains(secret)
            && WorkflowDatabase.Unlock(replacedPath,password,false).Steps[0].Value==flow.Steps[0].Value);
        Check("replacement never inherits another document's recipes or revisions",
            WorkflowDatabase.RecipeCatalogFor(replacedPath)==null && WorkflowDatabase.History(replacedPath).Count==1);
        store.Delete(encryptedCopy);
        var leak=false;try{store.Export(flow,Path.Combine(root,"Export.json"));}catch(InvalidDataException){leak=true;}Check("plain JSON export refused for encrypted workflow",leak);
        WorkflowKeys.Forget(path);WorkflowDatabase.Unlock(path,password,true,"schedule-one");
        using(WorkflowKeys.Unattended("schedule-one")) Check("schedule-specific key available to that schedule",WorkflowStore.ReadFile(path).Id==flow.Id);
        using(WorkflowKeys.Unattended("other-schedule")) Check("schedule key cannot authorize another schedule",Locked(()=>WorkflowStore.ReadFile(path)));
        using(WorkflowKeys.Unattended(null)) Check("schedule key does not authorize a fresh manual run",Locked(()=>WorkflowStore.ReadFile(path)));
        var queue=new BackgroundJobStore(Path.Combine(root,"queue"));var schedule=new WorkflowSchedule{WorkflowId=flow.Id,Enabled=false};
        WorkflowDatabase.Unlock(path,password,true,schedule.Id);queue.SaveSchedule(new(){Workflow=flow},schedule);
        Check("encrypted schedule saved with separate key",queue.GetSchedules().Count==1);
        using(var state=System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(queue.RootDirectory,"queue.json"))))
        {
            var requestId=state.RootElement.GetProperty("Schedules")[0].GetProperty("RequestId").GetString()!;
            WorkflowKeys.ClearSessionForTests();Check("queued schedule reload uses its protected credential",queue.ReadRequest(requestId).Workflow.Id==flow.Id);
            var start=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
            start.ArgumentList.Add("--workflow-key-worker-check");start.ArgumentList.Add(queue.RootDirectory);start.ArgumentList.Add(requestId);
            using var child=System.Diagnostics.Process.Start(start)!;if(!child.WaitForExit(30000)){child.Kill();throw new Exception("Worker credential check timed out");}
            Check("separate worker process decrypts scheduled workflow",child.ExitCode==0);
        }
        using(WorkflowKeys.Unattended(schedule.Id)) Check("native crypto settings use strong defaults",WorkflowDatabase.CipherSettings(path).Contains("256000") && WorkflowDatabase.CipherSettings(path).Contains("SHA512"));
        WorkflowKeys.Forget(path);
        var locked=store.LoadAll().Single(w=>w.Id==flow.Id);Check("saved-key removal leaves workflow locked",locked.IsLocked);
        queue.SaveSchedule(new(){Workflow=locked},schedule);Check("turning off a locked schedule needs no password",!queue.GetSchedules().Single().Enabled);
        WorkflowDatabase.Unlock(path,password,false);
        var tampered=Path.Combine(root,"Tampered.awflow");File.Copy(path,tampered);var bytes=File.ReadAllBytes(tampered);bytes[4096+100]^=1;File.WriteAllBytes(tampered,bytes);
        var corrupt=false;try{WorkflowDatabase.Unlock(tampered,password,false);}catch(InvalidDataException){corrupt=true;}Check("tampered encrypted database rejected",corrupt);
        void CheckDeletion(string targetPath, string label)
        {
            var original=WorkflowStore.ReadFile(targetPath);
            var before=WorkflowDatabase.History(targetPath);
            var current=before.Single(v=>v.Current);
            var list=WorkflowDatabase.HistoryIndex(targetPath);
            Check(label+": selected historical version is verified on demand", list.Rows.Count==before.Count &&
                WorkflowDatabase.ReadHistorySelection(targetPath,current.Id,list.Rows[^1].Id).Steps[0].Value==before[^1].Document.Steps[0].Value);
            var old=before.Where(v=>!v.Current).Take(2).ToArray();
            var refused=false;
            try{WorkflowDatabase.DeleteHistory(targetPath,current.Id,[old[0].Id,current.Id]);}catch(InvalidOperationException){refused=true;}
            Check(label+": current-version deletion rejected atomically",refused&&WorkflowDatabase.History(targetPath).Count==before.Count);
            refused=false;
            try{WorkflowDatabase.DeleteHistory(targetPath,current.Id,[old[0].Id,"missing"]);}catch(IOException){refused=true;}
            Check(label+": stale selection rejected without partial deletion",refused&&WorkflowDatabase.History(targetPath).Count==before.Count);
            WorkflowDatabase.BeforeCommitForTests=()=>throw new IOException("interrupted history deletion");
            try{WorkflowDatabase.DeleteHistory(targetPath,current.Id,old.Select(v=>v.Id));}catch(IOException){}finally{WorkflowDatabase.BeforeCommitForTests=null;}
            Check(label+": interrupted deletion rolls back",WorkflowDatabase.History(targetPath).Count==before.Count);
            var deleted=WorkflowDatabase.DeleteHistory(targetPath,current.Id,old.Select(v=>v.Id).Concat([old[0].Id]));
            Check(label+": a pruned historical selection can no longer be restored",Refused(()=>WorkflowDatabase.PrepareHistoryRestore(targetPath,current.Id,old[0].Id)));
            var remaining=WorkflowDatabase.History(targetPath);
            Check(label+": multiple selected versions deleted once",deleted==2&&remaining.Count==before.Count-2&&remaining.All(v=>old.All(o=>o.Id!=v.Id)));
            Check(label+": current content and save revision preserved",WorkflowHistory.Content(WorkflowStore.ReadFile(targetPath))==WorkflowHistory.Content(original)&&remaining.Single(v=>v.Current).Id==current.Id);
            original.Steps[0].Value+=" newer save";store.Save(original);
            refused=false;
            try{WorkflowDatabase.DeleteHistory(targetPath,current.Id,[remaining.Last().Id]);}catch(IOException){refused=true;}
            Check(label+": concurrent workflow save refuses stale deletion",refused);
            remaining=WorkflowDatabase.History(targetPath);
            WorkflowDatabase.DeleteHistory(targetPath,remaining.Single(v=>v.Current).Id,remaining.Where(v=>!v.Current).Select(v=>v.Id));
            Check(label+": keep current only retains a readable workflow",WorkflowDatabase.History(targetPath).Count==1&&WorkflowStore.ReadFile(targetPath).Steps[0].Value==original.Steps[0].Value);
            original.Steps[0].Value+=" after pruning";store.Save(original);
            Check(label+": saving after pruning creates only new history",WorkflowDatabase.History(targetPath).Count==2);
        }
        CheckDeletion(path,"Encrypted history");
        Check("history deletion preserves encryption",WorkflowKeys.IsEncrypted(path)&&!Encoding.UTF8.GetString(ReadShared(path)).Contains(secret));
        var plain=new Workflow {Steps=new(){new(){Kind="fill",Selector="#test",Value="initial"}}};
        var plainPath=Path.Combine(root,"Plain history.awflow");store.SaveAs(plain,plainPath);
        for(var i=0;i<4;i++){plain.Steps[0].Value="version "+i;store.Save(plain);}
        CheckDeletion(plainPath,"Plain history");
        File.AppendAllText(report,"ALL PASSED\n");
    }
}


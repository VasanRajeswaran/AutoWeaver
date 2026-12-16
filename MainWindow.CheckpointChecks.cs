using System.IO;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver;

public partial class MainWindow
{
    private static async Task CheckRestartPlaybackAsync(RecipeFixtureSite site, string root, WorkflowStore store,
        Action<string> write, CancellationToken ct)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Test isolation required.");
        site.NestedPage = true;
        var failures = 0;
        void Check(string name, bool passed)
        {
            write((passed ? "PASS " : "FAIL ") + name);
            if (!passed) failures++;
        }
        Workflow Example() => new()
        {
            Name = "Restart boundary", StartUrl = site.Url + "prefix", ExecutionMode = "background", Headless = true,
            Steps = new()
            {
                new() { Kind="click", Selector="#outer", Label="Already done", DelayMs=0, TimeoutMs=3000, Url=site.Url+"prefix" },
                new() { Kind="navigate", Url=site.Url+"resume", DelayMs=0, Label="Continue here" },
                new() { Kind="assertText", Selector="#outer", Value="Open folder", DelayMs=0, TimeoutMs=3000 }
            }
        };
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();
        var settings = new BackgroundBrowserOptions
        {
            ProxyServer=gateway.ProxyUri,Headless=true,ProfileDirectory=Path.Combine(root,"resume-profile"),
            ArtifactsDirectory=Path.Combine(root,"resume-artifacts")
        };
        var runner = new PlaywrightWorkflowRunner();
        IReadOnlyList<JobStepResult> rows = [];
        runner.RecipeReportForTests = report => rows = report;
        foreach (var attempt in new[]{"first","reused"})
        {
            var workflow = Example();
            site.PrefixVisits = site.ResumeVisits = 0;
            await runner.RunAsync(workflow,new(){ResumeAtStepId=workflow.Steps[1].Id},settings,ct);
            Check(attempt + " resume never requests the previous starting page",site.PrefixVisits==0);
            Check(attempt + " resume skips exactly the completed prefix",rows.Count==3 && rows[0].Status=="Skipped" &&
                rows[1].Status=="Passed" && rows[2].Status=="Passed" && site.ResumeVisits==1);
        }
        foreach (var mode in new[]{"missing","disabled","wrong kind","navigation wait"})
        {
            var workflow = Example();
            var id=workflow.Steps[1].Id;
            if (mode=="missing") id=Guid.NewGuid().ToString("N");
            if (mode=="disabled") workflow.Steps[1].Enabled=false;
            if (mode=="wrong kind") id=workflow.Steps[2].Id;
            if (mode=="navigation wait") workflow.Steps[1].Value="checkpoint";
            site.PrefixVisits = site.ResumeVisits = 0;
            var stopped=false;
            try { await new PlaywrightWorkflowRunner().RunAsync(workflow,new(){ResumeAtStepId=id},settings,ct); }
            catch(Exception ex) when (!ct.IsCancellationRequested)
            { stopped=ex.Message.Contains("checkpoint",StringComparison.OrdinalIgnoreCase); }
            Check(mode+" checkpoint refused before navigation",stopped && site.PrefixVisits==0 && site.ResumeVisits==0);
        }
        var nested = Example();
        var nest = new StepNest { Mode=StepNests.RotateMode };
        nested.Nests.Add(nest);
        nested.Steps.Last().NestId=nest.Id;
        nested.Steps.Add(new(){Kind="assertText",Selector="#outer",Value="Open folder",NestId=nest.Id,DelayMs=0,TimeoutMs=3000});
        var resume=new ReplayOptions { ResumeAtStepId=nested.Steps[1].Id };
        var rejected=false;
        try { RunCheckpoints.ValidateStart(nested,resume); } catch(InvalidDataException) { rejected=true; }
        Check("missing nest decision blocks resume",rejected);
        resume.ResumeNestChoices=new(){[nest.Id]=nested.Steps.Last().Id};
        runner.NestChooser=(_,_,_)=>throw new Exception("Repeat rotation at restart.");
        await runner.RunAsync(nested,resume,settings,ct);
        Check("preserves the picked nest member without a second rotation",
            rows.Any(r=>r.Number==4 && r.Status=="Passed") && rows.Any(r=>r.Number==3 && r.Status=="Not chosen"));
        var locked=Path.Combine(root,"locked.json");
        rejected=false;
        using (File.Create(locked))
        {
            try { RunCheckpoints.InvalidateBeforeAction(locked); } catch(InvalidOperationException) { rejected=true; }
        }
        Check("a locked checkpoint blocks the next potentially committing action",rejected);
        RunCheckpoints.InvalidateBeforeAction(locked);
        foreach(var mode in new[]{"valid","cancelled","deleted","changed","edited after enqueue","encrypted","foreign","expired",
            "default","adaptive","recipe change","wrong index","worker stop","pause after enqueue","pause requested","paused"})
        {
            var folder = Path.Combine(root,"restart-"+mode);
            Directory.CreateDirectory(folder);
            var queue = new BackgroundJobStore(Path.Combine(folder,"queue"));
            var file = Path.Combine(folder,"Restart.awflow");
            var w = Example(); store.SaveAs(w,file);
            if(mode is "default" or "adaptive" or "recipe change")
            {
                var catalog=WorkflowDatabase.InitializeRecipes(file);
                WorkflowDatabase.SetRecipeMatching(file,catalog.Revision,mode=="adaptive");
            }
            var now=DateTimeOffset.Now;
            var schedule=new WorkflowSchedule {WorkflowId=w.Id,WorkflowName=w.Name,Enabled=true,RunsPerDay=1,StartTime="00:00",EndTime="23:59"};
            if(mode=="encrypted")
            {
                var password=Guid.NewGuid().ToString("N");
                WorkflowDatabase.Encrypt(file,password,false);
                w=WorkflowDatabase.Unlock(file,password,true,schedule.Id);
                WorkflowKeys.ClearSessionForTests();
            }
            new RandomDailyScheduler().EnsurePlan(schedule,now); schedule.Slots.Single().DueAt=now.AddSeconds(1);
            queue.SaveSchedule(new(){ Workflow=w,AutoRotateIdentity=false,AllowDirectConnection=true },schedule,now);
            queue.BeginWorker(Environment.ProcessId,now);
            var job=queue.ClaimNext(now.AddSeconds(2)) ?? throw new Exception("No due fixture job.");
            var request=queue.ReadRequest(job.RequestId);
            using (WorkflowKeys.Unattended(schedule.Id))
                RecipeRunPreparation.Prepare(request.Workflow,request.Options);
            var path=Path.Combine(RunCheckpoints.FolderFor(queue.RootDirectory),job.Id+".json");
            var origin=mode=="foreign"?Path.Combine(Path.GetDirectoryName(path)!,Guid.NewGuid().ToString("N")+".json"):path;
            RunCheckpoints.Save(origin,request,request.Workflow.Steps[1],mode=="wrong index"?2:1,new Dictionary<string,string>(),null);
            if(mode=="adaptive") Check("adaptive runs never store a straight restart",!File.Exists(path));
            if(mode=="recipe change") WorkflowDatabase.SetRecipeMatching(file,WorkflowDatabase.InitializeRecipes(file).Revision,true);
            if(mode=="worker stop") { queue.RequestStop(); queue.PrepareStart(); }
            if(mode is "paused" or "pause requested")
            {
                if(!queue.PauseJob(job.Id)) throw new Exception("Pause rejected.");
                if(mode=="paused") queue.MarkPaused(job.Id,true,now.AddSeconds(3),TimeSpan.FromMinutes(5));
            }
            if(mode=="foreign") File.Copy(origin,path);
            if(mode=="cancelled") queue.Cancel(job.Id);
            if(mode=="deleted") File.Delete(file);
            void ChangeFile()
            {
                var edit=WorkflowStore.ReadFile(file);
                edit.Steps[1].Url=site.Url+"changed"; store.Save(edit);
            }
            if(mode=="changed") ChangeFile();
            queue.BeginWorker(Environment.ProcessId,now.AddSeconds(4));
            var retryTime=mode=="expired"?now.AddHours(2):now.AddSeconds(4);
            foreach (var note in RunCheckpoints.ResumeInterrupted(queue,retryTime)) write("INFO "+mode+" "+note);
            RunCheckpoints.ResumeInterrupted(queue,retryTime);
            var pending=queue.GetJobs().Where(j=>j.Status==BackgroundJobStatus.Pending).ToList();
            if(mode is "valid" or "encrypted" or "edited after enqueue" or "default" or "pause after enqueue")
            {
                Check(mode+" restart queued exactly once",pending.Count==1);
                if(pending.Count!=1) continue;
                if(mode=="pause after enqueue")
                {
                    queue.PauseSchedule(w.Id);
                    Check("manual pause blocks an already queued continuation",queue.ClaimNext(retryTime)==null);
                    continue;
                }
                if(mode=="edited after enqueue") ChangeFile();
                try
                {
                    var claimed=queue.ClaimNext(retryTime);
                    Check(mode+" continuation claims only the interrupted slot",claimed?.Id==pending[0].Id &&
                        claimed.ScheduleId==schedule.Id && claimed.RestartOfJobId==job.Id &&
                        queue.GetScheduleById(schedule.Id) is { Enabled:false, NeedsReview:true });
                    var next=queue.ReadRequest(pending[0].RequestId);
                    Check(mode+" preserves the original source and checkpoint",mode!="edited after enqueue" &&
                        next.Workflow.FilePath==file && next.Options.ResumeAtStepId==w.Steps[1].Id);
                }
                catch(InvalidDataException) { Check(mode+" edited source refused",mode=="edited after enqueue"); }
            }
            else Check(mode+" cannot enqueue a resumed job",pending.Count==0);
        }
        if(failures>0) throw new Exception(failures + " restart safety failures.");
    }
}

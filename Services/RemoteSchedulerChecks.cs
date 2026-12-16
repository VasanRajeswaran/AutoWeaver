using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoWeaver.Models;
namespace AutoWeaver.Services;
internal static class RemoteSchedulerChecks
{
    internal static async Task RunAsync(string report)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Test isolation required");
        File.WriteAllText(report, "");
        void Check(string name, bool ok) { File.AppendAllText(report, (ok ? "PASS " : "FAIL ") + name + "\n"); if (!ok) throw new Exception(name); }
        var root = Path.Combine(TestIsolation.Root!, "remote-fixture");
        var files = new WorkflowStore(Path.Combine(root,"library")); var queue = new BackgroundJobStore(Path.Combine(root,"queue"));
        var flow = new Workflow { Name = "Local fixture", Steps = new() { new() { Kind="wait", Value="1" } } };
        files.SaveAs(flow, Path.Combine(root,"Fixture.awflow"));
        var schedule = new WorkflowSchedule { WorkflowId=flow.Id, Enabled=false, Recurrence="weekly", Weekdays=[DayOfWeek.Monday],
            Days=[new() { Day=DayOfWeek.Monday, RunsMin=1, RunsMax=2 }], AddVariableDelay=true, MinimumRuntimeMinutes=3, MaximumRuntimeMinutes=8, ErrorTimeoutMinutes=17, ReserveMinutes=9 };
        JsonObject Command(string op, string version) => new() { ["id"]=Guid.NewGuid().ToString("N"), ["agent_id"]="fixture", ["expires_at"]=DateTimeOffset.UtcNow.AddHours(1), ["operation"]=op, ["schedule_id"]=schedule.Id, ["expected_version"]=version, ["settings"]=RemoteScheduler.Config(schedule) };
        void Apply(JsonObject command, bool resume=false) => RemoteScheduler.Apply(queue, files, JsonSerializer.SerializeToElement(command), "fixture", resume);
        bool Reject(JsonObject command) { try { Apply(command); return false; } catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { return true; } }
        Apply(Command("upsert","missing"));
        var saved=queue.GetSchedules().Single();
        Check("create retains complete scheduler settings", RemoteScheduler.Version(saved)==RemoteScheduler.Version(schedule));
        schedule.IncludePreviousRecipeVersions = true;
        Apply(Command("upsert", RemoteScheduler.Version(saved)));
        saved = queue.GetSchedules().Single();
        Check("recipe history flag persists through remote scheduler", saved.IncludePreviousRecipeVersions);
        var legacy = Command("upsert", RemoteScheduler.Version(saved));
        legacy["settings"]!.AsObject().Remove("IncludePreviousRecipeVersions"); Apply(legacy);
        saved = queue.GetSchedules().Single();
        Check("older server preserves recipe history flag", saved.IncludePreviousRecipeVersions);
        var version=RemoteScheduler.Version(saved); schedule.ErrorTimeoutMinutes=19;
        Apply(Command("upsert",version));
        Check("update changes persisted queue settings", queue.GetSchedules().Single().ErrorTimeoutMinutes==19);
        Check("stale edit rejected",Reject(Command("upsert",version)));
        Apply(Command("upsert",version),true);
        Check("crash recovery recognizes applied edit",queue.GetSchedules().Count==1);
        var bad=Command("upsert",RemoteScheduler.Version(queue.GetSchedules().Single())); bad["settings"]!["Slots"]=new JsonArray();
        Check("remote runtime state injection rejected",Reject(bad));
        bad=Command("upsert",version); bad["settings"]!.AsObject().Remove("Days"); Check("partial settings rejected without resetting omitted options",Reject(bad));
        bad=Command("upsert",version); bad["agent_id"]="another-installation"; Check("wrong installation rejected",Reject(bad));
        bad=Command("upsert",version); bad["expires_at"]=DateTimeOffset.UtcNow.AddMinutes(-1); Check("expired command rejected",Reject(bad));
        var pause=Command("set_pause_limit",version); pause["minutes"]=45; pause["expected_minutes"]=30; Apply(pause);
        Check("global pause limit updated",queue.GetPauseLimit().TotalMinutes==45);
        Check("stale pause-limit edit rejected",Reject(pause));
        var request=new BackgroundExecutionRequest { Workflow=flow }; flow.Headless=true; flow.ExecutionMode="background";
        var job=queue.Enqueue(request); flow.Steps[0].Value="2"; files.Save(flow);
        var fresh=queue.ReadRequest(job.RequestId);
        Check("queued execution reloads source file and preserves headless mode",fresh.Workflow.Steps[0].Value=="2" && fresh.Workflow.Headless);
        var active=queue.ClaimNext(DateTimeOffset.UtcNow)!;
        var reportId=Guid.NewGuid().ToString("N");
        using(var registration=new RemoteRunControl(queue.RootDirectory,reportId,flow.Name,active.Id))
        {
            var snapshot=RemoteScheduler.ActiveRuns(queue).Single();
            Check("worker snapshot links queue ID to report job ID",snapshot.id==active.Id&&snapshot.report_job_id==reportId);
            queue.PauseJob(active.Id);queue.MarkPaused(active.Id,true,DateTimeOffset.UtcNow,queue.GetPauseLimit());
            Check("paused worker remains remotely stoppable",RemoteScheduler.ActiveRuns(queue).Single().status=="Paused");
            var stop=Command("stop_run",version);stop["job_id"]=reportId;Apply(stop);
            Check("stop by report job ID cancels the correct worker job",queue.GetJobs().Single(j=>j.Id==active.Id).CancelRequested);
            Apply(stop);Check("duplicate worker stop is safe",queue.GetJobs().Single(j=>j.Id==active.Id).CancelRequested);
            queue.Heartbeat(active.Id,DateTimeOffset.UtcNow,out var control);
            Check("worker heartbeat receives remote cancellation",control.Cancel);
        }
        queue.Complete(active.Id,BackgroundJobStatus.Cancelled,DateTimeOffset.UtcNow,"fixture stopped");
        using(var studioStop=new CancellationTokenSource())
        {
            var studioId=Guid.NewGuid().ToString("N");
            using(var registration=new RemoteRunControl(queue.RootDirectory,studioId,"Studio fixture",studioCancellation:studioStop))
            {
                Check("Studio run is advertised without a queue job",RemoteScheduler.ActiveRuns(queue).Any(r=>r.id==studioId&&r.execution_mode=="studio"&&r.can_stop&&!r.can_pause));
                var stop=Command("stop_run",version);stop["job_id"]=studioId;Apply(stop);
                for(var i=0;i<30&&!studioStop.IsCancellationRequested;i++)await Task.Delay(50);
                Check("remote Studio stop cancels its execution token",studioStop.IsCancellationRequested);
                Apply(stop);
            }
            var stale=Command("stop_run",version);stale["job_id"]=studioId;
            Check("finished Studio run is removed and stale stop refused",!RemoteScheduler.ActiveRuns(queue).Any(r=>r.id==studioId)&&Reject(stale));
        }
        File.Delete(flow.FilePath!); var unavailable=false;
        try {queue.ReadRequest(job.RequestId);} catch (IOException) {unavailable=true;}
        Check("deleted source cannot execute a cached workflow",unavailable);
        Check("stale deletion rejected",Reject(Command("delete",version)));
        Apply(Command("delete",RemoteScheduler.Version(queue.GetSchedules().Single())));
        Check("delete removes authoritative schedule",queue.GetSchedules().Count==0);
        await CheckHttpAsync(queue,Check);
        File.AppendAllText(report,"ALL PASSED\n");
    }

    private static async Task CheckHttpAsync(BackgroundJobStore queue, Action<string,bool> check)
    {
        var oldRoot=JobReporting.Root;var oldSuppressed=JobReporting.Suppressed;
        using var bind=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);bind.Start();
        var port=((System.Net.IPEndPoint)bind.LocalEndpoint).Port;bind.Stop();
        using var listener=new System.Net.HttpListener();listener.Prefixes.Add($"http://127.0.0.1:{port}/");listener.Start();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancelled=new CancellationTokenSource();
        using var unrelated=new CancellationTokenSource();
        var reportId=Guid.NewGuid().ToString("N");
        using var registration=new RemoteRunControl(queue.RootDirectory,reportId,"HTTP Studio fixture",studioCancellation:cancelled);
        using var other=new RemoteRunControl(queue.RootDirectory,Guid.NewGuid().ToString("N"),"Other Studio",studioCancellation:unrelated);
        var bodies=new List<JsonElement>();var authenticated=true;string? responseText=null;
        var commandId=Guid.NewGuid().ToString("N");
        var server=Task.Run(async()=>
        {
            for(var i=0;i<2;i++)
            {
                var context=await listener.GetContextAsync().WaitAsync(deadline.Token);
                authenticated &= context.Request.Headers["Authorization"]=="Bearer fixture-control-key" && context.Request.QueryString["action"]=="scheduler_sync";
                using var reader=new StreamReader(context.Request.InputStream);
                using var body=JsonDocument.Parse(await reader.ReadToEndAsync(deadline.Token));bodies.Add(body.RootElement.Clone());
                responseText ??= JsonSerializer.Serialize(new { commands=new[]{new {id=commandId, agent_id=body.RootElement.GetProperty("agent_id").GetString(), operation="stop_run", job_id=reportId, expires_at=DateTimeOffset.UtcNow.AddMinutes(1)}} });
                var bytes=System.Text.Encoding.UTF8.GetBytes(responseText);
                context.Response.ContentType="application/json";context.Response.ContentLength64=bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes,deadline.Token);context.Response.Close();
            }
        });
        try
        {
            JobReporting.Root=Path.Combine(TestIsolation.Root!,"remote-http-reporting");JobReporting.Suppressed=false;
            JobReporting.Save(true,$"http://127.0.0.1:{port}/api.php","fixture-control-key",JobReportSettings.NoRuns,false,false);
            RemoteScheduler.ResetTimerForChecks();await RemoteScheduler.TickAsync(queue,deadline.Token);
            for(var i=0;i<30&&!cancelled.IsCancellationRequested;i++)await Task.Delay(50,deadline.Token);
            registration.Dispose();other.Dispose();
            RemoteScheduler.ResetTimerForChecks();await RemoteScheduler.TickAsync(queue,deadline.Token);
            await server.WaitAsync(deadline.Token);
            check("HTTP sync authenticates and advertises Studio report IDs",authenticated&&bodies[0].GetProperty("active_runs").EnumerateArray().Any(r=>r.GetProperty("report_job_id").GetString()==reportId));
            check("HTTP stop cancels only the addressed run",cancelled.IsCancellationRequested&&!unrelated.IsCancellationRequested);
            check("stop works while schedule publishing is disabled",!bodies[0].GetProperty("scheduler_enabled").GetBoolean()&&bodies[0].GetProperty("schedules").GetArrayLength()==0);
            var result=bodies[1].GetProperty("results").EnumerateArray().Single(r=>r.GetProperty("id").GetString()==commandId);
            check("stop receipt is delivered after run exits and duplicate delivery is safe",result.GetProperty("status").GetString()=="applied"&&result.GetProperty("message").GetString()!.Contains("Stop requested")&&bodies[1].GetProperty("active_runs").GetArrayLength()==0);
        }
        finally
        {
            deadline.Cancel();listener.Stop();try{await server;}catch(OperationCanceledException){}catch(System.Net.HttpListenerException){}
            JobReporting.Root=oldRoot;JobReporting.Suppressed=oldSuppressed;RemoteScheduler.ResetTimerForChecks();
        }
    }
}

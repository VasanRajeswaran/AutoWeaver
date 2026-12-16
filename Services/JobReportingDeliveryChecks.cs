using System.Net;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

namespace AutoWeaver.Services;

internal static class JobReportingDeliveryChecks
{
    internal static async Task RunAsync(List<string> passed)
    {
        var oldRoot = JobReporting.Root; var oldSuppressed = JobReporting.Suppressed;
        var gate = (SemaphoreSlim)typeof(JobReporting).GetField("UploadGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using var bind = new TcpListener(IPAddress.Loopback, 0); bind.Start();
        var port = ((IPEndPoint)bind.LocalEndpoint).Port; bind.Stop();
        using var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var id = Guid.NewGuid().ToString("N"); var attempts = 0; var received = "";
        var stallResponse = false;
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync().WaitAsync(stop.Token);
                    using var reader = new StreamReader(context.Request.InputStream);
                    received = await reader.ReadToEndAsync(stop.Token);
                    if (stallResponse)
                    {
                        context.Response.StatusCode=200;context.Response.ContentLength64=1024;
                        await context.Response.OutputStream.WriteAsync(new byte[]{(byte)'{'},stop.Token);
                        await context.Response.OutputStream.FlushAsync(stop.Token);
                        await Task.Delay(Timeout.Infinite,stop.Token);
                    }
                    context.Response.StatusCode = ++attempts == 1 ? 503 : 200;
                    var bytes = Encoding.UTF8.GetBytes($"{{\"ok\":true,\"job_id\":\"{id}\"}}");
                    await context.Response.OutputStream.WriteAsync(bytes, stop.Token); context.Response.Close();
                }
            }
            catch (OperationCanceledException) { }
            catch (HttpListenerException) when (stop.IsCancellationRequested) { }
        });
        var held = false;
        try
        {
            JobReporting.Root = Path.Combine(TestIsolation.Root!, "report-delivery-check"); JobReporting.Suppressed = false;
            JobReporting.Save(true, $"http://127.0.0.1:{port}/api.php", "local-test-key", JobReportSettings.NoRuns, false, true);
            var settings = JobReporting.Begin("scheduled-headless")!;
            await gate.WaitAsync(stop.Token); held = true;
            var damaged = Path.Combine(JobReporting.Root,"broken-start.pending");
            await File.WriteAllBytesAsync(damaged,new byte[]{1,2,3,4},stop.Token);
            await JobReporting.CompleteAsync(settings, "Local delivery check", 1, DateTimeOffset.UtcNow.AddMinutes(-4), "success",
                () => Task.FromResult(Array.Empty<byte>()), metadata: new JobRunMetadata { Comments = "tracked-example", VpnProfile = "test-profile", UserAgent = "test-agent", Steps = [new(1, 2, "Fixture step", "click", "Passed") { RecipeId = "recipe-fixture", RecipeRevision = "revision-fixture", RecipeName = "Fixture recipe", StepId = "step-fixture" }] }, runId: id);
            var drain = JobReporting.DrainBeforeDisconnectAsync();
            await Task.Delay(100, stop.Token);
            if (drain.IsCompleted) throw new Exception("Completion flush did not wait for the busy uploader.");
            gate.Release(); held = false;
            await drain.WaitAsync(stop.Token);
            if (attempts < 2 || File.Exists(Path.Combine(JobReporting.Root, id + ".pending")) || !received.Contains("tracked-example") || !received.Contains("test-profile") || !received.Contains("finished_at") || !received.Contains("recipe-fixture") || !received.Contains("revision-fixture") || !received.Contains("step-fixture"))
                throw new Exception("Final metadata was not retried and acknowledged before disconnect.");
            passed.Add("Final reports wait for a busy uploader, retry HTTP 503, and deliver finish time, VPN and tracked API metadata before disconnect.");
            if(File.Exists(damaged)||Directory.GetFiles(JobReporting.Root,"broken-start.pending.unreadable-*").Length!=1)
                throw new Exception("Damaged queued report blocked delivery or was not preserved.");
            passed.Add("Unreadable queued report is preserved separately and cannot block healthy reports.");
            if (JobReporting.UploadPriority(id + ".pending") >= JobReporting.UploadPriority(id + "-step-test.pending")) throw new Exception("Completion report was not prioritized.");
            passed.Add("Completion metadata has priority over queued step screenshots.");
            JobReporting.CaptureTimeoutForChecks=TimeSpan.FromMilliseconds(50);
            await gate.WaitAsync(stop.Token);held=true;
            await JobReporting.CompleteAsync(settings with {ScreenshotsForThisRun=true},"Stalled capture",1,DateTimeOffset.UtcNow,"success",
                ()=>new TaskCompletionSource<byte[]>().Task,runId:id).WaitAsync(TimeSpan.FromSeconds(2));
            if(!File.Exists(Path.Combine(JobReporting.Root,id+".pending")))throw new Exception("Stalled screenshot prevented saving completion metadata.");
            passed.Add("A hung final screenshot cannot prevent saving the completion report.");
            await JobReporting.CaptureStepAsync(settings with {ScreenshotsForThisRun=true},id,"Stalled step capture",1,DateTimeOffset.UtcNow,1,"Wait","wait","after",
                ()=>new TaskCompletionSource<byte[]>().Task,stop.Token).WaitAsync(TimeSpan.FromSeconds(2));
            if(!Directory.GetFiles(JobReporting.Root,id+"-step-*.pending").Any())throw new Exception("Stalled step screenshot prevented saving step evidence.");
            passed.Add("A hung step screenshot is bounded and retains step evidence without an image.");
            gate.Release();held=false;
            await JobReporting.FlushAsync(wait:true,token:stop.Token);
            // Unlike HttpClient.Timeout with ResponseHeadersRead, the deadline must cover the response body too.
            await gate.WaitAsync(stop.Token);held=true;
            stallResponse=true;JobReporting.UploadTimeoutForChecks=TimeSpan.FromMilliseconds(200);
            await JobReporting.CompleteAsync(settings,"Stalled response",1,DateTimeOffset.UtcNow,"success",()=>Task.FromResult(Array.Empty<byte>()),runId:id);
            gate.Release();held=false;
            await JobReporting.FlushAsync(wait:true,token:stop.Token).WaitAsync(TimeSpan.FromSeconds(3));
            if(!File.Exists(Path.Combine(JobReporting.Root,id+".pending"))||!await gate.WaitAsync(TimeSpan.FromSeconds(1),stop.Token))
                throw new Exception("Stalled acknowledgement lost the report or held the uploader gate.");
            held=true;
            passed.Add("Stalled HTTP acknowledgement times out, retains the report and releases the uploader.");
        }
        finally
        {
            if (held) gate.Release();
            JobReporting.CaptureTimeoutForChecks=null;JobReporting.UploadTimeoutForChecks=null;
            stop.Cancel(); listener.Stop(); await server;
            JobReporting.Suppressed = oldSuppressed; JobReporting.Root = oldRoot;
        }
    }
}

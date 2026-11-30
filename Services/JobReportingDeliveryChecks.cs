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
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var id = Guid.NewGuid().ToString("N"); var attempts = 0; var received = "";
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync().WaitAsync(stop.Token);
                    using var reader = new StreamReader(context.Request.InputStream);
                    received = await reader.ReadToEndAsync(stop.Token);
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
            await JobReporting.CompleteAsync(settings, "Local delivery check", 1, DateTimeOffset.UtcNow.AddMinutes(-4), "success",
                () => Task.FromResult(Array.Empty<byte>()), metadata: new JobRunMetadata { Comments = "tracked-example", VpnProfile = "test-profile", UserAgent = "test-agent" }, runId: id);
            var drain = JobReporting.DrainBeforeDisconnectAsync();
            await Task.Delay(100, stop.Token);
            if (drain.IsCompleted) throw new Exception("Completion flush did not wait for the busy uploader.");
            gate.Release(); held = false;
            await drain.WaitAsync(stop.Token);
            if (attempts < 2 || File.Exists(Path.Combine(JobReporting.Root, id + ".pending")) || !received.Contains("tracked-example") || !received.Contains("test-profile") || !received.Contains("finished_at"))
                throw new Exception("Final metadata was not retried and acknowledged before disconnect.");
            passed.Add("Final reports wait for a busy uploader, retry HTTP 503, and deliver finish time, VPN and tracked API metadata before disconnect.");
            if (JobReporting.UploadPriority(id + ".pending") >= JobReporting.UploadPriority(id + "-step-test.pending")) throw new Exception("Completion report was not prioritized.");
            passed.Add("Completion metadata has priority over queued step screenshots.");
        }
        finally
        {
            if (held) gate.Release();
            stop.Cancel(); listener.Stop(); await server;
            JobReporting.Suppressed = oldSuppressed; JobReporting.Root = oldRoot;
        }
    }
}

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;

namespace AutoWeaver.Services;

internal static class EngineInstallChecks
{
    internal static async Task RunAsync(string report)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Test isolation required.");
        File.WriteAllText(report, "");
        void Check(string name, bool ok)
        {
            File.AppendAllText(report, (ok ? "PASS " : "FAIL ") + name + Environment.NewLine);
            if (!ok) throw new InvalidOperationException(name);
        }
        var selected = EngineInstaller.ChromePackage("""{"channels":{"Stable":{"version":"158.1.2.3","downloads":{"chrome":[{"platform":"linux64","url":"wrong"},{"platform":"win64","url":"https://example.test/chrome.zip"}]}}}}""");
        Check("latest discovery selects Stable win64", selected.Version == "158.1.2.3" && selected.Url.EndsWith("chrome.zip"));
        var root = Path.Combine(EngineStore.Root, "fixture"); Directory.CreateDirectory(root);
        var chrome = Path.Combine(root, "chrome.zip");
        using (var zip = ZipFile.Open(chrome, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("chrome-win64/chrome.exe").Open())) await writer.WriteAsync("Fixture only; never executed.");
        var exe = Path.Combine(root, "msedgewebview2.exe"); File.WriteAllText(exe, "Fixture only; never executed.");
        var cab = Path.Combine(root, "webview.cab");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        var directive = Path.Combine(root, "fixture.ddf");
        File.WriteAllText(directive, ".Set Cabinet=on\n.Set Compress=on\n.Set CabinetNameTemplate=webview.cab\n.Set DiskDirectoryTemplate=\"" + root + "\"\n\"" + exe + "\" msedgewebview2.exe\n");
        start.WorkingDirectory = root;
        start.ArgumentList.Add("/F"); start.ArgumentList.Add(directive);
        using (var process = Process.Start(start)!) { var output = process.StandardOutput.ReadToEndAsync(); await process.WaitForExitAsync(); await output; Check("local CAB fixture created", process.ExitCode == 0); }
        var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
        using var server = new HttpListener(); var url = $"http://127.0.0.1:{port}/"; server.Prefixes.Add(url); server.Start();
        var requests = 0;
        var serving = Task.Run(async () =>
        {
            try
            {
                while (server.IsListening)
                {
                    var request = await server.GetContextAsync(); Interlocked.Increment(ref requests);
                    var bytes = await File.ReadAllBytesAsync(request.Request.Url!.AbsolutePath == "/chrome" ? chrome : cab);
                    request.Response.ContentLength64 = bytes.Length;
                    await request.Response.OutputStream.WriteAsync(bytes); request.Response.Close();
                }
            }
            catch (Exception) when (!server.IsListening) { }
        });
        Environment.SetEnvironmentVariable("AW_INSTALL_BROWSER_URL", url + "chrome");
        Environment.SetEnvironmentVariable("AW_INSTALL_STUDIO_URL", url + "studio");
        try
        {
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Done(bool ok) => finished.TrySetResult(ok);
            EngineInstaller.Finished += Done;
            try
            {
                var run = EngineInstaller.Start();
                Check("repeated click shares one install", ReferenceEquals(run, EngineInstaller.Start()));
                var ok = await run.WaitAsync(TimeSpan.FromMinutes(1));
                if (!ok) File.AppendAllText(report, EngineInstaller.Error + "\n" + File.ReadAllText(EngineStore.LogPath));
                Check("download unpack activate succeeds", ok);
                Check("completion notification requests restart", await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)) && EngineInstaller.RestartNeeded);
                Check("progress reaches 100 percent", EngineInstaller.ProgressPercent == 100);
                Check("one download per browser, no verification downloads", requests == 2);
                Check("both browsers activated", !EngineInstaller.Needed(EngineStore.Load()));
                Check("repeat install skips current packages", await EngineInstaller.Start() && requests == 2);
            }
            finally { EngineInstaller.Finished -= Done; }
        }
        finally { server.Stop(); await serving; Environment.SetEnvironmentVariable("AW_INSTALL_BROWSER_URL", null); Environment.SetEnvironmentVariable("AW_INSTALL_STUDIO_URL", null); }
        File.AppendAllText(report, "ALL PASSED" + Environment.NewLine);
    }
}

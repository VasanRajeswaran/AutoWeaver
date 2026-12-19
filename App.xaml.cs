using System.Windows;

namespace AutoWeaver;
public partial class App : Application
{
    private bool _studio;

    protected override void OnExit(ExitEventArgs e)
    {
        // The Local AI runtime this process started ends with it (its job object would also end it).
        try { AutoWeaver.Services.LocalAi.LocalAiRuntime.Shared.StopNow(); } catch (Exception) { }
        try { Services.EngineMaintenance.StopOwnedHelpers(); } catch (Exception) { }
        base.OnExit(e);
        // For the engine update test gate: which engine this process actually used.
        if (Environment.GetEnvironmentVariable("AW_ENGINE_REPORT") is { Length: > 0 } report)
            try { System.IO.File.WriteAllText(report, Services.EngineBootstrap.Describe() + " | library " + Services.EngineBootstrap.LoadedLibrary()); } catch { }
        if (!_studio) return;
        Services.ShutdownLog.Write("Application exiting");
        // Safety net: anything still holding the process 3 s after the studio has closed (a hung system call, a
        // stuck finalizer) must not keep AutoWeaver in memory. A normal exit ends this thread with the process.
        var code = e.ApplicationExitCode;
        new Thread(() =>
        {
            Thread.Sleep(3000);
            Services.ShutdownLog.Write("Still running 3 s after closing: ending the process");
            Environment.Exit(code);
        }) { IsBackground = true, Name = "AutoWeaver exit watchdog" }.Start();
    }

    /// <summary>For the engine update gate: why this check failed (one line, shown in the update history).</summary>
    private static void GateFailure(string reason)
    {
        if (Environment.GetEnvironmentVariable("AW_GATE_FAILURE") is { Length: > 0 } file)
            try { System.IO.File.WriteAllText(file, reason.Replace("\r", " ").Replace("\n", " ")); } catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Settle the data folder (and move it from the old Saturn64 name once) before anything opens a file in it.
        // Self-tests and checks never move it.
        // So do the read-only and administrator commands (preflight, kill switch, firewall sync): they need no data folder move.
        if (e.Args.Any(a => a.Contains("check") || a.Contains("self-test") || a == "--ui-benchmark" || a.StartsWith("--kill-switch-", StringComparison.Ordinal)
            || a.StartsWith("--firewall-", StringComparison.Ordinal) || a == "--server-preflight")) Services.AppPaths.UseExistingWithoutMoving();
        else Services.AppPaths.Initialize();
        StrokeIcons.Register(Resources);
        // The Server Worker installer's elevated half (started by Install and start through UAC; password via a private pipe).
        if (e.Args.Length == 3 && e.Args[0] == "--install-server-worker-elevated")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Services.ServerWorkerInstaller.RunElevatedInstallAsync(e.Args[1], e.Args[2]));
            return;
        }
        // Separate elevated installer: never start the studio, worker, or reporting services.
        if (e.Args.Length > 0 && e.Args[0] == "--install-display-driver")
        {
            Services.WhatsAppAlerts.Suppressed = Services.JobReporting.Suppressed = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var result = e.Args.Length == 3
                ? await Task.Run(() => Services.DisplayDriverInstaller.RunElevatedAsync(e.Args[1], e.Args[2])) : 11;
            Shutdown(result);
            return;
        }
        Services.WhatsAppAlerts.Suppressed = e.Args.Any(a => a.Contains("check") || a.Contains("self-test") || a == "--ui-benchmark");
        Services.JobReporting.Suppressed = Services.WhatsAppAlerts.Suppressed;
        WindowChrome.Register();
        if (e.Args.Contains("--ui-soak-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var result = System.IO.Path.Combine(AppContext.BaseDirectory,"ui-soak-check.txt");
            var pos = Array.IndexOf(e.Args,"--cycles");
            var cycles = pos>=0 && pos+1<e.Args.Length && int.TryParse(e.Args[pos+1],out var nCycles) ? nCycles : 500;
            try { await AutoWeaver.MainWindow.CheckUiSoakAsync(result,cycles); Shutdown(0); }
            catch(Exception ex) { System.IO.File.AppendAllText(result,"ERROR "+ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--logo-render-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var report = System.IO.Path.Combine(AppContext.BaseDirectory, "logo-render-check.txt");
            try { await LogoRenderChecks.RunAsync(report); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(report, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--steps-design-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var report = System.IO.Path.Combine(AppContext.BaseDirectory, "steps-design-check.txt");
            try { await AutoWeaver.MainWindow.CheckStepsDesignAsync(report); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(report, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--ui-layout-check") || e.Args.Contains("--ui-dpi-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await Services.UiLayoutChecks.RunAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "ui-checks"), e.Args.Contains("--ui-dpi-check")); Shutdown(0); }
            catch (Exception ex) { System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "ui-check-failure.txt"), ex.ToString()); Shutdown(1); }
            return;
        }
        // A worker restarting onto a newly activated engine waits for the old process to release the queue first.
        var waitIndex = Array.IndexOf(e.Args, "--wait-for-exit");
        if (waitIndex >= 0 && waitIndex + 1 < e.Args.Length && int.TryParse(e.Args[waitIndex + 1], out var oldPid))
            try { using var old = System.Diagnostics.Process.GetProcessById(oldPid); await old.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); } catch { }
        // The Install button's work without a window (for set-up scripts): exit code 0 when both browsers are in place.
        if (e.Args.Contains("--engine-install"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Services.EngineInstaller.Start() ? 0 : 1); return;
        }
        if (e.Args.Contains("--engine-update"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var summary = await Services.EngineUpdater.RunAsync(e.Args.Contains("--force"), CancellationToken.None);
            Services.EngineStore.Log("Update pass finished: " + summary);
            Shutdown(0); return;
        }
        // The built-in kill switch (File › Preferences › Network › Kill switch): preview and preflight are read-only; install and disable
        // are the administrator steps the window starts elevated. A test process uses the test names (KillSwitchProfile).
        if (e.Args.Contains("--server-preflight") || e.Args.Contains("--kill-switch-preview") || e.Args.Contains("--kill-switch-install") || e.Args.Contains("--kill-switch-disable"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string? Arg(string name) { var i = Array.IndexOf(e.Args, name); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null; }
            var engines = Arg("--engines") ?? Services.EngineStore.Root; var app = Arg("--app") ?? Environment.ProcessPath!;
            var log = Arg("--log"); var output = Arg("--out");
            void Note(string text) { try { if (log != null) System.IO.File.AppendAllText(log, DateTimeOffset.Now.ToString("HH:mm:ss") + "  " + text + Environment.NewLine); } catch { } }
            try
            {
                if (e.Args.Contains("--server-preflight"))
                {
                    var report = await Services.ServerPreflight.RunAsync(app, engines, Services.AppPaths.DataRoot, e.Args.Contains("--vpn"), Note);
                    System.IO.File.WriteAllText(output ?? System.IO.Path.Combine(AppContext.BaseDirectory, "server-preflight.txt"), report);
                    // 0: no failed check; 2: at least one check failed (the report says which).
                    Shutdown(report.Contains("\n  FAIL", StringComparison.Ordinal) ? 2 : 0);
                }
                else if (e.Args.Contains("--kill-switch-preview"))
                {
                    System.IO.File.WriteAllText(output ?? System.IO.Path.Combine(AppContext.BaseDirectory, "kill-switch-preview.txt"), Services.KillSwitch.Preview(engines, app));
                    Shutdown(0);
                }
                else if (e.Args.Contains("--kill-switch-install")) Shutdown(await Services.KillSwitch.InstallAsync(engines, app, Note) ? 0 : 1);
                else Shutdown(Services.KillSwitch.Disable(Note) ? 0 : 1);
            }
            catch (Exception ex) { Note("Failed: " + ex.Message); Shutdown(1); }
            return;
        }
        // Controlled test of the REAL installer code: opens the normal Install Server Worker window in a test process,
        // which installs the test task (AutoWeaver-Server-Test) for the test root. The password is typed into that window.
        if (e.Args.Contains("--server-worker-install-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (!Services.TestIsolation.Active || Services.ServerWorkerInstaller.ActiveTaskName == Services.ServerWorkerInstaller.TaskName) { Shutdown(1); return; }
            new ServerWorkerWindow { Title = "AutoWeaver · Install server worker (CONTROLLED TEST: AutoWeaver-Server-Test)" }.ShowDialog();
            Shutdown(0); return;
        }
        // Administrator only (the sync task, or a controlled test): add/remove AutoWeaver's block rules.
        if (e.Args.Contains("--firewall-sync") || e.Args.Contains("--firewall-remove") || e.Args.Contains("--firewall-plan"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string? Arg(string name) { var i = Array.IndexOf(e.Args, name); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null; }
            var group = Arg("--group") ?? Services.FirewallEnforcement.Group;
            // The engines folder belongs to one Windows account. Run as another account (the SYSTEM sync task) it must
            // be named explicitly: guessing would look in the wrong profile.
            var engines = Arg("--engines");
            // 0.20.4: as SYSTEM, only a log inside the administrator-only state folder is written (null otherwise).
            var log = Services.FirewallEnforcement.SafeSyncLog(Arg("--log") ?? (engines != null ? System.IO.Path.Combine(engines, "firewall-sync.log") : null), group);
            void Note(string text)
            {
                try { if (log != null) System.IO.File.AppendAllText(log, DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + Environment.NewLine); } catch { }
                // No safe log (a task installed by an earlier AutoWeaver): refusals and failures still reach Event Viewer (review 0.20.4).
                if (log == null && (text.Contains("refused", StringComparison.OrdinalIgnoreCase) || text.Contains("failed", StringComparison.OrdinalIgnoreCase)))
                    Services.FirewallEnforcement.ReportSystemSyncProblem(text);
            }
            Action? recordFailedSync = null;
            try
            {
                Services.FirewallEnforcement.RequireSafeSystemSync(engines, group);   // 0.20.4: as SYSTEM, refuses an unsafe executable, state folder or engines path
                if (engines == null && !e.Args.Contains("--firewall-remove"))
                {
                    if (System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem) throw new InvalidOperationException("Name the engines folder with --engines when running as SYSTEM. Nothing was changed.");
                    engines = Services.EngineStore.Root;
                }
                var programs = engines == null ? [] : Services.FirewallEnforcement.ProtectedPrograms(engines, Arg("--app") ?? Environment.ProcessPath);
                if (e.Args.Contains("--firewall-plan"))
                {
                    // Read-only: the exact commands, and whether each program is covered right now.
                    var text = new System.Text.StringBuilder($"# AutoWeaver isolation plan · group \"{group}\" · {programs.Count} program(s) · nothing is changed by this command{Environment.NewLine}");
                    text.Append(Services.FirewallEnforcement.Plan(programs, group, Services.FirewallEnforcement.InboundOnlyPrograms(Arg("--app") ?? Environment.ProcessPath),
                        System.IO.Path.GetFullPath(Arg("--app") ?? Environment.ProcessPath!), engines == null ? [] : Services.ProxyFirewallExceptions.Load(engines)));
                    text.AppendLine("# Current status:");
                    using (Services.FirewallEnforcement.RuleSnapshot())
                    foreach (var p in programs) text.AppendLine($"#   {(Services.FirewallEnforcement.Verify(p, group).Ok ? "covered " : "NOT covered")}  {p}");
                    text.AppendLine($"# Enforcement required on this computer: {Services.FirewallEnforcement.Required()}");
                    System.IO.File.WriteAllText(Arg("--out") ?? System.IO.Path.Combine(AppContext.BaseDirectory, "firewall-plan.txt"), text.ToString());
                    Shutdown(0); return;
                }
                // 0.20.0: the SYSTEM task runs this every minute. When the registry store shows every rule in place and no sync
                // was requested (proxy exceptions changed), nothing is changed and the firewall service is not called at all:
                // the sync script's own rule listing goes through the firewall service (see FirewallEnforcement.ReadRules).
                if (e.Args.Contains("--firewall-sync") && engines != null)
                {
                    var inbound = Services.FirewallEnforcement.InboundOnlyPrograms(Arg("--app") ?? Environment.ProcessPath);
                    var appPath = System.IO.Path.GetFullPath(Arg("--app") ?? Environment.ProcessPath!);
                    var exceptions = Services.ProxyFirewallExceptions.Load(engines);
                    var flagged = System.IO.File.Exists(Services.FirewallEnforcement.SyncRequestFlag(engines));
                    bool inPlace;
                    try { inPlace = !flagged && Services.FirewallEnforcement.InPlace(programs, group, inbound, appPath, exceptions); }
                    catch (Exception ex) { inPlace = false; Note("Firewall: the rule store could not be checked (" + ex.Message + "); syncing."); }
                    if (inPlace) { Shutdown(0); return; }
                    // A sync with the same inputs as one in the last 30 minutes (it failed, or changed nothing the rule store
                    // shows) is not repeated every minute: each sync lists the group's rules through the firewall service.
                    var inputs = Services.FirewallEnforcement.SyncInputs(programs, group, inbound, appPath, exceptions, engines);
                    if (Services.FirewallEnforcement.SyncBackedOff(engines, inputs, group)) { Shutdown(0); return; }
                    Services.FirewallEnforcement.RecordSyncAttempt(engines, inputs, group);
                    // 0.20.5: a sync that fails after changing rules records the inputs it leaves behind, so the next minute
                    // backs off too (before, its own new rules changed the inputs and the same failing sync ran every minute).
                    recordFailedSync = () => Services.FirewallEnforcement.RecordSyncAttempt(engines, Services.FirewallEnforcement.SyncInputs(programs, group, inbound, appPath, exceptions, engines), group);
                }
                var output = e.Args.Contains("--firewall-remove") ? Services.FirewallEnforcement.Remove(group) : Services.FirewallEnforcement.Sync(programs, group, Services.FirewallEnforcement.InboundOnlyPrograms(Arg("--app") ?? Environment.ProcessPath),
                    System.IO.Path.GetFullPath(Arg("--app") ?? Environment.ProcessPath!), engines == null ? [] : Services.ProxyFirewallExceptions.Load(engines));
                if (engines != null) try { System.IO.File.Delete(Services.FirewallEnforcement.SyncRequestFlag(engines)); } catch { }
                Note("Firewall: " + output); Shutdown(0);
            }
            catch (Exception ex) { Note("Firewall change failed: " + ex.Message); try { recordFailedSync?.Invoke(); } catch { } Shutdown(1); }
            return;
        }
        var rollbackIndex = Array.IndexOf(e.Args, "--engine-rollback");
        if (rollbackIndex >= 0 && rollbackIndex + 1 < e.Args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(Services.EngineStore.Rollback(e.Args[rollbackIndex + 1], "Requested from the command line.") ? 0 : 1); return;
        }
        if (e.Args.Contains("--isolation-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = await Services.IsolationChecks.RunAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "isolation-check.txt"));
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--engine-update-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = await Services.EngineUpdateChecks.RunAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "engine-update-check.txt"), e.Args.Contains("--full-gate"));
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--stop-background-worker"))
        { new Services.BackgroundWorkerClient().StopWorker(); Shutdown(0); return; }
        if (e.Args.Contains("--background-worker"))
        {
            Services.PlaywrightSession.ConfigureWorkerMemory();
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var rootIndex = Array.IndexOf(e.Args, "--background-worker-root");
            var root = rootIndex >= 0 && rootIndex + 1 < e.Args.Length ? e.Args[rootIndex + 1] : null;
            // Explicit Start/Install clears the durable stop request; supervisor launches must respect it.
            var result = await Services.BackgroundWorkerHost.RunAsync(root);
            if (result == Services.BackgroundWorkerHost.RestartForNewEngine)
            {
                // Idle, and a newer verified engine is active: continue in a fresh process that loads it. A worker run by
                // Task Scheduler restarts through its task (so it stays supervised): the task is asked to run again
                // 3 seconds after this process has exited (the task ignores a second instance while this one runs).
                var marker = root == null ? null : System.IO.Path.Combine(root, "server-task.txt");
                if (e.Args.Contains("--server-worker") && marker != null && System.IO.File.Exists(marker)
                    && System.Text.RegularExpressions.Regex.IsMatch(System.IO.File.ReadAllText(marker).Trim(), @"^AutoWeaver-Server-[A-Za-z0-9_-]+$"))
                {
                    var task = System.IO.File.ReadAllText(marker).Trim();
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c timeout /t 3 /nobreak >nul & schtasks /Run /TN {task}") { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
                    Shutdown(0); return;
                }
                var args = e.Args.Where((a, i) => a != "--wait-for-exit" && (i == 0 || e.Args[i - 1] != "--wait-for-exit")).ToList();
                args.Add("--wait-for-exit"); args.Add(Environment.ProcessId.ToString());
                var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) start.ArgumentList.Add(a);
                System.Diagnostics.Process.Start(start)?.Dispose();
                result = 0;
            }
            Shutdown(result); return;
        }
        if (e.Args.Contains("--background-engine-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var output = System.IO.Path.Combine(AppContext.BaseDirectory, "background-engine-checks", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(output);
            try { var report = await Services.BackgroundBrowserChecks.RunAsync(output, aiOnly: e.Args.Contains("--ai-only")); await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "background-engine-checks", "latest.json"), System.Text.Json.JsonSerializer.Serialize(new { passed = true, report })); Shutdown(0); }
            catch (Exception ex) { await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(output, "failure.txt"), ex.ToString()); GateFailure(ex.Message); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--worker-client-vpn-probe"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Services.BackgroundWorkerChecks.EnqueueVpnProbe(e.Args[Array.IndexOf(e.Args, "--worker-client-vpn-probe") + 1]); Shutdown(0); return;
        }
        // Website Monitoring & Automation integration checks (loopback test server; test process).
        if (e.Args.Contains("--ai-live-check"))
        {
            // Real provider: the agent saved in AutoWeaver, through a real VPN tunnel. Optional: rounds N, --with-ai-mode.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var liveFile = System.IO.Path.Combine(AppContext.BaseDirectory, "ai-live-check.txt");
            var roundsIndex = Array.IndexOf(e.Args, "rounds");
            var rounds = roundsIndex >= 0 && roundsIndex + 1 < e.Args.Length && int.TryParse(e.Args[roundsIndex + 1], out var r) ? Math.Clamp(r, 1, 200) : 3;
            bool ok;
            try { ok = await Services.AiLiveChecks.RunAsync(liveFile, rounds, e.Args.Contains("--with-ai-mode")); }
            catch (Exception ex) { System.IO.File.AppendAllText(liveFile, "ERROR: " + ex + Environment.NewLine); ok = false; }
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--ai-unit-check"))
        {
            // The AI unit checks alone (no browser, no network): seconds instead of minutes.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var resultFile = System.IO.Path.Combine(AppContext.BaseDirectory, "ai-unit-check.txt");
            var lines = new List<string>(); var ok = true;
            try
            {
                async Task UnitCheck(string name, Func<Task<(bool, string)>> body)
                {
                    bool pass; string detail;
                    try { (pass, detail) = await body(); } catch (Exception ex) { pass = false; detail = ex.GetType().Name + ": " + ex.Message; }
                    ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · Unit (no browser) · {name} · {detail}"); System.IO.File.WriteAllLines(resultFile, lines);
                }
                await Services.AiUnitChecks.RunAsync(UnitCheck, System.IO.Path.Combine(Services.TestIsolation.Root ?? System.IO.Path.GetTempPath(), "ai-unit"));
                await Services.FirewallSnapshotChecks.RunAsync(UnitCheck);   // 0.20.0: one firewall rule enumeration per operation
            }
            catch (Exception ex) { lines.Add("ERROR: " + ex); ok = false; }
            lines.Add(ok ? "ALL PASSED" : "SOME FAILED"); System.IO.File.WriteAllLines(resultFile, lines);
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--ai-recovery-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var resultFile = System.IO.Path.Combine(AppContext.BaseDirectory, "ai-recovery-check.txt");
            bool ok;
            try { ok = await Services.AiRecoveryChecks.RunAsync(resultFile); }
            catch (Exception ex) { System.IO.File.AppendAllText(resultFile, "ERROR: " + ex + Environment.NewLine); ok = false; }
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--owned-helper-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await Task.Delay(TimeSpan.FromSeconds(60)); Shutdown(0); return;
        }
        if (e.Args.Contains("--close-stop-check") || e.Args.Contains("--close-keep-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var keep = e.Args.Contains("--close-keep-check");
            try { await AutoWeaver.MainWindow.CheckClosePolicyAsync(keep); Shutdown(0); }
            catch (Exception ex) { System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, keep ? "close-keep-check.txt" : "close-stop-check.txt"), ex.ToString()); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--mhtml-save-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await AutoWeaver.MainWindow.CheckMhtmlSaveAsync(); Shutdown(0); }
            catch (Exception ex) { System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "mhtml-save-check.txt"), ex.ToString()); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--shutdown-audit-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "shutdown-audit-check.txt");
            try { await AutoWeaver.MainWindow.CheckShutdownAsync(); System.IO.File.WriteAllText(file,"ALL PASSED"); Shutdown(0); }
            catch (Exception ex) { System.IO.File.WriteAllText(file,"ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--studio-audit-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "studio-audit-check.txt");
            try { await AutoWeaver.MainWindow.CheckStudioAuditAsync(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--cleanup-recording-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "cleanup-recording-check.txt");
            try { var ok = await Services.UiInteractionChecks.RunCleanupOnlyAsync(file); ok &= await AutoWeaver.MainWindow.CheckNestRecordingAsync(file); Shutdown(ok ? 0 : 1); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "\nERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--ui-interaction-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var resultFile = System.IO.Path.Combine(AppContext.BaseDirectory, "ui-interaction-check.txt");
            bool ok;
            try { ok = await Services.UiInteractionChecks.RunAsync(resultFile); }
            catch (Exception ex) { System.IO.File.AppendAllText(resultFile, "ERROR: " + ex + Environment.NewLine); ok = false; }
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--recipe-recovery-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "recipe-recovery-check.txt");
            try { await Services.RecipeRecoveryChecks.RunAsync(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--recipe-probe-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "recipe-probe-check.txt");
            try { await AutoWeaver.MainWindow.CheckRecipeProbeAsync(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex + "\n"); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--recipe-catalog-memory-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "recipe-catalog-memory-check.txt");
            try { Services.WorkflowDatabase.CheckCatalogMemory(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex + "\n"); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--runner-lifetime-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "runner-lifetime-check.txt");
            try { await Services.PlaywrightWorkflowRunner.CheckLifetimeAsync(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex + "\n"); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--recipe-memory-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "recipe-memory-check.txt");
            var soakEngine=Environment.GetEnvironmentVariable("AW_RECIPE_SOAK_ENGINE");
            if(soakEngine is "Studio" or "Background")
                file=System.IO.Path.Combine(AppContext.BaseDirectory,$"recipe-memory-{soakEngine}-check.txt");
            var rounds = Array.IndexOf(e.Args, "--rounds") is var index and >= 0 && index + 1 < e.Args.Length && int.TryParse(e.Args[index + 1], out var count) ? count : 100;
            try { await AutoWeaver.MainWindow.CheckRecipeMemoryAsync(file, rounds); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex + "\n"); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--recipe-performance-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "recipe-performance-check.txt");
            try { await AutoWeaver.MainWindow.CheckRecipePerformanceAsync(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex + "\n"); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--recipe-playback-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "recipe-playback-check.txt");
            try { await AutoWeaver.MainWindow.CheckRecipePlaybackAsync(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--live-step-edit-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var liveEditFile = System.IO.Path.Combine(AppContext.BaseDirectory, "live-step-edit-check.txt");
            _ = AutoWeaver.MainWindow.CheckLiveStepEditsAsync(liveEditFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(liveEditFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(liveEditFile) ? System.IO.File.ReadLines(liveEditFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--records-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var resultFile = System.IO.Path.Combine(AppContext.BaseDirectory, "records-check.txt");
            bool ok;
            try { ok = Services.RecordsChecks.Run(resultFile); }
            catch (Exception ex) { System.IO.File.AppendAllText(resultFile, "ERROR: " + ex + Environment.NewLine); ok = false; }
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--firewall-probe-check"))
        {
            // Test only (an isolated test process): can THIS executable open a TCP connection to host:port? Nothing is sent.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var at = Array.IndexOf(e.Args, "--firewall-probe-check");
            var host = e.Args.ElementAtOrDefault(at + 1) ?? ""; var port = int.TryParse(e.Args.ElementAtOrDefault(at + 2), out var p) ? p : 0;
            string outcome;
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(6));
                await client.ConnectAsync(System.Net.IPAddress.Parse(host), port, timeout.Token);
                outcome = "connected";
            }
            catch (Exception ex) { outcome = "blocked: " + ex.GetType().Name; }
            var outAt = Array.IndexOf(e.Args, "--out");
            if (outAt >= 0 && outAt + 1 < e.Args.Length) System.IO.File.WriteAllText(e.Args[outAt + 1], outcome);
            Shutdown(outcome == "connected" ? 0 : 2); return;
        }
        if (e.Args.Contains("--endurance-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var resultFile = System.IO.Path.Combine(AppContext.BaseDirectory, "endurance-check.txt");
            bool ok;
            try { ok = await Services.EnduranceChecks.RunAsync(resultFile, e.Args.Contains("quick")); }
            catch (Exception ex) { System.IO.File.AppendAllText(resultFile, "ERROR: " + ex + Environment.NewLine); ok = false; }
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--signin-lockout-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var resultFile = System.IO.Path.Combine(AppContext.BaseDirectory, "signin-lockout-check.txt");
            bool ok;
            try { ok = await Services.SignInLockoutChecks.RunAsync(resultFile, e.Args.Contains("all"), e.Args.Contains("control")); }
            catch (Exception ex) { System.IO.File.AppendAllText(resultFile, "ERROR: " + ex.Message + Environment.NewLine); ok = false; }
            if (!ok) GateFailure("a browser start caused a failed Windows sign-in, or the check could not run (see signin-lockout-check.txt)");
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--monitoring-check-background"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = await Services.MonitoringChecks.RunBackgroundAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "monitoring-check-background.txt"));
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--monitoring-check-worker"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = await Services.MonitoringChecks.RunWorkerAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "monitoring-check-worker.txt"));
            Shutdown(ok ? 0 : 1); return;
        }
        // The Server Worker installer's administrator hand-over, without Task Scheduler or UAC (test process, dry run).
        if (e.Args.Contains("--worker-install-handover-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var lines = new List<string>(); var ok = true;
            void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); }
            Environment.SetEnvironmentVariable("AW_TEST_INSTALL_NO_ELEVATION", "1"); Environment.SetEnvironmentVariable("AW_TEST_INSTALL_DRY_RUN", "1");
            const string secret = "    pässword with spaces    ";
            var seenOnCommandLine = false; var sawInstaller = false;
            using var watch = new CancellationTokenSource();
            var spy = Task.Run(async () =>
            {
                while (!watch.IsCancellationRequested)
                {
                    try
                    {
                        // Every AutoWeaver command line, as Windows records it (WMI).
                        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!)!;
                        dynamic service = locator.ConnectServer(".", @"root\cimv2");
                        foreach (dynamic process in service.ExecQuery("SELECT CommandLine FROM Win32_Process WHERE Name='AutoWeaver.exe'"))
                        {
                            string line = process.CommandLine ?? "";
                            if (line.Contains("--install-server-worker-elevated")) sawInstaller = true;
                            if (line.Contains(secret.Trim())) seenOnCommandLine = true;
                        }
                    }
                    catch { }
                    await Task.Delay(50);
                }
            });
            try
            {
                var message = await Services.ServerWorkerInstaller.InstallElevatedAsync(secret);
                Result("The password reaches the installer through the private channel, intact", message.Contains($"received {secret.Length} characters"), message);
            }
            catch (Exception ex) { Result("The password reaches the installer through the private channel, intact", false, ex.Message); }
            watch.Cancel(); await spy;
            var given = Services.ServerWorkerInstaller.LastInstallerArguments;
            Result("The password is not on the installer's command line (only the channel name and a result file)", !seenOnCommandLine && !given.Contains(secret.Trim()) && System.Text.RegularExpressions.Regex.IsMatch(given, @"^--install-server-worker-elevated AutoWeaver-worker-install-[a-f0-9]{32} ""[^""]+\.txt""$"),
                $"command line given to Windows: {given}; live process scan also found no password (installer seen by the scan: {sawInstaller})");
            var denied = Services.ServerWorkerInstaller.DescribeFailure(new UnauthorizedAccessException().HResult);
            Result("'Access denied' now explains itself (it used to show the generic message)", denied.Contains("Access was denied"), denied);
            System.IO.File.WriteAllLines(System.IO.Path.Combine(AppContext.BaseDirectory, "worker-install-handover-check.txt"), lines);
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--network-profiles-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = await Services.NetworkProfileChecks.RunAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "network-profiles-check.txt"));
            Shutdown(ok ? 0 : 1); return;
        }
        // --worker-client-interaction-probe <queue root> <fixture folder> [--headed] [--negative] (test processes only)
        if (e.Args.Contains("--worker-client-interaction-probe"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var index = Array.IndexOf(e.Args, "--worker-client-interaction-probe");
            if (!Services.TestIsolation.Active || index + 2 >= e.Args.Length) { Shutdown(1); return; }
            Services.BackgroundWorkerChecks.EnqueueInteractionProbe(e.Args[index + 1], e.Args[index + 2], e.Args.Contains("--headed"), e.Args.Contains("--negative")); Shutdown(0); return;
        }
        if (e.Args.Contains("--worker-client-probe"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var index = Array.IndexOf(e.Args, "--worker-client-probe");
            Services.BackgroundWorkerChecks.EnqueueProbe(e.Args[index + 1]); Shutdown(0); return;
        }
        if (e.Args.Contains("--schedule-conflict-check"))
        {
            // 0.21: several schedules per workflow, the conflict manager and held runs; scheduling logic only (seconds, no browser).
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var output = System.IO.Path.Combine(AppContext.BaseDirectory, "schedule-checks", Guid.NewGuid().ToString("N"));
            try { await Services.ScheduleConflictChecks.RunAsync(output); if (e.Args.Contains("--with-window-checks")) await Services.ScheduleWindowChecks.RunAsync(output); Shutdown(0); }
            catch (Exception ex) { System.IO.Directory.CreateDirectory(output); await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(output, "failure.txt"), ex.ToString()); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--force-run-check"))
        {
            // Force runs from the jobs website and the schedule snapshot, against a fake api.php on 127.0.0.1 (seconds, no browser).
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var output = System.IO.Path.Combine(AppContext.BaseDirectory, "force-run-checks", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(output);
            var passed = new List<string>();
            try
            {
                await Services.ForceRunChecks.RunAsync(passed);
                await System.IO.File.WriteAllLinesAsync(System.IO.Path.Combine(output, "passed.txt"), passed.Append("ALL PASSED"));
                Shutdown(0);
            }
            catch (Exception ex) { await System.IO.File.WriteAllLinesAsync(System.IO.Path.Combine(output, "failure.txt"), passed.Append(ex.ToString())); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--background-worker-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var output = System.IO.Path.Combine(AppContext.BaseDirectory, "worker-checks", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(output);
            try { await Services.BackgroundWorkerChecks.RunAsync(output); Shutdown(0); }
            catch (Exception ex) { await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(output, "failure.txt"), ex.ToString()); GateFailure(ex.Message); Shutdown(1); }
            return;
        }
        if (e.Args.Length > 0 && e.Args[0] == "--vpn-helper")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var result = e.Args.Length == 2 ? await Task.Run(() => Services.VpnElevatedHelper.Run(e.Args[1])) : 11;
            Shutdown(result);
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            _ = Services.WhatsAppAlerts.NotifyAsync("Unhandled application error", args.Exception);
            UiDialog.Show(args.Exception.Message, "AutoWeaver · Something needs attention", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        if (e.Args.Contains("--browsing-vpn-check"))
        {
            _ = AutoWeaver.MainWindow.CheckBrowsingVpnAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "browsing-vpn-check.txt"));
            return;
        }
        if (e.Args.Contains("--profile-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var profileFile = System.IO.Path.Combine(AppContext.BaseDirectory, "profile-check.txt");
            _ = AutoWeaver.MainWindow.RunProfileAsync(profileFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(profileFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                Shutdown(t.Exception == null ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--ui-benchmark"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var benchFile = System.IO.Path.Combine(AppContext.BaseDirectory, "ui-benchmark.txt");
            _ = AutoWeaver.MainWindow.RunUiBenchmarkAsync(benchFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(benchFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                Shutdown(t.Exception == null ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--ai-mode-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var aiFile = System.IO.Path.Combine(AppContext.BaseDirectory, "ai-mode-check.txt");
            _ = AutoWeaver.MainWindow.CheckAiModeAsync(aiFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(aiFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(aiFile) ? System.IO.File.ReadLines(aiFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--agent-benchmark-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var agentFile = System.IO.Path.Combine(AppContext.BaseDirectory, "agent-benchmark-check.txt");
            _ = AutoWeaver.MainWindow.CheckAgentBenchmarkAsync(agentFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(agentFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(agentFile) ? System.IO.File.ReadLines(agentFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--agent-browser-soak-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var soakFile = System.IO.Path.Combine(AppContext.BaseDirectory, "agent-browser-soak-check.txt");
            _ = AutoWeaver.MainWindow.CheckAgentBrowserSoakAsync(soakFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(soakFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(soakFile) ? System.IO.File.ReadLines(soakFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--agent-browser-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var browserFile = System.IO.Path.Combine(AppContext.BaseDirectory, "agent-browser-check.txt");
            _ = AutoWeaver.MainWindow.CheckAgentBrowserAsync(browserFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(browserFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(browserFile) ? System.IO.File.ReadLines(browserFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        // 0.19.2 agent worker components (test process only; never the production Server Worker). The child switch is the
        // runner that the check's crash case kills.
        if (e.Args.Contains(Services.Agent.Worker.AgentWorkerCheckMode.Switch) || e.Args.Contains(Services.Agent.Worker.AgentWorkerCheckMode.ChildSwitch))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var childAt = Array.IndexOf(e.Args, Services.Agent.Worker.AgentWorkerCheckMode.ChildSwitch);
            if (childAt >= 0) { Shutdown(childAt + 1 < e.Args.Length ? await Task.Run(() => Services.Agent.Worker.AgentWorkerCheckMode.ChildAsync(e.Args[childAt + 1])) : 2); return; }
            var workerFile = System.IO.Path.Combine(AppContext.BaseDirectory, "agent-worker-check.txt");
            try { Shutdown(await Task.Run(() => Services.Agent.Worker.AgentWorkerCheckMode.RunAsync(workerFile)) ? 0 : 1); }
            catch (Exception ex) { System.IO.File.AppendAllText(workerFile, "ERROR · " + ex + Environment.NewLine); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--model-qualification-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var qualificationFile = System.IO.Path.Combine(AppContext.BaseDirectory, "model-qualification-check.txt");
            _ = AutoWeaver.MainWindow.CheckModelQualificationAsync(qualificationFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(qualificationFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(qualificationFile) ? System.IO.File.ReadLines(qualificationFile).LastOrDefault() ?? "" : "";
                // AW_EVAL_REAL=1: a completed real-model evaluation exits 0 whatever its verdict (a measurement, not a test).
                Shutdown(t.Exception == null && (last.StartsWith("ALL PASSED", StringComparison.Ordinal) || last.StartsWith("COMPLETED ·", StringComparison.Ordinal)) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--recent-question-grouping-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "recent-question-grouping-check.txt");
            try { Services.RecentQuestionGroupingChecks.Run(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--available-nest-check") || e.Args.Contains("--browser-appearance-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "available-nest-check.txt");
            try { await AutoWeaver.MainWindow.CheckAvailableNestsAsync(file, e.Args.Contains("--browser-appearance-check")); Shutdown(System.IO.File.ReadLines(file).Last() == "ALL PASSED" ? 0 : 1); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--engine-install-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "engine-install-check.txt");
            try { await Services.EngineInstallChecks.RunAsync(file); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--awflow-crash-check"))
        {
            var after=e.Args.Contains("--after-commit");
            if(after) Services.WorkflowDatabase.AfterCommitForTests=()=>Environment.Exit(88);
            else Services.WorkflowDatabase.BeforeCommitForTests=()=>Environment.Exit(87);
            if(e.Args.Contains("--migration")) Services.WorkflowDatabase.InitializeRecipes(e.Args[1]);
            else {
                var workflow = Services.WorkflowStore.ReadFile(e.Args[1]);
                workflow.Steps.Clear(); workflow.Steps.Add(new() { Kind = "wait", Value = "99" });
                Services.WorkflowDatabase.Write(e.Args[1], workflow);
            }
            Shutdown(1); return;
        }
        if (e.Args.Contains("--remote-scheduler-check"))
        {
            var report = System.IO.Path.Combine(AppContext.BaseDirectory, "remote-scheduler-check.txt");
            try { await Services.RemoteSchedulerChecks.RunAsync(report); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(report, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--workflow-key-worker-check"))
        {
            try { var request=new Services.BackgroundJobStore(e.Args[1]).ReadRequest(e.Args[2]);Shutdown(request.Workflow.Steps.Count>0?0:1); }
            catch { Shutdown(1); }return;
        }
        if (e.Args.Contains("--editor-picker-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { await AutoWeaver.MainWindow.CheckEditorPickerAsync(); Shutdown(0); }
            catch (Exception ex) { System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "editor-picker-check.txt"), ex.ToString()); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--recipe-storage-check"))
        {
            var report = System.IO.Path.Combine(AppContext.BaseDirectory, "recipe-storage-check.txt");
            try { Services.RecipeStorageChecks.Run(report); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(report, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if(e.Args.Contains("--workflow-manager-ui-check")) {
            ShutdownMode=ShutdownMode.OnExplicitShutdown;
            var report=System.IO.Path.Combine(AppContext.BaseDirectory,"workflow-manager-ui-check.txt");
            try{await WorkflowManagerWindow.CheckDesignAsync(report);Shutdown(0);}catch(Exception ex){System.IO.File.AppendAllText(report,"ERROR "+ex);Shutdown(1);}return;
        }
        if (e.Args.Contains("--workflow-manager-check"))
        {
            var report=System.IO.Path.Combine(AppContext.BaseDirectory,"workflow-manager-check.txt");
            try { Services.WorkflowManagerChecks.Run(report); Shutdown(0); }
            catch(Exception ex){System.IO.File.AppendAllText(report,"ERROR "+ex);Shutdown(1);}return;
        }
        if (e.Args.Contains("--workflow-database-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "workflow-database-check.txt");
            try { await Services.WorkflowDatabaseChecks.RunAsync(file, e.Args.Length == 3 ? e.Args[1] : null, e.Args.Length == 3 ? e.Args[2] : null); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--workflow-file-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "workflow-file-check.txt");
            try { Services.WorkflowFileChecks.Run(file, e.Args.Length == 3 ? e.Args[1] : null, e.Args.Length == 3 ? e.Args[2] : null); Shutdown(0); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--workflow-integrity-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "workflow-integrity-check.txt");
            try { await AutoWeaver.MainWindow.CheckWorkflowIntegrityAsync(file); Shutdown(System.IO.File.ReadLines(file).Last() == "ALL PASSED" ? 0 : 1); }
            catch (Exception ex) { System.IO.File.AppendAllText(file, "ERROR " + ex); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--question-matching-check") || e.Args.Contains("--question-editor-check") || e.Args.Contains("--question-source-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var editorOnly = e.Args.Contains("--question-editor-check");
            var sourceOnly = e.Args.Contains("--question-source-check");
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, sourceOnly ? "question-source-check.txt" : editorOnly ? "question-editor-check.txt" : "question-matching-check.txt");
            try { await AutoWeaver.MainWindow.CheckQuestionMatchingAsync(file, editorOnly, sourceOnly); Shutdown(System.IO.File.ReadLines(file).Last().StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1); }
            catch (Exception ex) { await System.IO.File.AppendAllTextAsync(file, "ERROR " + ex.Message); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--target-compatibility-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "target-compatibility-check.txt");
            try
            {
                await AutoWeaver.MainWindow.CheckTargetCompatibilityAsync(file);
                Shutdown(System.IO.File.ReadLines(file).Last().StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }
            catch (Exception ex) { await System.IO.File.AppendAllTextAsync(file, "ERROR " + ex.Message); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--api-input-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "api-input-check.txt");
            try
            {
                await AutoWeaver.MainWindow.CheckApiInputAsync(file);
                Shutdown(System.IO.File.ReadLines(file).Last().StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }
            catch (Exception ex) { await System.IO.File.AppendAllTextAsync(file, "ERROR " + ex.Message); Shutdown(1); }
            return;
        }
        if (e.Args.Contains("--step-fault-matrix-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var faultFile = System.IO.Path.Combine(AppContext.BaseDirectory, "step-fault-matrix-check.txt");
            _ = AutoWeaver.MainWindow.CheckStepFaultMatrixAsync(faultFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(faultFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(faultFile) ? System.IO.File.ReadLines(faultFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--local-ai-child-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var markerIndex = Array.IndexOf(e.Args, "--local-ai-child-check") + 1;
            if (markerIndex < e.Args.Length && System.IO.Path.IsPathFullyQualified(e.Args[markerIndex]))
                _ = AutoWeaver.Services.LocalAi.LocalAiChecks.ChildAsync(e.Args[markerIndex]);
            else Shutdown(2);
            return;
        }
        if (e.Args.Contains("--local-ai-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var localAiFile = System.IO.Path.Combine(AppContext.BaseDirectory, "local-ai-check.txt");
            _ = AutoWeaver.Services.LocalAi.LocalAiChecks.RunAsync(localAiFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(localAiFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                Shutdown(t.Exception == null && t.Result ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--recorder-fidelity-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var fidelityFile = System.IO.Path.Combine(AppContext.BaseDirectory, "recorder-fidelity-check.txt");
            _ = AutoWeaver.MainWindow.CheckRecorderFidelityAsync(fidelityFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(fidelityFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(fidelityFile) ? System.IO.File.ReadLines(fidelityFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--recorder-capture-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var captureFile = System.IO.Path.Combine(AppContext.BaseDirectory, "recorder-capture-check.txt");
            _ = AutoWeaver.MainWindow.CheckRecorderCaptureAsync(captureFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(captureFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(captureFile) ? System.IO.File.ReadLines(captureFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--dynamic-navigation-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var navigationFile = System.IO.Path.Combine(AppContext.BaseDirectory, "dynamic-navigation-check.txt");
            _ = AutoWeaver.MainWindow.CheckDynamicNavigationAsync(navigationFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(navigationFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(navigationFile) ? System.IO.File.ReadLines(navigationFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--scroll-playback-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var scrollFile = System.IO.Path.Combine(AppContext.BaseDirectory, "scroll-playback-check.txt");
            _ = AutoWeaver.MainWindow.CheckScrollPlaybackAsync(scrollFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(scrollFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(scrollFile) ? System.IO.File.ReadLines(scrollFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--network-console-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var observationFile = System.IO.Path.Combine(AppContext.BaseDirectory, "network-console-check.txt");
            _ = AutoWeaver.MainWindow.CheckNetworkConsoleAsync(observationFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(observationFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(observationFile) ? System.IO.File.ReadLines(observationFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--browser-lifecycle-extended-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var extendedFile = System.IO.Path.Combine(AppContext.BaseDirectory, "browser-lifecycle-extended-check.txt");
            var extendedCycles = Array.IndexOf(e.Args, "--cycles") is var xi and >= 0 && xi + 1 < e.Args.Length && int.TryParse(e.Args[xi + 1], out var xn) ? xn : 1000;
            _ = AutoWeaver.MainWindow.CheckBrowserLifecycleExtendedAsync(extendedFile, extendedCycles).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(extendedFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(extendedFile) ? System.IO.File.ReadLines(extendedFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--browser-handles-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var handlesFile = System.IO.Path.Combine(AppContext.BaseDirectory, "browser-handles-check.txt");
            var cyclesArg = Array.IndexOf(e.Args, "--cycles") is var ci and >= 0 && ci + 1 < e.Args.Length && int.TryParse(e.Args[ci + 1], out var n) ? n : 200;
            _ = AutoWeaver.MainWindow.CheckBrowserHandlesAsync(handlesFile, cyclesArg).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(handlesFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                Shutdown(t.Exception == null ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--browser-lifecycle-check"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var lifecycleFile = System.IO.Path.Combine(AppContext.BaseDirectory, "browser-lifecycle-check.txt");
            _ = AutoWeaver.MainWindow.CheckBrowserLifecycleAsync(lifecycleFile).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) System.IO.File.AppendAllText(lifecycleFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                var last = System.IO.File.Exists(lifecycleFile) ? System.IO.File.ReadLines(lifecycleFile).LastOrDefault() ?? "" : "";
                Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
            }), TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--monitoring-check-studio"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var studioFile = System.IO.Path.Combine(AppContext.BaseDirectory, "monitoring-check-studio.txt");
            _ = AutoWeaver.MainWindow.CheckMonitoringStudioAsync(studioFile).ContinueWith(t =>
            {
                // A failure before the first result must still leave a record and a failing exit code.
                Dispatcher.Invoke(() =>
                {
                    if (t.Exception != null) System.IO.File.AppendAllText(studioFile, "ERROR · " + t.Exception.InnerException + Environment.NewLine);
                    var last = System.IO.File.Exists(studioFile) ? System.IO.File.ReadLines(studioFile).LastOrDefault() ?? "" : "";
                    Shutdown(t.Exception == null && last.StartsWith("ALL PASSED", StringComparison.Ordinal) ? 0 : 1);
                });
            }, TaskScheduler.Default);
            return;
        }
        if (e.Args.Contains("--network-leak-check-studio"))
        {
            _ = AutoWeaver.MainWindow.CheckNetworkLeaksStudioAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "network-leak-studio.txt"));
            return;
        }
        var changeIndex = Array.IndexOf(e.Args, "--network-change-check");
        if (changeIndex >= 0 && changeIndex + 1 < e.Args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = await Services.NetworkLeakChecks.RunNetworkChangesAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "network-change-check.txt"), e.Args[changeIndex + 1]);
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--network-leak-check-background"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = await Services.NetworkLeakChecks.RunBackgroundAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "network-leak-background.txt"));
            if (!ok)
            {
                var leakReport = System.IO.Path.Combine(AppContext.BaseDirectory, "network-leak-background.txt");
                GateFailure(string.Join("; ", System.IO.File.ReadAllLines(leakReport).Where(l => l.StartsWith("FAIL")).Take(2)));
                // The whole report is kept with the gate's reason: a later check in the same folder overwrites the original.
                if (Environment.GetEnvironmentVariable("AW_GATE_FAILURE") is { Length: > 0 } gateFile) try { System.IO.File.Copy(leakReport, gateFile + ".report.txt", overwrite: true); } catch { }
            }
            Shutdown(ok ? 0 : 1); return;
        }
        if (e.Args.Contains("--startup-check"))
        {
            _ = AutoWeaver.MainWindow.CheckStartupAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "startup-check.txt"));
            return;
        }
        if (e.Args.Contains("--delete-check"))
        {
            _ = AutoWeaver.MainWindow.CheckDeleteAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "delete-check.txt"));
            return;
        }
        if (e.Args.Contains("--site-security-check"))
        {
            _ = AutoWeaver.MainWindow.CheckSiteSecurityAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "site-security-check.txt"));
            return;
        }
        if (e.Args.Contains("--close-timing-check"))
        {
            _ = AutoWeaver.MainWindow.CloseTimingAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "close-timing.txt"));
            return;
        }
        // One studio per user: a second launch brings the open window forward instead of failing to open the shared browser profile.
        string[] isolatedRuns = ["--self-test", "--cursor-self-test", "--stop-key-self-test", "--pause-key-self-test", "--input-mode-self-test", "--background-self-test", "--browser-vpn-check"];
        if (!e.Args.Any(isolatedRuns.Contains) && !SingleInstance.TryClaim()) { Shutdown(0); return; }
        var window = new MainWindow();
        MainWindow = window;
        // Closing the studio window ends the app, even if some other window were somehow left open.
        if (!e.Args.Any(isolatedRuns.Contains)) { ShutdownMode = ShutdownMode.OnMainWindowClose; _studio = true; }
        if (e.Args.Contains("--self-test")) window.RunSelfTestOnLoad = true;
        if (e.Args.Contains("--cursor-self-test")) { window.RunSelfTestOnLoad = true; window.TestWindowsCursor = true; }
        if (e.Args.Contains("--stop-key-self-test")) { window.RunSelfTestOnLoad = true; window.TestEmergencyStop = true; }
        if (e.Args.Contains("--pause-key-self-test")) { window.RunSelfTestOnLoad = true; window.TestPauseKey = true; }
        if (e.Args.Contains("--input-mode-self-test")) { window.RunSelfTestOnLoad = true; window.TestInputMode = true; }
        var vpnCheckIndex = Array.IndexOf(e.Args, "--browser-vpn-check");
        if (vpnCheckIndex >= 0 && vpnCheckIndex + 1 < e.Args.Length) window.LiveVpnCheckProfileId = e.Args[vpnCheckIndex + 1];
        if (e.Args.Contains("--background-self-test") || window.LiveVpnCheckProfileId != null)
        {
            window.RunSelfTestOnLoad = true;
            window.TestWindowsCursor = window.TestEmergencyStop = window.TestPauseKey = window.TestInputMode = false;
            window.ShowActivated = false; window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000; window.Top = -20000;
        }
        // The engine update's test gate (0.20.1): an unattended check of a new browser engine. It runs out of sight,
        // never takes focus or a taskbar button, and never comes in front of the person (like the gate's leak check).
        if (Services.EngineGateRun.Active && e.Args.Contains("--self-test"))
        {
            window.ShowActivated = false; window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000; window.Top = -20000;
        }
        WindowChrome.UseAppIcon(window);   // the full-size icon before the taskbar button first appears
        window.Show();
        SingleInstance.ListenForActivation(window);
    }
}



using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
namespace AutoWeaver.Services;
/// <summary>Whether scheduled runs can survive sign-out: the server task exists, is enabled, runs this build, and its worker is alive.</summary>
public sealed record ServerWorkerState(bool Installed, bool Enabled, bool RunsThisBuild, bool TaskRunning, bool Heartbeat, string? Problem = null, bool Supervised = true)
{
    public bool IsActive => Installed && Enabled && RunsThisBuild && TaskRunning && Heartbeat;
    /// <summary>Installed for this build but not currently running: Start can fix it without reinstalling.</summary>
    public bool CanStart => Installed && Enabled && RunsThisBuild && !IsActive;
    public string Describe() =>
        Problem != null ? "Server worker status could not be read: " + Problem
        : !Installed ? "Server worker is not installed. Scheduled runs stop when you sign out or close the RDP session."
        : !Enabled ? "Server worker is installed but disabled in Task Scheduler."
        : !RunsThisBuild ? "Server worker is installed for a different AutoWeaver folder. Reinstall it from this build so schedules run this version."
        : !TaskRunning || !Heartbeat ? "Server worker is installed but not running. Start it before scheduling."
        : !Supervised ? "Server worker is active. Scheduled runs continue after sign-out. Reinstall it from this version to add automatic restart after a crash."
        : "Server worker is active. Scheduled runs continue after sign-out.";
}

public static class ServerWorkerInstaller
{
    public const string TaskName = "AutoWeaver-Server-Worker";
    /// <summary>The task this process installs and reads: the real one, or "AutoWeaver-Server-Test" in a test process (never the real task).</summary>
    public static string ActiveTaskName => TestIsolation.Active ? "AutoWeaver-Server-Test" : TaskName;
    /// <summary>How often Task Scheduler restarts a server worker that has exited or crashed (ignored while it runs).</summary>
    public const string SupervisionInterval = "PT5M";
    public static string Account => WindowsIdentity.GetCurrent().Name;

    /// <summary>Reads the registered task and the worker heartbeat. Never throws.</summary>
    public static ServerWorkerState GetState()
    {
        bool installed = false, enabled = false, sameBuild = false, running = false, supervised = false;
        try
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            try
            {
                service.Connect();
                dynamic? task = null;
                try { task = service.GetFolder("\\").GetTask(ActiveTaskName); }
                // .NET maps "task not found" (0x80070002/3) to FileNotFound/DirectoryNotFound rather than COMException.
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                    || ex is COMException && ex.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003)) { }
                if (task != null)
                {
                    installed = true;
                    enabled = (bool)task.Enabled;
                    running = (int)task.State == 4; // TASK_STATE_RUNNING
                    dynamic triggers = task.Definition.Triggers;
                    for (var i = 1; i <= (int)triggers.Count; i++)
                        supervised |= (int)triggers.Item(i).Type == 1 && !string.IsNullOrEmpty((string?)triggers.Item(i).Repetition.Interval);
                    dynamic actions = task.Definition.Actions;
                    for (var i = 1; i <= (int)actions.Count; i++)
                    {
                        dynamic action = actions.Item(i);
                        if ((int)action.Type != 0) continue; // TASK_ACTION_EXEC
                        string path = action.Path ?? "";
                        sameBuild |= Environment.ProcessPath != null && string.Equals(Path.GetFullPath(path.Trim('"')), Path.GetFullPath(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            finally { Marshal.FinalReleaseComObject(service); }
            var heartbeat = new BackgroundJobStore().GetStatus().IsRunning;
            return new(installed, enabled, sameBuild, running, heartbeat, Supervised: supervised);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or ArgumentException or System.Text.Json.JsonException)
        {
            var problem = ex is UnauthorizedAccessException ? "access was denied" : ex is InvalidDataException or System.Text.Json.JsonException ? "the background queue could not be read" : "Task Scheduler did not respond";
            return new(installed, enabled, sameBuild, running, false, problem);
        }
    }

    private static void DisableExistingTask()
    {
        try
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            try { service.Connect(); service.GetFolder("\\").GetTask(ActiveTaskName).Enabled = false; }
            finally { Marshal.FinalReleaseComObject(service); }
        }
        catch (Exception) { }   // not installed yet; re-registration below replaces and re-enables it either way
    }

    /// <summary>
    /// Installing a task that starts with Windows needs administrator rights. When AutoWeaver is not elevated, the
    /// installation runs in a second AutoWeaver process that Windows starts as administrator (UAC). The password is handed
    /// over through a one-time named pipe that only this Windows account can open, and only to that AutoWeaver process:
    /// it never appears on a command line, in a file or in a log.
    /// </summary>
    public static async Task<string> InstallElevatedAsync(string password, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("Enter your Windows account password, not a PIN.");
        var pipe = "AutoWeaver-worker-install-" + Guid.NewGuid().ToString("N");
        var result = Path.Combine(Path.GetTempPath(), "aw-worker-install-" + Guid.NewGuid().ToString("N") + ".txt");
        var security = new System.IO.Pipes.PipeSecurity();
        security.AddAccessRule(new System.IO.Pipes.PipeAccessRule(WindowsIdentity.GetCurrent().User!, System.IO.Pipes.PipeAccessRights.ReadWrite, System.Security.AccessControl.AccessControlType.Allow));
        using var server = System.IO.Pipes.NamedPipeServerStreamAcl.Create(pipe, System.IO.Pipes.PipeDirection.Out, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous, 0, 0, security);
        var elevate = !(TestIsolation.Active && Environment.GetEnvironmentVariable("AW_TEST_INSTALL_NO_ELEVATION") == "1");
        var info = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, $"--install-server-worker-elevated {pipe} \"{result}\"")
        { UseShellExecute = elevate, Verb = elevate ? "runas" : "", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden, CreateNoWindow = !elevate };
        LastInstallerArguments = info.Arguments;
        System.Diagnostics.Process process;
        try { process = System.Diagnostics.Process.Start(info)!; }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Administrator permission was not given, so nothing was installed. The server worker needs it once, to start with Windows."); }
        using (process)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(TimeSpan.FromMinutes(2));
                try { await server.WaitForConnectionAsync(wait.Token); }
                catch (OperationCanceledException) { try { process.Kill(); } catch { } throw new InvalidOperationException("The administrator installer did not start in time. Nothing was installed."); }
            }
            // Only the AutoWeaver process this window started may receive the password.
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out var clientId) || clientId != (uint)process.Id)
                throw new InvalidOperationException("Another program tried to read the installation channel. Nothing was sent or installed.");
            var bytes = System.Text.Encoding.UTF8.GetBytes(password);
            try { await server.WriteAsync(bytes, ct); await server.FlushAsync(ct); server.WaitForPipeDrain(); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
            server.Disconnect();
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromMinutes(4), ct);
            var message = File.Exists(result) ? File.ReadAllText(result).Trim() : "";
            try { File.Delete(result); } catch (IOException) { }
            if (process.ExitCode != 0) throw new InvalidOperationException(message.Length > 0 ? message : "The administrator installer stopped without finishing. Nothing was changed.");
            return message;
        }
    }

    /// <summary>The command line given to Windows for the elevated installer (for tests: it must hold no secret).</summary>
    internal static string LastInstallerArguments { get; private set; } = "";

    /// <summary>The elevated side: reads the password from the pipe, installs, writes the outcome (never the password).</summary>
    public static async Task<int> RunElevatedInstallAsync(string pipe, string resultFile)
    {
        string outcome; var code = 1;
        try
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(pipe, "^AutoWeaver-worker-install-[a-f0-9]{32}$")) throw new InvalidOperationException("Invalid installation channel.");
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipe, System.IO.Pipes.PipeDirection.In);
            await client.ConnectAsync(30000);
            using var buffer = new MemoryStream();
            await client.CopyToAsync(buffer);
            var password = System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer.GetBuffer());
            if (TestIsolation.Active && Environment.GetEnvironmentVariable("AW_TEST_INSTALL_DRY_RUN") == "1")
            { outcome = $"dry run: received {password.Length} characters; nothing installed"; code = 0; }   // tests: the hand-over only
            else
            {
                await InstallAsync(password);
                outcome = "Server worker installed and start requested. Check Background runs for its heartbeat before signing out."; code = 0;
            }
        }
        catch (InvalidOperationException ex) { outcome = ex.Message; }
        catch (Exception ex) { outcome = DescribeFailure(ex.HResult); }
        try { File.WriteAllText(resultFile, outcome); } catch { }
        return code;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);

    /// <summary>Plain-language reasons for the errors Task Scheduler gives when registering with a password.</summary>
    public static string DescribeFailure(int hresult) => unchecked((uint)hresult) switch
    {
        0x8007052E => "Windows rejected the password (0x8007052E). Enter the Windows account password, not a Windows Hello PIN. Careful: repeated wrong passwords lock the account.",
        0x80070775 => "Windows has locked this account after too many wrong passwords (0x80070775). Nothing was installed. Wait until the lockout ends (often 10 minutes; your account policy decides; \"net accounts\" shows it), make sure you can sign in normally, then enter the account password once.",
        0x80070569 => "This account may not \"Log on as a batch job\" (0x80070569), which the server worker needs. Ask an administrator to grant it in Local Security Policy (or the domain policy), then install again.",
        0x80070005 => "Access was denied (0x80070005). Reopen AutoWeaver as administrator under the same account, then install again.",
        0x8007052F => "Windows refused the sign-in because of an account restriction (0x8007052F), for example a blank password or sign-in hours. A password is required for a task that runs after sign-out.",
        _ => $"Windows could not install or start the server worker (0x{hresult:X8}). Check your account password and Task Scheduler permissions. If access is denied, reopen AutoWeaver as administrator under the same account."
    };

    /// <summary>Starts the registered task (after a stop or reboot) without reinstalling.</summary>
    public static void Start() => new BackgroundWorkerClient().StartWorker();
    public static async Task InstallAsync(string password)
    {
        if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("Enter your Windows account password, not a PIN.");
        var executable = Environment.ProcessPath!;
        if (!Path.GetFileName(executable).Equals("AutoWeaver.exe", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Install from the published AutoWeaver application.");
        var store = new BackgroundJobStore();
        if (store.GetStatus() is { IsRunning: true, ActiveJobId: not null }) throw new InvalidOperationException("Wait for the active background workflow to finish before installation.");
        DisableExistingTask();   // its supervision trigger must not start a worker while this one is being replaced
        store.RequestStop();
        var stopped = false;
        for (var i = 0; i < 90; i++)
        {
            using var lease = store.TryAcquireWorkerLease();
            if (lease != null) { stopped = true; break; }
            await Task.Delay(500);
        }
        if (!stopped) throw new InvalidOperationException("The previous worker has not stopped. Try again after it finishes.");
        await Task.Run(() =>
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            try
            {
                service.Connect();
                dynamic folder = service.GetFolder("\\");
                dynamic definition = service.NewTask(0);
                definition.RegistrationInfo.Description = "AutoWeaver independent server worker";
                definition.Principal.UserId = Account;
                definition.Principal.LogonType = 1; // Password-backed batch logon, not interactive.
                definition.Principal.RunLevel = 0;
                definition.Settings.Enabled = true;
                definition.Settings.StartWhenAvailable = true;
                definition.Settings.ExecutionTimeLimit = "PT0S";
                definition.Settings.MultipleInstances = 2;
                definition.Settings.DisallowStartIfOnBatteries = false;
                definition.Settings.StopIfGoingOnBatteries = false;
                definition.Settings.RestartCount = 3;
                definition.Settings.RestartInterval = "PT1M";
                definition.Triggers.Create(8); // At system startup.
                // Crash supervision: the restart setting above covers only a failed launch, not a worker that exits or is
                // killed. A start attempt every 5 minutes is ignored while the worker runs (one instance) and restarts it otherwise.
                dynamic supervise = definition.Triggers.Create(1); // TASK_TRIGGER_TIME
                supervise.StartBoundary = DateTime.Now.AddMinutes(5).ToString("yyyy-MM-dd'T'HH:mm:ss");
                supervise.Repetition.Interval = SupervisionInterval;
                supervise.Repetition.StopAtDurationEnd = false;
                dynamic action = definition.Actions.Create(0);
                action.Path = executable;
                action.WorkingDirectory = AppContext.BaseDirectory;
                action.Arguments = "--background-worker --server-worker --background-worker-root \"" + store.RootDirectory + "\""
                    // A test installation (same code, test task name): the worker must stay a test process, and Task Scheduler
                    // cannot pass environment variables, so the test root is named on the command line.
                    + (TestIsolation.Active ? $" {TestIsolation.TestRootArgument} \"{TestIsolation.Root}\"" : "");
                dynamic registered = folder.RegisterTaskDefinition(ActiveTaskName, definition, 6, Account, password, 1, null);
                File.WriteAllText(Path.Combine(store.RootDirectory, "server-task.txt"), ActiveTaskName);
                store.PrepareStart();
                registered.Run(null);
            }
            // Every Task Scheduler failure gets its plain reason (access denied arrives as UnauthorizedAccessException, not COMException).
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or ArgumentException or IOException or InvalidCastException)
            {
                throw new InvalidOperationException(DescribeFailure(ex.HResult));
            }
            finally { Marshal.FinalReleaseComObject(service); }
        });
    }
}

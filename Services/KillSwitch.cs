using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace AutoWeaver.Services;

/// <summary>What a kill switch installation touches: the production names, or the test names (test processes only).</summary>
public sealed record KillSwitchProfile(string Group, string SyncTask, bool MachinePolicy)
{
    public static readonly KillSwitchProfile Production = new(FirewallEnforcement.Group, "AutoWeaver-Firewall-Sync", true);
    /// <summary>Controlled tests: the test firewall group and task, and never the machine policy (it would affect the real app).</summary>
    public static readonly KillSwitchProfile Test = new(FirewallEnforcement.TestGroup, "AutoWeaver-Firewall-Sync-Test", false);
    public static KillSwitchProfile Current => TestIsolation.Active ? Test : Production;
}

/// <summary>
/// The permanent firewall kill switch, built in (File › Preferences › Network › Kill switch). See docs/NETWORK-ENFORCEMENT.md.
/// <list type="bullet">
/// <item><b>Preview</b>: read-only, no administrator rights. Preconditions, the exact rules, the sync task and the
/// policy that would be written; nothing on the computer changes.</item>
/// <item><b>Install</b> (administrator): verify-or-revert, never timer-based. Rules, verification, the SYSTEM sync task,
/// the machine policy, then both real-VPN leak checks against the installed engines and Remote Desktop. Any failure
/// undoes everything at once.</item>
/// <item><b>Disable</b> (administrator): the sync task first (so nothing re-adds rules), the rules, the policy.
/// scripts\Emergency-Disable-AutoWeaverKillSwitch.ps1 does the same with built-in Windows commands only, for when
/// AutoWeaver itself cannot start.</item>
/// </list>
/// Disabling never switches anything to the normal connection: browsers still go through the VPN gateway, which
/// blocks when the VPN is down.
/// </summary>
public static class KillSwitch
{
    public const string RdpGroup = "@FirewallAPI.dll,-28752";
    /// <summary>Test processes only: makes the named install stage fail, to prove the revert (rules, task, policy, verify).</summary>
    public const string FailVariable = "AW_TEST_KILLSWITCH_FAIL";

    public sealed record State(int Rules, int Programs, int Covered, bool SyncTask, bool Policy, bool StateFolderReady = true)
    {
        /// <summary>Installed, but its sync task cannot run with this AutoWeaver (installed by 0.20.3 or earlier: the
        /// administrator-only state folder the 0.20.4 SYSTEM sync requires does not exist yet). It must be installed again.</summary>
        public bool NeedsReinstall => SyncTask && !StateFolderReady;
        public bool Active => Rules > 0 && SyncTask && StateFolderReady && (Policy || KillSwitchProfile.Current == KillSwitchProfile.Test);
        public string Describe() => NeedsReinstall
            ? $"Kill switch NEEDS INSTALLING AGAIN: it was installed by an earlier AutoWeaver, and its sync task can no longer keep the rules current after browser updates ({Rules} rule(s) in place now). Choose Install Kill Switch."
            : Active
            ? $"Kill switch ACTIVE: {Rules} block rule(s), {Covered} of {Programs} AutoWeaver program(s) covered, sync task installed, enforcement required."
            : Rules == 0 && !SyncTask && !Policy ? "Kill switch not installed. Browsers still use the VPN gateway, which blocks when the VPN is down."
            : $"Kill switch PARTIAL: {Rules} rule(s), sync task {(SyncTask ? "installed" : "missing")}, machine policy {(Policy ? "set" : "not set")}. Install again or disable it.";
    }

    public static string DefaultApp => Environment.ProcessPath!;

    /// <summary>Read-only.</summary>
    public static State GetState(string engines, string app, KillSwitchProfile? profile = null)
    {
        profile ??= KillSwitchProfile.Current;
        using var once = FirewallEnforcement.RuleSnapshot();   // one rule enumeration for every program (0.20.0)
        var programs = FirewallEnforcement.ProtectedPrograms(engines, app);
        return new(GroupRules(profile.Group).Count, programs.Count, programs.Count(p => FirewallEnforcement.Verify(p, profile.Group).Ok),
            TaskExists(profile.SyncTask), profile.MachinePolicy && PolicySet(), Directory.Exists(FirewallEnforcement.ProtectedStateFolder(profile.Group)));
    }

    /// <summary>Read-only: preconditions and the exact changes an installation would make. Changes nothing.</summary>
    public static string Preview(string engines, string app, KillSwitchProfile? profile = null)
    {
        profile ??= KillSwitchProfile.Current;
        using var once = FirewallEnforcement.RuleSnapshot();   // one rule enumeration for every program (0.20.0)
        var text = new StringBuilder();
        text.AppendLine($"AutoWeaver kill switch preview · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} · READ-ONLY: nothing on this computer is changed.");
        text.AppendLine();
        text.AppendLine("PRECONDITIONS");
        foreach (var (ok, line) in Preconditions(engines, app)) text.AppendLine($"  {(ok ? "OK  " : "STOP")}  {line}");
        var programs = FirewallEnforcement.ProtectedPrograms(engines, app);
        text.AppendLine();
        text.AppendLine($"1. FIREWALL RULES · group \"{profile.Group}\" · {programs.Count} program(s), two outbound and two inbound block rules each (all protocols, every address except loopback)");
        foreach (var p in programs) text.AppendLine($"   {(FirewallEnforcement.Verify(p, profile.Group).Ok ? "already covered" : "would be added ")}  {p}");
        foreach (var p in FirewallEnforcement.InboundOnlyPrograms(app)) text.AppendLine($"   inbound only     {p} (the VPN client: it must reach the VPN server; nothing may connect to it)");
        text.AppendLine("   Not blocked: every program that isn't AutoWeaver's.");
        text.AppendLine("   Exact commands:");
        var exceptions = ProxyFirewallExceptions.Load(engines);
        if (exceptions.Count > 0) text.AppendLine($"   Proxy exceptions (AutoWeaver.exe only, TCP to exactly these, chosen in Preferences › Network › Proxies): {string.Join(", ", exceptions.Select(e => e.Address + ":" + e.Port))}");
        foreach (var line in FirewallEnforcement.Plan(programs, profile.Group, FirewallEnforcement.InboundOnlyPrograms(app), app, exceptions).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)) text.AppendLine("     " + line);
        text.AppendLine();
        text.AppendLine($"2. SYNC TASK \"{profile.SyncTask}\" · runs as SYSTEM at start-up and every minute (state and log: {FirewallEnforcement.ProtectedStateFolder(profile.Group)}, administrators only):");
        text.AppendLine($"     \"{app}\" {SyncArguments(engines, app, profile)}");
        text.AppendLine("   It adds rules for new browser versions before AutoWeaver starts them, and removes a rule only when its file no longer exists.");
        text.AppendLine();
        text.AppendLine(profile.MachinePolicy
            ? $"3. MACHINE POLICY · HKLM\\{FirewallEnforcement.PolicyKey}\\{FirewallEnforcement.PolicyValue} = required (currently {(PolicySet() ? "set" : "not set")})"
            : "3. MACHINE POLICY · not written by a test installation");
        text.AppendLine("   Protected browsers then start only with verified rules; the installed Edge is refused; the studio has no normal-connection mode.");
        text.AppendLine();
        text.AppendLine("4. VERIFICATION (after the changes): Background and Studio real-VPN leak checks against the installed engines, the");
        text.AppendLine("   Remote Desktop rules and listener, and every non-AutoWeaver firewall rule unchanged. Any failure reverts everything.");
        text.AppendLine();
        text.AppendLine("ROLLBACK: File › Preferences › Network › Kill switch › Emergency disable, or scripts\\Emergency-Disable-AutoWeaverKillSwitch.ps1 (needs only Windows).");
        text.AppendLine($"Current state: {GetState(engines, app, profile).Describe()}");
        return text.ToString();
    }

    /// <summary>Read-only checks that must all pass before an installation starts.</summary>
    public static List<(bool Ok, string Line)> Preconditions(string engines, string app)
    {
        var list = new List<(bool, string)>();
        try
        {
            var (enabled, modify) = FirewallEnforcement.QueryService(policy =>
                (new[] { (bool)policy.FirewallEnabled[1], (bool)policy.FirewallEnabled[2], (bool)policy.FirewallEnabled[4] }, (int)policy.LocalPolicyModifyState));
            foreach (var (index, name) in new[] { (0, "Domain"), (1, "Private"), (2, "Public") })
                list.Add((enabled[index], $"Windows Firewall {name} profile {(enabled[index] ? "on" : "OFF")}"));
            list.Add((modify == 0, modify == 0 ? "Local firewall rules take effect (no Group Policy override)" : $"Group Policy controls the firewall (state {modify}): local rules may be ignored. Ask the domain administrator."));
        }
        catch (Exception ex) { list.Add((false, "Windows Firewall could not be read: " + ex.Message)); }
        foreach (var hive in new[] { "DomainProfile", "PrivateProfile", "PublicProfile" })
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Policies\Microsoft\WindowsFirewall\{hive}");
            if (key?.GetValue("AllowLocalPolicyMerge") is int merge && merge == 0) list.Add((false, $"Group Policy ignores local firewall rules ({hive}: AllowLocalPolicyMerge = 0)"));
        }
        list.Add((File.Exists(app) && Path.GetFileName(app).Equals("AutoWeaver.exe", StringComparison.OrdinalIgnoreCase), "AutoWeaver: " + app));
        // 0.20.4 (security review): the sync task runs this AutoWeaver.exe as SYSTEM, so only administrators may be able
        // to change it, anything it loads, its folder or any folder above it (fail closed: unreadable counts as unsafe).
        list.Add(InstallLocation(app));
        if (AdminOnlyLocation.RedirectedComponent(engines, FirewallEnforcement.SecurityReader) is { } redirected)
            list.Add((false, $"The engines folder path goes through a junction or link ({redirected}); the SYSTEM task refuses such a path. Use the normal folder."));
        var wireproxy = Path.Combine(Path.GetDirectoryName(app) ?? "", "Assets", "Tools", "wireproxy.exe");
        list.Add((File.Exists(wireproxy), "VPN client (outbound open, inbound blocked): " + wireproxy));
        var manifestPath = Path.Combine(engines, "manifest.json");
        EngineManifest? manifest = null;
        try { manifest = File.Exists(manifestPath) ? System.Text.Json.JsonSerializer.Deserialize<EngineManifest>(File.ReadAllText(manifestPath)) : null; } catch { }
        list.Add((manifest != null, "Engines folder: " + engines + (manifest == null ? " (no readable manifest)" : "")));
        foreach (var (component, name) in new[] { (EngineStore.Browser, "Private background browser"), (EngineStore.WebView2, "Studio WebView2 runtime"), (EngineStore.Patchright, "Patchright") })
        {
            var active = manifest?.Component(component).Active;
            var exists = active != null && (File.Exists(active.Path) || Directory.Exists(active.Path));
            list.Add((exists || component == EngineStore.Patchright, $"{name}: {(active == null ? "none verified yet" : active.Version + " · " + active.Path + (exists ? "" : " (MISSING)"))}"
                + (component == EngineStore.Patchright && active == null ? " (the bundled version is used)" : "")));
        }
        if (manifest?.Component(EngineStore.Browser).Active is { } browser && !browser.Path.StartsWith(Path.GetFullPath(engines), StringComparison.OrdinalIgnoreCase))
            list.Add((false, "The active browser is outside the engines folder, so its rules would not be kept current: " + browser.Path));
        // 0.20.5: the walk is pinned and refuses a folder it cannot read safely (a junction above it, a folder that changes
        // while it is read): a STOP line, not an exception out of the preconditions.
        List<string> programs;
        try { programs = FirewallEnforcement.ProtectedPrograms(engines, app); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { list.Add((false, "The engines folder could not be read safely: " + ex.Message)); return list; }
        list.Add((programs.Count > 1, $"{programs.Count} AutoWeaver program(s) to protect"));
        return list;
    }

    /// <summary>The install-location precondition: AutoWeaver.exe and its whole folder tree, and every folder above, administrator-only.</summary>
    public static (bool Ok, string Line) InstallLocation(string app)
    {
        if (!File.Exists(app)) return (false, "Install location: AutoWeaver.exe was not found at " + app);
        var problems = AdminOnlyLocation.ExecutableProblems(app, FirewallEnforcement.SecurityReader, wholeTree: true);
        return problems.Count == 0
            ? (true, "Install location: only administrators can change AutoWeaver.exe and its folder (" + Path.GetDirectoryName(Path.GetFullPath(app)) + ")")
            : (false, "Install location: " + AdminOnlyLocation.Refusal(app, problems));
    }

    // 0.20.4: the SYSTEM task logs to (and keeps its state in) an administrator-only folder, never the user-writable
    // engines folder: a file SYSTEM appends to in a user-writable folder can be swapped for a link to any file.
    public static string SyncLog(KillSwitchProfile profile) => Path.Combine(FirewallEnforcement.ProtectedStateFolder(profile.Group), "firewall-sync.log");

    public static string SyncArguments(string engines, string app, KillSwitchProfile profile) =>
        $"--firewall-sync --engines \"{engines}\" --app \"{app}\" --group \"{profile.Group}\" --log \"{SyncLog(profile)}\"";

    /// <summary>
    /// Administrator. Creates the SYSTEM task's state folder (and its parent) owned by Administrators, with only SYSTEM and
    /// Administrators allowed to change it (users may read the log), then verifies that. Throws when it cannot.
    /// </summary>
    internal static void SecureStateFolder(string folder)
    {
        var parent = Path.GetDirectoryName(folder)!;
        foreach (var dir in new[] { parent, folder })
        {
            if (AdminOnlyLocation.RedirectedComponent(dir, FirewallEnforcement.SecurityReader) is { } redirected) throw new InvalidOperationException($"{redirected} is a junction or link. Delete it and install again.");
            Directory.CreateDirectory(dir);
            var security = new DirectorySecurity();
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags All = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, All, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, All, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, All, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).SetAccessControl(security);
        }
        var problems = AdminOnlyLocation.FolderProblems(folder, FirewallEnforcement.SecurityReader);
        if (problems.Count > 0) throw new InvalidOperationException($"the kill switch's state folder could not be made administrator-only ({problems[0]}). Delete {parent} and install again");
    }

    /// <summary>Administrator. Verify-or-revert: true only when every step and check passed; otherwise everything was undone.</summary>
    public static async Task<bool> InstallAsync(string engines, string app, Action<string> note, CancellationToken ct = default)
    {
        var profile = KillSwitchProfile.Current;
        if (!IsAdministrator()) { note("Run as administrator. Nothing was changed."); return false; }
        engines = Path.GetFullPath(engines); app = Path.GetFullPath(app);
        var failed = Preconditions(engines, app).Where(p => !p.Ok).ToList();
        foreach (var (_, line) in failed) note("STOP  " + line);
        if (failed.Count > 0) { note("Preconditions not met. Nothing was changed."); return false; }
        var rdpBefore = RdpRules(); var rdpListening = RdpListening(); var foreignBefore = ForeignRules(profile.Group);
        note($"Preconditions met. Remote Desktop listening: {rdpListening}; other firewall rules recorded: {foreignBefore.Count}.");
        void Stage(string stage) { if (TestIsolation.Active && Environment.GetEnvironmentVariable(FailVariable) == stage) throw new InvalidOperationException($"injected test failure at stage '{stage}'"); }
        try
        {
            SecureStateFolder(FirewallEnforcement.ProtectedStateFolder(profile.Group));
            note($"0. State and log folder (administrators only): {FirewallEnforcement.ProtectedStateFolder(profile.Group)}");
            var programs = FirewallEnforcement.ProtectedPrograms(engines, app);
            var exceptions = ProxyFirewallExceptions.Load(engines);
            note("1. Rules: " + FirewallEnforcement.Sync(programs, profile.Group, FirewallEnforcement.InboundOnlyPrograms(app), app, exceptions)
                + (exceptions.Count > 0 ? $" Proxy exceptions for AutoWeaver.exe: {string.Join(", ", exceptions.Select(e => e.Address + ":" + e.Port))}." : ""));
            using (FirewallEnforcement.RuleSnapshot())   // read after the sync above, once for every program
            {
            var uncovered = programs.Where(p => !FirewallEnforcement.Verify(p, profile.Group, p.Equals(app, StringComparison.OrdinalIgnoreCase) ? exceptions : []).Ok).ToList();
            if (uncovered.Count > 0) throw new InvalidOperationException("not covered after sync: " + string.Join("; ", uncovered));
            note($"   verified: {programs.Count} program(s) covered, {GroupRules(profile.Group).Count} rule(s).");
            }
            Stage("rules");

            note($"2. Sync task \"{profile.SyncTask}\" (SYSTEM, at start-up and every minute).");
            RegisterSyncTask(engines, app, profile);
            var result = await RunTaskOnceAsync(profile.SyncTask, ct);
            if (result != 0) throw new InvalidOperationException($"the sync task did not run successfully (result 0x{result:X8})");
            note("   installed and ran successfully.");
            Stage("task");

            if (profile.MachinePolicy)
            {
                using var key = Registry.LocalMachine.CreateSubKey(FirewallEnforcement.PolicyKey, true);
                key.SetValue(FirewallEnforcement.PolicyValue, "required");
                note($"3. Machine policy set: HKLM\\{FirewallEnforcement.PolicyKey}\\{FirewallEnforcement.PolicyValue} = required.");
            }
            else note("3. Machine policy: not written by a test installation.");
            Stage("policy");

            note("4. Verification under enforcement (real VPN, installed engines, read-only):");
            foreach (var check in new[] { "background", "studio" })
            {
                var (ok, summary) = await RunLeakCheckAsync(app, engines, check, ct);
                note($"   {(check == "background" ? "Background (Patchright)" : "Studio (WebView2)")} leak check: {summary}");
                if (!ok) throw new InvalidOperationException($"the {check} leak check failed");
            }
            Stage("verify");
            if (RdpRules() != rdpBefore) throw new InvalidOperationException("the Remote Desktop firewall rules changed");
            if (rdpListening && !RdpListening()) throw new InvalidOperationException("Remote Desktop stopped listening");
            var foreignAfter = ForeignRules(profile.Group);
            if (!foreignAfter.SetEquals(foreignBefore)) throw new InvalidOperationException($"other firewall rules changed ({foreignBefore.Except(foreignAfter).Count()} removed or altered, {foreignAfter.Except(foreignBefore).Count()} added)");
            note($"   Remote Desktop unchanged (listening: {rdpListening}); all {foreignAfter.Count} other firewall rules unchanged.");
            note("ACTIVATED: " + GetState(engines, app, profile).Describe());
            return true;
        }
        catch (Exception ex)
        {
            note("FAILED: " + ex.Message + ". Reverting everything…");
            var reverted = Disable(note, profile);
            note(reverted ? "Reverted: no kill switch rule, task or policy is left. NOT activated." : "REVERT INCOMPLETE: run scripts\\Emergency-Disable-AutoWeaverKillSwitch.ps1 as administrator.");
            return false;
        }
    }

    /// <summary>Administrator. The sync task first (so nothing re-adds rules), then the rules, then the policy. True when nothing is left.</summary>
    public static bool Disable(Action<string> note, KillSwitchProfile? profile = null)
    {
        profile ??= KillSwitchProfile.Current;
        if (!IsAdministrator()) { note("Run as administrator. Nothing was changed."); return false; }
        try { DeleteTask(profile.SyncTask); note($"Sync task \"{profile.SyncTask}\" removed."); } catch (Exception ex) { note("Sync task: " + ex.Message); }
        try { note("Rules: " + FirewallEnforcement.Remove(profile.Group)); } catch (Exception ex) { note("Rules: " + ex.Message); }
        if (profile.MachinePolicy)
            try { using var key = Registry.LocalMachine.OpenSubKey(FirewallEnforcement.PolicyKey, true); key?.DeleteValue(FirewallEnforcement.PolicyValue, false); note("Machine policy removed."); }
            catch (Exception ex) { note("Machine policy: " + ex.Message); }
        int left;
        try { left = GroupRules(profile.Group).Count; }
        catch (Exception ex) { left = -1; note("Rules could not be read afterwards (" + ex.Message + "). Run scripts\\Emergency-Disable-AutoWeaverKillSwitch.ps1 as administrator to be sure."); }
        var task = TaskExists(profile.SyncTask); var policy = profile.MachinePolicy && PolicySet();
        note($"After disable: {(left < 0 ? "unknown number of" : left.ToString())} rule(s), sync task {(task ? "STILL PRESENT" : "absent")}, policy {(policy ? "STILL SET" : "absent")}.");
        return left == 0 && !task && !policy;
    }

    // ---- read-only helpers ----
    public static bool IsAdministrator() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public static bool PolicySet() => string.Equals(FirewallEnforcement.MachinePolicy(), "required", StringComparison.OrdinalIgnoreCase);

    // Rule readers share FirewallEnforcement.Rules(): one enumeration per RuleSnapshot() scope (see the 0.20.0 note there).
    public static List<string> GroupRules(string group) => FirewallEnforcement.Rules().Where(r => r.Grouping == group).Select(r => r.Name).ToList();

    /// <summary>
    /// Every firewall rule outside <paramref name="group"/>, as a comparable line: its ID (the registry value name, unique
    /// per store), store, name, group, direction, action, enabled state, program, addresses, protocol and ports. 0.20.4:
    /// keyed by ID, not only by display name (two rules may share a name, so a rule replaced by another of the same name
    /// went unnoticed). Only the local and Group Policy stores are read; MDM/Intune rules are in neither (see
    /// docs/release-0.20.4/STABILITY-FINDINGS.md), so a change there is not seen here.
    /// </summary>
    public static HashSet<string> ForeignRules(string group) => FirewallEnforcement.Rules().Where(r => r.Grouping != group)
        .Select(r => $"{r.Id}|{(r.PolicyStore ? "gpo" : "local")}|{r.Name}|{r.Grouping}|{r.Direction}|{r.Action}|{r.Enabled}|{r.Application}|{r.RemoteAddresses}|{r.Protocol}|{r.RemotePorts}|{r.LocalPorts}|{r.Unconditional}").ToHashSet(StringComparer.Ordinal);

    public static string RdpRules()
    {
        var lines = FirewallEnforcement.Rules().Where(r => r.Grouping == RdpGroup).Select(r => $"{r.Name}|{r.Enabled}|{r.Action}|{r.Direction}|{r.LocalPorts}").ToList();
        lines.Sort(StringComparer.Ordinal);
        return string.Join("\n", lines);
    }

    public static int RdpPort()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
        return key?.GetValue("PortNumber") is int port ? port : 3389;
    }
    public static bool RdpListening() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == RdpPort());

    public static bool TaskExists(string name)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try { service.Connect(); try { service.GetFolder("\\").GetTask(name); return true; } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or COMException) { return false; } }
        finally { Marshal.FinalReleaseComObject(service); }
    }

    // ---- changes (administrator) ----
    private static void RegisterSyncTask(string engines, string app, KillSwitchProfile profile)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try
        {
            service.Connect();
            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "AutoWeaver: keeps the firewall block rules current for AutoWeaver's own browsers (block rules only).";
            definition.Principal.UserId = "SYSTEM";
            definition.Principal.LogonType = 5;   // TASK_LOGON_SERVICE_ACCOUNT
            definition.Principal.RunLevel = 1;    // highest
            definition.Settings.Enabled = true;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.ExecutionTimeLimit = "PT5M";
            definition.Settings.MultipleInstances = 2;   // ignore a new start while one runs
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Triggers.Create(8);   // at start-up
            dynamic every = definition.Triggers.Create(1);
            every.StartBoundary = DateTime.Now.AddMinutes(1).ToString("yyyy-MM-dd'T'HH:mm:ss");
            every.Repetition.Interval = "PT1M";
            every.Repetition.StopAtDurationEnd = false;
            dynamic action = definition.Actions.Create(0);
            action.Path = app;
            action.Arguments = SyncArguments(engines, app, profile);
            action.WorkingDirectory = Path.GetDirectoryName(app);
            service.GetFolder("\\").RegisterTaskDefinition(profile.SyncTask, definition, 6, "SYSTEM", null, 5, null);
        }
        finally { Marshal.FinalReleaseComObject(service); }
    }

    private static async Task<int> RunTaskOnceAsync(string name, CancellationToken ct)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try
        {
            service.Connect();
            dynamic task = service.GetFolder("\\").GetTask(name);
            DateTime before = task.LastRunTime;
            task.Run(null);
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(120))
            {
                await Task.Delay(1000, ct);
                task = service.GetFolder("\\").GetTask(name);
                int state = task.State; int result = task.LastTaskResult;
                if (state != 4 && (DateTime)task.LastRunTime > before && result != 267009 && result != 267011) return result;
            }
            return unchecked((int)0x8004131F);
        }
        finally { Marshal.FinalReleaseComObject(service); }
    }

    private static void DeleteTask(string name)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try
        {
            service.Connect();
            try { service.GetFolder("\\").GetTask(name).Stop(0); } catch { }
            try { service.GetFolder("\\").DeleteTask(name, 0); } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or COMException) { }
        }
        finally { Marshal.FinalReleaseComObject(service); }
    }

    /// <summary>
    /// A real-VPN leak check in a separate test process. In production it uses the INSTALLED engines read-only (the
    /// engine store refuses any change); a test installation passes its own test engines through the environment.
    /// </summary>
    internal static TimeSpan LeakCheckTimeout = TimeSpan.FromMinutes(10);
    internal static async Task<(bool Ok, string Summary)> RunLeakCheckAsync(string app, string engines, string check, CancellationToken ct)
    {
        var info = new ProcessStartInfo(app, "--network-leak-check-" + check) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app)! };
        if (!TestIsolation.Active) { info.Environment["AW_ENGINES_DIR"] = engines; info.Environment[TestIsolation.EnginesReadOnlyVariable] = "1"; }
        var output = Path.Combine(Path.GetDirectoryName(app)!, $"network-leak-{check}.txt");
        try { File.Delete(output); } catch { }
        using var process = Process.Start(info)!;
        try { await process.WaitForExitAsync(ct).WaitAsync(LeakCheckTimeout, ct); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // 0.20.4: a leak check that hangs (or an install that is cancelled) no longer leaves its test process, its
            // browsers and its VPN helper running.
            ProcessRunner.End(process);
            if (ex is OperationCanceledException) throw;
            return (false, $"the leak check did not finish within {LeakCheckTimeout.TotalMinutes:0} minutes; it was ended");
        }
        var text = File.Exists(output) ? await File.ReadAllTextAsync(output, ct) : "";
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("PASS") || l.StartsWith("FAIL")).ToList();
        var failures = lines.Where(l => l.StartsWith("FAIL")).ToList();
        var ok = process.ExitCode == 0 && lines.Count > 0 && failures.Count == 0;
        return (ok, ok ? $"all {lines.Count} passed" : $"exit {process.ExitCode}; {(lines.Count == 0 ? "no results" : string.Join(" | ", failures.Take(3)))}");
    }
}

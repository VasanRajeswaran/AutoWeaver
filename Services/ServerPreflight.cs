using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace AutoWeaver.Services;

/// <summary>
/// Read-only deployment preflight for the server (Tools › Network kill switch › Run preflight, or
/// <c>AutoWeaver.exe --server-preflight --out report.txt [--vpn]</c>). It reads Windows, firewall, account, session,
/// remote access, runtime, task and network state, includes the kill switch preview, and proves it changed nothing:
/// the firewall rules, scheduled tasks, AutoWeaver's machine policy, the engines and data folders and the network
/// configuration are captured before and after and compared. With <c>--vpn</c> it also runs both real-VPN leak checks
/// against the installed engines (read-only). It never changes DHCP, adapters, DNS, gateways or routes.
/// </summary>
public static class ServerPreflight
{
    private sealed record Item(string Status, string Area, string Detail);

    public static async Task<string> RunAsync(string app, string engines, string data, bool vpn, Action<string>? progress = null, CancellationToken ct = default)
    {
        var items = new List<Item>();
        void Add(string status, string area, string detail) { items.Add(new(status, area, detail)); progress?.Invoke($"{status,-4} {area}: {detail}"); }
        progress?.Invoke("Capturing the before-state…");
        var before = Snapshot.Capture(engines, data);

        Safe("Windows", () => Windows(Add));
        Safe("Firewall", () => Firewall(Add));
        Safe("Account", () => Account(Add));
        Safe("Session", () => Session(Add));
        Safe("Remote access", () => RemoteAccess(Add));
        Safe("Runtime", () => Runtime(Add, app, engines, data));
        Safe("Tasks", () => Tasks(Add, app));
        Safe("Network", () => Network(Add));
        Safe("Power", () => Power(Add));
        Safe("Hyper-V", () => HyperV(Add));
        var preview = "";
        Safe("Kill switch", () =>
        {
            using var once = FirewallEnforcement.RuleSnapshot();
            preview = KillSwitch.Preview(engines, app, KillSwitchProfile.Production);
            var state = KillSwitch.GetState(engines, app, KillSwitchProfile.Production);
            Add("INFO", "Kill switch", state.Describe());
            var blocked = KillSwitch.Preconditions(engines, app).Where(p => !p.Ok).ToList();
            Add(blocked.Count == 0 ? "PASS" : "FAIL", "Kill switch", blocked.Count == 0 ? "every installation precondition is met (preview below)" : "installation would stop: " + string.Join("; ", blocked.Select(b => b.Line)));
            var script = Path.Combine(Path.GetDirectoryName(app)!, "scripts", "Emergency-Disable-AutoWeaverKillSwitch.ps1");
            Add(File.Exists(script) ? "PASS" : "WARN", "Rollback", File.Exists(script) ? "independent emergency script present (built-in Windows commands only): " + script : "emergency script missing from the release folder: " + script);
        });
        if (vpn)
            foreach (var check in new[] { "background", "studio" })
            {
                progress?.Invoke($"Running the {check} real-VPN leak check against the installed engines (read-only)…");
                try
                {
                    var (ok, summary) = await KillSwitch.RunLeakCheckAsync(app, engines, check, ct);
                    Add(ok ? "PASS" : "FAIL", "VPN", $"{(check == "background" ? "Background (Patchright)" : "Studio (WebView2)")} real-VPN leak check: {summary}");
                }
                catch (Exception ex) { Add("FAIL", "VPN", $"{check} leak check could not run: {ex.Message}"); }
            }
        else Add("INFO", "VPN", "not tested in this run (choose Run preflight with VPN, or add --vpn)");

        progress?.Invoke("Capturing the after-state…");
        var after = Snapshot.Capture(engines, data);
        var changes = before.Compare(after);
        Add(changes.Count == 0 ? "PASS" : "FAIL", "Read-only", changes.Count == 0
            ? "nothing changed: firewall rules, scheduled tasks, machine policy, engines folder, data folder (except the worker's queue), adapters, addresses, DHCP, DNS, gateways and routes are identical before and after"
            : "CHANGED during the preflight: " + string.Join("; ", changes.Take(12)));

        var text = new StringBuilder();
        text.AppendLine($"AutoWeaver server preflight · {Environment.MachineName} · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · AutoWeaver {typeof(ServerPreflight).Assembly.GetName().Version}");
        text.AppendLine($"Run as {WindowsIdentity.GetCurrent().Name}{(KillSwitch.IsAdministrator() ? " (administrator)" : " (not elevated: a few checks need administrator rights and say so)")}. READ-ONLY.");
        text.AppendLine($"Summary: {items.Count(i => i.Status == "PASS")} pass, {items.Count(i => i.Status == "WARN")} warning, {items.Count(i => i.Status == "FAIL")} fail, {items.Count(i => i.Status == "INFO")} information.");
        text.AppendLine();
        foreach (var group in items.GroupBy(i => i.Area))
        {
            text.AppendLine(group.Key.ToUpperInvariant());
            foreach (var item in group) text.AppendLine($"  {item.Status,-4}  {item.Detail}");
        }
        text.AppendLine();
        text.AppendLine(new string('-', 100));
        text.AppendLine(preview);
        return text.ToString();

        void Safe(string area, Action check) { try { check(); } catch (Exception ex) { Add("WARN", area, "could not be read: " + ex.Message); } }
    }

    private static void Windows(Action<string, string, string> add)
    {
        using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")!;
        var type = nt.GetValue("InstallationType") as string ?? "";
        var build = $"{nt.GetValue("CurrentBuild")}.{nt.GetValue("UBR")}";
        add(type.Contains("Server") ? "PASS" : "INFO", "Windows", $"{nt.GetValue("ProductName")} ({nt.GetValue("EditionID")}, {type}), version {nt.GetValue("DisplayVersion")}, build {build}, {(Environment.Is64BitOperatingSystem ? "64-bit" : "32-BIT")}"
            + (type.Contains("Server") ? "" : " — not Windows Server; results still apply to this computer"));
        if (!Environment.Is64BitOperatingSystem) add("FAIL", "Windows", "AutoWeaver's engines are 64-bit only");
        var pending = new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired" }
            .Any(k => { using var key = Registry.LocalMachine.OpenSubKey(k); return key != null; });
        add(pending ? "WARN" : "PASS", "Windows", pending ? "a restart is pending (updates): restart before deploying" : "no restart pending");
        add("INFO", "Windows", $"up {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm} (days.hours:minutes); {Environment.ProcessorCount} logical processors; {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024 / 1024.0:0.#} GB memory");
    }

    private static void Firewall(Action<string, string, string> add)
    {
        var (current, on, outbound, modify) = FirewallEnforcement.QueryService(policy => ((int)policy.CurrentProfileTypes,
            new[] { (bool)policy.FirewallEnabled[1], (bool)policy.FirewallEnabled[2], (bool)policy.FirewallEnabled[4] },
            new[] { (int)policy.DefaultOutboundAction[1], (int)policy.DefaultOutboundAction[2], (int)policy.DefaultOutboundAction[4] },
            (int)policy.LocalPolicyModifyState));
        foreach (var (type, index, name) in new[] { (1, 0, "Domain"), (2, 1, "Private"), (4, 2, "Public") })
            add(on[index] ? "PASS" : "FAIL", "Firewall", $"{name} profile {(on[index] ? "on" : "OFF")}{((current & type) != 0 ? " (active)" : "")}; default outbound {(outbound[index] == 0 ? "block" : "allow")}");
        add(modify == 0 ? "PASS" : "FAIL", "Firewall", modify == 0 ? "local rules take effect (no Group Policy override)" : $"Group Policy overrides local rules (state {modify}): AutoWeaver's rules might be ignored");
        foreach (var hive in new[] { "DomainProfile", "PrivateProfile", "PublicProfile" })
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Policies\Microsoft\WindowsFirewall\{hive}");
            if (key == null) continue;
            add(key.GetValue("AllowLocalPolicyMerge") is int merge && merge == 0 ? "FAIL" : "INFO", "Firewall", $"Group Policy firewall settings present for {hive}" + (key.GetValue("AllowLocalPolicyMerge") is int m && m == 0 ? ": local rules are NOT merged" : ""));
        }
        var service = Process.GetProcessesByName("svchost").Length > 0;   // presence only; the COM read above already proves the service answers
        using (FirewallEnforcement.RuleSnapshot())
        add("INFO", "Firewall", $"AutoWeaver rules now: production group {KillSwitch.GroupRules(FirewallEnforcement.Group).Count}, test group {KillSwitch.GroupRules(FirewallEnforcement.TestGroup).Count}");
        var machinePolicy = FirewallEnforcement.MachinePolicy();
        add("INFO", "Firewall", $"machine policy HKLM\\{FirewallEnforcement.PolicyKey}\\{FirewallEnforcement.PolicyValue}: {machinePolicy ?? "not set"}");
        _ = service;
    }

    private static void Account(Action<string, string, string> add)
    {
        var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        var admin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        add("INFO", "Account", $"{identity.Name} (SID {identity.User}); {(identity.Name.StartsWith(Environment.MachineName + "\\", StringComparison.OrdinalIgnoreCase) ? "local account" : "domain or Microsoft account")}; elevated now: {admin}");
        // Under UAC a non-elevated token carries Administrators as deny-only, so read the local group itself.
        var adminMember = admin || LocalAdministrators().Any(m => m.Equals(identity.Name, StringComparison.OrdinalIgnoreCase));
        add(adminMember ? "PASS" : "WARN", "Account", adminMember ? "member of Administrators (needed once, to install the kill switch and the worker's start-up trigger)" : "not a member of Administrators: an administrator must install the kill switch");
        var lockout = System.Text.RegularExpressions.Regex.Match(Run("net", "accounts"), @"Lockout threshold:\s*(\S+)");
        add("INFO", "Account", $"account lockout threshold: {(lockout.Success ? lockout.Groups[1].Value : "unknown")} failed sign-ins. AutoWeaver's browsers make no sign-in attempts (Chromium's blank-password check is pre-answered in every new profile)");
        if (!admin) { add("INFO", "Account", "batch-logon right (\"Log on as a batch job\", needed by the Server Worker task): run the preflight as administrator to check it"); return; }
        try
        {
            // Failed sign-ins (event 4625) in the last 24 hours made by AutoWeaver's own browsers would mean the lockout fix is not in effect.
            var query = new System.Diagnostics.Eventing.Reader.EventLogQuery("Security", System.Diagnostics.Eventing.Reader.PathType.LogName, "*[System[(EventID=4625) and TimeCreated[timediff(@SystemTime) <= 86400000]]]");
            int fromBrowsers = 0, total = 0;
            using (var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query))
                for (var e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
                    using (e) { total++; if (System.Text.RegularExpressions.Regex.IsMatch(e.ToXml(), @"\\(chrome|msedge|msedgewebview2)\.exe<", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) fromBrowsers++; }
            add(fromBrowsers == 0 ? "PASS" : "WARN", "Account", $"failed sign-ins in the last 24 hours: {total}, of which from Chromium-based browsers (Chrome, Edge, WebView2): {fromBrowsers}"
                + (fromBrowsers > 0 ? " — Chromium's blank-password check. AutoWeaver 0.9.23 profiles no longer make it; browsers started by other programs or older AutoWeaver builds still can (compare the times)" : ""));
        }
        catch (Exception ex) { add("INFO", "Account", "failed sign-ins could not be read: " + ex.Message); }
        var sids = new List<SecurityIdentifier> { identity.User! };
        sids.AddRange(identity.Groups!.OfType<SecurityIdentifier>());
        var rights = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var deny = new List<string>();
        foreach (var sid in sids)
            foreach (var right in Lsa.Rights(sid))
            {
                rights.Add(right);
                if (right is "SeDenyBatchLogonRight") deny.Add(Name(sid));
            }
        var batchFrom = sids.Where(s => Lsa.Rights(s).Contains("SeBatchLogonRight", StringComparer.OrdinalIgnoreCase)).Select(Name).ToList();
        add(deny.Count > 0 ? "FAIL" : batchFrom.Count > 0 ? "PASS" : "FAIL", "Account",
            deny.Count > 0 ? "\"Deny log on as a batch job\" applies to " + string.Join(", ", deny) + ": the Server Worker task cannot run"
            : batchFrom.Count > 0 ? "\"Log on as a batch job\" granted (through " + string.Join(", ", batchFrom) + ")"
            : "\"Log on as a batch job\" is not granted to this account or its groups: the Server Worker task cannot run");
        static string Name(SecurityIdentifier sid) { try { return sid.Translate(typeof(NTAccount)).Value; } catch { return sid.Value; } }
    }

    private static List<string> LocalAdministrators()
    {
        var group = new SecurityIdentifier("S-1-5-32-544").Translate(typeof(NTAccount)).Value.Split('\\').Last();
        var lines = Run("net", $"localgroup \"{group}\"").Split('\n').Select(l => l.Trim()).ToList();
        var start = lines.FindIndex(l => l.StartsWith("---", StringComparison.Ordinal));
        return start < 0 ? [] : lines.Skip(start + 1).Where(l => l.Length > 0 && !l.StartsWith("The command", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Contains('\\') ? l : Environment.MachineName + "\\" + l).ToList();
    }

    private static void Session(Action<string, string, string> add)
    {
        var id = Process.GetCurrentProcess().SessionId;
        var name = Environment.GetEnvironmentVariable("SESSIONNAME") ?? "";
        add("INFO", "Session", $"this preflight runs in session {id} ({(name.StartsWith("RDP", StringComparison.OrdinalIgnoreCase) ? "Remote Desktop " + name : name.Length > 0 ? name : "unknown")}); the Server Worker runs in session 0 (no desktop), independent of any sign-in or Remote Desktop session");
        add("INFO", "Session", "the Server Worker uses the Background engine only: browser-level input (no Windows cursor, no desktop). Studio replays that move the real Windows cursor need a signed-in, unlocked desktop and are never used for unattended schedules");
    }

    private static void RemoteAccess(Action<string, string, string> add)
    {
        using var ts = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server");
        var enabled = ts?.GetValue("fDenyTSConnections") is int deny && deny == 0;
        using var tcp = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
        var nla = tcp?.GetValue("UserAuthentication") is int n && n == 1;
        var port = KillSwitch.RdpPort();
        var listening = KillSwitch.RdpListening();
        add(enabled ? "INFO" : "INFO", "Remote access", $"Remote Desktop {(enabled ? "enabled" : "disabled")}; port {port}; listening {listening}; Network Level Authentication {(nla ? "on" : "off")}");
        var rules = KillSwitch.RdpRules().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        add("INFO", "Remote access", $"Remote Desktop firewall rules: {rules.Length} ({rules.Count(r => r.Split('|')[1] == "True")} enabled). The kill switch never touches them; installation verifies they and the listener are unchanged");
        if (enabled && !listening) add("WARN", "Remote access", "Remote Desktop is enabled but not listening");
        foreach (var svc in new[] { "sshd", "WinRM" })
        {
            var running = ServiceRunning(svc);
            if (running != null) add("INFO", "Remote access", $"{svc}: {(running.Value ? "running" : "installed, stopped")} (an alternative way in if Remote Desktop is lost)");
        }
        add("INFO", "Remote access", "keep a console or out-of-band way in (hypervisor console, iDRAC/iLO, provider rescue console) for the first activation");
    }

    private static void Runtime(Action<string, string, string> add, string app, string engines, string data)
    {
        var version = FileVersionInfo.GetVersionInfo(app);
        add(File.Exists(app) ? "PASS" : "FAIL", "Runtime", $"AutoWeaver {version.ProductVersion} at {app}");
        var appDir = Path.GetDirectoryName(app)!;
        if (appDir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) || appDir.Contains(@"\Downloads\", StringComparison.OrdinalIgnoreCase))
            add("WARN", "Runtime", "the release runs from a temporary or Downloads folder: move it to a stable folder first (the worker task and the rules name this path)");
        var wireproxy = Path.Combine(appDir, "Assets", "Tools", "wireproxy.exe");
        add(File.Exists(wireproxy) ? "PASS" : "FAIL", "Runtime", "VPN client (never blocked): " + wireproxy);
        var drivers = Directory.Exists(Path.Combine(appDir, ".playwright")) ? Directory.GetFiles(Path.Combine(appDir, ".playwright"), "*.exe", SearchOption.AllDirectories) : [];
        add("INFO", "Runtime", $"bundled driver: {(drivers.Length == 0 ? "none" : string.Join(", ", drivers))}");
        add(Directory.Exists(data) ? "PASS" : "WARN", "Runtime", "data folder: " + data + (Directory.Exists(data) ? "" : " (not created yet: open AutoWeaver once)"));
        var profiles = Path.Combine(data, "VpnProfiles");
        var count = Directory.Exists(profiles) ? Directory.GetFiles(profiles, "*", SearchOption.AllDirectories).Length : 0;
        add(count > 0 ? "PASS" : "FAIL", "Runtime", $"VPN profiles: {count} file(s) in {profiles}{(count == 0 ? " — import NordVPN profiles under this Windows account" : "")}");
        add("INFO", "Runtime", "engines folder: " + engines);
        EngineManifest? manifest = null;
        try { var path = Path.Combine(engines, "manifest.json"); manifest = File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<EngineManifest>(File.ReadAllText(path)) : null; }
        catch (Exception ex) { add("FAIL", "Runtime", "engines manifest unreadable (enforcement then counts as required): " + ex.Message); }
        if (manifest == null) { add("WARN", "Runtime", "no engines manifest yet: open AutoWeaver and choose Install in Preferences › System › Browser & engine updates"); return; }
        foreach (var component in new[] { EngineStore.Patchright, EngineStore.Browser, EngineStore.WebView2 })
        {
            var state = manifest.Component(component);
            var active = state.Active;
            var exists = active != null && (File.Exists(active.Path) || Directory.Exists(active.Path));
            add(active == null ? (component == EngineStore.Patchright ? "INFO" : "FAIL") : exists ? "PASS" : "FAIL", "Runtime",
                $"{component}: {(active == null ? "none verified" : $"{active.Version} · {active.Path}{(exists ? "" : " (MISSING)")}")}{(state.Previous != null ? $"; previous {state.Previous.Version}" : "")}");
        }
        add("INFO", "Runtime", $"background browser choice: {manifest.BackgroundBrowser}; studio runtime: {manifest.StudioRuntime}; automatic updates: {manifest.TestNewerVersions}; enforcement setting: {manifest.FirewallEnforcement}");
        if (manifest.BackgroundBrowser != "private") add("FAIL", "Runtime", "the installed Edge is chosen for background runs: it can't be isolated, and it is refused under enforcement");
        var programs = FirewallEnforcement.ProtectedPrograms(engines, app);
        using (FirewallEnforcement.RuleSnapshot())
        add("INFO", "Runtime", $"{programs.Count} executable(s) would be protected; covered by production rules now: {programs.Count(p => FirewallEnforcement.Verify(p, FirewallEnforcement.Group).Ok)}");
        var drive = new DriveInfo(Path.GetPathRoot(engines)!);
        add(drive.AvailableFreeSpace > 5L << 30 ? "PASS" : "WARN", "Runtime", $"free space on {drive.Name}: {drive.AvailableFreeSpace / 1024.0 / 1024 / 1024:0.0} GB (updates need about 2 GB)");
    }

    private static void Tasks(Action<string, string, string> add, string app)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        try
        {
            service.Connect();
            var found = 0;
            foreach (dynamic task in service.GetFolder("\\").GetTasks(1))
            {
                string name = task.Name;
                if (!name.StartsWith("AutoWeaver", StringComparison.OrdinalIgnoreCase)) continue;
                found++;
                dynamic definition = task.Definition;
                var triggers = new List<string>(); var supervised = false;
                foreach (dynamic trigger in definition.Triggers)
                {
                    int type = trigger.Type; string interval = trigger.Repetition.Interval ?? "";
                    triggers.Add(type switch { 8 => "at start-up", 1 => "time" + (interval.Length > 0 ? " every " + interval : ""), 9 => "at logon", _ => "type " + type });
                    supervised |= type == 1 && interval.Length > 0;
                }
                var path = ""; var args = "";
                foreach (dynamic action in definition.Actions) if ((int)action.Type == 0) { path = action.Path; args = action.Arguments ?? ""; }
                int logon = definition.Principal.LogonType;
                var sameBuild = string.Equals(Path.GetFullPath(path.Trim('"')), Path.GetFullPath(app), StringComparison.OrdinalIgnoreCase);
                var worker = name == ServerWorkerInstaller.TaskName;
                add(worker && (!sameBuild || !supervised) ? "WARN" : "INFO", "Tasks",
                    $"{name}: {(bool)task.Enabled switch { true => "enabled", false => "DISABLED" }}, state {(int)task.State}, last result 0x{(int)task.LastTaskResult:X8}, account {definition.Principal.UserId} (logon type {logon}), triggers [{string.Join(", ", triggers)}], runs {path} {args}"
                    + (worker && !sameBuild ? " — a DIFFERENT AutoWeaver folder: reinstall the worker from this release" : "")
                    + (worker && !supervised ? " — no crash supervision (from before 0.9.22): reinstall the worker" : ""));
            }
            if (found == 0) add("INFO", "Tasks", "no AutoWeaver scheduled tasks are installed");
        }
        finally { Marshal.FinalReleaseComObject(service); }
    }

    private static void Network(Action<string, string, string> add)
    {
        // Adapters that carry an address (filter drivers and miniports without one are left out).
        var up = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
            && n.GetIPProperties().UnicastAddresses.Any(a => !a.Address.IsIPv6LinkLocal)).ToList();
        foreach (var nic in up)
        {
            var ip = nic.GetIPProperties();
            var v4 = ip.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => $"{a.Address}/{a.PrefixLength}");
            var v6 = ip.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal).Select(a => a.Address.ToString());
            bool? dhcp = null; try { dhcp = ip.GetIPv4Properties()?.IsDhcpEnabled; } catch { }
            add("INFO", "Network", $"{nic.Name} ({nic.Description}): DHCP {(dhcp == null ? "n/a" : dhcp.Value ? "on" : "off")}; IPv4 {string.Join(", ", v4)}; global IPv6 {(v6.Any() ? string.Join(", ", v6) : "none")}; gateway {string.Join(", ", ip.GatewayAddresses.Select(g => g.Address))}; DNS {string.Join(", ", ip.DnsAddresses)}");
            if (System.Text.RegularExpressions.Regex.IsMatch(nic.Description + " " + nic.Name, "VPN|TAP|WireGuard|NordLynx|Wintun|OpenVPN|Tunnel", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                add("WARN", "Network", $"another VPN adapter is up ({nic.Name}): it can change the route to the NordVPN servers; AutoWeaver's own tunnel needs no adapter");
        }
        var dns = up.SelectMany(n => n.GetIPProperties().DnsAddresses).Distinct().ToList();
        add("INFO", "DNS", $"Windows' DNS Client service sends lookups to: {string.Join(", ", dns)}. AutoWeaver's browsers resolve names through the VPN; the service itself can't be blocked per program (see docs/DNS-AND-HYPERV.md). Nothing here is changed");
        add("INFO", "DNS", "the VPN client (wireproxy.exe) looks up the NordVPN server names through this DNS; that reveals only that a NordVPN server is used");
        var proxy = Run("netsh", "winhttp show proxy");
        add("INFO", "Network", "system (WinHTTP) proxy: " + (proxy.Contains("Direct access", StringComparison.OrdinalIgnoreCase) ? "none (direct)" : proxy.Replace("\r", " ").Replace("\n", " ").Trim()));
    }

    private static void Power(Action<string, string, string> add)
    {
        var text = Run("powercfg", "/query SCHEME_CURRENT SUB_SLEEP STANDBYIDLE");
        var ac = System.Text.RegularExpressions.Regex.Match(text, @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)");
        if (!ac.Success) { add("INFO", "Power", "sleep setting could not be read"); return; }
        var seconds = Convert.ToInt32(ac.Groups[1].Value, 16);
        add(seconds == 0 ? "PASS" : "WARN", "Power", seconds == 0 ? "never sleeps on mains power" : $"sleeps after {seconds / 60} minute(s) on mains power: scheduled runs stop while asleep");
    }

    private static void HyperV(Action<string, string, string> add)
    {
        var vmms = ServiceRunning("vmms");
        add("INFO", "Hyper-V", vmms == null ? "Hyper-V is not installed (the VPN-only VM design would need it, or another hypervisor)" : $"Hyper-V Virtual Machine Management is {(vmms.Value ? "running" : "installed, stopped")}. Nothing is changed here; the VM design needs separate approval");
    }

    private static bool? ServiceRunning(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        if (key == null) return null;
        var text = Run("sc.exe", "query " + name);
        return text.Contains("RUNNING", StringComparison.Ordinal);
    }

    // 0.20.4: bounded (the read used to block for ever on a hung command, and stderr was never drained); a command that
    // times out is ended and reported as no output.
    private static string Run(string file, string args) => ProcessRunner.Run(file, args, TimeSpan.FromSeconds(15)).Output;

    /// <summary>Everything the preflight (or a preview) must leave unchanged, captured for comparison.</summary>
    public sealed class Snapshot
    {
        private readonly Dictionary<string, string> _parts = new();
        public static Snapshot Capture(string engines, string data)
        {
            var s = new Snapshot();
            s._parts["firewall rules"] = string.Join("\n", KillSwitch.ForeignRules("\0").OrderBy(x => x, StringComparer.Ordinal));
            s._parts["firewall profiles"] = Profiles();
            s._parts["scheduled tasks"] = TaskDefinitions();
            s._parts["machine policy"] = PolicyValues();
            s._parts["engines folder"] = Tree(engines, null);
            s._parts["data folder"] = Tree(data, "BackgroundRuns");
            s._parts["adapters, addresses, DHCP, DNS, gateways"] = Adapters();
            s._parts["route table"] = Run("route.exe", "print");
            s._parts["WinHTTP proxy"] = Run("netsh", "winhttp show proxy");
            return s;
        }
        public List<string> Compare(Snapshot after) => _parts.Where(p => after._parts.GetValueOrDefault(p.Key) != p.Value)
            .Select(p => $"{p.Key} ({Difference(p.Value, after._parts.GetValueOrDefault(p.Key) ?? "")})").ToList();
        public string Hash(string part) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_parts[part])))[..16];

        private static string Difference(string a, string b)
        {
            var x = a.Split('\n').ToHashSet(); var y = b.Split('\n').ToHashSet();
            var gone = x.Except(y).Take(2).ToList(); var added = y.Except(x).Take(2).ToList();
            return $"removed/changed: {(gone.Count == 0 ? "-" : string.Join(" ¦ ", gone))}; added: {(added.Count == 0 ? "-" : string.Join(" ¦ ", added))}";
        }
        private static string Profiles()
        {
            try { return FirewallEnforcement.QueryService(policy => string.Join(",", new[] { 1, 2, 4 }.Select(t => $"{t}:{(bool)policy.FirewallEnabled[t]}:{(int)policy.DefaultOutboundAction[t]}:{(int)policy.DefaultInboundAction[t]}"))); }
            catch (InvalidOperationException ex) { return "not read: " + ex.Message; }   // refused in a test process (security review, 21 Nov)
        }
        private static string TaskDefinitions()
        {
            var lines = new List<string>();
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            try
            {
                service.Connect();
                void Walk(dynamic folder)
                {
                    foreach (dynamic task in folder.GetTasks(1))
                        // The definition that matters (account, triggers, actions), not the whole XML: Windows reschedules some of
                        // its own tasks by rewriting their start times, which is not a change made by AutoWeaver.
                        try
                        {
                            dynamic d = task.Definition;
                            var parts = new List<string> { (string)task.Path, ((bool)task.Enabled).ToString(), (string?)d.Principal.UserId ?? "", ((int)d.Principal.LogonType).ToString() };
                            foreach (dynamic t in d.Triggers) parts.Add($"trigger {(int)t.Type} {(string?)t.Repetition.Interval}");
                            foreach (dynamic a in d.Actions) parts.Add((int)a.Type == 0 ? $"run {(string?)a.Path} {(string?)a.Arguments}" : $"action {(int)a.Type}");
                            lines.Add(string.Join("|", parts));
                        }
                        catch { lines.Add((string)task.Path + "|unreadable"); }
                    foreach (dynamic sub in folder.GetFolders(0)) Walk(sub);
                }
                Walk(service.GetFolder("\\"));
            }
            finally { Marshal.FinalReleaseComObject(service); }
            lines.Sort(StringComparer.Ordinal);
            return string.Join("\n", lines);
        }
        private static string PolicyValues()
        {
            using var key = Registry.LocalMachine.OpenSubKey(FirewallEnforcement.PolicyKey);
            return key == null ? "(no key)" : string.Join(",", key.GetValueNames().Select(n => $"{n}={key.GetValue(n)}"));
        }
        private static string Tree(string root, string? skip)
        {
            if (!Directory.Exists(root)) return "(absent)";
            var lines = new List<string>();
            foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                var relative = Path.GetRelativePath(root, file);
                if (skip != null && relative.StartsWith(skip + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                var info = new FileInfo(file);
                lines.Add($"{relative}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            }
            foreach (var dir in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                var relative = Path.GetRelativePath(root, dir);
                if (skip != null && (relative.Equals(skip, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(skip + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
                lines.Add(relative + Path.DirectorySeparatorChar);
            }
            lines.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join("\n", lines);
        }
        private static string Adapters()
        {
            var lines = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().OrderBy(n => n.Id))
            {
                var ip = nic.GetIPProperties();
                bool? dhcp = null; try { dhcp = ip.GetIPv4Properties()?.IsDhcpEnabled; } catch { }
                lines.Add($"{nic.Id}|{nic.Name}|{nic.OperationalStatus}|dhcp {dhcp}|{string.Join(",", ip.UnicastAddresses.Select(a => a.Address + "/" + a.PrefixLength).Order())}|gw {string.Join(",", ip.GatewayAddresses.Select(g => g.Address.ToString()).Order())}|dns {string.Join(",", ip.DnsAddresses.Select(d => d.ToString()))}");
            }
            return string.Join("\n", lines);
        }
    }

    /// <summary>Reads (never changes) the user rights held by a SID. Needs administrator rights.</summary>
    private static class Lsa
    {
        [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes; public IntPtr SecurityDescriptor, SecurityQualityOfService; }
        [DllImport("advapi32.dll")] private static extern uint LsaOpenPolicy(IntPtr system, ref ObjectAttributes attributes, uint access, out IntPtr handle);
        [DllImport("advapi32.dll")] private static extern uint LsaEnumerateAccountRights(IntPtr policy, byte[] sid, out IntPtr rights, out uint count);
        [DllImport("advapi32.dll")] private static extern uint LsaFreeMemory(IntPtr buffer);
        [DllImport("advapi32.dll")] private static extern uint LsaClose(IntPtr handle);
        private const uint PolicyLookupNames = 0x00000800;
        public static List<string> Rights(SecurityIdentifier sid)
        {
            var list = new List<string>();
            var attributes = new ObjectAttributes();
            if (LsaOpenPolicy(IntPtr.Zero, ref attributes, PolicyLookupNames, out var policy) != 0) return list;
            try
            {
                var bytes = new byte[sid.BinaryLength]; sid.GetBinaryForm(bytes, 0);
                if (LsaEnumerateAccountRights(policy, bytes, out var rights, out var count) != 0) return list;   // no rights, or not found
                try
                {
                    var size = Marshal.SizeOf<UnicodeString>();
                    for (var i = 0; i < count; i++)
                    {
                        var item = Marshal.PtrToStructure<UnicodeString>(rights + i * size);
                        list.Add(Marshal.PtrToStringUni(item.Buffer, item.Length / 2));
                    }
                }
                finally { LsaFreeMemory(rights); }
            }
            finally { LsaClose(policy); }
            return list;
        }
    }
}

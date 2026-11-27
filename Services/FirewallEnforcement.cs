using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace AutoWeaver.Services;

/// <summary>
/// Windows Firewall enforcement for AutoWeaver's own executables (see docs/NETWORK-ENFORCEMENT.md).
/// <list type="bullet">
/// <item>Rules: for each executable, two outbound <b>block</b> rules (IPv4 and IPv6, every protocol) covering every
/// address except loopback. Block rules take precedence over any allow rule, so only the local gateway is reachable.</item>
/// <item>Scope: only executables inside AutoWeaver's engines folder, AutoWeaver.exe and its bundled Node driver. The
/// VPN helper (wireproxy.exe) is never blocked; your own Edge, other apps, Windows services and Remote Desktop are
/// untouched. Only block rules are ever written.</item>
/// <item>Fail closed: enforcement is required when the machine policy (HKLM, administrators only) or the manifest says
/// so, and also when the manifest exists but cannot be read. When required, a protected browser starts only after its
/// rules are verified; a new version is tested only after its rules are verified.</item>
/// <item>Sync (administrator) is additive: it adds missing rules and removes a rule only when its executable no longer
/// exists on disk. It refuses to act when the engines folder is missing or names no executable, so a wrong path or an
/// unreadable folder can never strip protection.</item>
/// </list>
/// </summary>
public static class FirewallEnforcement
{
    public const string Group = "AutoWeaver Isolation";
    /// <summary>The group used by controlled tests (the production group is refused to test processes).</summary>
    public const string TestGroup = TestIsolation.TestFirewallGroup;
    public const string PolicyKey = @"SOFTWARE\AutoWeaver";
    public const string PolicyValue = "FirewallEnforcement";
    private const string V4 = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255";
    private const string V6 = "::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";

    /// <summary>The machine policy value ("required" or null). Unreadable for any reason other than "not set" counts as required.</summary>
    public static Func<string?> MachinePolicy { get; set; } = () =>
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(PolicyKey);
            return key?.GetValue(PolicyValue) as string;
        }
        catch (Exception) { return "required"; }
    };

    /// <summary>Whether protected browsers may only start with verified firewall rules. Never silently false.</summary>
    public static bool Required()
    {
        if (string.Equals(MachinePolicy(), "required", StringComparison.OrdinalIgnoreCase)) return true;
        var manifest = EngineStore.Load(out var unreadable);
        return unreadable || manifest.FirewallEnforcement == "required";
    }

    /// <summary>The executables that must be isolated: everything under the engines root, AutoWeaver.exe and its bundled driver; never the VPN helper.</summary>
    public static List<string> ProtectedPrograms(string enginesRoot, string? appExecutable)
    {
        var list = new List<string>();
        // 0.20.4: junctions and symbolic links are skipped (never followed): the engines folder is user-writable and the
        // SYSTEM sync reads it, so a junction could otherwise make SYSTEM write block rules for programs elsewhere.
        // An unreadable subfolder still throws (fail closed: the sync refuses instead of protecting fewer programs).
        // 0.20.5: the walk is pinned (PinnedWalk): every folder is a handle that follows no link and cannot be renamed
        // while it is read, the root's real location is read back from its handle, and entries are listed from the
        // handles. Before, a junction swapped in between the SYSTEM task's check and Directory.GetFiles redirected one walk.
        if (Directory.Exists(enginesRoot))
            list.AddRange(PinnedWalk.Files(enginesRoot, IsExe).Where(p =>
                !p.Contains(Path.DirectorySeparatorChar + ".staging", StringComparison.Ordinal) &&
                !p.Contains(Path.DirectorySeparatorChar + "rejected" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
        if (appExecutable != null)
        {
            list.Add(appExecutable);
            var driver = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(appExecutable))!, ".playwright");
            if (Directory.Exists(driver)) list.AddRange(PinnedWalk.Files(driver, IsExe));
        }
        return list.Where(p => !Path.GetFileName(p).Equals("wireproxy.exe", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsExe(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Programs that get INBOUND block rules only: the VPN helper (wireproxy.exe) next to AutoWeaver.exe. Its WireGuard
    /// socket must send to the VPN server (outbound stays open, and replies to what it sent are admitted by Windows'
    /// stateful filtering), but nothing on the network may connect to it. A matching rule also stops Windows from
    /// creating its own "Query User" allow rules for it, which changed the firewall during earlier tests.
    /// </summary>
    public static List<string> InboundOnlyPrograms(string? appExecutable)
    {
        if (appExecutable == null) return [];
        var helper = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(appExecutable))!, "Assets", "Tools", "wireproxy.exe");
        return File.Exists(helper) ? [Path.GetFullPath(helper)] : [];
    }

    /// <summary>
    /// Whether <paramref name="program"/> has enabled IPv4 and IPv6 outbound block rules of the group covering every
    /// non-loopback address, and Windows Firewall is on for every active profile. Reads rules without elevation.
    /// </summary>
    /// <summary>The group checked by this process: the production group, or a test group named by AW_FIREWALL_GROUP in a test process only.</summary>
    public static string ActiveGroup => TestIsolation.Active && Environment.GetEnvironmentVariable("AW_FIREWALL_GROUP") is { Length: > 0 } test && test != Group ? test : Group;

    public static (bool Ok, string Detail) Verify(string program, string? group = null, IReadOnlyCollection<ProxyException>? exceptions = null)
    {
        group ??= ActiveGroup;
        // Only AutoWeaver.exe (the gateway) may have proxy exceptions; every other program must be fully blocked.
        exceptions ??= Path.GetFileName(program).Equals("AutoWeaver.exe", StringComparison.OrdinalIgnoreCase) ? ProxyFirewallExceptions.Load(EngineStore.Root) : [];
        try
        {
            var (active, enabled) = Profiles();
            foreach (var (type, index) in new[] { (1, 0), (2, 1), (4, 2) })
                if ((active & type) != 0 && !enabled[index]) return (false, "Windows Firewall is off for an active network profile.");
            List<ProxyFirewallExceptions.RuleInfo> rules = OutboundBlockRules(program, group);
            var (ok, detail) = ProxyFirewallExceptions.Covers(rules, exceptions);
            return ok ? (true, detail) : (false, detail + " for " + program);
        }
        catch (Exception ex) { return (false, "Firewall rules could not be read: " + ex.Message); }
    }

    private static List<ProxyFirewallExceptions.RuleInfo> OutboundBlockRules(string program, string group)
    {
        var localIgnored = LocalRulesIgnored();
        return Rules().Where(r => r.Grouping == group && r.Enabled && r.Direction == 2 && r.Action == 0 && Counts(r, localIgnored)
                && string.Equals(r.Application, program, StringComparison.OrdinalIgnoreCase))
            .Select(r => new ProxyFirewallExceptions.RuleInfo(r.Protocol, r.RemoteAddresses, r.Protocol is 6 or 17 ? r.RemotePorts : "")).ToList();
    }

    // ---- 0.20.0: Windows Firewall rules are read ONCE per operation, and never through the firewall service (21 Nov
    // 2026 incident). Enumerating the rules through INetFwPolicy2 asks the firewall service (MpsSvc) for the whole rule
    // list by RPC. A Windows defect in that RPC path (publicly reported, unfixed as of October 2026) can crash the service
    // while it answers, and Windows then stops the machine (bugcheck 0xEF CRITICAL_PROCESS_DIED): three times on the
    // owner's PC, the last while the Kill switch window enumerated all ~900 rules once per protected program. Now the
    // rules come from the registry store (ReadRules below), and inside a RuleSnapshot() scope every reader on that thread
    // reuses one copy.

    /// <summary>A firewall rule as plain data (read once; no COM object is kept).</summary>
    public sealed record FirewallRule(string Name, string Grouping, int Direction, int Action, bool Enabled, string Application,
        string RemoteAddresses, string RemotePorts, int Protocol, string LocalPorts)
    {
        /// <summary>The rule has no condition beyond direction, action, protocol, program, remote addresses and ports, and
        /// applies to every profile. Only such a rule can count as part of a block-all (security review, 21 Nov): a rule
        /// limited to one profile, a local address, an interface, a service, a package, a user or any unknown condition
        /// does not cover the program everywhere.</summary>
        public bool Unconditional { get; init; } = true;
        /// <summary>The rule's description (AutoWeaver.exe's outbound rules carry the proxy-exception signature in it).</summary>
        public string Description { get; init; } = "";
        /// <summary>From the Group Policy store (still enforced when Group Policy turns local rules off).</summary>
        public bool PolicyStore { get; init; }
        /// <summary>The rule's ID (its registry value name).</summary>
        public string Id { get; init; } = "";
    }

    [ThreadStatic] private static List<FirewallRule>? _snapshot;
    /// <summary>Enumerations of the firewall's rules this process made (checks: one per operation, not one per program).</summary>
    public static int RuleEnumerations => Volatile.Read(ref _enumerations);
    private static int _enumerations;
    /// <summary>Test hook: replaces the COM enumeration (unit tests never touch the real firewall).</summary>
    internal static Func<List<FirewallRule>>? ReadRulesOverride { get; set; }

    /// <summary>
    /// Within the returned scope, every rule reader on this thread (Verify, ProxyReachable, KillSwitch.GroupRules /
    /// RdpRules / ForeignRules) uses one copy of the rules, read at the first use. Nested scopes share the outer copy.
    /// Use it around any operation that checks several programs or groups.
    /// </summary>
    public static IDisposable RuleSnapshot() { _scopeDepth++; return new Scope(Environment.CurrentManagedThreadId); }
    private sealed class Scope(int thread) : IDisposable
    {
        private bool _done;
        // Synchronous callers only: the scope ends on the thread that opened it. A scope disposed on another thread (an
        // await inside it) cannot reach the opener's thread-static state; the 10 s age limit below bounds any staleness.
        public void Dispose()
        {
            if (_done) return; _done = true;
            if (Environment.CurrentManagedThreadId != thread) return;
            if (--_scopeDepth <= 0) { _scopeDepth = 0; _snapshot = null; _profiles = null; }
        }
    }
    [ThreadStatic] private static int _scopeDepth;
    [ThreadStatic] private static long _snapshotAt;
    /// <summary>A snapshot is never used once it is older than this, whatever the scope (security review, 21 Nov).</summary>
    private const long SnapshotMaxAgeMs = 10_000;

    /// <summary>The firewall's rules: the snapshot of the current scope (at most 10 s old), or one fresh read.</summary>
    public static List<FirewallRule> Rules()
    {
        if (_snapshot != null && Environment.TickCount64 - _snapshotAt <= SnapshotMaxAgeMs) return _snapshot;
        var rules = ReadRules();
        if (_scopeDepth > 0) { _snapshot = rules; _snapshotAt = Environment.TickCount64; }
        else _snapshot = null;
        return rules;
    }

    // ---- 0.20.0 (second step): the rules are read from the firewall's own rule store in the registry, not through
    // INetFwPolicy2. The crash was inside the firewall service while it packaged the whole rule list for an RPC reply
    // (WER: svchost.exe_mpssvc, c0000005 in RPCRT4; the public report traces it to NDR64 sizing of the rule structures in
    // MpsSvc's fw_lrpc interface). Reading the registry makes no call into the firewall service at all. The local store
    // (where New-NetFirewallRule and the Windows Firewall UI keep persistent rules, AutoWeaver's included) and the Group
    // Policy store are both read. Fail closed: a store that cannot be opened throws, and every caller then reports the
    // rules as unverified (a protected browser is not started). Unknown fields are ignored; a rule with no remote-address
    // field at all means "any address", exactly as the firewall itself treats it (every RA* field is collected).
    internal const string LocalRulesKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
    internal const string PolicyRulesKey = @"SOFTWARE\Policies\Microsoft\WindowsFirewall\FirewallRules";

    /// <summary>Every rule of the local and Group Policy stores, read from the registry (no call into the firewall service).</summary>
    private static List<FirewallRule> ReadRules()
    {
        Interlocked.Increment(ref _enumerations);
        if (ReadRulesOverride is { } fake) return fake();
        var list = new List<FirewallRule>();
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using (var local = hklm.OpenSubKey(LocalRulesKey) ?? throw new InvalidOperationException("the Windows Firewall rule store could not be opened"))
            foreach (var name in local.GetValueNames())
                if (local.GetValue(name) is string text && ParseRule(text) is { } rule) list.Add(rule with { Id = name });
        using (var policy = hklm.OpenSubKey(PolicyRulesKey))
            if (policy != null)
                foreach (var name in policy.GetValueNames())
                    if (policy.GetValue(name) is string text && ParseRule(text) is { } rule) list.Add(rule with { Id = name, PolicyStore = true });
        return list;
    }

    /// <summary>
    /// One rule of the registry store ("v2.33|Action=Block|Active=TRUE|Dir=Out|Protocol=6|App=…|RA4=…|RPort=…|Name=…|EmbedCtxt=…|"),
    /// with the values INetFwRule reports: Direction 1 in / 2 out, Action 0 block / 1 allow, Protocol 256 for any, "*" for
    /// any address or port. Null for text that is not a rule (no direction or action).
    /// </summary>
    internal static FirewallRule? ParseRule(string text)
    {
        var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split('|'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;   // the version token and empty tails
            var key = part[..eq];
            (fields.TryGetValue(key, out var values) ? values : fields[key] = new List<string>()).Add(part[(eq + 1)..]);
        }
        string One(string key) => fields.TryGetValue(key, out var v) && v.Count > 0 ? v[0] : "";
        string All(Func<string, bool> keyMatch) => string.Join(",", fields.Where(f => keyMatch(f.Key)).SelectMany(f => f.Value).Where(v => v.Length > 0));
        var dir = One("Dir"); var action = One("Action");
        if (dir.Length == 0 || action.Length == 0) return null;
        // A missing Protocol means any (256); one that is present but unreadable is not a rule we can rely on (fail closed).
        int protocol;
        if (!fields.ContainsKey("Protocol")) protocol = 256;
        else if (!int.TryParse(One("Protocol"), out protocol)) return null;
        var profiles = fields.TryGetValue("Profile", out var pv) ? pv : null;
        var everyProfile = profiles == null || new[] { "Domain", "Private", "Public" }.All(x => profiles.Contains(x, StringComparer.OrdinalIgnoreCase));
        var unconditional = everyProfile && fields.Keys.All(k => UnconditionalFields.Contains(k));
        var remote = All(k => k.Length > 2 && k.StartsWith("RA", StringComparison.OrdinalIgnoreCase) && char.IsDigit(k[2]));
        var remotePorts = All(k => k.StartsWith("RPort", StringComparison.OrdinalIgnoreCase));
        var localPorts = All(k => k.StartsWith("LPort", StringComparison.OrdinalIgnoreCase));
        // The program path exactly as stored (as INetFwRule reported it): never expanded with the reading account's
        // environment, which could make a per-user path match the wrong file (AutoWeaver writes absolute paths).
        return new FirewallRule(One("Name"), One("EmbedCtxt"),
            dir.Equals("In", StringComparison.OrdinalIgnoreCase) ? 1 : dir.Equals("Out", StringComparison.OrdinalIgnoreCase) ? 2 : 0,
            action.Equals("Block", StringComparison.OrdinalIgnoreCase) ? 0 : action.Equals("Allow", StringComparison.OrdinalIgnoreCase) ? 1 : -1,
            One("Active").Equals("TRUE", StringComparison.OrdinalIgnoreCase),
            One("App"),
            remote.Length > 0 ? remote : "*",
            protocol is 6 or 17 ? (remotePorts.Length > 0 ? remotePorts : "*") : "",
            protocol,
            protocol is 6 or 17 ? (localPorts.Length > 0 ? localPorts : "*") : "")
        { Unconditional = unconditional, Description = One("Desc") };
    }

    /// <summary>The fields a block-all rule may carry (anything else is a condition, or unknown, so the rule does not count).
    /// "Profile" is checked separately: absent, or naming all three profiles.</summary>
    private static readonly HashSet<string> UnconditionalFields = new(StringComparer.OrdinalIgnoreCase)
    { "Action", "Active", "Dir", "Protocol", "App", "Name", "Desc", "EmbedCtxt", "RA4", "RA6", "RA42", "RA62", "RPort", "RPort2_10", "Profile" };

    /// <summary>Test hook for <see cref="LocalRulesIgnored"/>.</summary>
    internal static Func<bool>? LocalRulesIgnoredOverride { get; set; }
    /// <summary>
    /// Group Policy has turned off merging of local rules for some profile (AllowLocalPolicyMerge = 0): Windows then
    /// ignores local rules, AutoWeaver's included, so only Group Policy rules count (security review, 21 Nov). Strict:
    /// any profile counts. Read from the registry, no call into the firewall service.
    /// </summary>
    public static bool LocalRulesIgnored()
    {
        if (LocalRulesIgnoredOverride is { } fake) return fake();
        foreach (var hive in new[] { "DomainProfile", "PrivateProfile", "PublicProfile" })
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Policies\Microsoft\WindowsFirewall\{hive}");
            if (key?.GetValue("AllowLocalPolicyMerge") is int merge && merge == 0) return true;
        }
        return false;
    }

    /// <summary>Whether a rule can count towards coverage: unconditional, and enforced (Group Policy may ignore local rules).</summary>
    private static bool Counts(FirewallRule r, bool localIgnored) => r.Unconditional && (r.PolicyStore || !localIgnored);

    // ---- The remaining calls into the firewall service: a few global settings (profiles on, active profiles, Group
    // Policy state), never the rule list. They go through one gate: one at a time in this process, the COM object
    // released at once, read once per RuleSnapshot scope, and never from an isolated test process unless the
    // AW_FIREWALL_SERVICE_TESTS=1 environment variable allows it (set only in a disposable VM).
    private static readonly object ServiceGate = new();
    /// <summary>Calls into the firewall service this process made (checks).</summary>
    public static int ServiceCalls => Volatile.Read(ref _serviceCalls);
    private static int _serviceCalls;
    /// <summary>Test hook: replaces the firewall service's global settings.</summary>
    internal static Func<(int ActiveProfiles, bool[] Enabled)>? ProfilesOverride { get; set; }
    public static bool ServiceQueriesAllowed => !TestIsolation.Active || Environment.GetEnvironmentVariable("AW_FIREWALL_SERVICE_TESTS") == "1";

    /// <summary>Reads global firewall settings through the gate. Throws when the service may not be queried here.</summary>
    public static T QueryService<T>(Func<dynamic, T> read)
    {
        if (!ServiceQueriesAllowed) throw new InvalidOperationException("the Windows Firewall service is not queried from an isolated test process");
        lock (ServiceGate)
        {
            Interlocked.Increment(ref _serviceCalls);
            object? policy = null;
            try
            {
                policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2")!)!;
                return read(policy);
            }
            finally { if (policy != null && System.Runtime.InteropServices.Marshal.IsComObject(policy)) System.Runtime.InteropServices.Marshal.ReleaseComObject(policy); }
        }
    }

    [ThreadStatic] private static (int ActiveProfiles, bool[] Enabled)? _profiles;
    [ThreadStatic] private static long _profilesAt;
    /// <summary>The active profile types and whether the firewall is on for Domain, Private, Public (once per snapshot).</summary>
    private static (int ActiveProfiles, bool[] Enabled) Profiles()
    {
        if (_scopeDepth > 0 && _profiles is { } cached && Environment.TickCount64 - _profilesAt <= SnapshotMaxAgeMs) return cached;
        var value = ProfilesOverride is { } fake ? fake()
            : QueryService(policy => ((int)policy.CurrentProfileTypes, new[] { (bool)policy.FirewallEnabled[1], (bool)policy.FirewallEnabled[2], (bool)policy.FirewallEnabled[4] }));
        if (_scopeDepth > 0) { _profiles = value; _profilesAt = Environment.TickCount64; }
        return value;
    }

    /// <summary>
    /// Whether THIS AutoWeaver.exe may open a TCP connection to the proxy right now: the firewall leaves exactly that
    /// address and port open (and the exception is one the user allowed). Reads rules without elevation.
    /// </summary>
    public static (bool Ok, string Detail) ProxyReachable(string address, int port)
    {
        if (ProxyFirewallExceptions.ParseLiteral(address) is not { } ip) return (false, "under the kill switch a proxy must be given by its IP address (its name is never looked up)");
        var normalized = ip.ToString();
        if (!ProxyFirewallExceptions.Load(EngineStore.Root).Contains(new ProxyException(normalized, port))) return (false, "this proxy is not allowed while the kill switch is on (Preferences › Network › Proxies › Allow while the kill switch is on)");
        try
        {
            using var once = RuleSnapshot();
            List<ProxyFirewallExceptions.RuleInfo> rules = OutboundBlockRules(Environment.ProcessPath!, ActiveGroup);
            var v6 =ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            var n = new System.Numerics.BigInteger(ip.GetAddressBytes(), isUnsigned: true, isBigEndian: true);
            bool On(ProxyFirewallExceptions.RuleInfo r) => ProxyFirewallExceptions.ParseRanges(r.RemoteAddresses, v6).Any(x => x.Start <= n && n <= x.End);
            if (rules.Any(r => r.Protocol == 256 && On(r))) return (false, "the firewall still blocks this proxy; the sync task applies the exception within a minute");
            if (rules.Any(r => r.Protocol == 6 && On(r) && r.RemotePorts.Split(',').Any(p => p.Split('-') is var e && int.TryParse(e[0], out var a) && port >= a && port <= (e.Length > 1 && int.TryParse(e[1], out var b) ? b : a))))
                return (false, "the firewall blocks this proxy's port");
            var (covered, detail) = Verify(Environment.ProcessPath!);
            return covered ? (true, $"the firewall opens only TCP {normalized}:{port} for AutoWeaver") : (false, detail);
        }
        catch (Exception ex) { return (false, "firewall rules could not be read: " + ex.Message); }
    }

    /// <summary>Before a protected browser starts: with enforcement required, every executable beside it, AutoWeaver.exe and its driver must verify.</summary>
    public static void RequireBeforeStart(string program)
    {
        if (!Required()) return;
        using var once = RuleSnapshot();   // one read of the rules for every executable (was one full enumeration each)
        var programs = Directory.GetFiles(Path.GetDirectoryName(program)!, "*.exe", SearchOption.AllDirectories)
            .Concat(ProtectedPrograms(Path.Combine(Path.GetTempPath(), "aw-no-engines"), Environment.ProcessPath!))   // AutoWeaver.exe and its bundled driver
            .Concat(EngineBootstrap.PatchrightPath is { } engine ? Directory.GetFiles(engine, "*.exe", SearchOption.AllDirectories) : []);
        foreach (var p in programs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (ok, detail) = Verify(p);
            if (!ok) throw new InvalidOperationException("Firewall enforcement is required and is not in place (" + detail + "). The browser did not start.");
        }
    }

    /// <summary>
    /// For the updater: with enforcement required, a new version's executables must be covered before its first test.
    /// A sync is requested (the administrator-installed task picks the request up within a minute); when the rules do
    /// not appear in 4 minutes the update is deferred to the next pass, never tested unprotected and never rejected.
    /// </summary>
    public static async Task RequireForNewVersionAsync(EngineManifest manifest, string program, CancellationToken ct)
    {
        if (!Required()) return;
        var folder = Path.GetDirectoryName(program)!;
        var programs = Directory.GetFiles(folder, "*.exe", SearchOption.AllDirectories).ToList();
        bool AllCovered() { using var once = RuleSnapshot(); return programs.All(p => Verify(p).Ok); }   // one read per pass
        if (AllCovered()) { EngineStore.Log($"Firewall rules already in place for {programs.Count} new executable(s) before testing."); return; }
        File.WriteAllText(SyncRequestFlag(EngineStore.Root), DateTimeOffset.UtcNow.ToString("O"));
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromMinutes(4))
        {
            if (AllCovered()) { EngineStore.Log($"Firewall rules verified for {programs.Count} new executable(s) before testing."); return; }
            await Task.Delay(5000, ct);
        }
        throw new UpdateDeferred("Firewall enforcement is required, and the rules for the new version are not installed yet. It was not started or tested; the next update pass tries again.");
    }

    /// <summary>
    /// Whether a sync would change nothing, read from the registry store (no call into the firewall service): every
    /// existing program has outbound and inbound block rules covering every non-loopback address (AutoWeaver.exe outbound
    /// with exactly its proxy exceptions open), every inbound-only program has inbound block rules, and no rule of the
    /// group names a file that is gone. Uses the same coverage test as Verify, which gates every protected browser start,
    /// so a wrong "in place" can never let an uncovered browser start.
    /// </summary>
    public static bool InPlace(IReadOnlyCollection<string> programs, string group, IReadOnlyCollection<string> inboundOnly, string app, IReadOnlyCollection<ProxyException> exceptions)
    {
        using var once = RuleSnapshot();
        var localIgnored = LocalRulesIgnored();
        var rules = Rules().Where(r => r.Grouping == group).ToList();
        if (rules.Any(r => r.Application.Length > 0 && !File.Exists(r.Application))) return false;
        List<FirewallRule> Mine(string program, int direction) => rules
            .Where(r => r.Enabled && r.Direction == direction && r.Action == 0 && Counts(r, localIgnored) && string.Equals(r.Application, program, StringComparison.OrdinalIgnoreCase)).ToList();
        List<ProxyFirewallExceptions.RuleInfo> Of(string program, int direction) => Mine(program, direction)
            .Select(r => new ProxyFirewallExceptions.RuleInfo(r.Protocol, r.RemoteAddresses, r.Protocol is 6 or 17 ? r.RemotePorts : "")).ToList();
        foreach (var p in programs.Where(File.Exists))
        {
            var isApp = string.Equals(p, app, StringComparison.OrdinalIgnoreCase);
            if (!ProxyFirewallExceptions.Covers(Of(p, 2), isApp ? exceptions : []).Ok || !ProxyFirewallExceptions.Covers(Of(p, 1), []).Ok) return false;
            // AutoWeaver.exe: exactly the rule set Sync writes for the current proxy exceptions (Sync's own test, from the
            // registry): an added exception is applied even if the sync request flag was lost (security review, 21 Nov).
            if (isApp)
            {
                var specs = ProxyFirewallExceptions.AppOutboundRules(exceptions); var signature = ProxyFirewallExceptions.Signature(specs);
                var outbound = rules.Where(r => r.Direction == 2 && string.Equals(r.Application, p, StringComparison.OrdinalIgnoreCase)).ToList();
                if (outbound.Count != specs.Count || !outbound.All(r => r.Enabled && r.Action == 0 && r.Description == signature)) return false;
            }
        }
        return inboundOnly.Where(File.Exists).All(p => ProxyFirewallExceptions.Covers(Of(p, 1), []).Ok);
    }

    // ---- Sync backoff (security review, 21 Nov): the SYSTEM task runs every minute; a sync whose inputs have not changed
    // since an attempt in the last 30 minutes is skipped, so a failing or no-op sync cannot list the rules through the
    // firewall service every minute. Any change of the group's rules, the programs, the exceptions or a new sync request
    // changes the inputs and syncs at once.
    public const int SyncBackoffMinutes = 30;
    // 0.20.4: run as SYSTEM, the state lives in the administrator-only folder (a user-writable file written by SYSTEM
    // could be a link to any file on the computer); an interactive or test run keeps it in the engines folder.
    private static string SyncStatePath(string enginesRoot, string? group) => RunningAsSystem()
        ? Path.Combine(ProtectedStateFolder(group ?? (TestIsolation.Active ? TestGroup : Group)), "firewall-sync.state")
        : Path.Combine(enginesRoot, "firewall-sync.state");

    /// <summary>A fingerprint of everything a sync depends on (rules of the group from the registry store, programs, inbound-only programs, app, exceptions, the request flag's time).</summary>
    public static string SyncInputs(IReadOnlyCollection<string> programs, string group, IReadOnlyCollection<string> inboundOnly, string app, IReadOnlyCollection<ProxyException> exceptions, string enginesRoot)
    {
        var text = new StringBuilder();
        try { foreach (var r in Rules().Where(r => r.Grouping == group).OrderBy(r => r.Id, StringComparer.Ordinal)) text.Append(r).Append(r.Unconditional).Append(r.Description).Append('\n'); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { text.Append("rules unreadable\n"); }
        foreach (var p in programs.Concat(["|"]).Concat(inboundOnly)) text.Append(p).Append(File.Exists(p) ? "+" : "-").Append('\n');
        text.Append(app).Append('\n').Append(string.Join(",", exceptions.Select(e => e.Address + ":" + e.Port))).Append('\n');
        var flag = SyncRequestFlag(enginesRoot);
        text.Append(File.Exists(flag) ? File.GetLastWriteTimeUtc(flag).Ticks : 0);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>A sync with exactly these inputs was attempted less than 30 minutes ago.</summary>
    public static bool SyncBackedOff(string enginesRoot, string inputs, string? group = null)
    {
        try
        {
            var parts = File.ReadAllText(SyncStatePath(enginesRoot, group)).Split('|');
            return parts.Length == 2 && parts[0] == inputs && long.TryParse(parts[1], out var at)
                && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - at is >= 0 and < SyncBackoffMinutes * 60_000L;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static void RecordSyncAttempt(string enginesRoot, string inputs, string? group = null)
    {
        try { File.WriteAllText(SyncStatePath(enginesRoot, group), inputs + "|" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string SyncRequestFlag(string enginesRoot) => Path.Combine(enginesRoot, "firewall-sync-requested.flag");

    /// <summary>The exact rules for these programs, as the PowerShell commands that create them (nothing is changed).</summary>
    public static string Plan(IEnumerable<string> programs, string group = Group, IEnumerable<string>? inboundOnly = null, string? app = null, IReadOnlyCollection<ProxyException>? exceptions = null)
    {
        var text = new StringBuilder();
        exceptions ??= [];
        foreach (var p in inboundOnly ?? [])
        {
            text.AppendLine($"New-NetFirewallRule -Group \"{group}\" -DisplayName \"AutoWeaver isolation · inbound · IPv4 · {p}\" -Direction Inbound -Action Block -Profile Any -Protocol Any -Program \"{p}\" -RemoteAddress {V4}");
            text.AppendLine($"New-NetFirewallRule -Group \"{group}\" -DisplayName \"AutoWeaver isolation · inbound · IPv6 · {p}\" -Direction Inbound -Action Block -Profile Any -Protocol Any -Program \"{p}\" -RemoteAddress {V6}");
        }
        foreach (var p in programs)
        {
            if (app != null && string.Equals(p, app, StringComparison.OrdinalIgnoreCase))
                foreach (var r in ProxyFirewallExceptions.AppOutboundRules(exceptions))
                    text.AppendLine($"New-NetFirewallRule -Group \"{group}\" -DisplayName \"AutoWeaver isolation · {r.Label} · {p}\" -Direction Outbound -Action Block -Profile Any -Protocol {r.Protocol} -Program \"{p}\" -RemoteAddress {r.RemoteAddress}" + (r.RemotePort != null ? $" -RemotePort {r.RemotePort}" : ""));
            else
            {
            text.AppendLine($"New-NetFirewallRule -Group \"{group}\" -DisplayName \"AutoWeaver isolation · IPv4 · {p}\" -Direction Outbound -Action Block -Profile Any -Protocol Any -Program \"{p}\" -RemoteAddress {V4}");
            text.AppendLine($"New-NetFirewallRule -Group \"{group}\" -DisplayName \"AutoWeaver isolation · IPv6 · {p}\" -Direction Outbound -Action Block -Profile Any -Protocol Any -Program \"{p}\" -RemoteAddress {V6}");
            }
            // Inbound too (defence in depth): nothing on the network can connect to AutoWeaver's programs; loopback stays open.
            text.AppendLine($"New-NetFirewallRule -Group \"{group}\" -DisplayName \"AutoWeaver isolation · inbound · IPv4 · {p}\" -Direction Inbound -Action Block -Profile Any -Protocol Any -Program \"{p}\" -RemoteAddress {V4}");
            text.AppendLine($"New-NetFirewallRule -Group \"{group}\" -DisplayName \"AutoWeaver isolation · inbound · IPv6 · {p}\" -Direction Inbound -Action Block -Profile Any -Protocol Any -Program \"{p}\" -RemoteAddress {V6}");
        }
        return text.ToString();
    }

    /// <summary>
    /// Administrator only. Adds the missing block rules for <paramref name="programs"/>; removes a rule of the group only
    /// when its executable no longer exists, or once a complete replacement for it exists. Refuses an empty list, so a
    /// wrong or unreadable folder changes nothing.
    /// 0.20.4: what exists is read from the registry store (no rule listing through the firewall service); the changes are
    /// planned here and applied with one targeted New-/Remove-NetFirewallRule call per rule (see FirewallWritePlan). When
    /// nothing needs to change, PowerShell is not started at all.
    /// </summary>
    public static string Sync(IReadOnlyCollection<string> programs, string group = Group, IReadOnlyCollection<string>? inboundOnly = null, string? app = null, IReadOnlyCollection<ProxyException>? exceptions = null)
    {
        if (TestIsolation.Active && group == Group) throw new InvalidOperationException("A test process must use a test firewall group, never the production group.");
        var wanted = programs.Where(File.Exists).ToList();
        if (wanted.Count == 0) throw new InvalidOperationException("No executable to protect was found (wrong or unreadable folder?). Nothing was changed.");
        var plan = PlanSync(wanted, group, inboundOnly ?? [], app, exceptions ?? []);
        if (plan.Empty) return plan.Summary + "; nothing to change";
        var faked = RunPowerShellOverride != null;
        var output = RunPowerShell(FirewallWritePlan.Script(plan, group));
        if (faked) return output;   // checks: the fake store is updated by the check itself
        // 0.20.5: what the script did is read back from the registry store (fresh, no snapshot, no call into the firewall
        // service). A created rule missing under its name, or a removed ID still present, fails the sync loudly instead of
        // letting the next run plan the same changes again (W6: whether registry value names equal rule names).
        List<string> problems;
        try { problems = FirewallWritePlan.VerifyApplied(plan, ReadRules().Where(r => r.Grouping == group && !r.PolicyStore).Select(r => r.Id).ToHashSet(StringComparer.Ordinal)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { problems = ["the rule store could not be read afterwards (" + ex.Message + ")"]; }
        if (problems.Count > 0)
            throw new InvalidOperationException($"The firewall change ran ({output}), but the rule store does not show it: {string.Join("; ", problems)}. " +
                "Rule IDs in the registry may differ from rule names, or another program changed the rules. The sync stops here; if AutoWeaver rules accumulate, run scripts\\Emergency-Disable-AutoWeaverKillSwitch.ps1 as administrator.");
        return output;
    }

    /// <summary>The changes a sync would make, from the registry store (throws when the store cannot be read: nothing is changed).</summary>
    internal static FirewallWritePlan.Plan PlanSync(IReadOnlyCollection<string> wanted, string group, IReadOnlyCollection<string> inboundOnly, string? app, IReadOnlyCollection<ProxyException> exceptions)
    {
        var mine = Rules().Where(r => r.Grouping == group)
            .Select(r => new FirewallWritePlan.ExistingRule(r.Id, r.Direction, r.Action, r.Enabled, r.Application, r.Protocol, r.RemoteAddresses, r.RemotePorts, r.Description, r.PolicyStore,
                // A full unconditional block, whether or not Group Policy currently enforces local rules (review 0.20.4): when
                // it ignores them, more local rules cannot help, and rewriting them every minute only loads the firewall service.
                r.Unconditional))
            .ToList();
        return FirewallWritePlan.Compute(mine, wanted, inboundOnly, app, exceptions, File.Exists);
    }

    /// <summary>
    /// Administrator only. Removes the group's rules from the local store, each by its ID as the registry store lists it
    /// (0.20.4: no Get-NetFirewallRule, no -Group filter). Throws when the store cannot be read: nothing is changed, and
    /// scripts\Emergency-Disable-AutoWeaverKillSwitch.ps1 remains the fallback. Group Policy rules are never touched.
    /// </summary>
    public static string Remove(string group = Group)
    {
        if (TestIsolation.Active && group == Group) throw new InvalidOperationException("A test process must use a test firewall group, never the production group.");
        var ids = Rules().Where(r => r.Grouping == group && !r.PolicyStore && r.Id.Length > 0).Select(r => r.Id).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return "no rules to remove";
        return RunPowerShell(FirewallWritePlan.RemoveScript(ids));
    }

    /// <summary>Test hook: receives the script instead of PowerShell (the checks never change the firewall).</summary>
    internal static Func<string, string>? RunPowerShellOverride { get; set; }

    private static string RunPowerShell(string script)
    {
        if (RunPowerShellOverride is { } fake) return fake(script);
        // 0.20.5: no script file (a file in an elevated user's TEMP folder could be replaced before it ran): the script goes
        // through standard input to a fixed bootstrap, powershell.exe is started by its full path, both pipes are drained
        // at once and the whole process tree is ended on the 2-minute timeout (ProcessRunner, FirewallWritePlan.HostArguments).
        var result = ProcessRunner.Run("powershell.exe", FirewallWritePlan.HostArguments(), TimeSpan.FromMinutes(2), input: FirewallWritePlan.RequireAscii(script));
        if (result.TimedOut) throw new InvalidOperationException("Firewall change timed out after 2 minutes; the PowerShell process was ended.");
        var output = result.Output + result.Error;
        if (result.ExitCode != 0) throw new InvalidOperationException("Firewall change failed: " + output.Trim());
        return output.Trim();
    }

    // ---- 0.20.4 (security review): the SYSTEM sync task. It runs AutoWeaver.exe as SYSTEM every minute and reads the
    // user-writable engines folder, so before it acts it checks that (1) the running AutoWeaver.exe, its folder and every
    // folder above are administrator-only (Install refuses otherwise; this catches a later change), (2) its own state and
    // log folder is administrator-only, and (3) the engines folder path does not go through a junction or link. Any
    // problem: nothing is changed, and nothing is written outside the administrator-only folder.

    /// <summary>Test hook for <see cref="RunningAsSystem"/>.</summary>
    internal static Func<bool>? RunningAsSystemOverride { get; set; }
    public static bool RunningAsSystem()
    {
        if (RunningAsSystemOverride is { } fake) return fake();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.IsSystem;
    }
    /// <summary>Test hook: the security descriptor reader (the real one reads Windows' permissions, read-only).</summary>
    internal static AdminOnlyLocation.ISecurityReader SecurityReader { get; set; } = new AdminOnlyLocation.WindowsReader();
    /// <summary>Test hook: the program data folder (C:\ProgramData).</summary>
    internal static string? ProgramDataOverride { get; set; }

    /// <summary>The administrator-only folder for the SYSTEM task's state and log (created and secured by Install).</summary>
    public static string ProtectedStateFolder(string group) =>
        Path.Combine(ProgramDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutoWeaver", group == Group ? "KillSwitch" : "KillSwitch-Test");

    /// <summary>The log path the SYSTEM task may write: only one inside its administrator-only folder, and only while that folder is administrator-only. Unchanged for any other account.</summary>
    public static string? SafeSyncLog(string? log, string group)
    {
        if (log == null || !RunningAsSystem()) return log;
        var folder = ProtectedStateFolder(group);
        try
        {
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(log)), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase)) return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        return Directory.Exists(folder) && AdminOnlyLocation.FolderProblems(folder, SecurityReader).Count == 0 ? log : null;
    }

    /// <summary>
    /// Run as SYSTEM when there is no safe log file (review 0.20.4): the reason goes to the Windows Application event log
    /// (source "AutoWeaver Kill Switch", event 4100), so a refused or failing sync is visible in Event Viewer.
    /// </summary>
    public static void ReportSystemSyncProblem(string message)
    {
        if (!RunningAsSystem()) return;
        try
        {
            const string source = "AutoWeaver Kill Switch";
            if (!System.Diagnostics.EventLog.SourceExists(source)) System.Diagnostics.EventLog.CreateEventSource(source, "Application");
            System.Diagnostics.EventLog.WriteEntry(source, message, System.Diagnostics.EventLogEntryType.Error, 4100);
        }
        catch (Exception) { /* nothing else can be done from a SYSTEM task */ }
    }

    /// <summary>Run as SYSTEM: throws (nothing is changed) unless the executable, the state folder and the engines path are safe. Does nothing for any other account.</summary>
    public static void RequireSafeSystemSync(string? engines, string group)
    {
        if (!RunningAsSystem()) return;
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("The SYSTEM sync could not find its own executable. Nothing was changed.");
        var problems = AdminOnlyLocation.ExecutableProblems(exe, SecurityReader, wholeTree: false);
        if (problems.Count > 0) throw new InvalidOperationException("The SYSTEM sync refused to run. " + AdminOnlyLocation.Refusal(exe, problems) + " Nothing was changed.");
        var folder = ProtectedStateFolder(group);
        var folderProblems = Directory.Exists(folder) ? AdminOnlyLocation.FolderProblems(folder, SecurityReader) : [folder + " does not exist"];
        if (folderProblems.Count > 0) throw new InvalidOperationException($"The SYSTEM sync refused to run: its state folder is not administrator-only ({folderProblems[0]}). Install the kill switch again. Nothing was changed.");
        if (engines != null && AdminOnlyLocation.RedirectedComponent(engines, SecurityReader) is { } redirected)
            throw new InvalidOperationException($"The SYSTEM sync refused to run: the engines folder path goes through a junction or link ({redirected}). Nothing was changed.");
    }
}

/// <summary>An update that could not be tested yet (for example, firewall rules pending). Retried on the next pass; not a rejection.</summary>
public sealed class UpdateDeferred(string message) : Exception(message);

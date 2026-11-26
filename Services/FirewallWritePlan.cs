using System.Security.Cryptography;
using System.Text;

namespace AutoWeaver.Services;

/// <summary>
/// 0.20.4: the firewall WRITE paths (Sync, Remove) without any rule enumeration through the firewall service.
///
/// Background: on 21 Nov 2026 the Windows Firewall service (MpsSvc) crashed three times in RPCRT4 while it answered a
/// full rule enumeration (bugcheck 0xEF). 0.20.0 moved every rule READ to the registry store. The writes still ran
/// <c>Get-NetFirewallRule -Group … | Get-NetFirewallApplicationFilter</c>, which asks MpsSvc for rule lists over the same
/// RPC interface. Now:
/// <list type="bullet">
/// <item>What exists is read from the registry store (the same snapshot every read path uses), never from the service.</item>
/// <item>The exact changes are computed here, in plain C# (testable with fakes): the rules to add and the rule IDs to remove.</item>
/// <item>The script only calls <c>New-NetFirewallRule -Name</c> and <c>Remove-NetFirewallRule -Name</c>: one targeted
/// call per rule, no Get-NetFirewallRule, no -Group filter, no filter cmdlets. Nothing is listed.</item>
/// <item>Bounded: a plan with more than <see cref="MaximumOperations"/> changes is refused (nothing is changed).</item>
/// <item>Injection-proof: every string (group, names, program paths, addresses, ports, descriptions) is passed base64
/// encoded and decoded inside the script, so no file name in the user-writable engines folder can become PowerShell
/// code in the SYSTEM sync (PowerShell also treats the typographic quotes ‘ ’ ‚ ‛ as single quotes, so doubling ' is
/// not enough). Direction and protocol come from a fixed list.</item>
/// <item>Order: every new rule is created before any old rule is removed, so a program is never without rules.</item>
/// </list>
/// </summary>
public static class FirewallWritePlan
{
    /// <summary>Above this many changes in one sync the plan is refused: something is wrong (a wrong folder, a loop).</summary>
    public const int MaximumOperations = 600;
    public const string NamePrefix = "AutoWeaver-Isolation-";
    private const string V4 = ProxyFirewallExceptions.V4;
    private const string V6 = ProxyFirewallExceptions.V6;

    /// <summary>A rule of the group as the registry store shows it (only what the planner needs).</summary>
    /// <param name="Counts">A full unconditional block rule (FirewallRule.Unconditional). Deliberately not "enforced": when Group
    /// Policy ignores local rules, adding more cannot help, so the plan must not keep replacing them (review 0.20.4).</param>
    public sealed record ExistingRule(string Id, int Direction, int Action, bool Enabled, string Application, int Protocol,
        string RemoteAddresses, string RemotePorts, string Description, bool PolicyStore, bool Counts);

    /// <summary>A rule to create. Direction is "Inbound" or "Outbound"; Protocol "Any", "TCP" or "UDP".</summary>
    public sealed record RuleToAdd(string Name, string DisplayName, string Direction, string Protocol, string Program,
        string RemoteAddress, string? RemotePort, string? Description);

    public sealed record Plan(IReadOnlyList<RuleToAdd> Add, IReadOnlyList<string> Remove, int Programs, int InboundOnly, int StaleRemoved)
    {
        /// <summary>0.20.5: the most local rules for existing files the group holds while this plan runs (every addition
        /// comes before any removal, and a removal may not take effect; rules for deleted files never grow, so they are not
        /// counted), and how many the programs need (0: not computed).</summary>
        public int PeakRules { get; init; }
        public int RulesWanted { get; init; }
        /// <summary>
        /// 0.20.5: the most rules the group may hold during a sync: twice what the programs need, plus 50 (old versions whose
        /// files still exist, rules for files in a rejected folder). A sync whose removals keep failing (for example if rule
        /// IDs in the registry ever differed from the names given to New-NetFirewallRule) would otherwise add a fresh set of
        /// AutoWeaver.exe rules on every run; this stops that growth before anything is written.
        /// </summary>
        public int RuleCeiling => RulesWanted * 2 + 50;
        public int Operations => Add.Count + Remove.Count;
        public bool Empty => Operations == 0;
        public string Summary => $"protected {Programs} program(s) (+ {InboundOnly} inbound-only: the VPN client); {Add.Count} rule(s) to add, {Remove.Count} to remove ({StaleRemoved} for missing files)";
    }

    /// <summary>
    /// The changes a sync makes, from the group's rules as the registry store shows them. Same policy as before 0.20.4:
    /// additive; a rule is removed only when its file is gone or when a complete replacement set was just added.
    /// Group Policy rules (PolicyStore) are never touched: AutoWeaver cannot and must not change them.
    /// </summary>
    public static Plan Compute(IReadOnlyCollection<ExistingRule> groupRules, IReadOnlyCollection<string> wanted, IReadOnlyCollection<string> inboundOnly,
        string? app, IReadOnlyCollection<ProxyException> exceptions, Func<string, bool> fileExists, Func<string>? newName = null)
    {
        newName ??= () => NamePrefix + Guid.NewGuid().ToString("N");
        var add = new List<RuleToAdd>();
        var remove = new List<string>();
        var local = groupRules.Where(r => !r.PolicyStore && r.Id.Length > 0).ToList();
        void Remove(IEnumerable<ExistingRule> rules) { foreach (var r in rules) if (!remove.Contains(r.Id, StringComparer.Ordinal)) remove.Add(r.Id); }
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // 1. Rules whose executable is gone: nothing can run from a missing file, so no protection is lost.
        var stale = local.Where(r => r.Application.Length > 0 && !fileExists(r.Application)).ToList();
        Remove(stale);
        var live = local.Except(stale).ToList();

        var programs = wanted.Where(fileExists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var inbound = inboundOnly.Where(fileExists).Where(p => !programs.Contains(p, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var appPath = app != null ? programs.FirstOrDefault(p => Same(p, app)) : null;

        // 2. AutoWeaver.exe's outbound set (with the proxy exceptions and their signature): rewritten only when it differs.
        if (appPath != null)
        {
            var specs = ProxyFirewallExceptions.AppOutboundRules(exceptions);
            var signature = ProxyFirewallExceptions.Signature(specs);
            var appOut = live.Where(r => r.Direction == 2 && Same(r.Application, appPath)).ToList();
            var exact = appOut.Count == specs.Count && appOut.All(r => r.Enabled && r.Action == 0 && r.Description == signature);
            if (!exact)
            {
                foreach (var s in specs) add.Add(new(newName(), $"AutoWeaver isolation · {s.Label} · {appPath}", "Outbound", s.Protocol, appPath, s.RemoteAddress, s.RemotePort, signature));
                Remove(appOut);
            }
        }

        // 3. Every program and direction: an IPv4 + IPv6 block pair covering every non-loopback address. The same coverage
        // test as Verify and InPlace, so after a successful sync InPlace sees nothing left to do.
        foreach (var p in programs.Concat(inbound))
        {
            var directions = inbound.Contains(p, StringComparer.OrdinalIgnoreCase) || (appPath != null && Same(p, appPath)) ? new[] { 1 } : new[] { 2, 1 };
            foreach (var dir in directions)
            {
                var mine = live.Where(r => r.Direction == dir && Same(r.Application, p)).ToList();
                var counting = mine.Where(r => r.Enabled && r.Action == 0 && r.Counts)
                    .Select(r => new ProxyFirewallExceptions.RuleInfo(r.Protocol, r.RemoteAddresses, r.Protocol is 6 or 17 ? r.RemotePorts : "")).ToList();
                if (ProxyFirewallExceptions.Covers(counting, []).Ok) continue;
                var label = dir == 1 ? "inbound · " : "";
                var direction = dir == 1 ? "Inbound" : "Outbound";
                add.Add(new(newName(), $"AutoWeaver isolation · {label}IPv4 · {p}", direction, "Any", p, V4, null, null));
                add.Add(new(newName(), $"AutoWeaver isolation · {label}IPv6 · {p}", direction, "Any", p, V6, null, null));
                // Only after the new pair exists is the incomplete older set for this program and direction removed.
                Remove(mine);
            }
        }
        // What the programs need: 4 rules per program (2 outbound, 2 inbound), AutoWeaver.exe its outbound set plus 2, 2 per inbound-only program.
        var wantedRules = programs.Count * 4 + inbound.Count * 2 + (appPath != null ? ProxyFirewallExceptions.AppOutboundRules(exceptions).Count - 2 : 0);
        return new(add, remove, programs.Count, inbound.Count, stale.Count) { PeakRules = live.Count + add.Count, RulesWanted = wantedRules };
    }

    /// <summary>
    /// The PowerShell that applies <paramref name="plan"/>: targeted New-/Remove-NetFirewallRule calls only, every string
    /// base64-encoded. Refuses a plan above <see cref="MaximumOperations"/> or with an unexpected direction or protocol.
    /// </summary>
    public static string Script(Plan plan, string group)
    {
        if (plan.Operations > MaximumOperations)
            throw new InvalidOperationException($"The firewall sync would make {plan.Operations} changes (more than {MaximumOperations}). Nothing was changed; check the engines folder.");
        if (plan.RulesWanted > 0 && plan.PeakRules > plan.RuleCeiling)
            throw new InvalidOperationException($"The firewall sync would hold {plan.PeakRules} AutoWeaver rules where {plan.RulesWanted} are needed (more than {plan.RuleCeiling}): earlier removals did not take effect. Nothing was changed; run scripts\\Emergency-Disable-AutoWeaverKillSwitch.ps1 as administrator, then install the kill switch again.");
        var text = new StringBuilder();
        AppendPrelude(text);
        text.Append("$group = ").Append(Literal(group)).Append('\n');
        text.Append("$added = 0; $removed = 0; $missing = 0\n");
        foreach (var r in plan.Add)
        {
            if (r.Direction is not ("Inbound" or "Outbound")) throw new InvalidOperationException("unexpected rule direction: " + r.Direction);
            if (r.Protocol is not ("Any" or "TCP" or "UDP")) throw new InvalidOperationException("unexpected rule protocol: " + r.Protocol);
            text.Append("NetSecurity\\New-NetFirewallRule -PolicyStore PersistentStore -Name ").Append(Literal(r.Name))
                .Append(" -Group $group -DisplayName ").Append(Literal(r.DisplayName));
            if (r.Description != null) text.Append(" -Description ").Append(Literal(r.Description));
            text.Append(" -Direction ").Append(r.Direction).Append(" -Action Block -Profile Any -Protocol ").Append(r.Protocol)
                .Append(" -Program ").Append(Literal(r.Program))
                .Append(" -RemoteAddress ").Append(List(r.RemoteAddress));
            if (r.RemotePort != null) text.Append(" -RemotePort ").Append(List(r.RemotePort));
            text.Append(" | Out-Null; $added++\n");
        }
        foreach (var id in plan.Remove) AppendRemove(text, id);
        text.Append(Literal(plan.Summary)).Append(" + \"; added $added, removed $removed, already gone $missing\"\n");
        return text.ToString();
    }

    /// <summary>
    /// 0.20.5: one removal. A rule that no longer exists (ObjectNotFound: removed meanwhile by someone else, or an ID that
    /// is not the rule's name) is counted, not fatal, so one missing rule no longer stops every later removal; any other
    /// error still stops the script. Whether the removals took effect is then checked from the registry store
    /// (<see cref="VerifyApplied"/>), which is what answers the "registry value name = rule name" question on a real machine.
    /// </summary>
    private static void AppendRemove(StringBuilder text, string id) =>
        text.Append("try { NetSecurity\\Remove-NetFirewallRule -PolicyStore PersistentStore -Name ").Append(Literal(id))
            .Append(" -ErrorAction Stop; $removed++ } catch { if ($_.CategoryInfo.Category -ne [System.Management.Automation.ErrorCategory]::ObjectNotFound) { throw }; $missing++ }\n");

    /// <summary>
    /// 0.20.5: what the registry store must show after <paramref name="plan"/> ran: every created rule listed under the
    /// name it was given (New-NetFirewallRule -Name), and no removed ID left. Empty when it does. A created rule that is
    /// missing under its name means the registry value names are not the rule names (assumption W6 of 0.20.4), and every
    /// removal by ID would then silently do nothing: the caller reports it as a failed sync instead of trying again.
    /// </summary>
    public static List<string> VerifyApplied(Plan plan, IReadOnlyCollection<string> localIdsAfter)
    {
        var ids = localIdsAfter as ISet<string> ?? new HashSet<string>(localIdsAfter, StringComparer.Ordinal);
        var problems = new List<string>();
        var missing = plan.Add.Where(a => !ids.Contains(a.Name)).Select(a => a.Name).ToList();
        if (missing.Count > 0) problems.Add($"{missing.Count} created rule(s) are not listed under their names (first: {missing[0]})");
        var left = plan.Remove.Where(ids.Contains).ToList();
        if (left.Count > 0) problems.Add($"{left.Count} rule(s) are still present after their removal (first: {left[0]})");
        return problems;
    }

    /// <summary>
    /// 0.20.5: how a generated script is run. Before, the script was written to a .ps1 file in the TEMP folder and run with
    /// -File. For the SYSTEM task that folder is administrator-only, but Install and Disable run elevated from the signed-in
    /// user's session, whose TEMP folder that user's unelevated programs can write: one of them could replace the file
    /// between writing and running it, and its commands would run as administrator. Now no file exists: a fixed bootstrap
    /// (-EncodedCommand) reads the script from standard input and runs it as one script block, so a terminating error
    /// still stops it (exit code 1). Every generated script is plain ASCII (all strings are base64), so the console's code
    /// page cannot change it; <see cref="RequireAscii"/> refuses anything else.
    /// Review 0.20.5: the firewall cmdlets come only from Windows' own NetSecurity module. Module auto-loading searched the
    /// user's PSModulePath first (Documents/WindowsPowerShell/Modules, or an HKCU override), where an unelevated program
    /// could plant a "NetSecurity" module that would then run as administrator at Install or Disable. The bootstrap sets
    /// PSModulePath to the system module folder and imports NetSecurity from it by full path, and the script calls the
    /// cmdlets module-qualified (NetSecurity\New-NetFirewallRule).
    /// </summary>
    public static string HostArguments()
    {
        const string bootstrap = "$ErrorActionPreference = 'Stop'; try { $env:PSModulePath = Join-Path $PSHOME 'Modules'; Import-Module -Name (Join-Path (Join-Path (Join-Path $PSHOME 'Modules') 'NetSecurity') 'NetSecurity.psd1') -Force; $s = [Console]::In.ReadToEnd(); & ([ScriptBlock]::Create($s)) } catch { [Console]::Error.WriteLine($_.ToString()); exit 1 }";
        return "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(bootstrap));
    }

    /// <summary>The script, refused unless every character is ASCII (nothing a code page could reinterpret).</summary>
    public static string RequireAscii(string script)
    {
        foreach (var c in script) if (c > 127) throw new InvalidOperationException("A generated firewall script contained a character outside ASCII. Nothing was changed.");
        return script;
    }

    /// <summary>Removes exactly these rules (by ID, from the local store). No listing, no -Group filter.</summary>
    public static string RemoveScript(IReadOnlyCollection<string> ids)
    {
        if (ids.Count > MaximumOperations)
            throw new InvalidOperationException($"{ids.Count} rules to remove (more than {MaximumOperations}). Nothing was changed; use scripts\\Emergency-Disable-AutoWeaverKillSwitch.ps1.");
        var text = new StringBuilder();
        AppendPrelude(text);
        text.Append("$removed = 0; $missing = 0\n");
        foreach (var id in ids) AppendRemove(text, id);
        text.Append("\"removed $removed rule(s), already gone $missing\"\n");
        return text.ToString();
    }

    private static void AppendPrelude(StringBuilder text)
    {
        text.Append("$ErrorActionPreference = 'Stop'\n");
        // Every string arrives base64-encoded (UTF-8): no quote, $, backtick or semicolon of a file name can reach the parser.
        text.Append("function D([string]$b) { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)) }\n");
    }

    /// <summary>A string as a PowerShell expression that cannot contain code: (D 'base64').</summary>
    internal static string Literal(string value) => "(D '" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "')";
    /// <summary>A comma-separated list (addresses, ports) as a string array expression.</summary>
    private static string List(string value) => "@(" + Literal(value) + " -split ',')";

    /// <summary>Test helper: decodes every (D '…') literal of a script, to check what it would do.</summary>
    internal static string Decode(string script) =>
        System.Text.RegularExpressions.Regex.Replace(script, @"\(D '([A-Za-z0-9+/=]*)'\)", m => "«" + Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value)) + "»");

    /// <summary>A stable fingerprint of a plan (logging only).</summary>
    public static string Fingerprint(Plan plan) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join("\n", plan.Add.Select(a => $"{a.Direction}|{a.Protocol}|{a.Program}|{a.RemoteAddress}|{a.RemotePort}")) + "\n" + string.Join("\n", plan.Remove))))[..12];
}

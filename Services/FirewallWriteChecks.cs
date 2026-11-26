using System.IO;

namespace AutoWeaver.Services;

/// <summary>
/// 0.20.4: the firewall write paths and the SYSTEM sync's safety checks, end to end through FirewallEnforcement with a
/// fake registry store, a fake permission reader and a fake PowerShell (the script is captured, never run). Part of
/// --ai-unit-check. Nothing here can reach the Windows Firewall service.
/// </summary>
internal static class FirewallWriteChecks
{
    private sealed class FakeReader(Func<string, bool> unsafePath, Func<string, bool> reparse) : AdminOnlyLocation.ISecurityReader
    {
        public AdminOnlyLocation.Security? Read(string path, bool directory) => unsafePath(path)
            ? new("S-1-5-21-1-2-3-1001", [new("S-1-5-21-1-2-3-1001", 0x1F01FF, true, false)], reparse(path))
            : new(AdminOnlyLocation.AdministratorsSid, [new(AdminOnlyLocation.SystemSid, 0x1F01FF, true, false), new("S-1-5-32-545", 0x1200A9, true, false)], reparse(path));
        public IEnumerable<string> Directories(string root) => Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories);
        public IEnumerable<string> Files(string root, bool recursive) => Directory.EnumerateFiles(root, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
    }

    public static async Task RunAsync(Func<string, Func<Task<(bool, string)>>, Task> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "aw-fw-write-" + Guid.NewGuid().ToString("N"));
        var engines = Path.Combine(root, "Engines"); var appFolder = Path.Combine(root, "App");
        var browser = Path.Combine(engines, "browser", "1", "chrome.exe");
        var app = Path.Combine(appFolder, "AutoWeaver.exe");
        var vpn = Path.Combine(appFolder, "Assets", "Tools", "wireproxy.exe");
        foreach (var f in new[] { browser, app, vpn }) { Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, ""); }
        const string G = FirewallEnforcement.TestGroup;
        var rules = new List<FirewallEnforcement.FirewallRule>();
        var scripts = new List<string>();
        var previousRead = FirewallEnforcement.ReadRulesOverride; var previousRun = FirewallEnforcement.RunPowerShellOverride; var previousIgnored = FirewallEnforcement.LocalRulesIgnoredOverride;
        try
        {
            FirewallEnforcement.ReadRulesOverride = () => rules.ToList();
            FirewallEnforcement.RunPowerShellOverride = script => { scripts.Add(script); return "fake: not run"; };
            FirewallEnforcement.LocalRulesIgnoredOverride = () => false;
            string Sync() => FirewallEnforcement.Sync([browser, app], G, [vpn], app, []);
            bool InPlace() => FirewallEnforcement.InPlace([browser, app], G, [vpn], app, []);

            await check("Firewall write path (0.20.4): Sync reads the rule store from the registry and writes with targeted calls only (no Get-NetFirewallRule, no filter cmdlets, no group-wide call); afterwards InPlace finds nothing to do, and a second Sync starts no PowerShell at all", () =>
            {
                scripts.Clear(); rules.Clear();
                Sync();
                var first = scripts.Count == 1 ? scripts[0] : "";
                var plan = FirewallEnforcement.PlanSync([browser, app], G, [vpn], app, []);
                var listing = System.Text.RegularExpressions.Regex.IsMatch(first, @"Get-NetFirewall|Get-CimInstance|FwPolicy2|netsh|-Group\s+'|Remove-NetFirewallRule\s+-Group", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "firewall-write-sample.txt"), "# NOT A SCRIPT TO RUN: a generated sample for parse checks (fake paths, test group)\n" + first);
                // What the store would show after that script: exactly the planned rules, IDs as named.
                rules.AddRange(plan.Add.Select(a => new FirewallEnforcement.FirewallRule(a.DisplayName, G, a.Direction == "Inbound" ? 1 : 2, 0, true, a.Program, a.RemoteAddress,
                    a.Protocol is "TCP" or "UDP" ? a.RemotePort ?? "*" : "", a.Protocol switch { "TCP" => 6, "UDP" => 17, _ => 256 }, "") { Id = a.Name, Description = a.Description ?? "" }));
                var inPlace = InPlace();
                scripts.Clear();
                var second = Sync();
                var ok = first.Length > 0 && !listing && plan.Add.Count == 10 && plan.Remove.Count == 0 && inPlace && scripts.Count == 0 && second.Contains("nothing to change");
                return Task.FromResult((ok, $"first sync: {plan.Add.Count} add(s), {plan.Remove.Count} removal(s), listing calls {listing}; InPlace afterwards {inPlace}; second sync '{second}', PowerShell started {scripts.Count} time(s)"));
            });

            await check("Firewall write path (review 0.20.4): when Group Policy ignores local rules, a complete rule set is not rewritten (no PowerShell, no firewall-service calls every minute)", () =>
            {
                scripts.Clear();
                FirewallEnforcement.LocalRulesIgnoredOverride = () => true;
                string result;
                try { result = Sync(); }
                finally { FirewallEnforcement.LocalRulesIgnoredOverride = () => false; }
                var ok = scripts.Count == 0 && result.Contains("nothing to change");
                return Task.FromResult((ok, $"PowerShell started {scripts.Count} time(s); result '{result}'"));
            });

            await check("Firewall write path: a rule for a deleted file and an incomplete pair are fixed with exactly those IDs removed (after the new pair); Group Policy and other groups' rules are never removed", () =>
            {
                scripts.Clear();
                var victim = rules.First(r => r.Application == browser && r.Direction == 2);
                rules.Remove(victim);
                rules.Add(new FirewallEnforcement.FirewallRule("old", G, 2, 0, true, Path.Combine(engines, "browser", "0", "chrome.exe"), ProxyFirewallExceptions.V4, "", 256, "") { Id = "stale-id" });
                rules.Add(new FirewallEnforcement.FirewallRule("gpo", G, 2, 0, true, Path.Combine(engines, "gone.exe"), ProxyFirewallExceptions.V4, "", 256, "") { Id = "gpo-id", PolicyStore = true });
                rules.Add(new FirewallEnforcement.FirewallRule("other", "Someone else", 2, 0, true, Path.Combine(engines, "gone2.exe"), ProxyFirewallExceptions.V4, "", 256, "") { Id = "other-id" });
                Sync();
                var decoded = scripts.Count == 1 ? FirewallWritePlan.Decode(scripts[0]) : "";
                var partner = rules.First(r => r.Application == browser && r.Direction == 2).Id;
                var removed = System.Text.RegularExpressions.Regex.Matches(decoded, @"Remove-NetFirewallRule -PolicyStore PersistentStore -Name «([^»]*)»").Select(m => m.Groups[1].Value).OrderBy(x => x).ToList();
                var added = System.Text.RegularExpressions.Regex.Matches(decoded, "New-NetFirewallRule").Count;
                var ok = removed.SequenceEqual(new[] { partner, "stale-id" }.OrderBy(x => x)) && added == 2 && decoded.LastIndexOf("New-NetFirewallRule", StringComparison.Ordinal) < decoded.IndexOf("Remove-NetFirewallRule", StringComparison.Ordinal);
                return Task.FromResult((ok, $"removed [{string.Join(", ", removed)}] (want the incomplete partner and stale-id), added {added} (want 2)"));
            });

            await check("Firewall write path: an unreadable rule store refuses Sync and Remove (nothing is run); Remove deletes only the group's local rules, each by ID; an empty group starts no PowerShell", () =>
            {
                scripts.Clear();
                FirewallEnforcement.ReadRulesOverride = () => throw new InvalidOperationException("the Windows Firewall rule store could not be opened");
                bool Refused(Action a) { try { a(); return false; } catch (InvalidOperationException) { return true; } }
                var syncRefused = Refused(() => Sync()); var removeRefused = Refused(() => FirewallEnforcement.Remove(G));
                var ranWhileUnreadable = scripts.Count;
                FirewallEnforcement.ReadRulesOverride = () => rules.ToList();
                FirewallEnforcement.Remove(G);
                var decoded = scripts.Count == 1 ? FirewallWritePlan.Decode(scripts[0]) : "";
                var local = rules.Where(r => r.Grouping == G && !r.PolicyStore).Select(r => r.Id).ToList();
                var allLocal = local.All(id => decoded.Contains("-Name «" + id + "»")); var noGpo = !decoded.Contains("gpo-id") && !decoded.Contains("other-id");
                scripts.Clear();
                FirewallEnforcement.ReadRulesOverride = () => [];
                var empty = FirewallEnforcement.Remove(G);
                FirewallEnforcement.ReadRulesOverride = () => rules.ToList();
                var ok = syncRefused && removeRefused && ranWhileUnreadable == 0 && allLocal && noGpo && !decoded.Contains("Get-NetFirewall") && scripts.Count == 0 && empty.Contains("no rules");
                return Task.FromResult((ok, $"unreadable: sync refused {syncRefused}, remove refused {removeRefused}, scripts run {ranWhileUnreadable}; remove covers all {local.Count} local rule(s) {allLocal}, never Group Policy/other groups {noGpo}; empty group '{empty}' with {scripts.Count} script(s)"));
            });

            await check("Kill switch (0.20.4): Other-rule comparison is keyed by rule ID: a rule replaced by another with the same name and settings is noticed", () =>
            {
                var a = new FirewallEnforcement.FirewallRule("Same name", "Someone else", 1, 1, true, @"C:\x.exe", "*", "*", 6, "80") { Id = "{A}" };
                FirewallEnforcement.ReadRulesOverride = () => [a, a with { Id = "{B}" }];
                var two = KillSwitch.ForeignRules(G);
                FirewallEnforcement.ReadRulesOverride = () => [a with { Id = "{C}" }, a with { Id = "{B}" }];
                var replaced = KillSwitch.ForeignRules(G);
                FirewallEnforcement.ReadRulesOverride = () => rules.ToList();
                return Task.FromResult((two.Count == 2 && !two.SetEquals(replaced), $"two rules with one name: {two.Count} entries (want 2); replaced rule noticed {!two.SetEquals(replaced)}"));
            });

            await check("SYSTEM sync (0.20.4 security review): as SYSTEM it refuses a user-changeable AutoWeaver.exe, a missing or user-changeable state folder and an engines path through a junction; it logs only inside the administrator-only folder and keeps its state there", () =>
            {
                var previousSystem = FirewallEnforcement.RunningAsSystemOverride; var previousReader = FirewallEnforcement.SecurityReader; var previousData = FirewallEnforcement.ProgramDataOverride;
                try
                {
                    FirewallEnforcement.RunningAsSystemOverride = () => true;
                    FirewallEnforcement.ProgramDataOverride = Path.Combine(root, "ProgramData");
                    var state = FirewallEnforcement.ProtectedStateFolder(G);
                    var exe = Environment.ProcessPath!;
                    string? Refusal(Func<string, bool> unsafePath, Func<string, bool>? reparse = null)
                    {
                        FirewallEnforcement.SecurityReader = new FakeReader(unsafePath, reparse ?? (_ => false));
                        try { FirewallEnforcement.RequireSafeSystemSync(engines, G); return null; } catch (InvalidOperationException ex) { return ex.Message; }
                    }
                    var missing = Refusal(_ => false);
                    Directory.CreateDirectory(state);
                    var safe = Refusal(_ => false);
                    var badExe = Refusal(p => string.Equals(p, exe, StringComparison.OrdinalIgnoreCase));
                    var badState = Refusal(p => string.Equals(p, state, StringComparison.OrdinalIgnoreCase));
                    var junction = Refusal(_ => false, p => string.Equals(p, engines, StringComparison.OrdinalIgnoreCase));
                    FirewallEnforcement.SecurityReader = new FakeReader(_ => false, _ => false);
                    var goodLog = FirewallEnforcement.SafeSyncLog(Path.Combine(state, "firewall-sync.log"), G);
                    var userLog = FirewallEnforcement.SafeSyncLog(Path.Combine(engines, "firewall-sync.log"), G);
                    var stateFolder = FirewallEnforcement.ProtectedStateFolder(TestIsolation.Active ? FirewallEnforcement.TestGroup : FirewallEnforcement.Group);
                    Directory.CreateDirectory(stateFolder);
                    FirewallEnforcement.RecordSyncAttempt(engines, "inputs");
                    var stateWritten = File.Exists(Path.Combine(stateFolder, "firewall-sync.state")) && !File.Exists(Path.Combine(engines, "firewall-sync.state"));
                    FirewallEnforcement.RunningAsSystemOverride = () => false;
                    var interactive = FirewallEnforcement.SafeSyncLog(Path.Combine(engines, "firewall-sync.log"), G) != null && Refusal(_ => true) == null;
                    var ok = missing != null && safe == null && badExe != null && badExe.Contains(@"C:\Program Files\AutoWeaver") && badState != null && junction != null && junction.Contains("junction")
                        && goodLog != null && userLog == null && stateWritten && interactive;
                    return Task.FromResult((ok, $"state folder missing: {(missing == null ? "ACCEPTED" : "refused")}; safe: {safe ?? "accepted"}; user-changeable exe: {(badExe == null ? "ACCEPTED" : "refused")}; user-changeable state: {(badState == null ? "ACCEPTED" : "refused")}; junction: {(junction == null ? "ACCEPTED" : "refused")}; log in state folder {(goodLog != null)}, log in engines folder {(userLog == null ? "refused" : "WRITTEN")}; state in protected folder {stateWritten}; interactive runs unaffected {interactive}"));
                }
                finally { FirewallEnforcement.RunningAsSystemOverride = previousSystem; FirewallEnforcement.SecurityReader = previousReader; FirewallEnforcement.ProgramDataOverride = previousData; }
            });

            await check("Kill switch Install precondition (0.20.4): this build, in a user-writable temporary folder, is refused with the reason and the fix (read-only permission check of the real files)", () =>
            {
                var (ok, line) = KillSwitch.InstallLocation(Environment.ProcessPath!);
                var good = !ok && line.Contains("only administrators") && line.Contains(@"C:\Program Files\AutoWeaver");
                return Task.FromResult((good, line));
            });

            await check("Protected programs (0.20.4): a junction inside the engines folder is not followed (the SYSTEM sync never writes rules for programs outside it)", () =>
            {
                var outside = Path.Combine(root, "Outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "elsewhere.exe"), "");
                var link = Path.Combine(engines, "linked");
                var made = ProcessRunner.Run("cmd.exe", $"/d /c mklink /J \"{link}\" \"{outside}\"", TimeSpan.FromSeconds(20));
                if (!Directory.Exists(link)) return Task.FromResult((false, "the test junction could not be created: " + made.Output + made.Error));
                var programs = FirewallEnforcement.ProtectedPrograms(engines, null);
                var ok = programs.Contains(Path.GetFullPath(browser), StringComparer.OrdinalIgnoreCase) && !programs.Any(p => p.Contains("elsewhere.exe", StringComparison.OrdinalIgnoreCase));
                try { Directory.Delete(link); } catch (IOException) { }
                return Task.FromResult((ok, "programs: " + string.Join(", ", programs.Select(Path.GetFileName))));
            });
        }
        finally
        {
            FirewallEnforcement.ReadRulesOverride = previousRead; FirewallEnforcement.RunPowerShellOverride = previousRun; FirewallEnforcement.LocalRulesIgnoredOverride = previousIgnored;
            try { var link = Path.Combine(engines, "linked"); if (Directory.Exists(link)) Directory.Delete(link); Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

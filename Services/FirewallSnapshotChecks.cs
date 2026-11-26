using System.IO;

namespace AutoWeaver.Services;

/// <summary>
/// 0.20.0: firewall rules are enumerated once per operation (see the note on FirewallEnforcement.RuleSnapshot). These
/// checks use a fake rule source, so they never touch the real Windows Firewall service.
/// </summary>
internal static class FirewallSnapshotChecks
{
    public static async Task RunAsync(Func<string, Func<Task<(bool, string)>>, Task> check)
    {
        static FirewallEnforcement.FirewallRule R(string name, string group, int dir = 2, int action = 0, bool enabled = true, string app = "", int protocol = 256, string ports = "", string local = "") =>
            new(name, group, dir, action, enabled, app, "0.0.0.0-126.255.255.255", ports, protocol, local);
        var fake = new List<FirewallEnforcement.FirewallRule>
        {
            R("AW out A", FirewallEnforcement.TestGroup, app: @"C:\aw\a.exe"),
            R("AW out B", FirewallEnforcement.TestGroup, app: @"C:\aw\b.exe"),
            R("AW in A", FirewallEnforcement.TestGroup, dir: 1, app: @"C:\aw\a.exe"),
            R("Remote Desktop - User Mode (TCP-In)", KillSwitch.RdpGroup, dir: 1, action: 1, protocol: 6, local: "3389"),
            R("Other app", "Someone else", dir: 2, action: 1, app: @"C:\other\x.exe"),
        };
        var previous = FirewallEnforcement.ReadRulesOverride;
        try
        {
            FirewallEnforcement.ReadRulesOverride = () => fake.ToList();

            await check("Firewall rules: inside one RuleSnapshot every reader shares ONE enumeration (Kill switch state read 4 groups/listings = 1 enumeration); outside a scope each read enumerates", () =>
            {
                var before = FirewallEnforcement.RuleEnumerations;
                List<string> group; string rdp; HashSet<string> foreign; int again;
                using (FirewallEnforcement.RuleSnapshot())
                {
                    group = KillSwitch.GroupRules(FirewallEnforcement.TestGroup);
                    rdp = KillSwitch.RdpRules();
                    foreign = KillSwitch.ForeignRules(FirewallEnforcement.TestGroup);
                    using (FirewallEnforcement.RuleSnapshot()) again = KillSwitch.GroupRules(FirewallEnforcement.TestGroup).Count;   // nested: shares the copy
                }
                var inside = FirewallEnforcement.RuleEnumerations - before;
                KillSwitch.GroupRules(FirewallEnforcement.TestGroup); KillSwitch.RdpRules();
                var outside = FirewallEnforcement.RuleEnumerations - before - inside;
                var ok = inside == 1 && outside == 2 && group.Count == 3 && again == 3 && foreign.Count == 2
                    && rdp == "Remote Desktop - User Mode (TCP-In)|True|1|1|3389";
                return Task.FromResult((ok, $"enumerations inside the scope {inside} (want 1), outside {outside} (want 2); group {group.Count}, nested {again}, foreign {foreign.Count}, rdp '{rdp}'"));
            });

            await check("Firewall rules: a scope ends cleanly (the next operation reads the rules afresh, so a rule added in between is seen)", () =>
            {
                using (FirewallEnforcement.RuleSnapshot()) KillSwitch.GroupRules(FirewallEnforcement.TestGroup);
                fake.Add(R("AW out C", FirewallEnforcement.TestGroup, app: @"C:\aw\c.exe"));
                int count;
                using (FirewallEnforcement.RuleSnapshot()) count = KillSwitch.GroupRules(FirewallEnforcement.TestGroup).Count;
                return Task.FromResult((count == 4, $"rules in the group after a rule was added between two operations: {count} (want 4)"));
            });

            await check("Firewall rules: a snapshot belongs to its thread (another thread reading at the same time enumerates for itself)", async () =>
            {
                var before = FirewallEnforcement.RuleEnumerations;
                int other;
                using (FirewallEnforcement.RuleSnapshot())
                {
                    KillSwitch.GroupRules(FirewallEnforcement.TestGroup);
                    other = await Task.Run(() => { KillSwitch.GroupRules(FirewallEnforcement.TestGroup); return FirewallEnforcement.RuleEnumerations; });
                    KillSwitch.RdpRules();
                }
                var total = FirewallEnforcement.RuleEnumerations - before;
                return (total == 2, $"enumerations: {total} (want 2: one per thread)");
            });

            await check("Firewall rules: the registry rule format parses to the values INetFwRule reports (direction, action, enabled, program, every RA* address field, any = '*', ports only for TCP/UDP); text that is not a rule is ignored", () =>
            {
                var block = FirewallEnforcement.ParseRule(@"v2.33|Action=Block|Active=TRUE|Dir=Out|App=C:\aw\chrome.exe|RA4=0.0.0.0-126.255.255.255|RA4=128.0.0.0-255.255.255.255|RA6=::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff|Name=AutoWeaver isolation · IPv4|EmbedCtxt=AutoWeaver Isolation|");
                var rdp = FirewallEnforcement.ParseRule(@"v2.33|Action=Allow|Active=FALSE|Dir=In|Protocol=6|LPort=3389|App=%SystemRoot%\system32\svchost.exe|Svc=termservice|Name=@FirewallAPI.dll,-28775|Desc=@FirewallAPI.dll,-28756|EmbedCtxt=@FirewallAPI.dll,-28752|");
                var keyword = FirewallEnforcement.ParseRule("v2.33|Action=Block|Active=TRUE|Dir=In|Protocol=17|RA42=LocalSubnet|RPort=53|RPort=5353|Name=x|");
                var noAddress = FirewallEnforcement.ParseRule("v2.33|Action=Block|Active=TRUE|Dir=Out|Protocol=6|Name=y|");
                var ok = block is { Direction: 2, Action: 0, Enabled: true, Protocol: 256, RemotePorts: "", Grouping: "AutoWeaver Isolation" }
                    && block.Application == @"C:\aw\chrome.exe" && block.RemoteAddresses == "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255,::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff"
                    && rdp is { Direction: 1, Action: 1, Enabled: false, Protocol: 6, LocalPorts: "3389", RemotePorts: "*", RemoteAddresses: "*", Grouping: "@FirewallAPI.dll,-28752" }
                    && rdp.Application == @"%SystemRoot%\system32\svchost.exe" && !rdp.Unconditional   // kept as stored (never expanded); Svc= is a condition
                    && keyword is { RemoteAddresses: "LocalSubnet", RemotePorts: "53,5353", Protocol: 17 } && noAddress is { RemoteAddresses: "*", RemotePorts: "*" }
                    && FirewallEnforcement.ParseRule("v2.33|Name=no direction or action|") == null && FirewallEnforcement.ParseRule("") == null;
                return Task.FromResult((ok, $"block {block}; rdp {rdp}; keyword {keyword}; any {noAddress}"));
            });

            await check("Firewall rules: Verify covers a program only with enabled outbound block rules for every non-loopback IPv4 AND IPv6 address; a missing IPv6 rule, a disabled rule or an allow rule is not covered; a firewall that is off for an active profile is not covered", () =>
            {
                const string App = @"C:\aw\cover.exe";
                var v4 = R("v4", FirewallEnforcement.TestGroup, app: App) with { RemoteAddresses = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255" };
                var v6 = R("v6", FirewallEnforcement.TestGroup, app: App) with { RemoteAddresses = "::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff" };
                var previousProfiles = FirewallEnforcement.ProfilesOverride;
                try
                {
                    FirewallEnforcement.ProfilesOverride = () => (2, new[] { true, true, true });
                    bool Covered(params FirewallEnforcement.FirewallRule[] rules) { FirewallEnforcement.ReadRulesOverride = () => rules.ToList(); return FirewallEnforcement.Verify(App, FirewallEnforcement.TestGroup, []).Ok; }
                    var full = Covered(v4, v6);
                    var noV6 = Covered(v4);
                    var disabled = Covered(v4, v6 with { Enabled = false });
                    var allow = Covered(v4, v6 with { Action = 1 });
                    var otherGroup = Covered(v4, v6 with { Grouping = "Someone else" });
                    FirewallEnforcement.ProfilesOverride = () => (2, new[] { true, false, true });   // Private active and off
                    var off = Covered(v4, v6);
                    return Task.FromResult((full && !noV6 && !disabled && !allow && !otherGroup && !off, $"full {full}, no IPv6 {noV6}, disabled {disabled}, allow {allow}, other group {otherGroup}, firewall off {off}"));
                }
                finally { FirewallEnforcement.ProfilesOverride = previousProfiles; FirewallEnforcement.ReadRulesOverride = () => fake.ToList(); }
            });

            await check("Firewall service gate: an isolated test process never calls the firewall service (the query is refused), and Verify then fails closed (not covered, with the reason)", () =>
            {
                var calls = FirewallEnforcement.ServiceCalls;
                var refused = false;
                try { FirewallEnforcement.QueryService(policy => (int)policy.CurrentProfileTypes); } catch (InvalidOperationException) { refused = true; }
                var verdict = FirewallEnforcement.Verify(@"C:\aw\a.exe", FirewallEnforcement.TestGroup, []);
                var ok = !FirewallEnforcement.ServiceQueriesAllowed && refused && !verdict.Ok && verdict.Detail.Contains("not queried") && FirewallEnforcement.ServiceCalls == calls;
                return Task.FromResult((ok, $"allowed {FirewallEnforcement.ServiceQueriesAllowed}, refused {refused}, verify {verdict.Ok} '{verdict.Detail}', service calls {FirewallEnforcement.ServiceCalls - calls}"));
            });

            await check("Firewall sync: 'nothing to change' only when every existing program has full outbound and inbound block rules, AutoWeaver.exe exactly its proxy exceptions, and no rule names a missing file; otherwise a sync runs", () =>
            {
                var dir = Path.Combine(Path.GetTempPath(), "aw-fw-inplace-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    var browser = Path.Combine(dir, "chrome.exe"); File.WriteAllText(browser, "");
                    var vpn = Path.Combine(dir, "wireproxy.exe"); File.WriteAllText(vpn, "");
                    const string V4 = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255", V6 = "::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";
                    FirewallEnforcement.FirewallRule Rule(string app, int dir2, string ra) => R("r", FirewallEnforcement.TestGroup, dir: dir2, app: app) with { RemoteAddresses = ra };
                    var complete = new List<FirewallEnforcement.FirewallRule> { Rule(browser, 2, V4), Rule(browser, 2, V6), Rule(browser, 1, V4), Rule(browser, 1, V6), Rule(vpn, 1, V4), Rule(vpn, 1, V6) };
                    bool InPlace(List<FirewallEnforcement.FirewallRule> rules) { FirewallEnforcement.ReadRulesOverride = () => rules; return FirewallEnforcement.InPlace([browser], FirewallEnforcement.TestGroup, [vpn], @"C:\aw\AutoWeaver.exe", []); }
                    var all = InPlace(complete);
                    var noInbound = InPlace(complete.Where(r => !(r.Application == browser && r.Direction == 1)).ToList());
                    var vpnMissing = InPlace(complete.Where(r => r.Application != vpn).ToList());
                    var stale = InPlace(complete.Append(Rule(Path.Combine(dir, "gone.exe"), 2, V4)).ToList());
                    return Task.FromResult((all && !noInbound && !vpnMissing && !stale, $"complete {all}, no inbound {noInbound}, VPN client missing {vpnMissing}, rule for a missing file {stale}"));
                }
                finally { try { Directory.Delete(dir, true); } catch (IOException) { } FirewallEnforcement.ReadRulesOverride = () => fake.ToList(); }
            });

            await check("Firewall rules (security review): a rule with any extra condition (one profile, a local address, an interface, an unknown field) or an unreadable protocol never counts as a block-all; all three profiles listed does", () =>
            {
                const string App = @"C:\aw\cover.exe";
                string Rule(string extra, string ra) => $"v2.33|Action=Block|Active=TRUE|Dir=Out|App={App}|{ra}|Name=n|EmbedCtxt={FirewallEnforcement.TestGroup}|{extra}";
                const string RA4 = "RA4=0.0.0.0-126.255.255.255|RA4=128.0.0.0-255.255.255.255", RA6 = "RA6=::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";
                var previousProfiles = FirewallEnforcement.ProfilesOverride;
                try
                {
                    FirewallEnforcement.ProfilesOverride = () => (4, new[] { true, true, true });
                    bool Covered(string extra) { FirewallEnforcement.ReadRulesOverride = () => new[] { Rule(extra, RA4), Rule(extra, RA6) }.Select(t => FirewallEnforcement.ParseRule(t)!).ToList(); return FirewallEnforcement.Verify(App, FirewallEnforcement.TestGroup, []).Ok; }
                    var plain = Covered("");
                    var allProfiles = Covered("Profile=Domain|Profile=Private|Profile=Public|");
                    var domainOnly = Covered("Profile=Domain|");
                    var localAddress = Covered("LA4=192.168.1.10|");
                    var iface = Covered("IF={11111111-2222-3333-4444-555555555555}|");
                    var unknown = Covered("SomeFutureCondition=1|");
                    var badProtocol = FirewallEnforcement.ParseRule($"v2.33|Action=Block|Active=TRUE|Dir=Out|Protocol=tcp?|App={App}|Name=n|");
                    var ok = plain && allProfiles && !domainOnly && !localAddress && !iface && !unknown && badProtocol == null;
                    return Task.FromResult((ok, $"plain {plain}, all profiles {allProfiles}, Domain only {domainOnly}, local address {localAddress}, interface {iface}, unknown field {unknown}, unreadable protocol parsed {(badProtocol == null ? "no (ignored)" : "YES")}"));
                }
                finally { FirewallEnforcement.ProfilesOverride = previousProfiles; FirewallEnforcement.ReadRulesOverride = () => fake.ToList(); }
            });

            await check("Firewall rules (security review): when Group Policy turns off local rules (AllowLocalPolicyMerge = 0), local rules no longer count; Group Policy rules still do", () =>
            {
                const string App = @"C:\aw\cover.exe";
                var v4 = R("v4", FirewallEnforcement.TestGroup, app: App) with { RemoteAddresses = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255" };
                var v6 = R("v6", FirewallEnforcement.TestGroup, app: App) with { RemoteAddresses = "::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff" };
                var previousProfiles = FirewallEnforcement.ProfilesOverride;
                try
                {
                    FirewallEnforcement.ProfilesOverride = () => (4, new[] { true, true, true });
                    bool Covered(bool localIgnored, params FirewallEnforcement.FirewallRule[] rules)
                    {
                        FirewallEnforcement.LocalRulesIgnoredOverride = () => localIgnored; FirewallEnforcement.ReadRulesOverride = () => rules.ToList();
                        return FirewallEnforcement.Verify(App, FirewallEnforcement.TestGroup, []).Ok;
                    }
                    var localMerged = Covered(false, v4, v6);
                    var localIgnored = Covered(true, v4, v6);
                    var policyRules = Covered(true, v4 with { PolicyStore = true }, v6 with { PolicyStore = true });
                    return Task.FromResult((localMerged && !localIgnored && policyRules, $"local rules, merge on {localMerged}; local rules, merge off {localIgnored}; Group Policy rules, merge off {policyRules}"));
                }
                finally { FirewallEnforcement.ProfilesOverride = previousProfiles; FirewallEnforcement.LocalRulesIgnoredOverride = null; FirewallEnforcement.ReadRulesOverride = () => fake.ToList(); }
            });

            await check("Firewall sync (security review): AutoWeaver.exe is 'in place' only with exactly the rule set Sync writes for the current proxy exceptions (its signature in the description); a stale set (exception added, flag lost) syncs", () =>
            {
                var dir = Path.Combine(Path.GetTempPath(), "aw-fw-app-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    var app = Path.Combine(dir, "AutoWeaver.exe"); File.WriteAllText(app, "");
                    const string V4 = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255", V6 = "::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";
                    List<FirewallEnforcement.FirewallRule> RulesFor(IReadOnlyCollection<ProxyException> ex)
                    {
                        var specs = ProxyFirewallExceptions.AppOutboundRules(ex); var sig = ProxyFirewallExceptions.Signature(specs);
                        var list = specs.Select(s => R("app " + s.Label, FirewallEnforcement.TestGroup, app: app, protocol: s.Protocol == "TCP" ? 6 : s.Protocol == "UDP" ? 17 : 256, ports: s.RemotePort ?? "*")
                            with { RemoteAddresses = s.RemoteAddress, Description = sig }).ToList();
                        list.Add(R("in4", FirewallEnforcement.TestGroup, dir: 1, app: app) with { RemoteAddresses = V4 });
                        list.Add(R("in6", FirewallEnforcement.TestGroup, dir: 1, app: app) with { RemoteAddresses = V6 });
                        return list;
                    }
                    var proxy = new List<ProxyException> { new("10.0.0.5", 8080) };
                    bool InPlace(List<FirewallEnforcement.FirewallRule> rules, IReadOnlyCollection<ProxyException> ex) { FirewallEnforcement.ReadRulesOverride = () => rules; return FirewallEnforcement.InPlace([app], FirewallEnforcement.TestGroup, [], app, ex); }
                    var noExceptions = InPlace(RulesFor([]), []);
                    var withProxy = InPlace(RulesFor(proxy), proxy);
                    var exceptionAdded = InPlace(RulesFor([]), proxy);      // old full block still covers, but Sync must open the exception
                    var exceptionRemoved = InPlace(RulesFor(proxy), []);   // hole left open: must sync
                    return Task.FromResult((noExceptions && withProxy && !exceptionAdded && !exceptionRemoved, $"no exceptions {noExceptions}, with proxy {withProxy}, exception added {exceptionAdded}, exception removed {exceptionRemoved}"));
                }
                finally { try { Directory.Delete(dir, true); } catch (IOException) { } FirewallEnforcement.ReadRulesOverride = () => fake.ToList(); }
            });

            await check("Firewall sync backoff (security review): the same inputs within 30 minutes are not synced again (no rule listing through the firewall service every minute); a changed rule or a new request syncs at once", () =>
            {
                var engines = Path.Combine(Path.GetTempPath(), "aw-fw-backoff-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(engines);
                try
                {
                    var rules = fake.ToList(); FirewallEnforcement.ReadRulesOverride = () => rules;
                    string Inputs() => FirewallEnforcement.SyncInputs([@"C:\aw\a.exe"], FirewallEnforcement.TestGroup, [], @"C:\aw\AutoWeaver.exe", [], engines);
                    var first = Inputs();
                    var before = FirewallEnforcement.SyncBackedOff(engines, first);
                    FirewallEnforcement.RecordSyncAttempt(engines, first);
                    var same = FirewallEnforcement.SyncBackedOff(engines, Inputs());
                    rules.Add(R("new rule", FirewallEnforcement.TestGroup, app: @"C:\aw\a.exe"));
                    var ruleChanged = FirewallEnforcement.SyncBackedOff(engines, Inputs());
                    File.WriteAllText(FirewallEnforcement.SyncRequestFlag(engines), "now");
                    var requested = FirewallEnforcement.SyncBackedOff(engines, Inputs());
                    return Task.FromResult((!before && same && !ruleChanged && !requested, $"before any attempt {before}, same inputs {same}, rule changed {ruleChanged}, new request {requested}"));
                }
                finally { try { Directory.Delete(engines, true); } catch (IOException) { } FirewallEnforcement.ReadRulesOverride = () => fake.ToList(); }
            });

            await check("Firewall rules on THIS computer: read from the registry store with no call into the firewall service (the rule list is never requested over RPC)", () =>
            {
                FirewallEnforcement.ReadRulesOverride = null;
                var calls = FirewallEnforcement.ServiceCalls;
                List<FirewallEnforcement.FirewallRule> rules;
                using (FirewallEnforcement.RuleSnapshot()) rules = FirewallEnforcement.Rules();
                var ok = rules.Count > 0 && FirewallEnforcement.ServiceCalls == calls && rules.All(r => r.Direction is 1 or 2);
                return Task.FromResult((ok, $"{rules.Count} rule(s) read; {rules.Count(r => r.Grouping == KillSwitch.RdpGroup)} Remote Desktop; {rules.Count(r => r.Grouping == FirewallEnforcement.Group)} AutoWeaver; service calls {FirewallEnforcement.ServiceCalls - calls}"));
            });
            await FirewallWriteChecks.RunAsync(check);   // 0.20.4: write paths and the SYSTEM sync's safety checks (fakes only)
        }
        finally { FirewallEnforcement.ReadRulesOverride = previous; }
    }
}

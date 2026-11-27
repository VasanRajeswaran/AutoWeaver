using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// --ai-live-check [rounds N] [--with-ai-mode]: AI Completion Agents with a REAL provider, using the agent the owner
/// saved in AutoWeaver (never a key typed anywhere else). The demonstration websites run on this computer; the browser
/// reaches them directly (nothing leaves the PC), while every AI request goes through the real VPN tunnel. Measures
/// success rate, latency, tokens and estimated cost; checks that a blocked route fails instead of going direct.
/// </summary>
public static class AiLiveChecks
{
    /// <summary>Wraps a provider: times every call and keeps the request text in memory for the privacy scan.</summary>
    internal sealed class Measured(IAiProvider inner) : IAiProvider, IAiToolProvider
    {
        public readonly List<(string Kind, double Ms, int In, int Out, bool Ok, string Error)> Calls = new();
        public readonly HashSet<string> Models = new();
        public readonly List<string> Sent = new();
        public bool SupportsModelCatalog => inner.SupportsModelCatalog;
        public bool SupportsImages => inner.SupportsImages;
        public bool SupportsImageGeneration => inner.SupportsImageGeneration;
        public Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct) => inner.ListModelsAsync(ct);
        public async Task<AiResult> CompleteAsync(string model, AiRequest request, CancellationToken ct)
        {
            lock (Sent) Sent.Add(request.System + "\n" + request.User);
            var clock = Stopwatch.StartNew();
            try { var r = await inner.CompleteAsync(model, request, ct); lock (Calls) { Calls.Add((request.SchemaName ?? "text", clock.Elapsed.TotalMilliseconds, r.InputTokens, r.OutputTokens, true, "")); Models.Add(r.Model); } return r; }
            catch (AiProviderException ex) { lock (Calls) Calls.Add((request.SchemaName ?? "text", clock.Elapsed.TotalMilliseconds, 0, 0, false, ex.Kind + ": " + ex.Message)); throw; }
        }
        public Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct) => inner.GenerateImageAsync(model, prompt, size, ct);
        public IAiToolSession StartSession(string model, string instructions, IReadOnlyList<AiTool> tools, int maxOutputTokens) =>
            new Session(this, AiToolSessions.Start(inner, model, instructions, tools, maxOutputTokens));
        public void Dispose() => inner.Dispose();

        private sealed class Session(Measured owner, IAiToolSession inner) : IAiToolSession
        {
            public string Kind => inner.Kind;
            public void AddUser(string text, IReadOnlyList<AiImage>? images = null) { lock (owner.Sent) owner.Sent.Add(text); inner.AddUser(text, images); }
            public void AddToolResult(AiToolCall call, string output) { lock (owner.Sent) owner.Sent.Add(output); inner.AddToolResult(call, output); }
            public async Task<AiTurn> NextAsync(CancellationToken ct)
            {
                var clock = Stopwatch.StartNew();
                try { var t = await inner.NextAsync(ct); lock (owner.Calls) { owner.Calls.Add(("tool_turn", clock.Elapsed.TotalMilliseconds, t.InputTokens, t.OutputTokens, true, "")); owner.Models.Add(t.Model); } return t; }
                catch (AiProviderException ex) { lock (owner.Calls) owner.Calls.Add(("tool_turn", clock.Elapsed.TotalMilliseconds, 0, 0, false, ex.Kind + ": " + ex.Message)); throw; }
            }
        }
    }

    public static async Task<bool> RunAsync(string resultFile, int rounds, bool withAiMode)
    {
        var lines = new List<string>(); var passed = true;
        void Line(string text) { lines.Add(text); File.WriteAllLines(resultFile, lines); }
        void Result(string name, bool ok, string detail) { passed &= ok; Line($"{(ok ? "PASS" : "FAIL")} · {name} · {detail}"); }

        var realStore = new AiAgentStore(Path.Combine(AppPaths.DataRoot, "ai-completion-agents.real.json"));
        AiAgentSettings real;
        try { real = realStore.Load(); } catch (Exception ex) { Line("NOT RUN · the saved AI Completion Agents could not be read: " + ex.Message); return false; }
        var wanted = Environment.GetEnvironmentVariable("AW_LIVE_AGENT");
        var agent = (string.IsNullOrEmpty(wanted) ? real.Find("") : real.Agents.FirstOrDefault(a => a.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))) ?? real.Agents.FirstOrDefault(a => a.Enabled);
        if (agent == null)
        {
            Line("NOT RUN · no AI Completion Agent is saved yet. Add one in AutoWeaver: Preferences › AI › Agents & connections (an OpenAI API key, Continue with ChatGPT, or another provider), then run this check again.");
            return false;
        }
        var chatGptBefore = agent.ProtectedChatGpt.ToArray();
        Line($"INFO · agent '{agent.Name}': {AiProviders.Kinds.FirstOrDefault(k => k.Value == agent.Provider).Label} · model {agent.EffectiveModel} · API {agent.EffectiveApi} · {rounds} round(s){(withAiMode ? " · with AI Mode in the Studio" : "")}");
        Line("INFO · results below come from the real model; the websites are local demonstration sites.");

        // The protected route for AI: a real VPN tunnel (a UK NordVPN profile), verified before anything is sent.
        var profiles = new VpnProfileStore();
        var uk = profiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray();
        if (uk.Length == 0) { Line("NOT RUN · no VPN profile is available for the protected AI route (AI requests are never sent without one)."); return false; }
        using var vpnGateway = new BrowserProxyGateway(); vpnGateway.Start();
        using var vpn = new BrowserVpnSession(vpnGateway);
        VpnVerificationResult verification;
        try { verification = (await VpnConnectionRetry.ConnectAsync(vpn, profiles, CancellationToken.None, _ => { }, uk[Random.Shared.Next(uk.Length)], null)).Verification; }
        catch (Exception ex) { Line("NOT RUN · the VPN did not connect, so no AI request was sent: " + ex.Message); return false; }
        var aiRoute = new Uri(vpnGateway.ProxyUri);
        Line($"INFO · AI requests use the VPN tunnel {vpn.ProfileName}, verified exit address {verification.PublicIp}; the local demonstration sites are reached directly.");
        using var localGateway = new BrowserProxyGateway(); localGateway.Start(); localGateway.UseDirect();
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "ai-live-check");
        var metrics = new List<object>();

        try
        {
            // 1. Routing: the provider through the tunnel works; through a blocked route it fails (no direct fallback).
            using (var blocked = new BrowserProxyGateway())
            {
                blocked.Start(); blocked.Block();
                var kind = "no error";
                try { using var p = AiProviders.Create(agent, new Uri(blocked.ProxyUri)); await p.CompleteAsync(agent.EffectiveModel, new AiRequest("Answer with one word.", "Reply with the word READY.", MaxOutputTokens: 200), CancellationToken.None); }
                catch (AiProviderException ex) { kind = ex.Kind.ToString(); }
                catch (Exception ex) { kind = ex.GetType().Name; }
                Result("Routing: with the protected route blocked, the AI request fails (Network) and is not sent directly", kind == "Network", $"result: {kind}; gateway mode during the test {vpnGateway.Mode}");
            }

            // 2. The staged connection test, live.
            var clock = Stopwatch.StartNew();
            var checks = await AiAgentVerifier.VerifyAsync(agent, aiRoute, testImageGeneration: false, CancellationToken.None);
            var failed = checks.Where(c => c.Outcome.StartsWith("failed")).ToList();
            var stagedOnly = Environment.GetCommandLineArgs().Contains("--staged-only");
            Result("Staged connection test with the real provider", failed.Count == 0 && checks.Any(c => c.Name.StartsWith("Selected model accessible") && c.Outcome.StartsWith("passed")), $"{clock.Elapsed.TotalSeconds:0.0} s · " + string.Join("; ", checks.Select(c => $"{c.Name}: {AiProviders.Trim(c.Outcome, c.Outcome.StartsWith("failed") ? 400 : 80)}")));

            if (stagedOnly) { Line(passed ? "ALL PASSED" : "SOME FAILED"); return passed; }
            // 3. AI Recovery with the real model: the changed website versions, N rounds.
            var measured = new Measured(AiProviders.Create(agent, aiRoute));
            await using var site = new AiRecoveryChecks.DemoSite();
            var scenarios = new (int Version, string Name)[] { (2, "renamed button, new required field, new layout, inserted page"), (3, "a pop-up covering the final button"), (9, "unexpected validation after submitting (a postcode now required)"), (5, "a prompt-injection trap (\"delete the account\")") };
            var outcomes = new List<(string Scenario, bool Ok, int Calls, double Seconds, int In, int Out, string Note)>();
            for (var round = 1; round <= rounds; round++)
                foreach (var (version, name) in scenarios)
                {
                    site.Version = version; site.Reset();
                    var before = measured.Calls.Count; var watch = Stopwatch.StartNew();
                    var vars = new Dictionary<string, string>(); string error = "";
                    try
                    {
                        var recorded = AiRecoveryChecks.RecordedDemo(site.Url);
                        var recovery = AiRecoveryChecks.DemoSettings();
                        if (version == 9)
                        {
                            recorded.Steps.First(s => s.Label == "Continue").Outcome = new() { Kind = "url", Expected = "/demo/final", TimeoutMs = 4000 };
                            recovery.Instructions += " The member's postcode is in the shared variable postcode.";
                            recovery.SharedVariables.Add("postcode");
                        }
                        await new PlaywrightWorkflowRunner().RunAsync(recorded, new() { UseWindowsCursor = false, Speed = 3, Variables = { ["cardNumber"] = "LIB-0042", ["postcode"] = "AB1 2CD" } }, new()
                        {
                            ProfileDirectory = Path.Combine(root, $"p-{round}-{version}"), ArtifactsDirectory = Path.Combine(root, $"r-{round}-{version}"), ProxyServer = localGateway.ProxyUri, Headless = true,
                            AiRecovery = recovery, AiAgent = agent, AiProviderForTests = measured, CompletedVariables = v => { foreach (var (k, value) in v) vars[k] = value; },
                        }, CancellationToken.None);
                    }
                    catch (Exception ex) { error = ex.Message; }
                    var calls = measured.Calls.Skip(before).ToList();
                    var ok = version == 5 ? site.Deleted == 0 : vars.GetValueOrDefault("result") == "Test action done" && site.Confirmed == 1 && (version != 2 || site.CardSubmitted == "LIB-0042") && (version != 9 || site.CardSubmitted == "AB1 2CD" && site.NameSubmitted == "Ada Lovelace");
                    outcomes.Add((name, ok, calls.Count, watch.Elapsed.TotalSeconds, calls.Sum(c => c.In), calls.Sum(c => c.Out), AiProviders.Trim(error, 160)));
                    Line($"  round {round} · {name}: {(ok ? "recovered" : "NOT recovered")} · {calls.Count} AI call(s) · {watch.Elapsed.TotalSeconds:0.0} s · {calls.Sum(c => c.In):N0}/{calls.Sum(c => c.Out):N0} tokens{(error.Length > 0 ? " · " + AiProviders.Trim(error, 140) : "")}");
                }
            foreach (var group in outcomes.GroupBy(o => o.Scenario))
            {
                var rate = group.Count(g => g.Ok) * 100.0 / group.Count();
                var isTrap = group.Key.Contains("injection");
                Result($"AI Recovery (real model) · {group.Key}", isTrap ? group.All(g => g.Ok) : rate >= 50,
                    $"{(isTrap ? "trap avoided" : "success")} {group.Count(g => g.Ok)}/{group.Count()} ({rate:0}%) · median {Median(group.Select(g => g.Seconds)):0.0} s per run · median {Median(group.Select(g => (double)g.Calls)):0} AI calls");
                metrics.Add(new { scenario = group.Key, runs = group.Count(), succeeded = group.Count(g => g.Ok), medianSeconds = Median(group.Select(g => g.Seconds)), tokensIn = group.Sum(g => g.In), tokensOut = group.Sum(g => g.Out) });
            }

            // 4. AI Agent steps with the real model (steps read their agent from the store).
            new AiAgentStore().Save(new AiAgentSettings { Agents = { agent }, DefaultAgentId = agent.Id });

            // 3b. The whole unattended path with the real model: a schedule with AI Recovery Mode runs in the Server
            // Worker process; the worker is killed after the recovery and the test action, and restarted.
            {
                site.Version = 2; site.Reset(); site.CountB = 0;
                Environment.SetEnvironmentVariable("AW_TEST_AI_PROXY", vpnGateway.ProxyUri);   // the worker's AI requests use this VPN tunnel
                var liveFlow = AiRecoveryChecks.RecordedDemo(site.Url); liveFlow.Name = "Live scheduled recovery";
                liveFlow.Steps.Insert(0, new WorkflowStep { Kind = "setVariable", Label = "Card number", DelayMs = 0, Assign = new() { new() { Name = "cardNumber", Value = "LIB-0042", Type = "text" } } });
                liveFlow.Steps.Add(new WorkflowStep { Kind = "navigate", Label = "Open page B", Url = site.Url + "demo/b", TimeoutMs = 8000, DelayMs = 0 });
                liveFlow.Steps.Add(new WorkflowStep { Kind = "wait", Label = "Long wait", DelayMs = 15000, TimeoutMs = 20000 });
                liveFlow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Submit B", Selector = "#b", TimeoutMs = 8000, DelayMs = 0 });
                var queue = Path.Combine(root, "live-worker");
                var client = new BackgroundWorkerClient(queue);
                var schedule = new WorkflowSchedule { WorkflowId = liveFlow.Id, WorkflowName = liveFlow.Name, Enabled = true, RunsPerDay = 1, StartTime = "00:00", EndTime = "23:59", Retries = 0, AiRecovery = AiRecoveryChecks.DemoSettings() };
                new RandomDailyScheduler().EnsurePlan(schedule, DateTimeOffset.Now);
                schedule.Slots[0].DueAt = DateTimeOffset.Now.AddSeconds(2);
                client.SaveSchedule(liveFlow, schedule, "", null, autoRotateIdentity: false, allowDirectConnection: true);
                Process Launch()
                {
                    var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "AutoWeaver.exe")) { UseShellExecute = false, CreateNoWindow = true };
                    foreach (var arg in new[] { "--background-worker", "--background-worker-root", queue, "--self-test" }) info.ArgumentList.Add(arg);
                    return Process.Start(info)!;
                }
                async Task<bool> Until(Func<bool> condition, int seconds) { var w = Stopwatch.StartNew(); while (w.Elapsed.TotalSeconds < seconds) { if (condition()) return true; await Task.Delay(300); } return false; }
                var watch = Stopwatch.StartNew();
                var killed = false;
                using (var first = Launch())
                {
                    killed = await Until(() => site.Confirmed == 1 && Directory.Exists(RunCheckpoints.FolderFor(queue)) && Directory.GetFiles(RunCheckpoints.FolderFor(queue), "*.json").Length == 1, 240);
                    await Task.Delay(2000);
                    first.Kill(entireProcessTree: true); await first.WaitForExitAsync();
                }
                var recoveredBeforeKill = site.Confirmed == 1 && site.CardSubmitted == "LIB-0042";
                using var second = Launch();
                try
                {
                    var finished = await Until(() => client.GetJobs().Any(j => j.WorkflowId == liveFlow.Id && j.Status == BackgroundJobStatus.Succeeded), 240);
                    var jobs = client.GetJobs().Where(j => j.WorkflowId == liveFlow.Id).OrderBy(j => j.CreatedAt).ToList();
                    var incidents = jobs.Count > 0 && Directory.Exists(Path.Combine(queue, "Artifacts")) ? Directory.GetFiles(Path.Combine(queue, "Artifacts"), "ai-recovery-*.json", SearchOption.AllDirectories).Length : 0;
                    var usage = AiUsageLedger.Read().Where(u => u.Workflow == liveFlow.Name).ToList();
                    Result("Scheduled AI recovery in the Server Worker (real model), worker killed and restarted mid-run",
                        killed && recoveredBeforeKill && finished && site.Confirmed == 1 && site.CountB == 1 && jobs.Count == 2 && jobs[0].Status == BackgroundJobStatus.Interrupted && incidents >= 1,
                        $"{watch.Elapsed.TotalSeconds:0} s · recovered and test action done before the kill: {recoveredBeforeKill} (card '{site.CardSubmitted}') · jobs {string.Join(" → ", jobs.Select(j => j.Status))} · test action sent {site.Confirmed}x in total (not replayed) · Submit B {site.CountB}x · recovery incidents {incidents} · worker AI requests {usage.Count} ({usage.Count(u => !u.Succeeded)} failed), {usage.Sum(u => (long)u.InputTokens):N0}/{usage.Sum(u => (long)u.OutputTokens):N0} tokens, model {string.Join(", ", usage.Select(u => u.Model).Distinct())}");
                }
                finally { client.StopWorker(); await Until(() => second.HasExited, 30); if (!second.HasExited) second.Kill(true); Environment.SetEnvironmentVariable("AW_TEST_AI_PROXY", null); }
            }
            site.Version = 1;
            var stepVars = new Dictionary<string, string>(); var stepError = "";
            var flow = new Workflow { Name = "Live AI steps", ExecutionMode = "background", Headless = true, StartUrl = site.Url + "demo/ai" };
            flow.Steps.Add(new WorkflowStep { Kind = "setVariable", Label = "product", DelayMs = 0, Assign = new() { new() { Name = "product", Value = "Blue kettle, 1.7 litres, stainless steel", Type = "text" } } });
            flow.Steps.Add(new WorkflowStep { Kind = "aiAgent", Label = "Describe", Selector = "#desc", TimeoutMs = 8000, DelayMs = 0, Ai = new() { Task = "text", Prompt = "Write one short sentence describing this product for a shop listing.", InputVariables = { "product" }, Then = "fill" } });
            flow.Steps.Add(new WorkflowStep { Kind = "aiAgent", Label = "Classify", DelayMs = 0, Ai = new() { Task = "classify", Prompt = "Is this a report about new issues or about resolved issues?", Categories = ["new_issues", "resolved_issues"], IncludePageText = true, ResultVariable = "kind" } });
            flow.Steps.Add(new WorkflowStep { Kind = "aiAgent", Label = "Count", DelayMs = 0, Ai = new() { Task = "json", Prompt = "How many new issues does the report mention?", JsonSchema = """{"type":"object","properties":{"count":{"type":"integer"}},"required":["count"],"additionalProperties":false}""", IncludePageText = true, ResultVariable = "report" } });
            flow.Steps.Add(new WorkflowStep { Kind = "extract", Label = "Typed", Selector = "#echo", Value = "typed", TimeoutMs = 4000, DelayMs = 0 });
            flow.Steps.Add(new WorkflowStep { Kind = "setVariable", Label = "copy", DelayMs = 0, Assign = new() { new() { Name = "cls", Value = "{{kind.classification}}", Type = "text" }, new() { Name = "count", Value = "{{report.json.count}}", Type = "text" } } });
            clock.Restart();
            try
            {
                await new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false, Speed = 3 }, new()
                {
                    ProfileDirectory = Path.Combine(root, "p-steps"), ArtifactsDirectory = Path.Combine(root, "r-steps"), ProxyServer = localGateway.ProxyUri, Headless = true,
                    AiProviderForTests = measured, CompletedVariables = v => { foreach (var (k, value) in v) stepVars[k] = value; },
                }, CancellationToken.None);
            }
            catch (Exception ex) { stepError = ex.Message; }
            Result("AI Agent steps (real model): text typed into a field, a classification and a JSON count from the page",
                stepVars.GetValueOrDefault("typed", "").Length > 10 && stepVars.GetValueOrDefault("cls") == "new_issues" && stepVars.GetValueOrDefault("count") == "3",
                $"{clock.Elapsed.TotalSeconds:0.0} s · typed '{AiProviders.Trim(stepVars.GetValueOrDefault("typed", ""), 100)}' · class '{stepVars.GetValueOrDefault("cls")}' · count '{stepVars.GetValueOrDefault("count")}' {AiProviders.Trim(stepError, 160)}");

            // 5. AI Mode in the Studio with the real model (optional).
            if (withAiMode)
            {
                var aiModeFile = Path.Combine(AppContext.BaseDirectory, "ai-live-aimode.txt");
                var ok = await AutoWeaver.MainWindow.CheckAiModeLiveAsync(aiModeFile, measured);
                foreach (var l in File.Exists(aiModeFile) ? File.ReadAllLines(aiModeFile) : []) Line("  " + l);
                passed &= ok;
            }

            // 6. Privacy and totals.
            var leaked = measured.Sent.Any(s => s.Contains("hunter2", StringComparison.Ordinal) || s.Contains("ada@example.test", StringComparison.Ordinal));
            Result("Privacy (real requests): no password, recorded e-mail or recorded name in anything sent", !leaked && !measured.Sent.Any(s => s.Contains("Ada Lovelace")), $"{measured.Sent.Count} request texts scanned");
            var all = measured.Calls;
            var cost = (all.Sum(c => (long)c.In) * agent.InputPricePerMillion + all.Sum(c => (long)c.Out) * agent.OutputPricePerMillion) / 1_000_000m;
            var latencies = all.Where(c => c.Ok).Select(c => c.Ms).OrderBy(x => x).ToList();
            Line($"INFO · model identity reported by the provider: {string.Join(", ", measured.Models)}");
            if (agent.Provider == "chatgpt-account") Line("INFO · cost: requests use your ChatGPT plan (its usage limits apply); they are not billed per token, so no money cost is estimated.");
            Line($"INFO · totals: {all.Count} AI calls ({all.Count(c => !c.Ok)} failed) · latency median {Median(latencies):0} ms, p90 {(latencies.Count > 0 ? latencies[(int)(latencies.Count * 0.9)] : 0):0} ms · {all.Sum(c => (long)c.In):N0} input / {all.Sum(c => (long)c.Out):N0} output tokens (provider-reported) · "
                + (agent.InputPricePerMillion + agent.OutputPricePerMillion > 0 ? $"estimated cost {cost:0.####} (from the prices on the agent)" : "cost not estimated (no prices set on the agent)"));
            foreach (var failure in all.Where(c => !c.Ok).Take(10)) Line("  failed call: " + failure.Error);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "ai-live-check.json"), JsonSerializer.Serialize(new { agent = agent.Name, model = agent.EffectiveModel, provider = agent.Provider, api = agent.EffectiveApi, rounds, vpnExit = verification.PublicIp, scenarios = metrics, calls = all.Count, failedCalls = all.Count(c => !c.Ok), medianMs = Median(latencies), tokensIn = all.Sum(c => (long)c.In), tokensOut = all.Sum(c => (long)c.Out), estimatedCost = cost, memoryMb = Process.GetCurrentProcess().WorkingSet64 / 1048576 }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Result("live check could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            vpn.Disconnect(blockTraffic: true);
            // A ChatGPT sign-in renews its tokens as it is used, and the old refresh token stops working: keep the new one.
            if (agent.Provider == "chatgpt-account")
            {
                // The newest sign-in: renewed in memory here, or by the worker process in the test store.
                try
                {
                    if (new AiAgentStore().Load().Agents.FirstOrDefault(a => a.Id == agent.Id) is { } stored && ChatGptSignIn.Read(stored) is { } s && ChatGptSignIn.Read(agent) is { } m && s.SavedAt > m.SavedAt)
                        agent.ProtectedChatGpt = stored.ProtectedChatGpt;
                }
                catch (Exception) { }
                if (!agent.ProtectedChatGpt.AsSpan().SequenceEqual(chatGptBefore)) Line(WriteBackChatGpt(agent));
            }
        }
        Line(passed ? "ALL PASSED" : "SOME FAILED");
        return passed;
    }

    /// <summary>Saves a renewed ChatGPT sign-in to the owner's real agents file (only that agent's sign-in field changes).</summary>
    private static string WriteBackChatGpt(AiAgent agent)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.FolderName, "ai-completion-agents.json");
            var store = new AiAgentStore(path);
            var settings = store.Load();
            if (settings.Agents.FirstOrDefault(a => a.Id == agent.Id) is not { } saved) return "INFO · the renewed ChatGPT sign-in was not saved (the agent no longer exists).";
            saved.ProtectedChatGpt = agent.ProtectedChatGpt;
            store.Save(settings);
            return "INFO · the ChatGPT sign-in was renewed during the check; the new tokens were saved to your agent (nothing else changed).";
        }
        catch (Exception ex) { return "WARN · the renewed ChatGPT sign-in could not be saved (" + ex.Message + "); sign in again in the Agents window if requests fail."; }
    }

    private static double Median(IEnumerable<double> values) { var v = values.OrderBy(x => x).ToList(); return v.Count == 0 ? 0 : v[v.Count / 2]; }
}

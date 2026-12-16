using System.Diagnostics;
using System.Text.Json;
using AutoWeaver.Services.Recipes;

var checks = 0;
void Check(string name, bool result)
{
    if (!result) throw new Exception("FAIL " + name);
    checks++; Console.WriteLine("PASS " + name);
}
bool Invalid(Action action) { try { action(); return false; } catch (ArgumentException) { return true; } }
RecipeCandidate Candidate(string recipe, string page = "page-A", bool latest = true, bool enabled = true, long sequence = 2) =>
    new(new(recipe, "v" + sequence, "entry"), "https://fixture.invalid", "main", sequence, latest, enabled, page);
RecipeEvidence Proof(RecipeCandidate c) => new(c.Id, "snapshot-1", c.PageSignature, true, true, true, false, true);
var snapshot = new RecipeSnapshot("snapshot-1", "https://fixture.invalid", "main", "page-A", true);
var a = Candidate("A"); var b = Candidate("B", "page-B");
var old = Candidate("B", latest: false, sequence: 1);
var policy = new RecipeDecisionPolicy([a, b, old]);
RecipeDecision Decide(RecipeDecisionPolicy p, RecipeEvidence[] proofs, bool history = false, RecipeSnapshot? page = null,
    RecipeFailureKind failure = RecipeFailureKind.TargetMissing, bool acted = false, bool enabled = true) =>
    p.Decide(enabled, history, failure, acted, page ?? snapshot, proofs);

Check("master off takes precedence over history", Decide(policy, [Proof(a), Proof(old)], true, enabled: false).Kind == RecipeDecisionKind.Disabled);
Check("latest compatible recipe takes precedence", Decide(policy, [Proof(a), Proof(old)], true).Selected == a.Id);
var historic = new RecipeDecisionPolicy([b, old]);
Check("history is not selected by default", Decide(historic, [Proof(old)]).Kind == RecipeDecisionKind.NoMatch);
var matchedHistory = Decide(historic, [Proof(old)], true);
Check("history opt-in after latest no-match", matchedHistory.Selected == old.Id && matchedHistory.Historical);
Check("latest-only index excludes old revisions", policy.Candidates(snapshot, false).All(c => c.Latest));
Check("history index excludes current revisions", policy.Candidates(snapshot, true).All(c => !c.Latest));
var disabled = Candidate("Disabled", enabled: false);
Check("disabled recipe excluded", Decide(new([disabled]), [Proof(disabled)], true).Kind == RecipeDecisionKind.NoMatch);
Check("origin mismatch excludes candidates", Decide(policy, [Proof(a)], page: snapshot with { Origin = "https://other.invalid" }).Kind == RecipeDecisionKind.NoMatch);
Check("frame mismatch excludes candidates", Decide(policy, [Proof(a)], page: snapshot with { Context = "main/frame-2" }).Kind == RecipeDecisionKind.NoMatch);
Check("unstable page is rejected", Decide(policy, [Proof(a)], page: snapshot with { Stable = false }).Kind == RecipeDecisionKind.StaleSnapshot);
Check("stale evidence is rejected", Decide(policy, [Proof(a) with { SnapshotId = "previous-page" }]).Kind == RecipeDecisionKind.StaleSnapshot);
Check("duplicate evidence is rejected", Decide(policy, [Proof(a), Proof(a)]).Kind == RecipeDecisionKind.StaleSnapshot);
Check("page resemblance without proof is insufficient", Decide(policy, []).Kind == RecipeDecisionKind.NoMatch);
foreach (var proof in new[] { Proof(a) with { TargetUnique = false }, Proof(a) with { PrerequisitesVerified = false },
    Proof(a) with { PriorActionsReconciled = false }, Proof(a) with { CouldRepeatEffect = true },
    Proof(a) with { NextActionCompatible = false }, Proof(a) with { PageSignature = "different" } })
    Check("unsafe continuation rejected: " + JsonSerializer.Serialize(proof), Decide(policy, [proof]).Kind == RecipeDecisionKind.NoMatch);
foreach (var failure in Enum.GetValues<RecipeFailureKind>().Except([RecipeFailureKind.TargetMissing, RecipeFailureKind.PageMismatch, RecipeFailureKind.TargetAmbiguous]))
    Check("non-mismatch excluded: " + failure, Decide(policy, [Proof(a)], failure: failure).Kind == RecipeDecisionKind.NotApplicable);
Check("uncertain action never triggers switch", Decide(policy, [Proof(a)], acted: true).Kind == RecipeDecisionKind.NotApplicable);
var ambiguous = Candidate("Ambiguous");
Check("equivalent page candidates remain ambiguous", Decide(new([a, ambiguous, b, old]), [Proof(a), Proof(ambiguous), Proof(old)], true).Kind == RecipeDecisionKind.Ambiguous);
Check("duplicate checkpoint manifest rejected", Invalid(() => new RecipeDecisionPolicy([a, a])));
Check("two latest revisions rejected", Invalid(() => new RecipeDecisionPolicy([a, a with { Id = a.Id with { Revision = "other" }, RevisionSequence = 3 }])));
Check("no latest revision rejected", Invalid(() => new RecipeDecisionPolicy([old])));
Check("inconsistent sequence rejected", Invalid(() => new RecipeDecisionPolicy([a, a with { Id = a.Id with { Revision = "other" }, Latest = false }])));
Check("incomplete checkpoint rejected", Invalid(() => new RecipeDecisionPolicy([a with { PageSignature = "" }])));
var mutable = new List<RecipeCandidate> { a };
var pinned = new RecipeDecisionPolicy(mutable); mutable.Clear(); mutable.Add(b);
Check("manifest remains pinned after source edits", Decide(pinned, [Proof(a)]).Selected == a.Id);

var budget = new RecipeAttemptBudget(4, TimeSpan.FromMinutes(1));
Check("first checkpoint attempt allowed", budget.TryAttempt(a.Id, "page-A", 0));
Check("unchanged state cannot retry same checkpoint", !budget.TryAttempt(a.Id, "page-A", 0));
Check("another recipe may be considered", budget.TryAttempt(b.Id, "page-A", 0));
Check("return after journal progress allowed", budget.TryAttempt(a.Id, "page-A", 1));
Check("progress cannot move backwards", !budget.TryAttempt(b.Id, "page-A", 0));
Check("new state allowed within budget", budget.TryAttempt(b.Id, "page-B", 1));
Check("total attempts bounded", !budget.TryAttempt(a.Id, "page-C", 2));
Check("expired recovery budget rejected", !new RecipeAttemptBudget(2, TimeSpan.Zero).TryAttempt(a.Id, "page-A", 0));

var random = new Random(20261205);
for (var trial = 0; trial < 200; trial++)
{
    var count = random.Next(2, 100);
    var winner = random.Next(count);
    var candidates = Enumerable.Range(0, count).Select(i => Candidate("recipe-" + i, i == winner ? "page-A" : "page-" + i)).OrderBy(_ => random.Next()).ToArray();
    var decision = Decide(new(candidates), candidates.Select(Proof).ToArray());
    Check("manifest order permutation " + trial, decision.Selected == candidates.Single(c => c.PageSignature == "page-A").Id);
}

// Synthetic policy benchmark only: no browser, DOM collection, persistence or end-to-end run.
var metrics = new List<object>();
foreach (var count in new[] { 1, 5, 10, 50, 100, 500 })
{
    var rows = Enumerable.Range(0, count).Select(i => Candidate("recipe-" + i, i == count - 1 ? "page-A" : "page-" + i)).ToArray();
    var proofs = rows.Select(Proof).ToArray();
    var start = Stopwatch.GetTimestamp(); var index = new RecipeDecisionPolicy(rows);
    var indexMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    for (int i = 0; i < 20; i++) Decide(index, proofs);
    using var process = Process.GetCurrentProcess();
    var cpu = process.TotalProcessorTime; var allocated = GC.GetAllocatedBytesForCurrentThread();
    var timings = new double[200];
    for (int i = 0; i < timings.Length; i++)
    {
        start = Stopwatch.GetTimestamp();
        var result = Decide(index, proofs);
        timings[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (result.Kind != RecipeDecisionKind.Matched) throw new Exception("Benchmark selected no candidate.");
    }
    var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    process.Refresh(); var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
    Array.Sort(timings);
    metrics.Add(new { recipes = count, checkpointsPerRecipe = 1, samples = timings.Length, indexMs,
        medianMs = timings[timings.Length / 2], p95Ms = timings[(int)(timings.Length * .95)],
        totalCpuMs = cpuMs, allocatedBytesPerDecision = bytes / timings.Length, workingSetBytes = process.WorkingSet64 });
}
Console.WriteLine($"ALL {checks} CHECKS PASSED");
Console.WriteLine(JsonSerializer.Serialize(new { scope = "Synthetic decision policy only; engine integration untested", runtime = Environment.Version.ToString(), processors = Environment.ProcessorCount, metrics }, new JsonSerializerOptions { WriteIndented = true }));

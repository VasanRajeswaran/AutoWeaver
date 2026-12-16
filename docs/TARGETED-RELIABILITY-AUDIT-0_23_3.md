# AutoWeaver 0.23.3 â€” targeted reliability audit

Date: 7 December 2026. Source: `C:\Users\Vasan\Desktop\New folder (59)\AutoWeaver`.

## Release decision

The separate **0.23.3 Candidate** is suitable for controlled deployment of the fixes below. The selected local regression suites pass. This is not full verification of every deployment, website, operating-system session or concurrency interleaving.

Candidate: `bin/AutoWeaver-0_23_3-Candidate/AutoWeaver.exe`. It includes the Windows x64 .NET and Windows Desktop 9.0.14 runtimes. Copy the entire folder, not just the executable. Browser engine installation remains a separate prerequisite. No ZIP was created. The 0.23.0 and 0.23.1 releases and 0.23.2 candidate were preserved. Existing UI/code changes were retained; this audit did not redesign the interface.

All website submissions in these tests went to isolated local fixtures. Live Jobs deployments, real VPN settings/services and production websites were not modified. Worker/process fault tests target their own isolated processes.

## Confirmed production defects

### High: 5,000-recipe matching exhausted the recovery deadline

The previous production path sent thousands of separate browser evaluations, repeatedly transporting/parsing the accessibility and target-matching code. The original diagnostic recorded no result after 20,003.5 ms in Studio and 20,005.0 ms in Background. These are individual observations, not percentile estimates; that older run was not an isolated performance comparison.

The fix batches at most **128 distinct target probes** into one browser evaluation and constructs the existing matcher once per batch. Origin indexing and the full matcher remain authoritative. There is no new heuristic candidate prefilter, no early first-match acceptance and no increased timeout: the coordinator deadline is still **20 seconds**. All eligible candidates must be considered to establish uniqueness. Historical versions remain a fallback after latest versions.

The cache includes selector, alternatives, hints, context, question rules and sensitivity. Partial batch responses are refused. Fresh winning evidence uses uncached probes, and cancellation is checked around each batch. Sensitive anchors and unsupported frame/page contexts cannot establish adaptive entry evidence.

Affected implementation: `Services/Recipes/RecipeRecoveryCoordinator.cs`, `Services/TargetMatch.cs`, `Services/BrowserAutomation.Recipes.cs`, `Services/PlaywrightWorkflowRunner.Recipes.cs` and their runner integration points.

Before: `artifacts/extended-scale-diagnostic/recipe-performance-check.txt`.
After: candidate `recipe-performance-check.txt`; `recipe-recovery-check.txt` includes bounded-batch and incomplete-evidence assertions.

### Critical: recovered continuation could submit a changed, previously verified API field

An actual-browser barrier reproduced this sequence: fetch API once, fill and verify, select a recovery continuation, mutate that field, then execute the next submit. The baseline fixture received `changed-after-recovery`. The action journal alone did not revalidate evidence after recovery-related pacing and capture work.

The coordinator now retains the winning page, anchor identities and observed states. Both engines call `VerifyContinuationAsync` after pacing/capture work and before dispatching the first recovered action. It checks readiness/document identity, live DOM identities, values/check states and a final page snapshot. A changed precondition refuses the action and is deliberately not treated as another adaptive target mismatch. Revalidation has a bounded deadline and respects cancellation.

Permanent actual-browser tests in both engines change the verified value, replace its DOM node and replace the page with a session-expired form at this boundary. They require zero subsequent submissions and no second API fetch. Deterministic checks additionally change document token and readiness.

Affected implementation: `RecipeRecoveryCoordinator.VerifyContinuationAsync`, `Services/BrowserAutomation.cs` and `Services/PlaywrightWorkflowRunner.cs`.

Before: `artifacts/boundary-baseline/recipe-playback-check.txt`.
After: candidate `recipe-playback-check.txt` (98 assertions) and `recipe-recovery-check.txt`.

**Residual risk:** this narrows the validation-to-action window; it does not make browser events, native input, asynchronous page code, navigation or server effects atomic. A change after the final check can still race with action execution. No exactly-once or universal wrong-action prevention guarantee is claimed.

### High: projection recovery rejected current schema-3 recipe containers

The recovery reader accepted schema versions 1 and 2 but not the current recipe schema 3. Valid embedded projection history therefore could not be recovered. It now accepts schema 3 while retaining application-ID, digest and workflow validation.

Affected implementation: `Services/WorkflowDatabase.cs`, `Recover`.

Before: `artifacts/schema3-recovery-before-fix.txt`.
After: candidate `recipe-storage-check.txt` verifies recovery and that the original container is unchanged.

This recovery operation extracts a valid original projection/history into a separate workflow. It does **not** reconstruct every alternative recipe and its history from an arbitrarily damaged container. Ordinary copy/save-as still preserves the complete valid recipe catalog.

## Performance measurements

Published executable, local fixture, Studio WebView2 158.0.4370.61 and Background Chrome 158.0.8127.107. No other AutoWeaver audit workload was running during the final optimized benchmark. Twenty samples per size, alternating forward/reversed/seeded catalog order (seed 20261210), including the deliberate 200 ms stability wait. Index construction is timed separately. This measures recovery, not complete workflow throughput.

| Recipes | Studio median / observed p95 / max, ms | Background median / observed p95 / max, ms |
|---:|---:|---:|
| 1 | 219.1 / 225.1 / 253.7 | 218.0 / 223.8 / 231.9 |
| 5 | 218.8 / 228.8 / 231.9 | 219.7 / 235.6 / 244.8 |
| 10 | 220.4 / 229.4 / 230.4 | 227.0 / 235.0 / 235.4 |
| 50 | 217.3 / 229.2 / 231.0 | 230.0 / 236.2 / 240.9 |
| 100 | 219.7 / 235.3 / 239.9 | 228.3 / 238.5 / 238.5 |
| 500 | 244.9 / 254.2 / 255.4 | 265.2 / 271.3 / 274.5 |
| 1,000 | 277.1 / 290.4 / 292.8 | 305.2 / 313.8 / 314.9 |
| 5,000 | 554.4 / 577.2 / 588.3 | 636.6 / 667.8 / 748.9 |

These are observed sample statistics, not precise population tail estimates. No P99 claim is made.

First-sample 5,000-recipe profiles in each engine: 5,000 candidates evaluated/eligible, 5,001 unique probes, 4,964 read-cache hits, 40 cache misses that each initiate a batch, two fresh winner probes and **46 total instrumented browser calls**. Cache miss count is not the number of missing target elements. Studio/Background respectively: browser operations 288.1/367.1 ms; identity construction 34.1/34.7 ms; candidate evaluation excluding measured browser/identity work 12.2/12.7 ms; final winner validation 3.8/5.8 ms. Identity timing covers probe-cache and semantic-anchor identities, not every internal hash/serialization. Winner timing overlaps the browser metric and should not be added to it.

Index medians at 5,000: Studio 30.12 ms, Background 29.36 ms. Across 20 matching samples, total managed allocations were 2,665.1/2,814.5 MiB (approximately 133/141 MiB per sample); these are allocation totals, not retained-memory growth. Allocation remains a worthwhile future optimization, particularly for repeated dense matching.

Dense catalog: 5,000 recipes with 12 anchors, five samples per case. Unique match median/max: Studio 746.8/829.0 ms, Background 811.8/942.6 ms. Conflicting overlap was refused every time: Studio 534.4/539.1 ms, Background 522.2/536.6 ms. No dense-case percentile is asserted.

After dense matching and GC, Studio host private/managed memory was 192.2/4.8 MiB; Background 274.0/10.1 MiB. Browser-child private memory at these snapshots was 855.9/1,000.1 MiB. These dense stress snapshots are materially higher than simple lifecycle fixtures and do not establish a long-term retention bound. Full process/CPU/handle measurements are in the raw benchmark log.

The controlled serial-reference diagnostic and comparison table are appended below. It uses a copied source tree with `probeBatch: null`, the same current matcher/criteria and three samples per size; it is not a byte-identical rerun of 0.23.2. Production source and the candidate are unchanged by that diagnostic.

## Recovery decision equivalence

The permanent coordinator suite compares serial and batched results/entry indices across **100 seeded corpora** (seed 20261208), varying target presence, enabled states, value conflicts and order. Ambiguous actions are also checked across 12 catalog permutations (seed 20261207). The large benchmark varies catalog order and checks the exact expected recipe, not merely a non-null answer.

Additional assertions cover matching-rule cache isolation, semantic region and repeated-item identity, distinct resolved DOM anchors, retained values, origin boundaries, sensitive evidence exclusion, incomplete batch responses, cancellation, historical fallback and fresh winning evidence. No prefilter was introduced that could hide a second compatible candidate.

## Storage fault injection

Production persistence paths are exercised using dedicated processes and isolated files. Process-exit barriers are asserted reached, not assumed:

- Save and migration exits immediately before commit (exit 87) and immediately after commit (exit 88).
- Reopen verifies application records, projection/recipe consistency and subsequent save/migration usability.
- Concurrent writers from one revision: exactly one new revision; the stale editor is refused.
- Reader sees the prior complete projection during an uncommitted write, then the new projection after commit.
- Recipe lock contention and an in-transaction process exit preserve the committed catalog.
- Injected SQLite `SQLITE_FULL` and `IOException` preserve prior data and report failure.
- Actual read-only file and NTFS write-deny ACL fixtures refuse writes without losing committed data. ACLs are restored in `finally`.
- Existing database/file suites retain corrupted-data, digest, truncation, stale revision, encryption and save-as coverage.

Evidence: candidate `recipe-storage-check.txt` (80), `workflow-database-check.txt` (19), `workflow-file-check.txt` (10), `workflow-manager-check.txt` (43), `workflow-integrity-check.txt` (18). Harness: `Services/RecipeDurabilityChecks.cs` plus existing database/storage checks. Commit hooks only run under test isolation.

Disk-full is simulated at the persistence boundary; no physical volume was exhausted. This is not hardware power-loss or network-filesystem durability certification. Concurrent editor and scheduler-store tests are present, but a full crash matrix of simultaneous real Studio UI edits and worker dispatch at every commit boundary was not executed.

## Scheduler, remote control and workers

The latest schedule suite has **146 passing checks**. New coverage includes eight independent queue clients racing to claim work (one active claim), and 12 seeded pause/resume/cancel/complete interleavings (seed 20261209). Terminal jobs cannot be resurrected or claimed twice. Existing checks verify failed slots do not disable later runs, conflicts, persisted plans, duration rules and retries.

DST fixtures exercise the 2026 spring skipped hour and autumn repeated hour in the planner, actually claim the autumn slot, then roll the injected clock back and repeat the hour: the completed slot is not dispatched again. Windows system time was not changed. This does not exhaust all clock jumps during active retry backoff.

Two actual worker suites ran concurrently in separate isolated roots, taking 60.00 and 60.44 seconds. Each has **15 passes and one explicitly skipped real-VPN case**. Tests include competing worker ownership, run leases, launch-client exit, active cancellation, process crash, retry budget, failed-slot continuation, one accepted local order followed by failure/crash, pause/resume and stop. Independent local HTTP counters verify submissions. Ownership cleanup rejects wrong executable and reused/unverifiable process ancestry without killing those processes.

Remote scheduler: **28 passing checks**, including stale/expired/wrong-installation commands, duplicate stops, report-job-ID addressing, Studio/worker cancellation and receipt delivery after the run ends. Tests use loopback protocol fixtures. No live Jobs sync or deployment was performed.

Artifacts: candidate `schedule-checks/*/schedule-conflict-checks.json` (latest has 146), `worker-checks/*/worker-checks.json`, `remote-scheduler-check.txt`, and `artifacts/targeted-published-results.json`.

## Mutation checks

All **12 new mutations were detected**; all copied source files were restored and restoration recorded with hashes. Production files were not mutated. Evidence: `artifacts/targeted-mutations/{results,restoration}.json`, `artifacts/targeted-extra-mutations/{results,restoration}.json`, and each mutation's build/test logs.

| Removed or weakened safeguard | Detecting suite |
|---|---|
| Scheduler conflict refusal | Schedule conflict |
| Single active queue claim | Schedule conflict |
| Worker ownership | Actual background worker |
| Transaction ordering | Workflow database |
| Uncertain-outcome handling | Actual browser fault matrix |
| Duplicate-submission protection | Actual browser fault matrix; fixture counted two submissions |
| Terminal pause/resume guard | Schedule conflict |
| Cleanup executable identity | Background worker |
| Cleanup PID/ancestry validation | Background worker |
| Sensitive-anchor exclusion | Recipe recovery; checks no sensitive probes |
| Fresh action-boundary preconditions | Recipe recovery |
| Stale-editor protection | Workflow database |

No executed mutation survived. A sensitivity-cache-key-only mutation was not counted: eligible anchors are already non-sensitive, so that change alone is equivalent under the current invariant. Sensitive-evidence exclusion itself was mutated and detected. Retry eligibility has real worker and uncertain/duplicate-action coverage; its complete predicate was not separately mutated as a thirteenth mutation. Prior recovery mutation artifacts remain preserved.

## Actual-browser coverage and limits

The full published fault matrix passed **236 assertions**, and adaptive playback passed **98** across Studio and Background. Tests distinguish supported execution from deliberate refusal: a Studio refusal of a Background-only context is not claimed as successful execution of that feature.

Covered cases include nested frames, cross-origin restrictions, expected/unexpected dialogs and popups, delayed responses, API value retention, accepted submissions followed by lost responses/browser crashes, next-run recovery and cleanup. New recovery barriers cover replaced fields, changed values and session-expired DOM in both engines. Local fixture counters are authoritative for submissions/API fetches.

The suite does not exhaust combinations of dynamically replaced nested iframes, rapid SPA transitions and redirects at every instruction boundary. Adaptive matching does not enter frame/popup contexts it cannot safely fingerprint; coordinator tests require refusal without probing the main document as a substitute. Ordinary Background frame support and Studio's cross-origin refusal are tested separately. Changes during native pointer travel or asynchronous handlers after the boundary remain outside an atomic guarantee.

## Endurance and resource observations

Completed Studio lifecycle stress: **600 cycles**, **19.0 minutes** for the full cycle loop (18.7 minutes excluding ten warm-up cycles), followed by 120 seconds idle. There were 610 browser starts and 610 stops including other fixture starts. Every cycle released its browser processes; zero leases or browser processes remained. All 24 reached fault injections recovered: 12 release-during-load, six actual failed navigations, six startup failures. Navigation failure requires an actual failed navigation event; release-during-load requires the local server to have received the slow request while navigation is still pending.

Start+page median/p95/max: 1,616/1,635/2,071 ms. Release-until-exit: 264/323/691 ms. Host CPU was 0.36% of all cores. After GC, cycle 10 to 600 host private memory rose **5.0 MB**, while handles fell by 26. After idle, private memory remained +5.0 MB and handles were 47 below warm-up. Post-release samples at cycles 100â€“600 were 152â€“157 MB, without monotonic growth. Live browser child/private-memory/handles/threads and process-tree totals were sampled every 25 cycles. WMI/COM/ETW registrations and module-load traces are included; the data supports bounded behavior over this interval, not proof that every residual byte is benign.

Artifact: `artifacts/endurance-0233/browser-lifecycle-extended-check.txt` (14/14). The previous 6.6 MB short-run residual was not reproduced as increasing growth in this longer fixture. Dense matching has substantially higher browser memory than this simple navigation fixture and must not inherit its memory bound.

The two concurrent worker suites lasted about one minute. No multi-hour run, higher-concurrency sustained soak, actual RDP logout or Windows service-session deployment test was performed. Do not extrapolate this evidence to those environments.

## Build, smoke checks and harness integrity

`dotnet publish AutoWeaver.csproj -c Release -r win-x64 --self-contained true -o bin/AutoWeaver-0_23_3-Candidate` succeeded. The final published smoke pass completed storage, scheduling, UI interaction, performance, recovery, file and Studio suites with exit 0. The broader published pass also completed playback, the full fault matrix, manager, database, integrity, live editing, grouping, remote scheduler, force-run, shutdown and both concurrent worker suites.

The first published UI suite failed three obsolete assertions: an install/retry fixture using invalid engine paths/versions, an exact two-item Tools-menu assumption, and an expected visible legacy Export command after Save/Save As replaced it. The harness was corrected to assert the current intended interface, with install actions stubbed to prevent a download. No production UI was changed to make tests pass. The corrected suite has 17 passes. Both the original failures and subsequent successes are retained.

Skipped worker VPN cases are reported separately from passes. Unexpected fault paths must reach their injection barriers; failure to reach them fails or is explicitly untested. The benchmark labels sample sizes and does not claim a single observation as P95/P99. The compiler-warning comparison has **14 unique pre-existing warnings, no additions or removals**; this is not a warning-free build.

Evidence index: `artifacts/targeted-evidence-index.json`. Build log: `artifacts/targeted-publish-final2.log`. Runs: `artifacts/targeted-published-results.json`, `artifacts/targeted-final-smoke.json`. Warning diff: `artifacts/targeted-warning-comparison.json`. Prior failing UI results are in `artifacts/targeted-first-published/` and `artifacts/release-gate/`.

## Remaining release risks

- Actual RDP logout/service deployment and live Jobs delivery remain unverified here.
- Real VPN helper/service behavior was deliberately skipped.
- Browser validation/action atomicity cannot be guaranteed by these changes.
- 5,000-recipe matching meets the deadline in local fixtures; dense workloads still allocate substantial memory and have higher child-process memory.
- Physical disk exhaustion, power loss, network filesystems, every scheduler crash interleaving and multi-hour multi-worker retention were not exercised.
- Recovery of a damaged schema-3 file is projection recovery, not a promise to reconstruct its entire recipe catalog.

There is no unresolved failure in the final selected local suite set. These explicit limits are why the output remains a candidate for controlled deployment rather than a claim of universal verification.

## Controlled serial-reference comparison

Same machine, browser versions and fixture; sequential isolated benchmark runs. Three serial samples versus twenty batched samples. This comparison changes only the benchmark adapter to disable batching; it does not revert all 0.23.3 production fixes. Dense and overlap cases use the optimized five-sample results above; no new serial dense-case benchmark was run.

| Recipes | Studio serial / batched median, ms | Background serial / batched median, ms |
|---:|---:|---:|
| 1 | 219.6 / 219.1 | 220.2 / 218.0 |
| 5 | 229.8 / 218.8 | 245.4 / 219.7 |
| 10 | 227.0 / 220.4 | 261.6 / 227.0 |
| 50 | 296.2 / 217.3 | 363.6 / 230.0 |
| 100 | 387.7 / 219.7 | 486.7 / 228.3 |
| 500 | 1733.2 / 244.9 | 1825.8 / 265.2 |
| 1,000 | 5470.1 / 277.1 | 4853.3 / 305.2 |
| 5,000 | 20008.9 / 554.4 | 20010.1 / 636.6 |

At 5,000, all three serial attempts in each engine exhausted the unchanged deadline without a compatible result; their timings are **deadline failures**, not successful matching latency. All twenty optimized attempts per engine found the expected unique recipe. At 1,000, serial required 1,007 instrumented browser calls, compared with 14 batched calls; at 5,000, optimized completed all candidates in 46 calls. Moving the valid recipe earlier did not rescue the serial 5,000-case because uniqueness requires checking the remaining compatible candidates.

Raw diagnostic: `artifacts/serial-reference/app/recipe-performance-check.txt`; runner and methodology: `artifacts/run-serial-reference.py`; exit/timing: `artifacts/serial-reference/result.json`. No serial P95/P99 is reported.

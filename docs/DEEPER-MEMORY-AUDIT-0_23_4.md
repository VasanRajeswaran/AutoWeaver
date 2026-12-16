# AutoWeaver 0.23.4 — large-catalog memory and extended regression audit

8 December 2026. Workspace: `C:\Users\Vasan\Desktop\New folder (59)\AutoWeaver`.

## Scope and release status

This audit follows the 0.23.3 reliability audit. It concentrates on large recipe catalogs, browser memory, longer lifecycle testing, retry safeguards and the remaining dynamic-frame/navigation coverage. The final evidence appendix records the completed durations and outcomes; unfinished tests are not counted as passes.

The output is a separate self-contained Windows x64 candidate in `bin/AutoWeaver-0_23_4-Candidate`. Existing release/candidate folders are preserved. No ZIP, live website submissions, Jobs deployment or real VPN/service changes are part of this audit. UI design is unchanged.

## Confirmed finding: excessive transient browser memory under changing probe payloads

The 0.23.3 batch matcher embedded its complete executable JavaScript and target hints in each evaluation. Shuffling 5,000 recipes with 12 anchors changes the composition of each 128-target batch. That generates many large, distinct script sources while repeatedly constructing the accessibility/matching helpers.

A stable-order control and shuffled-order experiment distinguish this from simple long-term host retention. The shuffled baseline reached roughly 2.7–2.9 GiB of Studio browser-child private memory by 100 recoveries on a page containing only 30 DOM nodes. Host managed memory was much smaller. The baseline's browser memory fell substantially after diagnostic V8 garbage collection; approximate JavaScript heap fell to about 4 MiB. Therefore the evidence supports **excessive transient allocation/compilation pressure**, not a claim that all observed growth was a permanently retained leak.

Intermediate experiments are retained: caching code while embedding changing data still caused growth; separating arguments without reusing the matcher also left avoidable overhead. The final implementation combines:

- One reusable matcher function per document. It caches executable helpers, not target availability, values, checked states, node identities or page snapshots.
- A constant invocation with target metadata passed separately as data. Background uses the browser evaluation argument; Studio uses CDP `Runtime.callFunctionOn` with a serialized argument.
- Studio captures the document's global object for the call and releases its remote-object group in `finally`, including cancellation/error paths. Cleanup has a separate two-second bound. A navigation that invalidates the captured object refuses the read instead of silently applying it to another document.
- The same expected-origin check inside every invocation, fresh target resolution and fresh action-boundary checks. Missing code after navigation can be installed once; repeated document changes are refused rather than retried indefinitely.
- Exact UTF-8 JSON cache identities in the host, avoiding the extra UTF-16 copy. Hashes only choose dictionary buckets; complete byte equality is required, so a hash collision cannot merge descriptions.

The 20-second recovery deadline, 128-target batch bound, conservative ambiguity decisions, sensitive-anchor exclusion and retained API-value rules are unchanged. No production garbage-collection commands were added. Browser GC is requested only by the isolated diagnostic after ordinary running and idle measurements.

Implementation: `Services/Recipes/RecipeBrowserProbe.cs`, `Services/Recipes/RecipeRecoveryCoordinator.cs`, `Services/TargetMatch.cs`, `Services/BrowserAutomation.Recipes.cs`, `Services/PlaywrightWorkflowRunner.Recipes.cs`.

The Background argument transport follows [Playwright's evaluation-argument API](https://playwright.dev/dotnet/docs/evaluating#evaluation-argument). Actual WebView2 protocol behavior, navigation invalidation and cleanup are exercised by the browser tests rather than inferred solely from API documentation.

## Experiment design and interpretation

`--recipe-memory-check --rounds N` constructs 5,000 recipes × 12 anchors, with exactly one compatible continuation. Each round creates a fresh coordinator against the same live document, shuffles the catalog using seed 20261208, selects the exact expected recipe and performs the fresh action-boundary check. This deliberately stresses a long-lived document; it is not a typical whole-workflow throughput measurement.

Every ten rounds the harness records host private/managed memory, allocation totals, handles, threads and CPU; child private memory/handles/threads; DOM count; and the browser's approximate `performance.memory` heap value. Host GC, 30-second idle and a final diagnostic browser GC are separate samples. The final harness closes Studio before measuring Background, then requires that no owned browser processes remain after disposal.

The earliest exploratory harness kept the Studio window alive during Background. Those Background child-memory totals include other owned processes and must not be compared as pure Chrome memory. The `memory-gc` baseline and final candidate close that window before Background. Child totals still include the browser's owned driver/process tree. The approximate JavaScript-heap values are not heap-snapshot retained-size measurements.

Catalog allocation totals represent all bytes allocated across the experiment, not retained memory. The 60,000-step manifest intentionally remains live through measurement. Tests run alongside isolated regression/lifecycle workloads; wall-clock results are stress observations, not controlled performance percentiles. Natural major-GC behavior makes a single end-of-round memory sample an unreliable estimate of a leak.

Artifacts:

- Stable-order control: `artifacts/memory-before/app/recipe-memory-check.txt`.
- Original shuffled path: `artifacts/memory-varied/app/recipe-memory-check.txt`.
- Code-cache-only experiment: `artifacts/memory-cached/app/recipe-memory-check.txt`.
- Parameter-only experiment: `artifacts/memory-parameter/app/recipe-memory-check.txt`.
- Combined transport experiment: `artifacts/memory-bounded/app/recipe-memory-check.txt`.
- Baseline with explicit GC diagnostic and separate engine lifetimes: `artifacts/memory-gc/app/recipe-memory-check.txt`.
- Interrupted longer experiments (not passes): `artifacts/memory-final/app/recipe-memory-check.txt` and the initial candidate memory log; interruption is recorded in `artifacts/deeper-0234/interrupted-unseeded-harness.json`.
- Corrected seeded-profile endurance: `artifacts/memory-safe/app/recipe-memory-check.txt`.

No fixed browser-memory cap or permanent leak-free guarantee follows from these fixtures. Residual collectible allocation and the browser's GC scheduling remain relevant for very dense, continuously recovering pages.

## New correctness and coverage checks

`MainWindow.RecipeProbeChecks.cs` exercises actual WebView2 and Background browsers. It compares the new transport with the inline reference, reads changed values, replaces nodes, disables/removes controls, refuses ambiguity, navigates to a new document and then another origin. It also invalidates a Studio execution context between capture and invocation and verifies remote-object cleanup. Deterministic protocol fixtures cover cancellation, a malformed context, script exceptions, invalid return values and incomplete evidence arrays.

`MainWindow.FaultMatrixChecks.cs` and `Services/FaultMatrix/FaultFixtureSite.cs` add:

- An outer iframe replaced while the runner waits, followed by replacement of the nested inner iframe. The local server must observe the final replacement-frame request, and exactly one submission must occur.
- Eight rapid SPA route changes with a delayed final target. The server must observe the final phase and exactly one submission.

Both cases are run in Studio and Background. Reaching the intended injection branch is required; a generic successful run is insufficient.

Five additional scheduler tests check cancellation before the first attempt, cancellation between attempts, exact retry-budget exhaustion, success on the last allowed attempt and propagation of callback errors without redispatch.

The existing full recipe, storage, editing, scheduler and browser fault suites are rerun against the published candidate. These tests retain the existing refusal policy for unsupported adaptive frame/popup entry, uncertain submissions and ambiguous continuation matches.

## Mutation testing

Four new copied-source mutations remove retry cancellation, shorten the retry budget, remove the probe origin check or omit remote-object cleanup. Each must be caught by the corresponding scheduler/probe regression. Copies are restored byte-for-byte and hashed afterward. Production source is not mutated. Results and per-mutation logs are in `artifacts/deeper-mutations/`.

## Longer endurance and concurrency

The existing lifecycle harness runs 1,200 start/use/release cycles, twice the previous 600-cycle count. It records reached startup, navigation and release-during-load failures, process exits, leases, memory, handles, threads, CPU and idle retention. This uses the saved baseline executable because the lifecycle production code is unchanged by the recipe-memory fix. The recipe-specific longer test runs on the final candidate.

The worker exercise runs two isolated test streams concurrently, six complete worker suites per stream. These are repeated worker lifecycles, not one continuously resident worker for the entire interval. Each suite has independent fixture counters and separate temporary storage, and retains its explicit real-VPN skip. Output: `artifacts/deeper-workers/` and the candidate's `worker-checks/`.

The completed numerical results are appended from the logs below. No RDP logout or Windows service-session claim is made.

## Remaining limits

- No real VPN/service integration or live Jobs delivery was exercised.
- No actual RDP logout or Windows Server service-session deployment was exercised.
- A longer bounded soak does not establish multi-day or arbitrary-concurrency stability.
- The tests narrow browser validation/action races; they do not make asynchronous page code and server effects atomic.
- Physical disk exhaustion, power failure and every cross-process scheduler crash ordering remain outside this pass.
- Collectible browser heap and peak private memory can remain substantial with 60,000-step catalogs. The comparison is evidence of reduced pressure, not a hard memory ceiling.

The 0.23.3 audit remains the record for earlier fixes and its original measurements; it has not been rewritten to imply that these new checks had already run.

## Test-harness defect and Windows sign-in observation

The new memory/probe harnesses and the existing performance harness used Playwright's ephemeral `LaunchAsync` + `NewContextAsync`, bypassing AutoWeaver's existing `TemporaryBrowserProfile.SeedLocalState` protection. A concurrent playback log reported the Windows account as locked out. Chromium can try a blank Windows password when its fresh Local State has no cached result; these unseeded harness launches are a plausible contributing cause. Event Viewer attribution was not established, so this is not proof of which individual process caused the reported lockout.

The two in-progress 600-round memory experiments were deliberately interrupted before further unseeded Background launches. Their partial measurements remain diagnostic only. Termination was restricted to verified owned test executable paths/arguments and captured descendant identities. The application, unrelated processes and account policy/password were not changed.

All three harnesses now create and seed a temporary profile **before** launching a persistent context, using the same browser arguments as production. The probe regression asserts the seed exists and compares read-only Windows failed-sign-in counts. The corrected run reported zero failed sign-ins, `LockedOut=false`, and no increase across its browser exercise. The longer memory harness records before/after readings too. No password, account-lockout policy or account-unlock action was changed. The unseeded browser launches are the test-side issue, not an intentional authentication test.

Switching the harness to production DNS restrictions also exposed a fixture assumption: `localhost` no longer resolves under the proxy-oriented host resolver policy. The cross-origin probe test now uses a second loopback fixture on a different port, which is a real distinct origin without DNS or external traffic. Production network restrictions were preserved.

Additional protocol tests cover cancellation before dispatch, a single bounded matcher installation followed by an identical-data retry, repeated document changes, malformed/null target evidence and preservation of the original error if remote-object cleanup also fails.

## Completed evidence — 8 December 2026

All selected final local checks passed. Two earlier memory experiments were intentionally interrupted to correct the unseeded test-browser startup; their nonzero exits are retained and are **not** counted as application failures or completed endurance passes.

### Large-catalog memory

The corrected isolated harness completed **600 recoveries per engine**, each over 5,000 recipes × 12 anchors with a fresh coordinator, shuffled catalog and fresh action-boundary verification. Studio took 9.37 minutes (median 872.7 ms, max 1,632.2 ms per recovery); Background took 14.27 minutes (median 1,373.5 ms, max 1,666.9 ms). The complete harness exited successfully after 1,427.125 seconds, about 23.8 minutes. No owned browser processes remained after disposal. Windows failed-sign-in readings were zero and unlocked before and after the Background portion.

| Measurement, MiB | Studio | Background |
|---|---:|---:|
| Shuffled inline baseline at 100 recoveries | 2,808.6 | 3,351.6 |
| Corrected transport at 100 recoveries | 832.6 | 1,101.3 |
| Maximum sampled child private memory across 600 recoveries | 1,773.7 | 1,832.5 |
| Child private range, rounds 300–600 | 1,643.4–1,773.7 | 1,697.6–1,832.5 |
| After final diagnostic browser GC | 225.6 | 530.3 |

These are aggregate owned child-process measurements, not renderer retained heap. Background includes driver/process-tree overhead and its corrected persistent-profile startup differs from the exploratory baseline. Runs also had different concurrent fixture loads. The Studio 100-round observation is about 70% lower; this is an observed reduction, not a controlled general-purpose memory guarantee. High residual transient allocation remains: about 415 MB is allocated by the host per dense recovery, most of it collectible. No production forced GC was added.

The successful long harness used the same production memory implementation as the final candidate, before later test-only protocol/catalog assertions and a comment clarification. The final candidate separately passed the browser probe and performance suites.

### SQLite loading

The published `--recipe-catalog-memory-check` created a 45,400,064-byte fixture with 5,000 recipes, 12 steps each and 100 historical revisions using one fixture transaction. Production catalog/history APIs and `PinRecipes` then performed twelve alternating latest-only/history-inclusive loads, verifying exact counts, distinct revision IDs and step counts. All twelve released manifests were collectible. After collection, managed memory was about 4.3 MiB and handles remained 352; final private memory was about 113 MiB. Metadata/history integrity and default-only loading with matching disabled passed. This checks the actual SQLite loading path separately from in-memory matching; it does not emulate 5,000 interactive edits.

### Lifecycle and workers

The lifecycle loop completed **1,200 cycles in 38.5 minutes**, followed by **120 seconds idle**. All 48 injected faults reached their intended branch and recovered: 24 release-during-load, 12 failed navigations and 12 startup failures. Including other fixture starts, 1,210 browser starts and stops were balanced. Zero leases or browser processes remained. Post-collection host private memory was +6.8 MB versus cycle 10, and +8.4 MB after idle; handles were down 105 and 131 respectively. Post-release private-memory samples ranged roughly 143–157 MB rather than growing monotonically. The measured residual is not proof of a permanent leak or a guarantee of multi-day stability.

Two concurrent worker streams completed six suites each in 387.42 seconds total. Each suite passed its 15 isolated checks and skipped its one real-VPN case; skipped VPN tests are not counted as passes. This is repeated worker lifecycle coverage, not a multi-hour continuously resident worker test.

### Correctness, mutations and build

- Browser fault matrix: 240/240, including dynamically replaced nested frames and rapid SPA changes in both engines.
- Recipe playback: 98; coordinator: 50; storage: 80; final browser/protocol probes: 54; SQLite catalog memory: 16.
- Scheduler conflict/retry suite: 151; remote scheduler: 28; live step editing: 26.
- Workflow database: 19; manager: 43; file handling: 10; integrity: 18; question grouping: 31; Studio audit: 13; UI interactions: 17. Shutdown, force-run and recording cleanup suites also exited successfully.
- Four additional copied-source mutations were detected: retry cancellation, retry budget, origin boundary and CDP object-group cleanup. All mutated copies were restored and hashed. Earlier mutation evidence remains in the 0.23.3 audit.
- Final `Release / win-x64 / self-contained` publish succeeded. .NET and Windows Desktop runtime files are included; browser engines remain separate prerequisites.
- Compiler-warning comparison found 16 distinct file/code/message combinations, unchanged from the compared 0.23.3 build log. This is not a warning-free build.

The final performance run was executed after the endurance processes had finished. Each catalog size has twenty samples; dense/overlap cases have five each. `BrowserCalls` counts logical coordinator callbacks. Studio's parameterized adapter performs multiple CDP calls per callback, so this value must not be described as the actual protocol round-trip count.

| Recipes | Studio median / observed P95, ms | Background median / observed P95, ms |
|---:|---:|---:|
| 1 | 217.3 / 220.1 | 220.5 / 224.0 |
| 5 | 217.2 / 224.4 | 218.0 / 228.3 |
| 10 | 218.1 / 222.3 | 218.2 / 226.2 |
| 50 | 217.0 / 221.1 | 217.1 / 222.9 |
| 100 | 217.1 / 222.5 | 217.2 / 223.9 |
| 500 | 233.6 / 244.2 | 234.8 / 245.4 |
| 1000 | 256.0 / 261.9 | 254.1 / 265.1 |
| 5000 | 414.0 / 449.5 | 414.9 / 465.0 |

Dense 5,000 × 12 unique-match medians/maxima were 655.8/690.0 ms in Studio and 686.1/751.6 ms in Background. Conflicting overlaps were safely refused in every sample. The recovery deadline remains 20 seconds.

Final evidence is packaged under Verification. Real VPN, live Jobs delivery, actual RDP logout/service deployment, physical disk exhaustion and multi-hour soak remain unverified. No ZIP or live deployment was created.


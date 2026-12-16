# Extended adversarial audit after 0.23.1

Date: 2026-12-07. Status: bounded audit; **not complete verification of every requested scenario**. Candidate 0.23.2 preserves the prior release folders. All web actions used isolated fixtures. Live Jobs deployment and VPN helper/service changes were excluded.

## Confirmed production defect: stale winning evidence (high impact)

`Services/Recipes/RecipeRecoveryCoordinator.cs`, `FindAsync`, cached probes while evaluating candidates, then checked a structural document token. That token deliberately excludes field values and DOM object identity. A field changing value, becoming disabled, detaching, or being replaced could leave the token unchanged and permit a switch based on stale evidence. Incorrect data could subsequently be submitted; the audit reproduced the incorrect coordinator decision, not a production submission.

Reproduction: use a two-target candidate, record a verified fill, then mutate the deterministic browser evidence on the third snapshot while retaining the same token. All four new assertions failed before the fix: `artifacts/extended-baseline/recipe-recovery-check.txt`.

Fix: read the winning anchors again directly, bypassing the candidate cache; compare target identity, availability, value and checked state; then recheck document readiness/token and cancellation before committing. No API values are fetched by this check. Permanent tests are in `Services/RecipeRecoveryChecks.cs`; the clean executable passes them. Existing actual-browser recipe scenarios pass with the additional probes.

This is a point-in-time validation, not an atomic transaction with the following browser action. A page can still change after validation. Normal action targeting/verification remains essential; this audit does not prove exactly-once effects or eliminate that final race window.

## Confirmed scalability limitation (unresolved)

The isolated scale harness expanded the existing two-target benchmark. Studio matched 1,000 recipes in three samples: median 5,905.6 ms, max 12,194.8 ms. A 5,000-recipe search failed to find its known compatible candidate. A diagnostic rerun in both engines confirmed the existing recovery deadline: Studio 20,003.5 ms; Background 20,005.0 ms. Both declined to switch rather than guessing. Timeout limits were not increased.

Evidence: `artifacts/extended-scale/output/recipe-performance-check.txt` and `artifacts/extended-scale-diagnostic/recipe-performance-check.txt`. The diagnostic header says three samples but its source intentionally runs **one** per engine; do not interpret its P95 as a statistical estimate. These probes ran alongside other isolated checks, so they are capacity/failure observations, not controlled speed comparisons. Host working sets at 5,000 were 208/227 MiB; browser child memory was not measured. Larger catalogs need candidate prefiltering/batched probing work; no 5,000-recipe support guarantee is made.

## Mutation testing

Mutations were applied only in copied source trees under `artifacts/extended-mutations/source` and `artifacts/extended-mutations-cache-followup/source`; production source was never mutated. Each copy was restored, with `restored.txt` recording equality to its original coordinator text.

Nine safeguards were mutated: fresh evidence, final readiness, document token, semantic regions, item identity, distinct DOM anchors, matching-rule cache keys, cancellation and retained-value compatibility. Initially eight were detected and the matching-rule-cache mutation survived. A new targeted test distinguishes denied and allowed question patterns with otherwise identical hints. The follow-up mutation is now detected too. The subsequent origin-boundary mutation was also detected (`artifacts/extended-mutations-origin/results.json`). This is ten distinct safeguards detected, not eleven: the cache follow-up repeats the initial survivor.

Evidence: each `results.json`, mutation-specific failure reports and build logs. Scheduler conflict, worker ownership and duplicate-submission safeguards were exercised by existing clean tests but **not mutation-tested in this pass**. Sensitivity-specific cache isolation is not independently established by the question-pattern mutation.

## Test approach and limits

New tests exercise the production coordinator with deterministic read-only evidence. Actual-browser playback and the existing fault matrix use loopback servers with independent submission, overlay-click and API-call counters. Worker tests launch and terminate only their own isolated processes. The worker suite explicitly skips its real-VPN helper scenario. Lifecycle endurance includes a 12-cycle preliminary pass and a separate 100-cycle run; neither is an overnight soak.

Seed 20261207 remains the existing catalog permutation seed; no claim is made of new randomized worker-interruption, storage-failure or scheduler-event fuzzing. Not every existing suite was run: external AI/VPN/network and interactive installation checks, child-only helper modes, and the remaining UI/recording suites were not included in this bounded pass. The final results table identifies exactly what ran.

Important requested coverage remains incomplete: process kill during database commit, disk-full/access-denied fault injection, arbitrary concurrent reader/writer fuzzing, all pause/startup/shutdown races, actual RDP logout, all iframe/dialog/session-expiration variants, long-duration multi-worker endurance, browser child-process memory, statistically useful P99 measurements, and larger multi-target catalog scaling. Existing passing suites are not proof of those cases.

## Build and isolation

Production change version: 0.23.2. Compilation reports 0 errors and 38 warnings; normalized comparison against the retained 0.23.1 log finds the same 14 unique warning messages, with no additions/removals (`artifacts/extended-warning-comparison.json`). No ZIP was created. No previously published release was overwritten. The new matching-rule assertion changes test coverage only. Fault injection/mutation code is not enabled in normal execution.

Candidate: `bin/AutoWeaver-0_23_2-Candidate`. Use the final results below to distinguish successful checks from exclusions and known failures. This is not labelled a fully verified release.


## Verification results and test-harness corrections

The clean run completed 15 selected suites: 14 exited successfully; workflow-file initially failed because the old harness assumed JSON Save As and `.previous` files. Production intentionally saves SQLite and embedded history. The harness was corrected to exercise that intended behavior, while retaining filename, order, source-path and damaged legacy-layout assertions. Its published rerun passes. This is a harness correction, not a production storage fix.

Both-engine recipe integration passed 71 assertions. The broader real-browser fault matrix passed all 236 assertions, including server-side side-effect counts and accepted submissions whose response was lost. The worker report has 12 passing process scenarios plus one explicitly skipped real-VPN scenario (its JSON total 13 includes the skip). Scheduler/reporting passed 117 assertions. Remote scheduler, live editing, shutdown, SQLite integrity, recipe storage and workflow history passed. Counts and exact artifact paths are in `artifacts/extended-evidence-index.json`; no combined total is claimed across overlapping suites and smoke reruns.

The final published executable passes 36 recovery assertions (including the added cache rule test), recipe storage, corrected workflow-file tests and Studio audit. Full 1–500 recipe performance checks passed. The 1,000/5,000 scale failures are separate, retained evidence, not overwritten by those smaller passing checks.

The 12-cycle lifecycle run passed 14 scenario assertions, but its periodic failure-injection branches start at cycles 25, 50 and 100. Its generic success label therefore overstated the short cycle portion. `artifacts/extended-lifecycle-12cycles.txt` is retained; it must not be cited as an injected-cycle endurance pass. A separate 100-cycle published-executable run is recorded below when completed.

## Published-executable endurance evidence

The separate 100-cycle run reached all periodic failure-injection branches: release during load recovered 2/2; navigation failure 1/1; missing-runtime startup failure 1/1. There were no leftover browser processes per cycle, no leases, and 110 starts/110 stops including setup scenarios. The measured cycle interval (clock restarts after warm-up cycle 10) was 2.9 minutes, not the entire process wall time.

Startup/page median 1,616 ms, P95 1,632 ms, max 2,189 ms; release median 262 ms, P95 324 ms, max 400 ms. AutoWeaver CPU was 0.36% of all cores. From cycle 10 to 100, handles fell by 15 and private bytes rose 14.3 MB; browser processes were zero at cycle 100. These are bounded observations, not a long-term leak guarantee. The final 120-second idle measurements are in `bin/AutoWeaver-0_23_2-Candidate/browser-lifecycle-extended-check.txt`.

All mutated coordinator copies were compared with final production source after restoration; all match (`artifacts/extended-mutation-restoration.json`). No mutation was applied to production source. The initial and follow-up mutation artifacts remain separate.

Final endurance outcome: exit 0, all 14 scenario assertions passed. After 120 seconds idle, handles were 64 below cycle 10 and private memory remained 6.6 MB above cycle 10. No AutoWeaver test process remained after completion. This finite residual memory change is reported without extrapolating to an overnight leak conclusion.

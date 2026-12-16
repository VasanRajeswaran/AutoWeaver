# Adaptive recipes — verification for 0.23.0

Updated 2026-12-07. Tests use isolated local data and loopback fixture websites. No live website submissions or Jobs server deployment were performed.

## Completed checks

| Suite | Passed checks | Evidence |
| --- | ---: | --- |
| Recent question/page grouping | 31 | artifacts/recipes-final-validation/recent-question-grouping-check.txt |
| Recipe storage/import/leases | 55 | artifacts/recipes-final-validation/recipe-storage-check.txt |
| Workflow SQLite integrity | 19 | artifacts/recipes-final-validation/workflow-database-check.txt |
| Workflow history/manager | 43 | artifacts/recipes-final-validation/workflow-manager-check.txt |
| Remote scheduler protocol | 28 | artifacts/recipes-final-validation/remote-scheduler-check.txt |
| Both-engine recipe playback | 66 | artifacts/recipes-release-validation/recipe-playback-check.txt |
| Live Steps Editor edits | 26 | artifacts/recipes-release-validation/live-step-edit-check.txt |
| Studio audit | 13 | artifacts/recipes-release-validation/studio-audit-check.txt |
| Workflow ordering/group integrity | 18 | artifacts/recipes-release-validation/workflow-integrity-check.txt |
| Scheduling and local HTTP reporting | 117 | artifacts/recipes-release-validation/schedule-checks/3a306116cc60437da659fc451da65866/schedule-conflict-checks.json |

416 assertions passed across these suites. The UI layout command also exited successfully; the rendered Workflow Manager Recipes tab was visually inspected at ui-checks/workflow-recipes.png. This is not exhaustive visual inspection of every window at every display scale.

The playback suite exercises Studio WebView2 and the Background private Chromium engine: A-to-B-to-A, default-only execution, disabled alternatives, history opt-in, ambiguity rejection, retaining a verified API response through a partial-page switch, available-option nests, actual Studio recording saved/reopened/replayed, recorded adaptive continuation, manually recording a side recipe, and automatically returning from it. Fixture servers count actual submissions to detect duplicates. Original step identity/order and enabled states are checked after repair.

## Regression findings

A same-URL wizard with a single heading was classified as one page because unchanged form landmarks outweighed replacement of the sole question. The grouping rule now accounts for one remaining heading while preserving in-page changes caused by typing. Actual recording and both-engine replay pass. The newly added pure fixture initially used invalid fingerprint marks; these were corrected to the model's required eight-hex-digit format. Model validation was not weakened.

A repeated target probe reconstructed the same large accessibility/matching script. Caching its immutable available-target variant reduced managed allocations without changing matching semantics. Repeated Background sessions also now use unique request-observation IDs, avoiding collisions with an earlier run's requests.

## Browser matching performance

Ten samples per catalog size, two targets per recipe, one compatible recipe, 200 ms deliberate stability wait included in every match. Studio WebView2 158.0.4370.61; Background private Chrome 158.0.8127.107. These are local matching benchmarks, not full workflow throughput or production capacity guarantees.

| Recipes | Studio median / p95 ms | Background median / p95 ms |
| ---: | ---: | ---: |
| 1 | 209 / 243 | 217 / 226 |
| 5 | 215 / 226 | 231 / 241 |
| 10 | 220 / 235 | 251 / 267 |
| 50 | 282 / 381 | 344 / 448 |
| 100 | 376 / 460 | 470 / 687 |
| 500 | 1684 / 3030 | 1957 / 5373 |

Snapshot median: Studio 0.3 ms, Background 0.8 ms. At 500 recipes, median index construction was 1.83 / 1.77 ms. Host working set was approximately 172 / 182 MiB at that size; this excludes browser child-process memory. Allocations across ten 500-recipe matches fell from 1472.6 to 789.4 MiB in Studio (46%) and 2004.8 to 1316.7 MiB in Background (34%). Latency varies; no broad speedup claim is made. Full measurements, CPU and allocations: artifacts/recipes-release-validation/recipe-performance-check.txt. Before-change measurements: artifacts/recipes-final-validation/recipe-performance-check.txt.

## Build and boundaries

Release compilation: 0 errors, 38 warnings. Warnings remain and this is not a warning-free build. Self-contained win-x64 packaging includes the .NET runtime; installed browser runtime requirements remain separate.

See ADAPTIVE-RECIPES-ARCHITECTURE.md for intentional boundaries: unresolved frame/tab/conditional context, ordinary randomized nest entry, ambiguous continuations, eager historical loading, and no automatic process-restart resume of interrupted adaptive runs. Future independent scheduled runs remain supported. The remote server's rendering of new recipe fields still requires the additive server changes in RECIPES-JOBS-SERVER-PROMPT.txt; only the local HTTP contract was verified here.

# Adaptive recipes implementation status

Updated 2026-12-07. The original `bin/AutoWeaver-0_22_12` release is preserved.

## Storage and manager

- [x] Recipe catalog, recordings and immutable revisions in the same SQLite/SQLCipher `.awflow` file.
- [x] Transactional migration, digest checks, optimistic edit leases, independent restore/export and full-container Save As.
- [x] Create, record, edit, rename, duplicate, enable, default and delete recipe actions.
- [x] Master matching checkbox enabled; default selection is independent of the recipe being edited.
- [x] Per-recipe run/success statistics; statistics do not invalidate an open editor.
- [x] Actual Studio recording saved and reopened with identical step IDs/order, then replayed by both engines.

- [x] Record a side recipe during repair; preserve original steps; verify and resume original continuation.
- [x] Automatic side-recipe playback and return verified in both engines.
- [x] Import legacy JSON or another SQLite default recording as an independent recipe.

## Playback and scheduling

- [x] Full runs start the latest default recipe; matching off executes that recipe only.
- [x] One immutable manifest per run; later edits affect subsequent runs.
- [x] Shared recovery coordinator integrated with Studio and Background.
- [x] Same-origin page grouping, multiple semantic target checks, stable document checks, partial-page journal and progress protection.
- [x] Ambiguous or unverifiable continuations do not execute.
- [x] Scheduler history checkbox persisted and carried to the worker; latest compatible versions take precedence.
- [x] Remote settings preserve the history option if an older server omits it.
- [x] Recipe-qualified step/report/screenshot identities and execution ledger.
- [x] Repeated Background sessions have unique network-observation IDs.

## Explicit boundaries

These are conservative runtime boundaries, not claims of universal recovery:

- Adaptive entry into unresolved condition/called-group stacks, iframe/tab contexts, or ordinary randomized nests is refused. Normal playback of those features remains available. Auto-Rotate/available nests can be entered when compatible options are verified.
- An interrupted adaptive run is not automatically resumed after process restart: the browser session and effect journal cannot be proven intact. Stale checkpoints are removed. Future scheduled runs remain separate runs.
- Historical candidate recordings are pinned eagerly when opted in. Matching benchmarks up to 500 small recipes passed; these are not full-workflow capacity certification.
- Two distinct semantic anchors are normally required. An exact structural signature permits a one-anchor side recipe. A lone generic Next button cannot identify a full recipe page.
- No live Jobs server deployment or live website submissions were performed during verification.

See `ADAPTIVE-RECIPES-VERIFICATION.md` for test evidence and `RECIPES-JOBS-SERVER-PROMPT.txt` for the additive server contract.

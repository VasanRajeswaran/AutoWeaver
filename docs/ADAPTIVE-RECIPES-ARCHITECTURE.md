# Adaptive workflow recipes — implemented architecture

Updated 2026-12-07 for AutoWeaver 0.23.0. See ADAPTIVE-RECIPES-VERIFICATION.md for measured evidence and limitations.

## One workflow container

Recipes and their independent revisions live in the existing SQLite/SQLCipher `.awflow` file. Container v3 adds `recipe_settings`, `recipes`, and `recipe_versions`. Recordings are validated, nonrecursive JSON payloads with digests inside transactional SQLite rows. The original recording retains the existing relational projection for compatibility. This is not the larger checkpoint-table schema considered in the initial proposal.

Recipe edits carry an explicit recipe/revision/catalog lease. Conflicting saves are rejected. Saving an alternative cannot overwrite the original recording. Restore creates a new revision. Save As copies the complete container, including histories and encryption. Import as recipe reads a legacy JSON recording or another container's current default recording; it does not modify the source or import its entire catalog.

The default is independent of the recipe open in the editor. Side recipes cannot be defaults. Workflow Manager controls the master matching setting, alternatives, default, recording, history, export and import.

## Execution

Full Studio and Background runs pin the latest default and eligible alternatives before executing. The latest default runs even when matching is off. Partial/debug continuation retains its explicit selection instead of silently starting the default. Scheduler optionally includes older revisions; an older remote server omitting that option preserves its local setting.

Both engines call `RecipeRecoveryCoordinator`. It indexes recorded logical pages by origin and action identity. Existing target lookup runs first. Recovery is triggered by classified target/page mismatches, not arbitrary API/network failures. Read-only probes require a stable page and distinct compatible semantic anchors. The coordinator reconciles actions already performed and verified field state before selecting a continuation. API values already used on that page are not fetched again to decide a switch. Conflicting equally supported continuations are refused.

Latest candidates are considered before historical candidates. History cannot bypass ambiguity among current candidates. The action ledger and Jobs identities include recipe revision and step identity, preventing step-number collisions across recordings. Normal successful actions do not scan all alternative recordings.

## Side recipes

When Studio is awaiting repair, Record a side recipe records only the repair actions. Stop recording verifies an original continuation, stores the repair separately, and resumes without replaying the actions just recorded. Original steps and enabled states are retained. Unfinished recording cancelled by Stop is not saved automatically.

Automatic side entry requires its recorded structural page signature as well as target evidence. The coordinator suspends the original recording, executes the repair, and verifies a return. The suspended recording includes live edits. If a return cannot be established, normal lookup and repair run on the interrupted step; it does not invent an answer or mark it successful. A newly recorded side recipe is explicitly added to an already-enabled run's manifest. If matching was off when that run began, the newly enabled master setting applies to future runs.

## Reporting

Step results and captures include optional `recipe_id`, `recipe_revision`, `recipe_name`, and `step_id`. Recipe transitions are logged and replaced steps are distinguished from passed actions. `RECIPES-JOBS-SERVER-PROMPT.txt` describes additive server handling. The live server and the older local jobs folder were not deployed or replaced.

## Supported recovery boundaries

- Main-page contexts only for adaptive entry. Normal iframe/tab execution remains available, but recovery does not reconstruct unresolved frame or tab context.
- Unresolved conditional/called-group stacks and ordinary randomized nest entry are refused. Available-option/Auto Rotate nests can be entered with verified compatible options.
- Two semantic anchors are normally required. A side recipe with an exact structural signature may use one. A generic Next button alone does not establish a full recipe match.
- Historical recordings are pinned eagerly. The benchmark covers matching up to 500 small recipes, not unlimited full-workflow throughput.
- Automatic process-restart resume is disabled for interrupted adaptive runs because the live browser state and effect journal cannot be established. This does not cancel future independent scheduled runs.
- Ambiguous pages, missing prerequisites, or unverified outcomes still require intervention. No promise of universal recovery or undetectable automation is made.

# Deeper regression audit — 0.23.1

Date: 2026-12-07. Follow-up to the 0.23.0 release checks.

## Reproduced defects and fixes

Five focused assertions failed against the original production recovery coordinator (artifacts/recipes-deep-baseline2/recipe-recovery-check.txt):

1. The final snapshot could have the same document token but be unready. Recovery now requires Ready at the final validation as well as a matching token.
2. A previous fill with Alice could be treated as satisfying an alternative recipe's required Bob value. A fixed fill must agree with the retained verified value before its action can be skipped. Typing and selection must also agree with the command already performed; their arguments are not interchangeable with the final field value. An unchanged literal command remains eligible when the browser normalized its value and that result was already verified. API-backed fills continue to use the retained response; matching does not refetch an API.
3. Identical labels in Shipping and Billing forms shared an action identity. Semantic region/group scope now forms part of that identity.
4. Identical Add buttons in different product rows shared an action identity. Item and enclosing-item text now participate in identity.
5. Duplicate entries for one matching target could be counted as independent anchors when another available-option nest member was missing. Evidence now counts distinct resolved DOM elements, falling back to semantic identity only for deterministic test adapters. Label/control aliases resolve to the same element identity. A target removed during probing is no longer reported as unique.

Target-probe caching also includes the step's question-matching rule and sensitivity, so probes with different matching rules cannot reuse the same cached result.

## Additional tests

The new --recipe-recovery-check exercises the actual shared production coordinator with deterministic read-only evidence, not the older prototype policy. It covers readiness races, changed documents, disabled targets, origin boundaries, conflicting and retained values, scoped identities, repeated anchors, exact side signatures, live-edit preservation, cancellation without dropping the return stack, variable prerequisites, failure classification, and twelve permutations of an ambiguous catalog.

An additional real-browser scenario runs a fixed fill, encounters a missing continuation, and offers a recipe requiring a different value. Both engines must refuse the switch before another submission. Existing API-reuse, side-recording and automatic-return cases are rerun alongside it.

The real worker-process suite covers survival after its launching client closes, cancellation, deliberate termination of isolated fixture workers, releasing their browser profiles, retry exhaustion, later scheduled jobs, preserving per-attempt evidence, preventing duplicate submissions, and pause/resume. Real VPN helper tests are explicitly skipped; no live VPN/server changes are part of this audit.

One worker assertion was obsolete: it expected a failed run to disable the entire schedule. The test now requires a failed slot with its schedule still enabled, matching the requested behavior. Production scheduling policy was not changed to make this old assertion pass.

Final results and package details are recorded below after the complete test sequence finishes.

## Completed regression results

- 31 focused production-coordinator assertions passed: artifacts/recipes-deep-verified/recipe-recovery-check.txt.
- 71 actual-browser assertions passed across Studio WebView2 and Background private Chrome: artifacts/recipes-deep-verified/recipe-playback-check.txt.
- 26 live step-edit assertions passed: artifacts/recipes-deep-final/live-step-edit-check.txt.
- 117 scheduler/report-delivery assertions passed: artifacts/recipes-deep-final/schedule-checks/cef63159736b4bae8b9a14ba22f4675e/schedule-conflict-checks.json.
- 55 recipe storage assertions and 28 remote-scheduler assertions passed in artifacts/recipes-deep-final.
- Shutdown audit passed in artifacts/recipes-deep-final/shutdown-audit-check.txt.
- 12 actual worker-process scenarios passed, with one real-VPN helper scenario explicitly skipped: artifacts/recipes-worker-deep/worker-checks/8ca690590cd4489fb1c20788fafcc690/worker-checks.json. The JSON total of 13 includes that skip; it is not 13 passing scenarios.
- Published 0.23.1 self-contained win-x64 executable passed recovery (31), recipe storage (55), and Studio audit (13) smoke checks.
- Compilation and publish succeeded; compilation reported 0 errors and 38 warnings.

These checks use isolated data and local fixture websites. They do not certify real RDP logoff behavior on every Windows Server configuration, exercise the live Jobs server, or prove that every workflow can recover. Existing conservative recovery boundaries still apply.

## Final performance check

The final 0.23.1 coordinator passed all catalog sizes (1, 5, 10, 50, 100, 500) in both real browser engines. Raw measurements: artifacts/recipes-deep-verified/recipe-performance-check.txt. Ten matches per size; the intentional 200 ms stability wait is included. This measures matching two-target fixture recipes, not full-workflow capacity or all browser-process memory.

Release folder: bin/AutoWeaver-0_23_1-Release. The prior 0.23.0 release remains preserved. No ZIP was created.

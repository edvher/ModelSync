# Implementation status

Status of the research extension against the phases of the kit's
specification (§13) and the master prompt's reporting requirements.
Last updated with the change that introduced the extension.

## Summary

| Phase | Status | Evidence |
|---|---|---|
| 0 · Repository audit | done | [modelsync-integration.md](modelsync-integration.md); 223 legacy tests green before and after |
| 1 · Dataset + core adapter | **partly** — adapter done; original dataset blocked | `Freezing/`, `Evaluation/Cases.cs`; synthetic analogues only |
| 2 · Context extraction | done (batch + incremental join) | `Selection/`, `Context/`; [context-selection.md](context-selection.md) |
| 3 · Resolver | done | `Analysis/`, `Resolution/`; native acceptance tests |
| 4 · Benchmark | done for the offline arms | `Evaluation/`; `research/results/offline-mock-v1/` |
| 5 · Live pilot | **not run** | provider implemented and compiled only |
| 6 · Final study | **not started** | needs phases 1 (originals) and 5 |
| 7 · Supplementary corpus | **not implemented** | – |
| 8 · Artifact release | partly | README, AGENTS.md, docs, source lock, pinned package versions; no archive/DOI |

## Commands that were run, and their results

```text
dotnet test                                   384 passed, 0 failed (223 legacy + 161 new)
modelsync-research smoke                      36/36 selector runs match the kit's smoke-results.json
modelsync-research benchmark run --cases all  350 runs, 350 merged, 350 converged (mock)
modelsync-research sources verify             exit 1 — 3 sources not pinned (expected: nothing was acquired)
```

The frontend was exercised in a headless browser: every page renders without
console errors in light and dark themes, and the merge workbench was driven
end to end (confirm a candidate, choose sides, publish, commit).

Not run: the kit's own Python unit tests (their content is ported to C# and
runs as `KitSelectorTests`, `KitDecisionGateTests`, `KitScorerTests`); any
live model call; BenchmarkDotNet suites (unchanged by this work).

## What exists

- Core extension point: `ModelService.Freeze`, `ModelService.ApplyMergeTransaction`.
- Selection: footprints, union graph, hub rules, six arms, state-diff
  baselines, batch selector (kit parity), incremental index and native
  incremental selector.
- Context: canonical payloads, external-reference marking, token estimate,
  `CONTEXT_LIMIT`.
- Analysis: provider abstraction (mock, scripted, recorded, recording, live),
  call ledger with budget, embedded kit prompts and schemas, placeholder
  lexicon, strict schema validator, evidence validation, bounded retry.
- Resolution: decision groups, dependency closure, native + compensation plan
  generation, structural check, decision gate (kit parity), reconciler with
  compose/preview/apply, block and skip-semantic-on-error policies, gating of
  human decisions.
- Evaluation: 20 hand-written cases, seeded generator (30 variants per seed),
  independent oracles with executable constraints, scorer (kit parity),
  runner, run/call records, reports.
- CLI `modelsync-research`; server endpoints `/api/research/*`; web frontend.

## Blockers and open items

| Item | Kind | What is needed |
|---|---|---|
| Original MODELS 2025 cases, lexicon, prompts | **external prerequisite** | Access to the upstream repository, a pinned revision, hashes and a licence check. The session that built this had repository access to this repository only. Until then every case is synthetic and nothing here is a reproduction. |
| Live pilot | **needs owner approval** | An API key, an approved budget and the explicit `--live` switch. Open risk: whether the provider accepts the kit's schemas unchanged (e.g. the `["string","null"]` type of `planId`) has not been tested. |
| Published lexicon | external prerequisite | The embedded lexicon is a labelled placeholder derived from category names. |
| `reference-original` arm | blocked by the first item | – |
| ModelSet / Ecore coverage, Arachne case studies | not implemented | An Ecore importer and the datasets. |
| Agentic arm, global-summary arm | not implemented | Read-only tool loop; a summary stage. |
| Context subdivision / expansion | not implemented | Dependency-safe splitting of an over-budget candidate. |
| Incremental footprints | not implemented | Footprints, graph and native conflicts are re-derived by replay on each update; only the join is incremental. |
| Host-side structural validation | minimal | Only dangling references and preview/replay equivalence are checked. |
| Restoring removed list items | native limitation | Reported as `UNSUPPORTED`; would need a native operation the core does not have. |

## Claims this repository supports

- The pipeline runs end to end on the real native engine; decisions are
  executed as native operations through an atomic, head-pinned transaction;
  original histories are retained; replicas converge after synchronization.
- The selector, decision gate and scorer behave like the kit's reference on
  the kit's fixtures.
- On the synthetic cases, candidate coverage per arm is as documented in
  [evaluation-protocol.md](evaluation-protocol.md).

## Claims it does not support

- Anything about LLM detection, classification or decision quality.
- Anything about the published benchmark cases.
- That operation histories outperform state differences (on the synthetic
  cases the scoped state baseline reaches the same coverage).
- Token or cost savings in billed tokens (only character-based estimates exist).
- The paper's hypotheses H1–H3. No live evaluation has taken place.

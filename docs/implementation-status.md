# Implementation status

Status of the research extension against the phases of the kit's
specification (§13), the master prompt's reporting requirements and the two
delta specifications (repository audit, ModelSet). The full requirement
matrix of the audit phase is in
[repository-delta-report.md](repository-delta-report.md).

## Summary

| Phase | Status | Evidence |
|---|---|---|
| 0 · Repository audit | done | [modelsync-integration.md](modelsync-integration.md) |
| 1 · Dataset + core adapter | **done for the MODELS 2025 source**: all ten published cases imported, hash-verified, round-tripping | `Original/`, `research/original/`, [original-cases.md](original-cases.md) |
| 2 · Context extraction | done (batch + incremental join) | `Selection/`, `Context/`; [context-selection.md](context-selection.md) |
| 3 · Resolver | done | `Analysis/`, `Resolution/`; native acceptance tests |
| 4 · Benchmark | done for the offline arms, on synthetic and original cases; scoring, identities, budgets and durable sessions hardened | `Evaluation/`; `research/results/` |
| 5 · Live pilot | **prepared, not run** | `research/experiments/pilot/` |
| 6 · Final study | **not started** | needs the pilot and the owner's decisions listed below |
| 7 · Supplementary corpus | ModelSet archives hash-verified; evaluation not part of this change. Arachne case studies not acquired | `research/sources.lock.json` |
| 8 · Artifact release | partly | README, AGENTS.md, docs, verified source lock, dataset manifest; no archive/DOI |

## Commands that were run, and their results

Run on the working tree of this change, .NET SDK 10.0.115, with
`MODELSYNC_ORIGINAL_CASES` pointing at a clone of the published repository at
commit `527e9b97ed2788100abd514db879376b75a9ea3d`.

```text
dotnet build                                              0 errors
dotnet test                                               464 passed, 0 failed, 0 skipped
dotnet test   (without MODELSYNC_ORIGINAL_CASES)          460 passed, 0 failed, 4 skipped (the golden tests on the published cases)
modelsync-research smoke                                  exit 0 — 36/36 selector runs match the kit's smoke-results.json
modelsync-research sources verify                         exit 0 — eisenberg2025 HASH_VERIFIED 52/52 files, commit matches;
                                                                   modelset HASH_VERIFIED 2/2 archives; olivier2026 MISSING (optional)
modelsync-research original verify                        exit 0 — 10/10 imported, 0 unresolved, 0 contradictions, 10/10 round trips
modelsync-research original manifest                      exit 0 — research/original/manifest.json, conversion-report.md
modelsync-research original reference --out …             exit 0 — 20 prompts built, 16 published responses parsed; arm NOT_RUN
modelsync-research benchmark run --cases all       (v2)   exit 0 — 350 runs, 350 merged, 350 converged; figures equal offline-mock-v1
modelsync-research benchmark run --cases original         exit 1 — 70 runs: 65 complete, 5 BLOCKED (CONTEXT_LIMIT at the default scoped cap)
modelsync-research benchmark run --cases original --scoped-token-cap 32768
                                                          exit 0 — 70 runs, 70 merged, 70 converged
modelsync-research benchmark run --cases history          exit 0 — 21 runs, 21 merged, 21 converged
modelsync-research benchmark plan  (two pilot experiments) exit 0 — no provider called; plans in research/experiments/pilot/
```

All benchmark runs used the **mock provider**. The exit code 1 of the
original cases at the default cap is the tool reporting that five runs did
not merge; it is a result, not an error.

Not run: any live model call; the `reference-original` arm; the kit's own
Python unit tests (ported to C# earlier); BenchmarkDotNet suites (unchanged);
the frontend was not changed in this phase and was not re-tested in a browser.

## What exists

- Core extension point: `ModelService.Freeze`, `ModelService.ApplyMergeTransaction`
  (unchanged in this phase; nothing was added to the core).
- Selection: footprints, union graph, hub rules, six arms, state-diff
  baselines, batch selector (kit parity), incremental index and native
  incremental selector.
- Context: canonical payloads, external-reference marking, token estimate,
  `CONTEXT_LIMIT`.
- Analysis: provider abstraction (mock, scripted, recorded, recording, live),
  call ledger with a per-run budget and an experiment-wide shared budget,
  embedded kit prompts and schemas, placeholder lexicon, strict schema
  validator, evidence validation, bounded retry.
- Resolution: decision groups, dependency closure, native + compensation plan
  generation, structural check, decision gate (kit parity), reconciler with
  compose/preview/apply, block and skip-semantic-on-error policies, gating of
  human decisions.
- **Original cases**: safe XML loading, EA-XMI reader, LemonTree change-report
  reader, rule-based interpretation with exclusion / loss / contradiction
  reporting, native encoding, reconstruction check, hand-authored oracles with
  alternative evidence sets, dataset manifest and conversion report.
- **`reference-original`**: port of the published preprocessing and prompt
  assembly (read from the pinned notebook), parsing of published responses,
  element-level comparison. Never run against a provider.
- **Source lock**: recomputed SHA-256, commit check, path-safety, statuses
  `MISSING` / `ACQUIRED` / `PARTIAL` / `MISMATCH` / `HASH_VERIFIED` /
  `LICENSE_REVIEWED`.
- Evaluation: 20 hand-written cases, 3 history controls, seeded generator (30
  variants per seed), 10 source-reconstructed cases, independent oracles,
  scorer (kit parity + alternatives, exact matching, localization, semantic
  recall, three coverage figures), structured case and oracle hashes, runner
  with execution statuses and model-identity check, append-only resumable run
  store, offline planner, reports.
- **Structural validator** for the UML class-model profile (host side,
  report-only, seven checks evaluated, three named as not evaluated).
- CLI `modelsync-research`; server endpoints `/api/research/*`; web frontend.

## Decisions and prerequisites that are the owner's

| Item | Kind | What is needed |
|---|---|---|
| Live pilot | **approval** | Model identifier, effort and the budget in `research/experiments/pilot/` (ceiling: 332 calls, 1.6 M tokens). An API key in the environment. Open technical risk: whether the provider accepts the kit's schemas unchanged has never been tested. |
| Published lexicon in the controlled arms | **decision** | The six arms use a placeholder lexicon. The published one sits in a repository without a licence; using it means loading it from the local checkout at run time (as `reference-original` does) or obtaining permission. |
| Running `reference-original` | **decision** | Sends the published instructions and lexicon to a provider. On any model but `gpt-4o-2024-11-20` it reproduces input and protocol only. |
| Licence of the MODELS 2025 repository | **external** | None found. Until clarified, nothing derived from its files beyond hashes, counts and findings is published here. |
| Arachne case studies | external | Not acquired; no revision pinned. |

## Open technical items

| Item | Status |
|---|---|
| `operation-guided-global` (change inventory), `operation-guided-adaptive` (tool loop) | not implemented. The OV2 miss on the original cases is a concrete case the global arm is meant for. |
| Context subdivision for over-budget candidates | not implemented; `CONTEXT_LIMIT` blocks (5 runs on the original cases at the default cap). |
| Incremental footprints | not implemented; only the candidate join is incremental. |
| Structural validation as a gate | not done on purpose (D22); it reports. |
| Orphans after `state-scoped` compensation | observed and reported; not fixed. |
| Preservation assertion `ELEMENT_ALIVE` does not notice detachment | known; the structural validator covers it. |
| Cost estimation, concurrency, cache-token accounting | not implemented. |
| Restoring removed list items | native limitation; `UNSUPPORTED`. |
| Frontend | unchanged; it shows the synthetic cases only. |

## Claims this repository supports

- The pipeline runs end to end on the real native engine; decisions are
  executed as native operations through an atomic, head-pinned transaction;
  original histories are retained; replicas converge after synchronization.
- The selector, decision gate and scorer behave like the kit's reference on
  the kit's fixtures.
- The ten published MODELS 2025 cases can be imported into native histories
  with every record accounted for, zero contradictions against their base
  models, and a native replay that equals the graph-level reconstruction.
- On the synthetic cases and on the original cases, candidate coverage per
  arm is as documented in [evaluation-protocol.md](evaluation-protocol.md).
- The published method's input preparation is reproduced byte for byte
  against an independent re-statement of its helper functions.

## Claims it does not support

- Anything about LLM detection, classification or decision quality. No model
  was called.
- A reproduction of the published results. The reconstructed histories are
  the adapter's; the published responses were only parsed.
- That the import equals the authors' modified models: those are not
  published. The check is round trip plus the reports' own old values.
- That operation histories outperform state differences. On the synthetic
  set, the history controls and the original cases the scoped state baseline
  reaches the same coverage.
- Token or cost savings in billed tokens (only character-based estimates
  exist) — and on the original cases the estimated saving of scoped selection
  is about a fifth, not a half.
- The paper's hypotheses H1–H3. No live evaluation has taken place.

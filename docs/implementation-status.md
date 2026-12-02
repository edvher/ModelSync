# Implementation status

Status of the research extension against the phases of the kit's
specification (§13), the master prompt's reporting requirements and the two
delta specifications (repository audit, ModelSet). The full requirement
matrix of the audit phase is in
[repository-delta-report.md](repository-delta-report.md). The state-space
evaluation of the native engine, added afterwards, is described in
[state-space-evaluation.md](state-space-evaluation.md). The work after the
owner's first live pilot — the third delta specification — is described in
[optimization-v3.md](optimization-v3.md); its requirement-to-test mapping, the
commands run for it and what was not done are in
[optimization-acceptance.md](optimization-acceptance.md).

## Summary

| Phase | Status | Evidence |
|---|---|---|
| 0 · Repository audit | done | [modelsync-integration.md](modelsync-integration.md) |
| 1 · Dataset + core adapter | **done for the MODELS 2025 source**: all ten published cases imported, hash-verified, round-tripping | `Original/`, `research/original/`, [original-cases.md](original-cases.md) |
| 2 · Context extraction | done (batch + incremental join) | `Selection/`, `Context/`; [context-selection.md](context-selection.md) |
| 3 · Resolver | done | `Analysis/`, `Resolution/`; native acceptance tests |
| 4 · Benchmark | done for the offline arms, on synthetic and original cases; scoring, identities, budgets and durable sessions hardened | `Evaluation/`; `research/results/` |
| 5 · Live pilot | **run by the owner** from the live-run page (7 sessions, 619 runs, 703 calls, one model); frozen as development evidence. The pilot prepared in `research/experiments/pilot/` itself was not run. | `research/results/live-pilot-v1/`, `live-pilot-v1-derived/` |
| – · Optimization and hardening (v3 delta) | **done offline, except Phase F**: canonical scoring, call accounting, dependency-aware repair with an opt-in strict gate, change bundles, hybrid selector, compact context, packing, bounded retrieval, decision protocol 2 with no-model strategies, corrected history fixtures, stress generator. Not built: incremental index, joint assignments, embeddings, a size-aware arm. **No new arm has been run against a model.** | [optimization-v3.md](optimization-v3.md); `research/results/optimization-v3-offline/` |
| 6 · Final study | **not started** | needs a held-out case set, a frozen policy and the owner's decisions listed below |
| 7 · Supplementary corpus | **partly** — ModelSet/Ecore applicability done on all 5,475 files; Arachne case studies not acquired | [modelset-applicability.md](modelset-applicability.md); `research/results/modelset-v0.9.4/` |
| – · State-space evaluation of the engine (not a kit phase) | done within stated bounds: four scenarios, eleven invariants, every state passes at default and maximum depth | `ModelSync.Exploration`; `research/results/state-space-v1/`; [state-space-evaluation.md](state-space-evaluation.md) |
| 8 · Artifact release | partly | README, AGENTS.md, docs, verified source lock, dataset manifest; no archive/DOI |

## Commands that were run, and their results

Run on the working tree of this change, .NET SDK 10.0.115, with
`MODELSYNC_ORIGINAL_CASES` pointing at a clone of the published repository at
commit `527e9b97ed2788100abd514db879376b75a9ea3d`.

```text
dotnet build                                              0 errors
dotnet test                                               exit 0 — 723 passed, 0 failed, 0 skipped (both external inputs present)
dotnet test   (without the external inputs)               exit 0 — 717 passed, 0 failed, 6 skipped (4 golden tests on the published cases,
                                                                   2 tests on the real ModelSet archive)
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
modelsync-research coverage --mode full                   exit 0 — 5,475 files in about 90 s: 5,472 imported and fidelity-checked,
                                                                   5,026 profile-supported, 491 strict exact; 0 timeouts, 0 exceptions
modelsync-exploration all --check          (default depths) exit 0 — paper-list 39/39, lifecycle 352/352, list 601/601,
                                                                   mixed 1,995/1,995 states pass; 53,766 checks; none truncated
modelsync-exploration <scenario> --depth <max> --check     exit 0 — paper-list d7 285/285, lifecycle d6 2,129/2,129, list d7 1,532/1,532,
                                                                   mixed d4 13,749/13,749 states pass; 318,510 checks; none truncated
```

Commands of the optimization work (all exit 0 unless stated; the full list
with results is in [optimization-acceptance.md](optimization-acceptance.md)):

```text
modelsync-research benchmark run --cases all                        350 runs; per-arm table identical to the pre-change baseline
modelsync-research benchmark run --cases all --methods <15 arms>    800 runs, all merged and converged (mock)
modelsync-research benchmark select --cases all|history|history-v2|original
                                                                    selection, context and packing only; no provider
research/results/optimization-v3-offline/run_stress.sh              115 design points × 3 selector families; 5 processes
                                                                    OUT_OF_MEMORY (the V1 selector at 10,000 elements × 1,000 changes)
modelsync-research benchmark resolve --cases requirements|library   decision strategies on oracle-derived groups; no model
modelsync-research benchmark rescore / replay-resolution <pilot>    canonical scores and resolution replays of the stored sessions
modelsync-research benchmark plan --config research/experiments/optimization-pilot.json
                                                                    54 runs, 62–257 calls, upper bound 3,153,472 tokens; nothing sent
```

`modelsync-exploration` = `dotnet run --project src/ModelSync.Exploration --`.
The test lines were re-run on the change that added the live-run page,
the exploration lines on the change that made the explorer breadth-first; the benchmark, import and coverage lines are those of
the repository-audit phase and were not re-run for it (that code is
unchanged).

The ModelSet sweep was run twice independently (once by its author session,
once after the merge); manifest, construct table and error log are
byte-identical and the per-file table is identical apart from timing columns.

All benchmark runs used the **mock provider**. The exit code 1 of the
original cases at the default cap is the tool reporting that five runs did
not merge; it is a result, not an error.

Not run: any live model call; the `reference-original` arm; the kit's own
Python unit tests (ported to C# earlier); BenchmarkDotNet suites (unchanged).

Frontend: checked in a headless browser. The editor was driven through
three scripted sessions, starting from an empty server — two workspaces created, a type and an
instance added by hand, an invalid value refused, properties of every kind,
conflicts made by hand and from recipes, commit, update with either winner,
convergence of both panes, and creating, discarding and deleting a third
workspace — without a script error. The live-run page was driven with a rehearsal (a
placeholder key saved and not shown, start blocked until planned and
confirmed, mock run to completion, session opened and reloaded); no live call
was made. All ten pages load; on the state-space page all four scenarios were
run at their default depth with *Run all checks* and a conflicted state was
selected; on the operation-tree page the head markers sit on their nodes.
The interactive flows of the other pages (merge workbench, pipeline lab)
were not walked through again.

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
- **Corpus** (`ModelSync.Research.Corpus`): zip/directory ingestion with
  manifest and identity check, C# Ecore XMI reader, declared Ecore profile,
  metamodel-as-model import, independent fidelity check, seeded instance
  construction and native edit/replay, sweep runner with resume.
- **Structural validator** for the UML class-model profile (host side,
  report-only, seven checks evaluated, three named as not evaluated).
- **State-space evaluation**: breadth-first explorer (complete within its
  depth bound, tested against a brute-force enumeration) and oracle library
  (`ModelSync.Exploration`: eleven invariants per state, both winner
  strategies, tombstone-exact comparison), four scenarios, CLI `--check` with verdict files, server
  endpoints `/api/exploration/*` and the frontend page *State space* (walk
  through states, inspect every replica, run the oracle on one state or all).
- **Workspace editor**: frontend page *Editor* with its endpoints (workspace
  create / reset / delete, the workspace as editable structure, operations)
  and twelve conflict recipes whose declared outcome is tested against the
  detector; one additive core member, `ModelService.RemoveWorkspace`.
- **Live runs from the frontend**: page *Live runs* with `/api/live/*`
  (connection with a memory-only key, offline plan, start with both budgets
  and a confirmation, progress, cancel, sessions, resume, mock rehearsal).
  Three services: Anthropic, OpenAI, Azure OpenAI (D32). Exercised with the
  mock provider and, for OpenAI, a stub transport only — **no live path has
  ever been executed**.
- CLI `modelsync-research`; server endpoints `/api/research/*`; web frontend.
- Optimization work (opt-in, the first study unchanged):
  canonical findings and rescoring; call accounting by phase and component;
  `ProfileRepair`, the strict profile gate and resolution replay;
  `BundleView` (bundles and effects) with nine new arms;
  `HybridSelector` with lexical retrieval, a selection trace and local tasks;
  `CompactContextBuilder` (protocol `analysis/2`), packing, `EvidenceAnalyzer`
  with conflicting / supporting / uncertain evidence and optional refinement;
  `GlobalDiscovery` and the bounded retrieval loop;
  decision protocol 2, executable requirements, `StrategyProvider` and
  `ResolutionStudy`; `HistoryCasesV2`, `TracePredicates`, `StressGenerator`,
  `RequirementCases`; `SelectionStudy` and a planner that covers the new stages;
  version-2 contracts in `research/contracts-v2/`, a category-only lexicon;
  the new arms and settings on the live-run page.

## Decisions and prerequisites that are the owner's

| Item | Kind | What is needed |
|---|---|---|
| Optimization pilot | **approval** | Provider, model, effort and the budget in `research/experiments/optimization-pilot.json` (9 development cases, 5 arms; at most 257 calls, upper bound 3.2 M tokens; hard limit in the file 330 calls / 4.5 M tokens). Prepared and rehearsed on the mock; not run. |
| Main treatment | **decision** | Whether the strict gate with repair, decision protocol 2 and the category-only lexicon become the treatment of a final study or stay ablations; whether `hybrid-selection/1` is frozen as it is. |
| Held-out cases | **decision** | Everything so far is development data. A final study needs cases that no weight, prompt or rule was chosen on. |
| First pilot configuration | approval | `research/experiments/pilot/` (ceiling: 332 calls, 1.6 M tokens) is still prepared and not run; the owner's own pilot used different settings. |
| Published lexicon in the controlled arms | **decision** | The six arms use a placeholder lexicon. The published one sits in a repository without a licence; using it means loading it from the local checkout at run time (as `reference-original` does) or obtaining permission. |
| Running `reference-original` | **decision** | Sends the published instructions and lexicon to a provider. On any model but `gpt-4o-2024-11-20` it reproduces input and protocol only. |
| Licence of the MODELS 2025 repository | **external** | None found. Until clarified, nothing derived from its files beyond hashes, counts and findings is published here. |
| Arachne case studies | external | Not acquired; no revision pinned. |

## Open technical items

| Item | Status |
|---|---|
| `operation-guided-global`, `operation-guided-adaptive` | implemented and tested with scripted providers; never run against a model. On the original cases the hybrid arm covers the OV2 conflict V1 misses (19/19 against 18/19, selection only). |
| Over-budget candidates | the hybrid selector builds local tasks that stayed within budget at every stress point; the V1 arms still end as `CONTEXT_LIMIT` there, and V1 runs out of memory at 10,000 elements × 1,000 changes (D45). |
| Size-aware choice of arm | not implemented. Where everything fits one request `changed-compact` is the smallest arm; the typed selector is larger than `changed-only` when many changes sit in a small model. |
| Incremental selection | V1: only the candidate join is incremental. Hybrid selector: batch only (Phase F not built). |
| Joint assignments over coupled native conflicts | not implemented; a group is decided all-LEFT or all-RIGHT. |
| Structural validation as a gate | opt-in (`--profile-gate strict`, D35); the default still reports only (D22). |
| Orphans after a decision | repaired by `--repair dependency-aware` where the decision explains them; otherwise reported. |
| Exact tokenizer, embeddings | not implemented; token figures are characters / 4. |
| Preservation assertion `ELEMENT_ALIVE` does not notice detachment | known; the structural validator covers it. |
| Cost estimation, concurrency, cache-token accounting | not implemented. |
| Restoring removed list items | native limitation; `UNSUPPORTED`. |
| Ordered-set and bag semantics | native limitation: 50,744 ordered-set and 348 bag features in ModelSet; a native kind is a core design decision for the owner. |
| EMF cross-check of the C# Ecore reader | not done; needs a Java/EMF environment. "Loaded" means none of the implemented load errors, not "EMF accepts it". |
| Concurrent edits and merges on imported metamodels | not done; the sweep exercises single-branch edit and replay. |
| Constraint (OCL / invariant) evaluation on ModelSet | not done; outside the declared profile. |
| Frontend research pages | they show the synthetic cases only; the original cases are run from the CLI. |
| Editor | no authentication or workspace ownership; no live refresh; a connected SDK client is not told that its workspace was removed or reset. |
| State space beyond the bounds | two private workspaces, one element, lists of at most three items, depth 4–7 depending on the scenario. Larger configurations are sampled by the randomized tests, not enumerated. |

## Claims this repository supports

- The pipeline runs end to end on the real native engine; decisions are
  executed as native operations through an atomic, head-pinned transaction;
  original histories are retained; replicas converge after synchronization.
- Within the explored bounds (two private workspaces, one element, depth 4–7),
  every reachable state converges under both winner strategies, tombstones
  included, and satisfies the other ten invariants of the oracle.
- The selector, decision gate and scorer behave like the kit's reference on
  the kit's fixtures.
- The ten published MODELS 2025 cases can be imported into native histories
  with every record accounted for, zero contradictions against their base
  models, and a native replay that equals the graph-level reconstruction.
- On the synthetic cases and on the original cases, candidate coverage per
  arm is as documented in [evaluation-protocol.md](evaluation-protocol.md).
- The published method's input preparation is reproduced byte for byte
  against an independent re-statement of its helper functions.
- The native representation can store and replay 5,472 of the 5,475 ModelSet
  Ecore metamodels as data, and build and edit instances for 93.8 % of their
  concrete classes (113,128 of 120,584).

## Claims it does not support

- Convergence beyond the explored bounds as a proven property. The
  exploration is complete within its bound, not complete; nothing here is a
  proof.
- Anything general about LLM detection, classification or decision quality.
  The only model results are the owner's pilot: one model, one repetition, 23
  development cases, a lexicon whose descriptions contain the scenarios of five
  of the six families (`research/lexicon/README.md`). It is development
  evidence.
- Anything about the detection or decision quality of the optimization arms.
  None of them has been run against a model; their figures are token estimates,
  candidate coverage and mock mechanics.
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
- That a ModelSync workspace keeps a model valid against an Ecore metamodel:
  the core enforces none of the declared bounds, types, containment or
  opposites, and has no ordered-set or bag kind.
- Anything comparable to Arachne's generation and compilation figures.
- The paper's hypotheses H1–H3. The owner's pilot is development evidence on
  development cases, not an evaluation; no held-out evaluation has taken place.

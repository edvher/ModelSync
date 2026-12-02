# Repository delta report — phase 3

What the repository-audit specification asked for, what was done about it,
where it lives, how it was checked, what the checks returned, and what is
still open. Baseline: commit `f68cadfe176e8111e42ad23e66f08a7544ea4be6`
(research kit v2 implemented; 384 tests; synthetic cases only; no upstream
source acquired).

This report covers both delta specifications (repository audit and
ModelSet). It describes the state at the end of that phase; what was changed
afterwards is listed in section 10. No model was called in this phase. Every number below comes from a command
listed in section 3, run with the mock provider or with no provider.

## 1. Baseline, re-run before any change

| Command | Result |
|---|---|
| `dotnet build` | 0 errors |
| `dotnet test` | 384 passed |
| `modelsync-research smoke` | 36/36, exit 0 |
| `modelsync-research benchmark run --cases all` | 350 runs, 350 merged, 350 converged |

One of the 384 tests (`EndToEndServerTests.PublicSubscription_StreamsCommittedOperations`)
failed intermittently under load: it committed before its live-only
subscription was registered. The race was in the test, not in the server;
the test now waits for the registration (section 5).

## 2. Requirements and their status

Status values: **done**, **partly**, **not done**. Paths are under
`src/ModelSync.Research/` unless stated; tests under `tests/ModelSync.Tests/`.

### P0 — reproduce the published benchmark inputs (§2)

| Requirement | Status | Where | Checked by |
|---|---|---|---|
| Acquire the published repository, pin the exact commit | done | `research/sources.lock.json` — commit `527e9b97…a9ea3d` (the specification called this value a tree hash; it is the HEAD **commit**, tree `05e85296…`) | `sources verify` |
| Explicit `original` dataset loader next to the synthetic library | done | `Original/OriginalCaseLibrary.cs`; selectors `original`, `original-isolated`, `original-combined` | `OriginalCaseImportTests`, `PublishedCasesTests` |
| All ten cases attempted; each exact or an explicit failure | done — 10/10 imported, 4 `CONVERTED`, 6 `CONVERTED_WITH_LOSS`, 0 `PARTIAL`, 0 `FAILED` | `research/original/manifest.json`, `conversion-report.md` | `AllTenCases_ImportExactlyAsTheCommittedManifestSays` |
| Provenance, commit, per-file SHA-256, factors, conversion status per case | done | case factors; manifest | same |
| New provenance label for source-derived reconstruction | done — `SOURCE_RECONSTRUCTED` | `Evaluation/Cases.cs` | `ACase_ReplaysNatively_…` |
| Narrow, loss-aware EA-XMI + LemonTree adapter; GUID matching; safe XML | done | `Original/EaXmiReader.cs`, `LemonTreeDiffReader.cs`, `DiffInterpreter.cs` | `OriginalAdapterTests` (13 tests), `ExternalEntities_AreNeverProcessed` |
| Enumerate actual tags and states before interpreting | done — vocabulary listed in [original-cases.md](original-cases.md); every record is interpreted, excluded by a named rule, reported as loss, or unresolved | `DiffInterpreter.cs` | conversion report: 0 unresolved |
| Reconstruct branch-end graphs and compare with replayed native histories | done — 20/20 branches equal | `Original/UmlNativeEncoder.cs`, `OriginalCaseLibrary.Import` | `EveryCase_IsImported_RoundTrips_…` |
| Golden tests | done | committed manifest compared with a fresh import | `PublishedCasesTests` (skipped without a checkout) |
| Never fill a failed original case with a synthetic analogue | done | failed imports yield no case; runner refuses mixed provenance | `AFailedImport_IsReportedAsFailed_…`, `SyntheticAndSourceDerivedCases_AreNeverRunInOneExperiment` |
| Do not publish copies of unlicensed files | done | nothing from the source is committed (D16) | review of the diff |
| Source-lock verification by recomputed SHA-256; statuses; non-zero exit | done | `Sources/SourceLock.cs`; CLI `sources verify`, `sources pin` | `SourceLockTests` (tampering, missing, six traversal forms, link escape, wrong revision, unknown licence) |
| `reference-original`: original preprocessing, instructions, lexicon, response format | **partly** — prompt construction and published-response parsing done and cross-checked; **the arm has not been run** | `Original/ReferenceOriginal.cs`, `OriginalReport.cs` | `ReferenceOriginalTests`; byte-identity with an independent Python re-statement on all 30 inputs |
| Parse KA / KB / KA,B / C as suggested options; published outputs kept apart | done | `ReferenceOriginal.ClassifyOption`, `ReadPublishedResponses` | `PublishedOptions_AreMappedLexically_…` |

### P0 — evaluation correctness and leakage (§3)

| Requirement | Status | Where | Checked by |
|---|---|---|---|
| Oracle from taxonomy and artifacts, not from published responses | done | `Original/OriginalOracles.cs`; rationale in [original-cases.md](original-cases.md) | oracle counts in the golden tests |
| OV1 syntactic, others semantic; native extras mapped explicitly | done — one `ARTIFACT_OBSERVED` conflict (OV2), two native pseudo conflicts counted apart | same | `EveryCase_…_HasAnAuthoredOracle` |
| Requirements separate from hidden assertions; none invented | done — original cases carry no requirement; outcomes `UNVERIFIED` | same | `ACase_ReplaysNatively_…` |
| Leakage test extended to original cases with labels, paths, hashes | done | – | `NoPrompt_OfAnyArm_ContainsCaseLabelsPathsHashesOrOracleContent` |
| Evidence precision / recall / Jaccard, exact match, stricter sensitivity | done | `Evaluation/Scoring.cs` | `EvidenceScoringTests` |
| Controls for broad and duplicate findings | done | – | `ABroadFinding_…`, `DuplicateFindings_…` |
| Separate raw LLM, native mandatory, native pseudo/automatic, combined | done | `RunRecord`, `MethodSummary` | `ARun_ReportsNativeAnalystAndSemanticOnlyFiguresSeparately` |
| Semantic-only recall; attempted vs served coverage | done | same | same; `EvidenceThatWasSelectedButNeverServed_…` |
| Alternative valid evidence sets, frozen | done — part of the oracle hash | `EvidenceItem.Alternatives`, `CaseBuilder.OrEvidence` | `AnAlternativeEvidenceSet_IsCredited_ButOnlyOnce` |
| Cross-source deduplication of native and analyst reports by canonical evidence | **not done** — both are reported raw and scored one-to-one against the oracle | – | – |
| Structured, versioned case hash (three arrays, full SHA-256, factors, provenance, source hashes); oracle hash separate | done — `ContentHashV2`, `CaseOracle.Hash`; legacy hash kept | `Evaluation/Cases.cs` | `CaseIdentityTests` (branch reassignment, same operation on both branches, factors, pinned literal, legacy continuity) |
| Record code commit, config hash, contract hashes, returned model, effort, seed, repetition, execution order | done | `RunRecord` (`Effort` is null for the mock), manifest | `EveryRecord_CarriesItsIdentities_…` |
| Experiment-wide shared budget; no multiplication loophole | done | `Analysis/Llm.cs` (`SharedBudget`), `ExperimentConfig.ExperimentBudget` | `TheExperimentBudget_CannotBeBypassed_ByAddingCases` |
| Dry-run plan before paid execution | done | `Evaluation/RunStore.cs` (`ExperimentPlanner`); CLI `benchmark plan` | `ThePlan_IsComputedWithoutAnyCall_…` |
| Model identity check | done | `RunRecord.ReturnedModels`, `ModelIdentityConfirmed` | same test as identities |
| Append-only durable records, resume by run id and configuration, statuses | done | `Evaluation/RunStore.cs` | `Records_AreAppended_…`, `ARunThatStartedAndLeftNoRecord_…`, `AResume_IsRefused_…` |
| Cost estimate from owner-supplied pricing; concurrency; cache-token accounting | **not done** | – | – |
| Offline plan and a pilot command/config only | done — **not run** | `research/experiments/pilot/` | plans regenerated by `benchmark plan` |

### P1

| Requirement | Status | Where / why |
|---|---|---|
| §4 History-sensitive cases, reported honestly | **partly** — three history controls (a matched pair with identical end states; a reference round trip). No case was found or built in which a history reveals a final-state conflict that state differences miss. Larger-model factor variation beyond the existing generator: not done | `SyntheticCaseLibrary.History()`; `HistoryControlTests`; `research/results/history-mock-v1` |
| §5.1 `operation-guided-global` | **not done** | needs a new prompt contract and stage; the OV2 miss is the motivating case |
| §5.2 `operation-guided-adaptive` | **not done** | optional in the specification |
| §5.3 Overflow subdivision | **not done** — over-budget contexts stay `CONTEXT_LIMIT` (never truncated); largest context is measured (`maxCallEstimatedInputTokens`) | – |
| §6 Schema-aware validator outside the core | done as a report-only reader (seven checks evaluated, three named as not evaluated; baseline vs introduced) | `Validation/UmlProfileValidator.cs`; `StructuralValidationTests` |
| §6 Resolution safety (gate, mandatory vs semantic, no LLM-authored operations) | unchanged from the baseline; re-verified by the existing tests and on the original cases | – |
| §7 ModelSet on the real C# branch | done — all 5,475 files, four separately reported levels, full denominators (section 7) | `src/ModelSync.Research.Corpus/`; `tests/ModelSync.Tests/Corpus/` (80 tests); [modelset-applicability.md](modelset-applicability.md) |
| §7 Three Olivier et al. case studies | **not done** — source not acquired | `research/sources.lock.json`: `MISSING` |

### P2

| Requirement | Status |
|---|---|
| §8 Genuine incremental selection | **not done**; the claim stays restricted to the incremental candidate join |

## 3. Commands, exit codes, counts, outputs

`CLI` = `dotnet run --project src/ModelSync.Research.Cli --`;
`MODELSYNC_ORIGINAL_CASES` set to a clone at the pinned commit.

| Command | Exit | Result | Output |
|---|---|---|---|
| `dotnet build` | 0 | 0 errors | – |
| `dotnet test` | 0 | 546 passed, 0 failed, 0 skipped (both external inputs present) | – |
| `dotnet test` without the external inputs | 0 | 540 passed, 6 skipped | – |
| `CLI coverage --output research/results/modelset-v0.9.4 --mode full --seed 42 --timeout-ms 60000 --workers 4` | 0 | 5,475 files, about 90 s; repeated independently after the merge with identical outputs | `research/results/modelset-v0.9.4/` |
| `CLI smoke` | 0 | 36/36 | – |
| `CLI sources verify` | 0 | `eisenberg2025` HASH_VERIFIED 52/52, commit matches, licence NONE_FOUND; `modelset` HASH_VERIFIED 2/2; `olivier2026` MISSING (optional) | – |
| `CLI original verify` | 0 | 10 imported, 0 unresolved, 0 contradictions, 10 round trips | – |
| `CLI original manifest` | 0 | – | `research/original/` |
| `CLI original reference --out research/results/reference-original-v1` | 0 | 20 prompts, 16 published responses, arm NOT_RUN | `reference-original.json` |
| `CLI benchmark run --cases all --experiment offline-mock-v2 --out research/results/offline-mock-v2` | 0 | 350 / 350 merged and converged; every figure equals `offline-mock-v1` | summary, manifest, metrics, coverage |
| `CLI benchmark run --cases original --experiment original-mock-v1 --out research/results/original-mock-v1` | **1** | 70 runs: 65 COMPLETE, 5 BLOCKED (`CONTEXT_LIMIT`) | + `runs.jsonl` |
| `CLI benchmark run --cases original --scoped-token-cap 32768 --experiment original-mock-v1-cap32k --out research/results/original-mock-v1-cap32k` | 0 | 70 / 70 merged and converged | + `runs.jsonl` |
| `CLI benchmark run --cases history --experiment history-mock-v1 --out research/results/history-mock-v1` | 0 | 21 / 21 merged and converged | + `runs.jsonl` |
| `CLI benchmark plan …` (two pilot experiments) | 0 | no provider called | `research/experiments/pilot/*/plan.json` |
| `CLI benchmark table research/results/original-mock-v1 …-cap32k …/offline-mock-v2 …/history-mock-v1` | 0 | the table of section 4 | – |

The earlier evidence, `research/results/offline-mock-v1/`, was not modified.
Its two files were referenced by the previous documentation but had never
reached the repository (the directory was covered by `.gitignore`). The
files committed now were produced by the baseline re-run of section 1, with
the unchanged code of commit `f68cadf`, before any change of this phase.

## 4. Paper table

Generated by `benchmark table` from the run records. **Provider: mock**
(analyst flags every candidate and cites everything it was shown; decider
takes LEFT). The detection and outcome columns are therefore properties of
that mock and of candidate selection — not of any model. For a live model
every cell of these columns is **NOT_RUN**; `reference-original` is
**NOT_RUN**.

Columns: *served coverage* — expected conflicts whose evidence was inside a
task the analyst answered; *native detected* — native mandatory conflicts
matching an expected syntactic conflict; *analyst semantic recalled* — from
analyst findings alone; *localization* — share of cited operations that
belong to the matched expectation; *outcomes* — verified by an executable
constraint / unverified (no constraint exists) / abstained / not decided or
not merged; *introduced structural violations* — host-side checks, final
model against base model.

| Experiment | Case group | Cases | Arm | Provider | Complete / runs | Served coverage | Native detected / syntactic expected | Analyst semantic recalled / expected | Localization (op. precision) | Calls | Est. input tokens | Outcomes verified / unverified / abstained / undecided | Preservation held / checked | Introduced structural violations |
|---|---|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| history-mock-v1 | SYNTHETIC_CONTROL | 3 | operations-full | mock | 3 / 3 | 2 / 2 | 0 / 0 | 2 / 2 | 22 % | 6 | 10907 | 0 / 2 / 0 / 0 | 1 / 2 | 0 |
| history-mock-v1 | SYNTHETIC_CONTROL | 3 | state-full | mock | 3 / 3 | 2 / 2 | 0 / 0 | 2 / 2 | 25 % | 4 | 7315 | 0 / 2 / 0 / 0 | 2 / 2 | 0 |
| history-mock-v1 | SYNTHETIC_CONTROL | 3 | changed-only | mock | 3 / 3 | 2 / 2 | 0 / 0 | 2 / 2 | 22 % | 6 | 8628 | 0 / 2 / 0 / 0 | 1 / 2 | 0 |
| history-mock-v1 | SYNTHETIC_CONTROL | 3 | operation-guided | mock | 3 / 3 | 2 / 2 | 0 / 0 | 2 / 2 | 22 % | 6 | 9346 | 0 / 2 / 0 / 0 | 1 / 2 | 0 |
| history-mock-v1 | SYNTHETIC_CONTROL | 3 | state-scoped | mock | 3 / 3 | 2 / 2 | 0 / 0 | 2 / 2 | 25 % | 4 | 6061 | 0 / 2 / 0 / 0 | 2 / 2 | 0 |
| history-mock-v1 | SYNTHETIC_CONTROL | 3 | static-only | mock | 3 / 3 | 0 / 2 | 0 / 0 | 0 / 2 | n/a | 0 | 0 | 0 / 0 / 0 / 2 | 2 / 2 | 0 |
| history-mock-v1 | SYNTHETIC_CONTROL | 3 | deterministic | none | 3 / 3 | n/a | 0 / 0 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 2 | 2 / 2 | 0 |
| offline-mock-v2 | GENERATED_VARIANT | 30 | operations-full | mock | 30 / 30 | 30 / 30 | 5 / 5 | 25 / 25 | 7 % | 60 | 306933 | 10 / 20 / 0 / 0 | 90 / 180 | 0 |
| offline-mock-v2 | GENERATED_VARIANT | 30 | state-full | mock | 30 / 30 | 30 / 30 | 5 / 5 | 25 / 25 | 7 % | 60 | 306117 | 10 / 20 / 0 / 0 | 90 / 180 | 0 |
| offline-mock-v2 | GENERATED_VARIANT | 30 | changed-only | mock | 30 / 30 | 30 / 30 | 5 / 5 | 25 / 25 | 7 % | 60 | 157324 | 10 / 20 / 0 / 0 | 90 / 180 | 0 |
| offline-mock-v2 | GENERATED_VARIANT | 30 | operation-guided | mock | 30 / 30 | 30 / 30 | 5 / 5 | 25 / 25 | 18 % | 60 | 117328 | 10 / 20 / 0 / 0 | 180 / 180 | 0 |
| offline-mock-v2 | GENERATED_VARIANT | 30 | state-scoped | mock | 30 / 30 | 30 / 30 | 5 / 5 | 25 / 25 | 14 % | 60 | 127398 | 10 / 20 / 0 / 0 | 180 / 180 | 60 |
| offline-mock-v2 | GENERATED_VARIANT | 30 | static-only | mock | 30 / 30 | 5 / 30 | 5 / 5 | 0 / 25 | n/a | 20 | 32406 | 0 / 5 / 0 / 25 | 180 / 180 | 10 |
| offline-mock-v2 | GENERATED_VARIANT | 30 | deterministic | none | 30 / 30 | n/a | 5 / 5 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 30 | 180 / 180 | 10 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE | 6 | operations-full | mock | 6 / 6 | 6 / 6 | 1 / 1 | 5 / 5 | 18 % | 12 | 24365 | 2 / 4 / 0 / 0 | 0 / 0 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE | 6 | state-full | mock | 6 / 6 | 6 / 6 | 1 / 1 | 5 / 5 | 18 % | 12 | 24100 | 2 / 4 / 0 / 0 | 0 / 0 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE | 6 | changed-only | mock | 6 / 6 | 6 / 6 | 1 / 1 | 5 / 5 | 18 % | 12 | 19753 | 2 / 4 / 0 / 0 | 0 / 0 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE | 6 | operation-guided | mock | 6 / 6 | 6 / 6 | 1 / 1 | 5 / 5 | 18 % | 12 | 20640 | 2 / 4 / 0 / 0 | 0 / 0 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE | 6 | state-scoped | mock | 6 / 6 | 6 / 6 | 1 / 1 | 5 / 5 | 18 % | 12 | 20377 | 2 / 4 / 0 / 0 | 0 / 0 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE | 6 | static-only | mock | 6 / 6 | 1 / 6 | 1 / 1 | 0 / 5 | n/a | 4 | 5539 | 0 / 1 / 0 / 5 | 0 / 0 | 2 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE | 6 | deterministic | none | 6 / 6 | n/a | 1 / 1 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 6 | 0 / 0 | 2 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE / combined | 4 | operations-full | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 5 % | 8 | 27612 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE / combined | 4 | state-full | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 5 % | 8 | 26319 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE / combined | 4 | changed-only | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 5 % | 8 | 25124 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE / combined | 4 | operation-guided | mock | 4 / 4 | 12 / 12 | 4 / 4 | 6 / 8 | 9 % | 12 | 27542 | 0 / 12 / 0 / 0 | 12 / 12 | 0 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE / combined | 4 | state-scoped | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 6 % | 8 | 22961 | 0 / 12 / 0 / 0 | 12 / 12 | 6 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE / combined | 4 | static-only | mock | 4 / 4 | 4 / 12 | 4 / 4 | 0 / 8 | n/a | 8 | 10889 | 0 / 4 / 0 / 8 | 12 / 12 | 4 |
| offline-mock-v2 | SYNTHETIC_ANALOGUE / combined | 4 | deterministic | none | 4 / 4 | n/a | 4 / 4 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 12 | 12 / 12 | 4 |
| offline-mock-v2 | SYNTHETIC_CONTROL | 10 | operations-full | mock | 10 / 10 | 5 / 5 | 2 / 2 | 3 / 3 | 46 % | 18 | 31780 | 0 / 5 / 0 / 0 | 1 / 3 | 0 |
| offline-mock-v2 | SYNTHETIC_CONTROL | 10 | state-full | mock | 10 / 10 | 5 / 5 | 2 / 2 | 3 / 3 | 46 % | 16 | 27930 | 0 / 5 / 0 / 0 | 2 / 3 | 0 |
| offline-mock-v2 | SYNTHETIC_CONTROL | 10 | changed-only | mock | 10 / 10 | 5 / 5 | 2 / 2 | 3 / 3 | 46 % | 18 | 24047 | 0 / 5 / 0 / 0 | 1 / 3 | 0 |
| offline-mock-v2 | SYNTHETIC_CONTROL | 10 | operation-guided | mock | 10 / 10 | 3 / 5 | 2 / 2 | 1 / 3 | 40 % | 10 | 14242 | 0 / 3 / 0 / 2 | 1 / 3 | 0 |
| offline-mock-v2 | SYNTHETIC_CONTROL | 10 | state-scoped | mock | 10 / 10 | 3 / 5 | 2 / 2 | 1 / 3 | 40 % | 8 | 10935 | 0 / 3 / 0 / 2 | 2 / 3 | 0 |
| offline-mock-v2 | SYNTHETIC_CONTROL | 10 | static-only | mock | 10 / 10 | 2 / 5 | 2 / 2 | 0 / 3 | n/a | 4 | 5200 | 0 / 2 / 0 / 3 | 3 / 3 | 0 |
| offline-mock-v2 | SYNTHETIC_CONTROL | 10 | deterministic | none | 10 / 10 | n/a | 2 / 2 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 5 | 3 / 3 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED | 6 | operations-full | mock | 6 / 6 | 7 / 7 | 2 / 2 | 5 / 5 | 9 % | 12 | 59508 | 0 / 7 / 0 / 0 | 0 / 0 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED | 6 | state-full | mock | 6 / 6 | 7 / 7 | 2 / 2 | 5 / 5 | 9 % | 12 | 61064 | 0 / 7 / 0 / 0 | 0 / 0 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED | 6 | changed-only | mock | 6 / 6 | 7 / 7 | 2 / 2 | 5 / 5 | 9 % | 12 | 35184 | 0 / 7 / 0 / 0 | 0 / 0 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED | 6 | operation-guided | mock | 6 / 6 | 6 / 7 | 2 / 2 | 4 / 5 | 12 % | 12 | 36220 | 0 / 6 / 0 / 1 | 0 / 0 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED | 6 | state-scoped | mock | 6 / 6 | 6 / 7 | 2 / 2 | 4 / 5 | 12 % | 12 | 37558 | 0 / 6 / 0 / 1 | 0 / 0 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED | 6 | static-only | mock | 6 / 6 | 2 / 7 | 2 / 2 | 0 / 5 | n/a | 8 | 15866 | 0 / 2 / 0 / 5 | 0 / 0 | 2 |
| original-mock-v1 | SOURCE_RECONSTRUCTED | 6 | deterministic | none | 6 / 6 | n/a | 2 / 2 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 7 | 0 / 0 | 2 |
| original-mock-v1 | SOURCE_RECONSTRUCTED / combined | 4 | operations-full | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 8 | 58556 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED / combined | 4 | state-full | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 8 | 58263 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED / combined | 4 | changed-only | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 8 | 47954 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED / combined | 4 | operation-guided | mock | 2 / 4 | 4 / 12 | 4 / 4 | 2 / 8 | 6 % | 8 | 25102 | 0 / 4 / 0 / 8 | 3 / 6 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED / combined | 4 | state-scoped | mock | 1 / 4 | 2 / 12 | 4 / 4 | 1 / 8 | 7 % | 5 | 11192 | 0 / 2 / 0 / 10 | 1 / 2 | 0 |
| original-mock-v1 | SOURCE_RECONSTRUCTED / combined | 4 | static-only | mock | 4 / 4 | 4 / 12 | 4 / 4 | 0 / 8 | n/a | 8 | 16147 | 0 / 4 / 0 / 8 | 12 / 12 | 4 |
| original-mock-v1 | SOURCE_RECONSTRUCTED / combined | 4 | deterministic | none | 4 / 4 | n/a | 4 / 4 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 12 | 12 / 12 | 4 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED | 6 | operations-full | mock | 6 / 6 | 7 / 7 | 2 / 2 | 5 / 5 | 9 % | 12 | 59508 | 0 / 7 / 0 / 0 | 0 / 0 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED | 6 | state-full | mock | 6 / 6 | 7 / 7 | 2 / 2 | 5 / 5 | 9 % | 12 | 61064 | 0 / 7 / 0 / 0 | 0 / 0 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED | 6 | changed-only | mock | 6 / 6 | 7 / 7 | 2 / 2 | 5 / 5 | 9 % | 12 | 35184 | 0 / 7 / 0 / 0 | 0 / 0 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED | 6 | operation-guided | mock | 6 / 6 | 6 / 7 | 2 / 2 | 4 / 5 | 12 % | 12 | 36220 | 0 / 6 / 0 / 1 | 0 / 0 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED | 6 | state-scoped | mock | 6 / 6 | 6 / 7 | 2 / 2 | 4 / 5 | 12 % | 12 | 37558 | 0 / 6 / 0 / 1 | 0 / 0 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED | 6 | static-only | mock | 6 / 6 | 2 / 7 | 2 / 2 | 0 / 5 | n/a | 8 | 15866 | 0 / 2 / 0 / 5 | 0 / 0 | 2 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED | 6 | deterministic | none | 6 / 6 | n/a | 2 / 2 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 7 | 0 / 0 | 2 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED / combined | 4 | operations-full | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 8 | 58556 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED / combined | 4 | state-full | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 8 | 58263 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED / combined | 4 | changed-only | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 8 | 47954 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED / combined | 4 | operation-guided | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 10 | 56595 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED / combined | 4 | state-scoped | mock | 4 / 4 | 12 / 12 | 4 / 4 | 4 / 8 | 3 % | 8 | 53488 | 0 / 12 / 0 / 0 | 6 / 12 | 0 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED / combined | 4 | static-only | mock | 4 / 4 | 4 / 12 | 4 / 4 | 0 / 8 | n/a | 8 | 16147 | 0 / 4 / 0 / 8 | 12 / 12 | 4 |
| original-mock-v1-cap32k | SOURCE_RECONSTRUCTED / combined | 4 | deterministic | none | 4 / 4 | n/a | 4 / 4 | n/a | n/a | 0 | 0 | 0 / 0 / 0 / 12 | 12 / 12 | 4 |

What the table supports, and what it does not:

- **Original cases.** Full-context arms see everything (19/19). The scoped
  arms need a cap above the default on the combined cases; with 32k they
  serve 18/19, missing the OV2 conflict whose evidence the conversion could
  not connect. `state-scoped` equals `operation-guided`. Estimated input of
  `operation-guided` is 61 % of `operations-full` on the isolated cases and
  97 % on the combined ones: on a 31-node model there is little to leave out.
- **Semantic outcomes on the original cases are all UNVERIFIED**, by design:
  the source provides neither requirements nor a preferred resolution.
- **Synthetic and generated cases**: unchanged from the first archived run.
- **History controls**: no arm gains coverage from histories; the
  operation-based arms pay for a round trip with a false candidate.
- **Structural column**: the native fixed policy and `static-only` leave
  orphaned or doubly-owned elements; `state-scoped` compensation leaves
  orphans on the synthetic and generated sets; arms that execute a plan for
  the conflict introduce none on the original cases.
- **Not supported**: any statement about model quality, any reproduction of
  the published results, any claim that histories beat state differences,
  any billed-token figure.

Published responses (not rerun; element-level rule; see
[original-cases.md](original-cases.md)): matched / expected — OV1 1/1,
OV2 1/2, OV3 1/1, OV4 1/1, V1 1/1, V2 1/1 (plain) and 0/1 (primed),
OV1-OV3 2/2 at both noise levels, OV1-OV3-OV4-V2 1/4 at both noise levels.

## 5. Verified deficiencies that were corrected

| Deficiency | Correction |
|---|---|
| `sources verify` only tested that fields were present | recomputes SHA-256 and the commit from the local copy; path-safe |
| Case hash concatenated the three histories and ignored factors and provenance | `ContentHashV2`; the old hash is kept and labelled legacy |
| Budget was per run only | experiment-wide `SharedBudget`, carried across resumed sessions |
| Results were collected in memory and written at the end; a re-run replaced the files | append-only session with journal, resume and identity check |
| A superset finding counted as much as an exact one, with nothing reported next to it | exact variant, localization, alternatives |
| Run records did not distinguish execution from merge status | `Execution`: COMPLETE / BLOCKED / FAILED / NOT_RUN_BUDGET / INTERRUPTED |
| Host-side structural validation was limited to dangling references | UML-profile validator (report-only) |
| Containment vocabulary lacked generalizations as owned elements; configuration hash did not cover the vocabulary | `ownedGeneralizations` added; vocabulary hashed |
| A server test raced its own subscription | test waits for the registration (`OperationHub.SubscriberCount`) |

## 6. Known limitations

- The import is verified by round trip and by the change reports' own old
  values. The authors' modified models are not published, so equality with
  them cannot be shown.
- Operation order within a reconstructed branch is the adapter's.
- OV2's association-class link, stereotypes and one alias change are outside
  the projection (reported, `CONVERTED_WITH_LOSS`).
- The oracle's element requirement for OV2 (both new classes) is strict; it
  was fixed before looking at how published responses score and was not
  changed afterwards.
- The six controlled arms use the placeholder lexicon.
- Token figures are character-based estimates.
- The validator checks a subset and gates nothing.
- The reference port was cross-checked with Python 3.11; upstream pins 3.9.
- The frontend was not extended to the original cases or the new metrics.

## 7. ModelSet (first delta specification)

Method, declared profile, all tables and limits:
[modelset-applicability.md](modelset-applicability.md). Offline,
deterministic, no model involved. Denominator everywhere: 5,475 files.

| | Files |
|---|---:|
| Raw `.ecore` files in the archive = `models JOIN metadata` rows (0 id mismatches) | 5,475 |
| Well-formed XML | 5,474 |
| Loaded as Ecore without a load error (C# reader, not EMF) | 5,472 |
| Imported as a native model, replay equal, independent fidelity check passed | 5,472 |
| All references resolved offline | 5,026 (446 partial) |
| Instances built for every concrete class | 4,878 (395 partial, 151 not feasible, 1 unsupported, 47 not applicable) |
| Native edit and replay passed | 5,273 of 5,273 attempted |
| Declared-profile supported (ordered sets held in lists) | 5,026 |
| Declared-profile exact | 592 |
| **Strict whole-file exact** | **491** |
| Strict whole-file exact including runtime enforcement | 85 |
| Timeouts / exceptions | 0 / 0 |

Of 66,962 multi-valued features, 50,744 (75.8 %) are ordered sets — no
native kind, held in a list, APPROXIMATED; 12,963 are sets (EXACT), 2,907
lists (EXACT), 348 bags (UNSUPPORTED). Runtime enforcement is EXACT for 914
of 235,733 features: the core enforces no bound, type, containment or
opposite, and the sweep shows it accepting 17,307 of 17,307 duplicate inserts
into ordered-unique features and 82,893 unsets of required features.

The file named in the specification
(`…/com.kaleidoscope.core.aux.simpletree/model/SimpleTree.ecore`) is rejected
by the .NET XML parser as well (`'xsi' is an undeclared prefix`); it is
recorded as `xml_parsed` FAILED with later stages NOT_RUN, counted in every
denominator, and neither repaired nor dropped. The two load failures are
files that write content under derived features.

Arachne's published figures for the same corpus (5,475 files, 2,699 parsed,
2,376 generated and compiled) are theirs. Only the corpus size is a
comparable row: Arachne generates and compiles a typed implementation per
language; ModelSync loads a metamodel into one untyped runtime that enforces
nothing. No superiority claim follows, and if one ModelSync number is ever
placed next to a code-generation result it is 491, not 5,472.

Not done for ModelSet: cross-check of the reader against EMF; constraint
evaluation; a repaired-file sensitivity run; concurrent edits or merges on
imported metamodels; a per-model licence review. The 81 MB per-feature detail
table is regenerable (`--feature-detail`) and not committed.

## 8. Decisions and prerequisites that need the owner

1. **Live pilot**: approve model, effort and budget
   (`research/experiments/pilot/`; ceiling 332 calls / 1.6 M tokens), or change them.
2. **Published lexicon** in the controlled arms: load it from the local
   checkout at run time, obtain permission, or keep the placeholder.
3. **`reference-original`**: whether to run it at all on a model other than
   the published snapshot (it would reproduce input and protocol only).
4. **Licence** of the MODELS 2025 repository: ask the authors; until then
   nothing of its content is published here.
5. **Arachne case studies**: provide or approve a source and revision.

## 9. Rerun

```bash
git clone https://github.com/jku-win-se/llm-model-conflict-analysis /path/outside/this/repo
export MODELSYNC_ORIGINAL_CASES=/path/outside/this/repo
export MODELSYNC_MODELSET_DIR=/path/to/dir          # modelset.zip and modelset-dataset-0.9.4.zip
dotnet build && dotnet test
CLI="dotnet run --project src/ModelSync.Research.Cli --"
$CLI coverage --output /tmp/out/modelset --mode full --seed 42          # ~90 s
$CLI sources verify && $CLI smoke && $CLI original verify --verbose
$CLI original manifest                      # must leave research/original/ unchanged
$CLI benchmark run --cases all      --experiment offline-mock-v2          --out /tmp/out/offline-mock-v2
$CLI benchmark run --cases original --experiment original-mock-v1         --out /tmp/out/original-mock-v1          # exit 1: 5 BLOCKED
$CLI benchmark run --cases original --experiment original-mock-v1-cap32k  --scoped-token-cap 32768 --out /tmp/out/original-mock-v1-cap32k
$CLI benchmark run --cases history  --experiment history-mock-v1          --out /tmp/out/history-mock-v1
$CLI benchmark table /tmp/out/original-mock-v1 /tmp/out/original-mock-v1-cap32k /tmp/out/offline-mock-v2 /tmp/out/history-mock-v1
```

Result directories are sessions: use fresh ones, or `--resume`.

## 10. After this report

Changes made after the phase this report describes. Sections 1–9 are left as
they were written; the test counts in section 3 are those of that phase.

| Change | Where | Check |
|---|---|---|
| Head markers of the operation-tree page were drawn two nodes away from the head they name; head names at the right edge were cut off | `src/ModelSync.Server/wwwroot/app.js` | screenshot of the seeded demo in a headless browser |
| State-space oracle as a library: eleven invariants, both winner strategies, tombstone-exact comparison; a `lifecycle` scenario; `--check` with verdict files | `src/ModelSync.Exploration/` | `StateSpaceOracleLibraryTests` |
| Frontend page *State space* and `/api/exploration/*` | `src/ModelSync.Server/Services/ExplorationEndpoints.cs`, `wwwroot/exploration.js` | `TheServer_ServesTheGraph_AState_AndTheVerdicts`; headless browser |
| **Explorer made breadth-first.** The bounded depth-first search could miss states that lie within the bound (D29). Found while collecting figures; default-depth state counts were unaffected, larger depths were not | `StateSpaceExplorer.cs` | `TheExplorer_FindsExactlyTheStatesReachableWithinTheBound` (brute force), `ADeeperBound_OnlyAddsStates_AndACappedSearchSaysSo` |
| Documentation brought up to date; new [state-space-evaluation.md](state-space-evaluation.md) | `docs/`, `README.md`, `AGENTS.md` | – |
| **Workspace editor**: frontend page to create, reset and delete workspaces, edit models and metamodels as native operations, and merge; twelve conflict recipes ([workspace-editor.md](workspace-editor.md)) | `wwwroot/editor.js`, `Services/EditorEndpoints.cs`, `Services/ConflictRecipes.cs` | `WorkspaceEditorTests` (17); a full session in a headless browser |
| **Live runs from the frontend** (owner decision D31): connection, plan, budgets, confirmation, progress, sessions, resume; the server now references the live provider ([live-runs.md](live-runs.md)). Tested with the mock provider only; no live call was made | `wwwroot/live.js`, `Services/LiveRuns.cs`, `Services/LiveEndpoints.cs`, `AnthropicProvider.cs` | `LiveRunPageTests` (6); a rehearsal in a headless browser |
| OpenAI and Azure OpenAI as live providers on that page (D32); stub transport only, never the real API | `OpenAiProvider.cs`, `Services/LiveRuns.cs`, `wwwroot/live.js` | `OpenAiProviderTests` (5) |
| `ModelService.RemoveWorkspace` — the one addition to the core (D30) | `src/ModelSync.Core/WorkspaceRemoval.cs`, `OperationTree.RemoveBranch` | `WorkspaceRemovalTests` (6) |

| Command | Exit | Result |
|---|---|---|
| `dotnet build` | 0 | 0 errors |
| `dotnet test` | 0 | 594 passed, 0 skipped (both external inputs present) |
| `dotnet test` without the external inputs | 0 | 588 passed, 6 skipped |
| `dotnet run --project src/ModelSync.Exploration -- all --out … --check` | 0 | 39 + 352 + 601 + 1,995 states, all pass; none truncated |
| the same per scenario with `--depth 7 / 6 / 7 / 4` | 0 | 285 + 2,129 + 1,532 + 13,749 states, all pass; none truncated |

Nothing in the research pipeline or in an archived result set was changed by
these, and `ModelSync.Core` only gained the additive workspace removal. The verdict files are a new result set,
`research/results/state-space-v1/`.

## Addendum — later work

This report records the repository-audit phase and is kept as it was written;
its test counts and commands are those of that phase. The work that followed
the owner's first live pilot (third delta specification: scoring, resolution
hardening, compact representation, a second selector, cost-aware requests,
requirement-guided decisions, new fixtures) has its own record:
[optimization-v3.md](optimization-v3.md) and
[optimization-acceptance.md](optimization-acceptance.md). The suite now has 723
tests.

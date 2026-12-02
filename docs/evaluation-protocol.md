# Evaluation protocol

How the benchmark is built, run and scored — and what the numbers in this
repository do and do not mean.

> **Status of the evidence.** Everything measured here was produced offline
> with the mock provider — on self-authored synthetic cases and, since the
> repository-audit phase, on the ten published MODELS 2025 cases imported as
> reconstructed histories (never in one experiment with the synthetic ones).
> It verifies that the pipeline works on the real native engine and measures
> candidate selection. It says nothing about LLM detection or decision
> quality, and it does not test the paper's hypotheses. No live model call
> has been made.
>
> Convergence of the native engine itself is a separate evaluation without
> any provider: [state-space-evaluation.md](state-space-evaluation.md).

Code: `src/ModelSync.Research/Evaluation/`.

## Cases

A case (`BenchmarkCase`) is a base history plus two concurrent branch
histories as native operations, with requirements both sides were given. Its
oracle (`CaseOracle`) is a separate object, authored by hand next to the case
and read only by the scorer.

| Set | Cases | Provenance label |
|---|---|---|
| Six isolated families | `ov1`, `ov2`, `ov3`, `ov4`, `v1`, `v2` | `SYNTHETIC_ANALOGUE` |
| Four combined conditions | `combined-{2c,4c}-{2n,4n}` (OV1+OV3, or OV1+OV3+OV4+V2, with 2 or 4 unrelated additions) | `SYNTHETIC_ANALOGUE` |
| Controls | benign shared owner, disjoint, hub-only, one-sided, disconnected alias, dependency distance 1 and 2, no-net-effect history, rename/rename, competing list inserts | `SYNTHETIC_CONTROL` |
| Generated matrix | 6 families × 5 noise levels per seed (30 variants) | `GENERATED_VARIANT` |

The `OV*`/`V*` cases are **analogues**, written from the paraphrased scenario
descriptions in the paper proposal on a self-designed Car Power Window class
model. They are not the upstream artifacts and may differ from them in every
detail. `research/sources.lock.json` records that no upstream source is
pinned; `modelsync-research sources verify` exits non-zero until that changes.

What each analogue plants:

| Case | Left | Right | Native result | Expected conflict | Verifiable outcome |
|---|---|---|---|---|---|
| `ov1` | delete ElectricHeater | add an attribute to it | delete/modify (mandatory) | syntactic | – (no preference derivable) |
| `ov2` | move `spec` to an association class | move `spec` to a plain class | pseudo conflict only | spec ends up with two owners | `SINGLE_OWNER(spec)` |
| `ov3` | Boolean `isDC` on the motor | `MotorType` enum + typed attribute | none | domain overlap | – |
| `ov4` | `volts`, `amperes` | `powerRating` | none | equivalent domain knowledge | – |
| `v1` | pull `getMaxPower()` up | add `WindowSensor` subtype | none | contract violation | sensor must not inherit the operation |
| `v2` | insert `OperableWindow` | add `Sunroof` under `Window` | none | domain-knowledge violation | – (useful fix lies outside LEFT/RIGHT) |

### Generator

`CaseGenerator.Generate(family, extraElements, extraOperationsPerBranch, seed)`
keeps the planted conflict and its evidence unchanged and varies two factors
independently: unrelated, unedited model elements, and unrelated compatible
concurrent additions. Names come from a fixed vocabulary that cannot collide
with a planted scenario. The same seed yields byte-identical cases (tested).
No model generates or scores anything.

## Arms

| Arm | Representation | Selection |
|---|---|---|
| `state-full` | state differences | everything, whole model |
| `operations-full` | ordered operations | everything, whole model |
| `state-scoped` | state differences | structural joins, no history |
| `static-only` | ordered operations | native conflict seeds only |
| `changed-only` | ordered operations | everything, changed elements only |
| `operation-guided` | ordered operations | native seeds + structural joins (proposed) |
| `deterministic` | – | no model; native `Update` with child-wins |

All LLM arms share the prompts, lexicon, schemas, provider settings and
decision protocol. Comparisons the design supports: operations-full vs
operation-guided (selection), state-full vs operations-full (representation),
state-scoped vs operation-guided (value of recorded history).

Not implemented: the agentic tool-using arm and the global-summary arm.
`reference-original` — the published method's own input preparation and
prompt — is implemented as a separate arm that reads the upstream material
from a local checkout; it has never been run against a provider (see
[original-cases.md](original-cases.md)).

## One run

For each case × arm × repetition (`BenchmarkRunner`):

1. Materialize the case on a fresh `ModelService`: the base is committed, both
   sides edit their own workspace, the right side commits.
2. Run the pipeline on the left workspace (freeze → … → publish).
3. If published: left commits, right updates; hash all three models.
4. Score against the oracle. This is the first time the oracle is read.

Execution order is shuffled by the seed; every run gets a fresh provider (no
cross-case memory). A run that fails or blocks is a record like any other.

## Metrics and denominators

| Metric | Definition | Denominator |
|---|---|---|
| Candidate coverage | expected conflicts whose left evidence, right evidence and elements are all inside **one serialized, in-budget** task | all expected conflicts of all runs of the arm |
| Detection TP/FP/FN | maximum-cardinality one-to-one matching of observations to expected conflicts; an observation matches when kinds agree and its evidence contains the expected evidence | precision: all observations; recall: all expected conflicts |
| Class-aware detection | as above, lexicon type must also match | same |
| `DetectionLlm` / `DetectionNative` / `DetectionCombined` | analyst findings only / native conflicts only / both | reported separately, never merged silently |
| FP on negatives | observations in runs whose oracle expects nothing | – (a count) |
| Mandatory decisions | accepted LEFT/RIGHT decisions on mandatory groups | expected mandatory groups (oracle), next to the natively detected count |
| Semantic decisions | executed LEFT/RIGHT, explicit ABSTAIN, errors | semantic groups |
| Outcome verification | per expected conflict exactly one of `VERIFIED_OK`, `VERIFIED_FAILED`, `UNVERIFIED`, `UNRESOLVED` (abstained), `NOT_DECIDED`, `NOT_MERGED` | all expected conflicts |
| Preservation | oracle postconditions of independent changes that hold in the merged model | postconditions of published runs |
| Convergence | equal logical hash of public, left and right after synchronization (history hash reported separately) | published runs |
| Tokens | sum over **all** calls of a run, retries included; estimate and provider-reported usage in separate fields | – |
| Saving | 1 − estimated input(arm) / estimated input(operations-full), paired by case and repetition | paired runs |

Conventions: an undefined ratio is `null`, never 0. Unknown usage is `null`,
never 0. Duplicated reports of one conflict are false positives. A conflict
that was never selected is a false negative. Abstention is valid merge
behaviour and is **not** counted as resolved. Where no executable constraint
exists the outcome is `UNVERIFIED` — no winner is invented.

## Output files

`modelsync-research benchmark run --out DIR` writes:

| File | Content |
|---|---|
| `runs.jsonl` | one `RunRecord` per scenario × arm × repetition |
| `calls.jsonl` | one record per provider call (request hash, prompt hash, schema, usage, error, raw response) |
| `metrics.csv` | one row per run, principal metrics |
| `coverage.csv` | one row per run × expected conflict |
| `summary.json` | per-arm aggregates, rebuilt from run records only |
| `manifest.json` | experiment id, provider mode, seed, methods, budget, hashes of prompts/schemas/lexicon, case list with hashes and provenance |

`benchmark report DIR` rebuilds the summary from `runs.jsonl` alone.

## The archived offline run

`research/results/offline-mock-v1/` holds `summary.json` and `manifest.json`
of this run (the raw files are regenerated by the command below):

```bash
dotnet run --project src/ModelSync.Research.Cli -- benchmark run --cases all \
    --experiment offline-mock-v1 --out research/results/offline-mock-v1
```

50 cases (20 hand-written + 30 generated, seed 42) × 7 arms = 350 runs,
radius 1, mock analyst "flags every candidate", mock decider "prefers LEFT".

| Arm | Merged | Converged | Candidate coverage | Combined recall | Combined precision | Calls | Est. input tokens | Saving vs operations-full |
|---|---|---|---|---|---|---|---|---|
| changed-only | 50/50 | 50 | 53/53 (100.0%) | 92.5% | 80.3% | 98 | 226 248 | 42.1% |
| operation-guided | 50/50 | 50 | 51/53 (96.2%) | 92.5% | 83.1% | 94 | 179 752 | 54.0% |
| operations-full | 50/50 | 50 | 53/53 (100.0%) | 92.5% | 80.3% | 98 | 390 690 | – |
| state-full | 50/50 | 50 | 53/53 (100.0%) | 92.5% | 81.7% | 96 | 384 466 | 1.6% |
| state-scoped | 50/50 | 50 | 51/53 (96.2%) | 88.7% | 83.9% | 88 | 181 671 | 53.5% |
| static-only | 50/50 | 50 | 12/53 (22.6%) | 22.6% | 40.0% | 36 | 54 034 | 86.2% |
| deterministic | 50/50 | 50 | n/a | 22.6% | 100.0% | 0 | 0 | n/a |

How to read this, and how not to:

- **What it does show.** All 350 merges were published through the native
  transaction and all workspaces converged. Coverage behaves as the selection
  rules predict: static seeds reach only the syntactic conflicts; the proposed
  arm misses exactly the two planted locality counterexamples
  (`limit-disconnected-alias`, `dist-dependency-2`); the full arms cover
  everything. On these inputs the scoped arms need about half the estimated
  input of the full arms.
- **What it does not show.** "Recall" and "precision" here are properties of a
  mock that flags every candidate with all its evidence — recall is bounded by
  coverage and by one finding per candidate, precision by how many candidates
  are benign. They are not model performance. Token figures are
  character-based estimates, not billed usage.
- **State-scoped equals operation-guided in coverage on these cases.** The
  synthetic cases contain no planted conflict that only a recorded history
  reveals (the one no-net-effect case is a negative). On this data the
  benchmark gives no evidence that operation histories beat structural
  slicing of state differences; a claim to that effect needs cases — ideally
  the original ones — where intermediate edits matter.
- **Over-broad findings destroy independent work.** In the full arms the mock
  flags one whole-model task; deciding it LEFT compensates every right-side
  change, including the unrelated additions. The preservation metric records
  that (e.g. 97/195 postconditions held for operations-full against 193/195
  for operation-guided). This is the mock's behaviour made visible, and the
  reason preservation is scored on effects rather than on operation counts.

Radius ablation on the 20 hand-written cases (operation-guided): coverage
20/23 at radius 0, 21/23 at radius 1, 22/23 at radius 2 — the remaining miss
is the disconnected alias, which no radius reaches.

## Additions of the repository-audit phase

The six arms, their prompts and the continuity metrics above are unchanged;
`research/results/offline-mock-v1/` is untouched. A re-run of the same 350
runs with the current code (`offline-mock-v2`) reproduces every figure of the
table above. What was added:

### Case sets and provenance

| Selector | Cases | Provenance | Needs |
|---|---|---|---|
| `all` | 20 hand-written + 30 generated | `SYNTHETIC_ANALOGUE`, `SYNTHETIC_CONTROL`, `GENERATED_VARIANT` | – |
| `history` | 3 history controls | `SYNTHETIC_CONTROL` | – |
| `original`, `original-isolated`, `original-combined` | the 10 / 6 / 4 published cases | `SOURCE_RECONSTRUCTED` | local checkout, see [original-cases.md](original-cases.md) |

Source-reconstructed and synthetic cases are never put into one experiment:
the runner refuses the mix, and every summary names the provenances behind
its numbers. A case that cannot be imported is reported as failed; it is not
replaced by its synthetic analogue.

### Scoring

The containment rule and the one-to-one maximum matching are kept as the
continuity metric. Added, and reported next to it:

- **Alternative evidence sets.** An expected conflict may declare further
  sufficient evidence sets; a finding that contains any one of them is
  credited, once. They are part of the oracle hash and are frozen before a
  model is run.
- **Exact-evidence matching** (`detectionLlmExact`, `detectionCombinedExact`):
  the stricter sensitivity variant — a finding must cite exactly an expected
  evidence set, nothing more.
- **Localization** of matched findings (`localizationLlm`,
  `localizationCombined`): operation precision, recall and Jaccard index,
  micro-averaged from raw counts, and the number of exact matches. Undefined
  when nothing matched.
- **Separate sources.** `detectionLlm` is computed from analyst findings
  alone, `detectionNative` from the native detector alone, `detectionCombined`
  from both. A native detection is never an analyst success. Native conflicts
  are counted as mandatory, automatic and pseudo.
- **Semantic-only recall** (`semanticRecalledLlm` / `semanticRecalledCombined`
  over `semanticExpected`).
- **Three coverage figures.** `coverageAttempted`: evidence inside any
  selected candidate; `coverage`: inside a task whose context fitted;
  `coverageServed`: inside a task the analyst actually answered. A conflict
  that was selected but never served is an end-to-end false negative.
- **Origin of an expectation**: `PUBLISHED_FAMILY`, `ARTIFACT_OBSERVED` or
  `AUTHORED`; artifact-observed expectations are counted separately.
- **Structural checks** of the merged model (host side, report-only, a stated
  subset; see [modelsync-integration.md](modelsync-integration.md)):
  violations the base already had are kept apart from those a merge
  introduced.

With the mock analyst, which cites everything it is shown, the exact variant
and the localization figures are low by construction (for example 1 exact
match in 37 for `operations-full` on the synthetic set, operation precision
8 %). That is the point of having them: an arm cannot look good by being
broad.

### Identities

Every run record carries: the legacy case hash (unchanged, so earlier results
stay comparable), `caseHashV2` — the full SHA-256 of a structured
serialization with base, left and right histories as three distinct arrays,
requirements, provenance and factors (for original cases the factors hold
source revision, per-file source hashes and adapter version) —, the separate
`oracleHash`, the configuration hash, the code commit, seed, repetition,
execution index, requested model and the model identifiers the provider
returned (`modelIdentityConfirmed` is null when nothing was returned and
false on a mismatch). The manifest lists both hashes per case and the
contract hashes of prompts and schemas. Note: the configuration hash now
also covers the containment vocabulary, so it differs from the one recorded
in `offline-mock-v1`.

### Budgets and durable sessions

- `--max-calls` / `--max-tokens` bound **one scenario run**.
- `--experiment-max-calls` / `--experiment-max-tokens` bound **the whole
  experiment**, across cases, arms, repetitions and resumed sessions. A call
  the experiment budget refuses is recorded and never sent; a run that would
  start after the budget is spent is recorded as `NOT_RUN_BUDGET` and stays
  in the denominator.
- `benchmark plan` computes, without any provider call, the candidates, ready
  tasks, context-limit tasks and call and token bounds of an experiment, and
  says whether they fit the budgets.
- `benchmark run` writes an append-only session: `experiment.json` (identity:
  definition hash, case-set hash, provider mode, model), `journal.jsonl`
  (started / finished / interrupted), `runs.jsonl`, `calls.jsonl`. An existing
  session is never overwritten. `--resume` continues it if and only if the
  identity matches; finished runs are taken over, interrupted and
  not-run-for-budget runs are executed again, and their earlier records
  remain in the file. Reports take the last record per run id.
- Execution status per run: `COMPLETE`, `BLOCKED`, `FAILED`,
  `NOT_RUN_BUDGET`, `INTERRUPTED`. The CLI exits non-zero unless every planned
  run was recorded and merged.

Not implemented: cache-token accounting beyond what the provider record
already holds, cost estimation from pricing, and concurrency (runs are
sequential).

### Result sets of this phase

All with the mock provider (flag every candidate, prefer LEFT), seed 42,
radius 1, one repetition, seven arms including the native baseline.

| Directory | Command (after `benchmark run`) | Runs | Outcome | Exit |
|---|---|---|---|---|
| `research/results/offline-mock-v2` | `--cases all` | 350 | 350 merged and converged; all figures equal `offline-mock-v1` | 0 |
| `research/results/original-mock-v1` | `--cases original` | 70 | 65 complete, 5 `BLOCKED` by `CONTEXT_LIMIT` | 1 |
| `research/results/original-mock-v1-cap32k` | `--cases original --scoped-token-cap 32768` | 70 | 70 merged and converged | 0 |
| `research/results/history-mock-v1` | `--cases history` | 21 | 21 merged and converged | 0 |
| `research/results/reference-original-v1` | `original reference --out …` | – | 20 prompts built, 16 published responses parsed; arm `NOT_RUN` | 0 |

Original cases, candidate coverage of 19 expected conflicts (18 published
family + 1 artifact-observed):

| Arm | Default cap (8,192): complete / blocked | covered | Cap 32,768: complete | covered | Est. input tokens (32k) | vs operations-full |
|---|---|---|---|---|---|---|
| operations-full | 10 / 0 | 19 | 10 | 19 | 118 064 | – |
| state-full | 10 / 0 | 19 | 10 | 19 | 119 327 | −1.1 % |
| changed-only | 10 / 0 | 19 | 10 | 19 | 83 138 | 29.6 % |
| operation-guided | 8 / 2 | 10 | 10 | 18 | 92 815 | 21.4 % |
| state-scoped | 7 / 3 | 8 | 10 | 18 | 91 046 | 22.9 % |
| static-only | 10 / 0 | 6 | 10 | 6 | 32 013 | 72.9 % |

Reading: see the findings in [original-cases.md](original-cases.md). In
short — the scoped arms need a larger cap than the default on the combined
cases; with it they miss one conflict whose evidence the conversion could not
connect; the state-based scoped arm does as well as the operation-based one;
and the saving on a 31-node model is about a fifth. The "recall" and
"precision" columns of the summaries remain properties of the mock.

History controls (`history-mock-v1`): on a matched pair with identical
branch-end states and different histories both scoped arms cover the
conflict; the operation-based arm selects more evidence for the history with
a detour. On a reference that one branch redirects and restores, the
operation-based arms build a candidate for a conflict that does not exist
(one false positive each with this mock, and — because the mock decider acts
on it — one of two independent effects lost), while the state-based arms
build none. These cases contain no situation in which a history reveals a
final-state conflict that state differences miss, and none was found.

Structural checks on the synthetic set: the native fixed policy and
`static-only` leave orphaned or doubly-owned elements in 16 of 50 runs each;
`state-scoped` leaves 66 orphaned elements over 24 runs (its compensation
detaches an added element without deleting it, which the `ELEMENT_ALIVE`
preservation assertion counts as preserved); the other arms introduce none.

## Before a real experiment

Frozen in advance, per the kit's protocol. Status after this phase:

1. ~~Acquire and pin the upstream cases, lexicon and prompts~~ — done for the
   MODELS 2025 source (hash-verified, licence: none found); branch end states
   are not published, so the import is verified by round trip and by the
   reports' own old values, and labelled reconstructed.
2. Replace the placeholder lexicon — **open**. The six controlled arms still
   use the placeholder; the published lexicon is read only by
   `reference-original`. Using it in the controlled arms means embedding or
   loading text from a source without a licence: an owner decision.
3. Pilot — **prepared, not run**: `research/experiments/pilot/`. Six isolated
   original cases and the ten synthetic controls, as two experiments, each
   with a per-run and an experiment budget. Purpose: check that the provider
   accepts the response schemas, inspect evidence mapping and real token
   usage. It needs the owner's approval of model and budget.
4. Freeze case list, arms, model, prompt/lexicon hashes, seeds, radius, hub
   rule, caps, budgets, matching rules and alternative evidence sets; then run
   and report every run, failures included, with mock, recorded and live
   results kept apart.

Planned comparisons (unchanged): `operation-guided` vs `operations-full`
(selection effect), `operation-guided` vs `state-scoped` (history effect),
`operations-full` vs `state-full` (representation effect); `static-only` and
`changed-only` as ablations; `reference-original` reported separately as an
external-method comparison with a different prompt and representation.
Pair by case and repetition; report totals and medians over all calls
including retries and decisions, detection-stage and resolution-stage tokens
separately, context-limit runs explicitly, and scenario-level bootstrap
intervals. With ten source cases the study is descriptive; a non-inferiority
margin for recall has to be declared before the final run, not after.

## After the first pilot: additional arms, views and treatments

The owner's first live pilot is archived as development evidence
(`research/results/live-pilot-v1/`). What was added afterwards is described in
[optimization-v3.md](optimization-v3.md); for the protocol it means:

- **Two scores per run.** The raw score is unchanged. The canonical score
  counts each conflict once (`canonical-findings/1`): a native conflict the
  model repeats is a confirmation, not a true positive plus a false positive.
  Report both; never replace one by the other.
- **Nine additional arms**, none of them a default: four that keep the V1
  selector and change the representation, five that use the hybrid selector.
  Comparisons are staged — V1 against compact (representation), compact against
  typed (selection), typed against hybrid (lexical retrieval), hybrid against
  global and adaptive (extra stages), packed against unpacked — with the
  decision contract, the profile treatment, the lexicon and the output caps held
  equal. `state-compact` and `state-scoped-v2` are the matched state arms.
- **Profile treatment is a factor**: report-only (the first study), repair
  without a gate, or the strict gate with repair. Report publication and
  rejection rates next to introduced violations; `PROFILE_REJECTED` is not
  `BLOCKED`.
- **A no-model decision baseline.** Wherever requirement-guided decisions are
  reported, the requirement-aware rule on the same groups and plans is reported
  next to them, with its fallback decisions counted separately.
- **History has two questions**: final-state conflict with history as context,
  and history-sensitive policy conflict. They are separate strata, and for the
  second a state arm receives identical input for both traces.
- **Cost**: calls and estimated input by phase (discovery, analysis, refinement,
  retrieval, resolution), failed and not-sent calls included, estimates apart
  from provider-reported usage.
- **Development and held-out data.** The 23 cases of the pilot, the 50
  development cases, the corrected history set and the requirement cases are
  development data: prompts, weights and rules were written with them in view.
  A final evaluation needs cases designed and hashed before any call and never
  used for tuning. No such set exists yet.
- **What may be claimed now**: the offline figures as estimates, coverage and
  mechanics. Nothing about the detection or decision quality of the new arms.

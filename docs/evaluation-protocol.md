# Evaluation protocol

How the benchmark is built, run and scored — and what the numbers in this
repository do and do not mean.

> **Status of the evidence.** Everything measured here was produced offline
> with the mock provider on self-authored synthetic cases. It verifies that
> the pipeline works on the real native engine and measures candidate
> selection. It says nothing about LLM detection or decision quality, and it
> does not test the paper's hypotheses. No published benchmark case has been
> imported and no live model call has been made.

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

Not implemented: `reference-original` (needs the upstream prompts and data),
the agentic tool-using arm, the global-summary arm.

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

## Before a real experiment

Frozen in advance, per the kit's protocol:

1. Acquire and pin the upstream cases, lexicon and prompts
   (`research/sources.lock.json`); import them with verified branch end states;
   label reconstructed histories as reconstructed.
2. Replace the placeholder lexicon.
3. Pilot on the six isolated cases with an explicit budget; check that the
   provider accepts the response schemas; inspect real token usage.
4. Freeze case list, arms, model, prompt/lexicon hashes, seeds, radius, hub
   rule, budgets and matching rules; then run and report every run, failures
   included, with mock, recorded and live results kept apart.

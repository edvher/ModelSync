# Research extension: operation-guided conflict analysis and resolution

This document describes the extension built for the paper *Operation-Guided
Context Selection for LLM-Assisted Conflict Detection and Resolution in Model
Versioning*. It implements the research kit in
[`research/llm-conflict-management/`](../research/llm-conflict-management/)
(specification, integration contract, prompts, schemas, fixtures) on top of
the existing ModelSync engine, in .NET.

Related documents:

| Document | Content |
|---|---|
| [modelsync-integration.md](modelsync-integration.md) | Contract → code mapping, acceptance criteria → tests |
| [context-selection.md](context-selection.md) | The selection algorithm, footprints, hubs, incremental index, known misses |
| [core-semantics.md](core-semantics.md) | Native operations, their inverses and what compensation can express |
| [evaluation-protocol.md](evaluation-protocol.md) | Cases, arms, metrics and denominators, budgets and sessions, the archived mock runs |
| [original-cases.md](original-cases.md) | The ten published MODELS 2025 cases: adapter, native encoding, oracles, findings, the `reference-original` arm |
| [modelset-applicability.md](modelset-applicability.md) | Ecore applicability of the native representation on ModelSet v0.9.4 |
| [state-space-evaluation.md](state-space-evaluation.md) | Convergence of the native engine on every state of bounded configurations; the frontend's state-space page |
| [repository-delta-report.md](repository-delta-report.md) | Requirement matrix, commands and results of the repository-audit phase |
| [decisions.md](decisions.md) | Design decisions and deviations from the specification |
| [implementation-status.md](implementation-status.md) | What is done, what is blocked, commands that were run |

## What it adds

ModelSync already detects *syntactic* conflicts between two operation
histories and resolves them deterministically with one global strategy. The
extension adds everything around that:

1. **Candidate selection.** Which concurrent changes might interact — even
   when the native detector reports nothing — found from operation footprints
   and the structural neighbourhood of the changed elements.
2. **Context extraction.** One compact, immutable, byte-stable analysis task
   per candidate instead of the whole model.
3. **LLM analysis** behind a provider abstraction (mock / recorded / live),
   with strict host-side validation of every answer.
4. **Controlled resolution.** The host generates LEFT/RIGHT plans from native
   operations; the analyst only picks a plan id (or abstains, where allowed);
   a decision gate checks the choice; one atomic native transaction publishes it.
5. **Evaluation.** Benchmark cases with independent oracles, six comparison
   arms plus a deterministic baseline, an evidence-based scorer, experiment
   budgets, an offline planner, append-only resumable run sessions and reports.
6. **The published benchmark cases.** An adapter that imports the ten MODELS
   2025 cases from a local checkout into native histories (hash-verified
   sources, every change-report record accounted for), hand-authored oracles,
   and a port of the published input preparation (`reference-original`,
   never run). See [original-cases.md](original-cases.md).
7. **A structural validator** for the UML class-model profile: a host-side,
   report-only reader of a final state. The core stays schema-free.
8. **A web frontend** that shows the collaboration state and every artifact of
   the pipeline, plus the state space of the native engine.

Two evaluations stand next to the pipeline and do not involve a model at
all: the Ecore applicability sweep over ModelSet
([modelset-applicability.md](modelset-applicability.md), project
`ModelSync.Research.Corpus`) and the state-space evaluation of the engine
([state-space-evaluation.md](state-space-evaluation.md), project
`ModelSync.Exploration`).

The native engine is not replaced. The operation tree, checkout/update/commit,
`ConflictDetector` and `ConflictResolver` are unchanged; the extension calls
them.

## Architecture

```mermaid
flowchart TD
    subgraph Core["ModelSync.Core (native, unchanged semantics)"]
        MS[ModelService<br/>checkout · apply · update · commit]
        TREE[(OperationTree)]
        DET[ConflictDetector]
        RES[ConflictResolver]
        HOOK["Freeze()<br/>ApplyMergeTransaction()"]
        MS --- TREE
        MS --- DET
        MS --- RES
        MS --- HOOK
    end

    subgraph Research["ModelSync.Research (new, no I/O except provider calls)"]
        FRZ[Freezing<br/>FrozenMerge · aliases · native conflicts]
        SEL[Selection<br/>footprints · graph · hubs · candidates<br/>batch + incremental]
        CTX[Context<br/>immutable payload · budget]
        ANA[Analysis<br/>provider · prompts · lexicon<br/>schema + evidence validation]
        GRP[Resolution: groups<br/>SYNTACTIC · MIXED · SEMANTIC]
        PLN[Resolution: plans<br/>native resolutions + compensation]
        GATE[Decision gate]
        TX[Reconciler<br/>compose · preview · validate]
        EVAL[Evaluation<br/>cases · oracle · scorer · runner · reports]
    end

    subgraph Providers
        MOCK[MockProvider / ScriptedProvider]
        REC[RecordedProvider]
        LIVE["AnthropicProvider<br/>(ModelSync.Research.Live, opt-in)"]
    end

    HOOK -->|read-only snapshot| FRZ --> SEL --> CTX --> ANA
    DET -. native conflicts seed .-> SEL
    ANA --> GRP --> PLN --> GATE --> TX
    RES -. native resolution ops .-> PLN
    TX -->|atomic, pinned heads| HOOK
    ANA <--> MOCK & REC & LIVE
    GATE <--> MOCK & REC & LIVE
    EVAL -. scores after the fact .-> TX

    CLI[modelsync-research CLI] --> EVAL
    WEB[Server + web frontend] --> FRZ
    WEB --> EVAL
```

Dependency rules (enforced by project references):

- `ModelSync.Core` references nothing. It knows no LLM, benchmark or UI code.
- `ModelSync.Research` references only Core. It has no network code; a
  provider is an interface.
- `ModelSync.Research.Live` is the only project that references a model SDK.
  The CLI and the server's live-run page use it; no test calls it.
- `ModelSync.Research.Corpus` references Core (and SQLite) only; nothing in
  the pipeline, the server or a prompt depends on it.
- `ModelSync.Server` references Core, Research, Exploration and Live.
- The oracle of a case is a separate object (`CaseOracle`). Selection,
  context building, analysis and decisions receive the `BenchmarkCase` only.

## The pipeline, step by step

`ResearchPipeline.RunAsync` (in `src/ModelSync.Research/Pipeline/`) is a thin
orchestrator over separately testable steps:

| # | Step | Component | Output |
|---|---|---|---|
| 1 | Freeze | `ModelService.Freeze` → `MergeFreezer` | `FrozenMerge`: base/left/right snapshots, ordered operations with stable aliases (`L-0001`, `R-0001`), native conflicts |
| 2 | Select | `NativeSelector` → `CandidateSelector` | `Candidate[]` with reasons and the elements each join went through |
| 3 | Context | `ContextBuilder` | `ContextTask[]`: canonical JSON payload, hash, token estimate, `READY`/`CONTEXT_LIMIT` |
| 4 | Analyse | `SemanticAnalyzer` + `ILlmProvider` | `AnalysisOutcome[]` with validated `Finding`s |
| 5 | Group | `GroupBuilder` | `DecisionGroup[]` of kind SYNTACTIC, MIXED or SEMANTIC |
| 6 | Plan | `PlanGenerator` → `TransactionComposer` | one LEFT and one RIGHT `ResolutionPlan` per group, previewed |
| 7 | Decide | `Reconciler.DecideAsync` + `DecisionGate` | `DecisionRecord[]` |
| 8 | Compose | `Reconciler.Compose` | `MergeTransaction` (READY / BLOCKED / REJECTED) with a preview hash |
| 9 | Publish | `Reconciler.Apply` → `ModelService.ApplyMergeTransaction` | APPLIED / STALE / ALREADY_APPLIED / BLOCKED |

### LEFT and RIGHT in ModelSync terms

ModelSync is a star: private workspaces merge with the public branch. A frozen
merge is therefore always *one private workspace against the public branch*:

| Contract term | ModelSync | Native strategy |
|---|---|---|
| LEFT | the private workspace being merged (native "child", local) | `ChildWins` |
| RIGHT | the public branch (native "parent", remote) | `ParentWins` |
| base | the branching point (LCA) | – |

Two modellers A and B who both edited concurrently meet like this: B commits
first (a fast-forward), then A merges — A is LEFT, B's committed work is RIGHT.

### Who decides what

| Group kind (assigned by the host) | Admissible decisions | Effect |
|---|---|---|
| SYNTACTIC — only mandatory native conflicts | LEFT, RIGHT | native resolution operations with the chosen strategy |
| MIXED — native conflicts coupled with findings | LEFT, RIGHT | native resolutions plus compensation of the losing side's cited effects |
| SEMANTIC — only findings | LEFT, RIGHT, ABSTAIN | LEFT/RIGHT: compensation. ABSTAIN: zero operations, both effects merged, finding recorded as unresolved |

Outcomes that are *not* decisions and never count as one: malformed answer,
unknown or infeasible plan, stale heads, timeout, refusal, budget exhaustion,
no feasible plan. Under the default research policy they block the merge; the
separately labelled `SkipSemanticOnError` arm lets natively mergeable edits
through and records the affected groups as `NOT_ANALYZED`.

### Where resolution operations come from

Only from the host (`TransactionComposer`):

- **Native resolutions** are produced by the unmodified `ConflictResolver`, in
  the detector's order, exactly as `ModelService.Update` does — but with the
  strategy taken per conflict from its group's decision.
- **Compensation** for a semantic decision: the losing side's cited
  operations and their dependency closure are the rejected effects. A
  counterfactual model is replayed without them, and for every slot they
  touched the difference between actual and counterfactual is expressed as
  ordinary native operations. See [core-semantics.md](core-semantics.md).

History is only ever extended. Nothing is removed from a branch; the losing
operations stay in the history and their effects are undone by appended
operations flagged `IsResolution`.

## Running it

Everything is offline by default.

```bash
# the test-suite (589 tests, no network; 6 are skipped without the external inputs)
dotnet test

# the CLI
alias msr='dotnet run --project src/ModelSync.Research.Cli --'
msr cases                                   # list the built-in synthetic cases
msr inspect ov4 --show-operations
msr detect ov1                              # native conflicts
msr context ov4 --method operation-guided --radius 1 --payload
msr resolve ov4 --decider abstain           # whole pipeline on one case
msr benchmark run --cases all --out results/offline-mock      # a new directory: a run directory is an append-only session
msr benchmark report results/offline-mock
msr benchmark plan --cases controls         # dry run: calls and tokens an experiment would send at most
msr smoke                                   # parity with the kit's reference selector

# the published cases, from a clone outside this repository
export MODELSYNC_ORIGINAL_CASES=/path/to/llm-model-conflict-analysis
msr sources verify                          # recomputes hashes against research/sources.lock.json
msr original verify --verbose               # imports the ten cases, checks the round trip
msr benchmark run --cases original --scoped-token-cap 32768 --out results/original-mock

# the state space of the native engine, with the oracle's verdicts
dotnet run --project src/ModelSync.Exploration -- all --out /tmp/space --check

# the server and web frontend
dotnet run --project src/ModelSync.Server -- --seed-demo
# open http://localhost:5000
```

### Live model calls

Live calls need explicit gates. From the frontend: the *Live runs* page
([live-runs.md](live-runs.md)) — key, both budgets, a plan and a
confirmation. From the CLI — the switch and a budget:

```bash
export ANTHROPIC_API_KEY=...            # never written to any file by this project
msr benchmark run --cases isolated --provider live --live \
    --model claude-opus-5-5 --effort medium \
    --max-calls 40 --max-tokens 400000 \
    --record results/pilot/recording.jsonl --experiment pilot-v1
```

`--record` captures the responses so the run can be replayed offline with
`--provider recorded --recording <file>` (tagged `recorded`). `--max-calls` /
`--max-tokens` bound one scenario run; `--experiment-max-calls` /
`--experiment-max-tokens` bound the whole experiment, and `benchmark plan`
computes the ceiling beforehand without calling anything. A live run needs
the repository owner's approval of model and budget (see `AGENTS.md`); the
prepared pilot is in `research/experiments/pilot/` and has not been run.
**No live call has been made in this repository**; the live provider
compiles against the official SDK and has never been executed.

## The web frontend

Served by `ModelSync.Server` from `src/ModelSync.Server/wwwroot/` — plain
HTML, CSS and ES modules, no build step.

| Page | Shows |
|---|---|
| Overview | workspaces (ahead/behind/state), operation counts, the pipeline in one strip |
| Editor | two workspaces side by side: workspace create / reset / delete, editing of elements, types and all property kinds as native operations, live conflicts between the two, update and commit, conflict recipes ([workspace-editor.md](workspace-editor.md)) |
| Operation tree | the tree as lanes per workspace; resolution operations as diamonds |
| Models | any workspace's model, compared element by element with another; tombstones on demand |
| Conflict awareness | pairwise conflict matrix across all workspaces, before anyone merges |
| Merge workbench | merge a live workspace deciding group by group; confirm a candidate as a semantic conflict; preview and publish through the same gate and transaction the pipeline uses |
| Pipeline lab | one built-in case in a sandbox: interaction graph, candidates, context payloads, findings, groups and plans, transaction, oracle and score, call ledger |
| Benchmark | the offline experiment: coverage and token charts, outcome breakdown, noise scaling, per-arm and per-run tables |
| Live runs | a live experiment from the browser: connection, offline plan, budgets, confirmation, progress, sessions; rehearsal with the mock provider ([live-runs.md](live-runs.md)) |
| State space | the native engine's state space for a bounded scenario: every state with its replicas and tombstones, pending conflicts and next actions; the convergence oracle on one state or on all of them ([state-space-evaluation.md](state-space-evaluation.md)) |

The server uses the mock provider everywhere except on the *Live runs* page,
where a person can start a live experiment; every other research page says
that it is mock.
The research pages work on the built-in synthetic cases; the original cases
are run from the CLI. The state-space page and the editor involve no
provider at all. A merge prepared in the editor can be opened in the merge
workbench (*decide one by one*) to decide it group by group.

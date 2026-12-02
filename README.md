# ModelSync

ModelSync is a collaborative model synchronization server — "Google Docs for
models". Multiple clients work concurrently on models **and metamodels** in
private workspaces and synchronize through a shared public workspace, with
incremental, operation-based conflict detection and deterministic resolution.

The implementation follows the operation-based collaboration approach of the
DesignSpace research line (flexible operation-based infrastructure,
conflict-based change awareness, incremental syntactic conflict detection and
resolution):

- **Everything is an operation.** A workspace can only change through discrete
  CMD operations (create/delete element, set/unset property, add/remove set
  item, put/remove map entry, insert/remove list item). There is no state
  upload — replaying a branch's operations *is* the model.
- **The operation history is a tree.** Every workspace is a branch with a head
  pointer; `P` is the public branch. Checkout starts a branch at the public
  head; update re-attaches the private branch onto the new public head;
  commit fast-forwards the public head. Replaying the path from the root to a
  head reproduces that workspace's model exactly.
- **Domain-agnostic property–value model** (streamlined MOF): elements with
  single-valued, set, map and list properties. Types are ordinary elements
  referenced via `ElementTypeId`, so metamodels synchronize through the same
  operations as models.
- **Lists synchronize incrementally** through stable item ids and anchor-based
  inserts (`insert item X after item Y`). Removals tombstone the node so that
  concurrent anchors stay executable and every replica converges. Re-executing
  an insert *moves* the item, which is what makes resolution deterministic.
- **Conflicts are detected between concurrent operation sequences** (the two
  deltas below the branching point, found via LCA) in O(n+m) using
  per-property-type keys, classified REAL vs PSEUDO and MMC/DMC/MDC/DDC with
  Ignore/Choose/Merge policies.
- **Resolutions are operations too.** Every non-commutative conflict yields a
  resolution operation appended to the updating branch (winner re-execution,
  delete-inversion into a resurrecting create, list re-anchoring, follower
  chain cloning). Because resolutions replay everywhere, all replicas converge
  to the same state — the invariant that is checked on every state of bounded
  configurations (see *State-space exploration* below) and on randomized runs.

On top of this engine sits a **research extension** for LLM-assisted conflict
analysis and resolution: operation-guided candidate selection, compact
context extraction, a provider abstraction (mock / recorded / live), a
decision gate with host-generated LEFT/RIGHT plans, an atomic merge
transaction, and a benchmark with independent oracles — see
[docs/research-extension.md](docs/research-extension.md). The ten published
MODELS 2025 benchmark cases can be imported into native histories from a
local checkout ([docs/original-cases.md](docs/original-cases.md)). Every
result in this repository comes from a mock provider or from no provider:
no model has been called.

### Ecore applicability on ModelSet (supplementary)

`modelsync-research coverage` loads every Ecore metamodel of ModelSet v0.9.4
with a C# Ecore reader, imports it as a native model, checks the import
against an independent scan of the source, and builds and edits instances
through the native operations. Measured on all 5,475 files (offline, no LLM):
5,472 load and import; 5,026 have every reference resolved and fit the
declared profile when ordered sets are held in native lists; 491 are exact as
a whole file. 76 % of all multi-valued features are ordered sets, for which
the core has no native kind, and the core enforces none of the declared
bounds, types, containment or opposites. Method, profile, numbers and limits:
[docs/modelset-applicability.md](docs/modelset-applicability.md). This is
evidence about the model representation, not about merging or conflict
resolution.

## Projects

| Project | Purpose |
|---|---|
| `src/ModelSync.Core` | Model state, operations, tree-shaped operation history, conflict detection/resolution, workspace service, conflict awareness. Pure .NET, no I/O. |
| `src/ModelSync.Server` | gRPC server (checkout/apply/update/commit/subscribe/awareness), JSON APIs and the web frontend (workspace editor, operation tree, models, awareness, merge workbench, pipeline lab, benchmark, live runs, state space). |
| `src/ModelSync.Research` | Research extension: frozen merges, candidate selection (batch + incremental), context extraction, analysis and decision contracts, plan generation, decision gate, reconciler, benchmark cases, scorer and reports. References Core only. |
| `src/ModelSync.Research.Live` | The opt-in live model providers: Anthropic (official SDK) and OpenAI / Azure OpenAI (Chat Completions over HTTP). Used by the CLI and by the frontend's live-run page; nothing calls it without an explicit go-ahead and a budget. |
| `src/ModelSync.Research.Corpus` | Ecore applicability evaluation on ModelSet: archive ingestion, C# Ecore reader, declared profile, import, fidelity check, instance exercise, sweep runner. References Core only. |
| `src/ModelSync.Research.Cli` | `modelsync-research`: inspect cases, import the original cases, run the pipeline, plan / run / report benchmarks, verify sources, corpus coverage. Offline by default. |
| `src/ModelSync.Sdk` | Client SDK: low-level `ModelSyncClient` and high-level `WorkspaceSession` with a local replica reconstructed purely by operation replay. |
| `src/ModelSync.Exploration` | Reusable breadth-first state-space explorer and its oracle (eleven invariants per state, both winner strategies), plus a CLI that generates the state/transition graphs (Graphviz DOT + Mermaid) and verdict files. Used by the tests, the CLI and the frontend's state-space page. |
| `tests/ModelSync.Tests` | xUnit suite: unit tests, the full conflict catalog, synchronization scenarios, bounded-exhaustive and randomized state-space oracles, and end-to-end tests with two clients against the real server. |
| `benchmarks/ModelSync.Benchmarks` | BenchmarkDotNet suites for the scalability curves: conflict detection vs. delta size, sync round vs. concurrent edits, checkout replay vs. history length. |

## Documentation

- [docs/architecture.md](docs/architecture.md) — system and operation-tree architecture (diagrams).
- [docs/list-synchronization.md](docs/list-synchronization.md) — the list merge algorithm, with pipeline and transition diagrams and the generated state-space figure.
- [docs/conflict-catalog.md](docs/conflict-catalog.md) — every possible conflict and its outcome per winning side.
- [docs/workspace-editor.md](docs/workspace-editor.md) — the frontend's editor: create and remove workspaces, edit models and metamodels, make conflicts by hand or from a recipe, merge.
- [docs/state-space-evaluation.md](docs/state-space-evaluation.md) — how convergence is checked on every state of bounded configurations: scenarios, the eleven invariants, results, the frontend page, CLI and API.
- [docs/figures/](docs/figures/) — the generated figure-sized state-space graph (DOT + Mermaid) and a screenshot of the state-space page.

Research extension:

- [docs/research-extension.md](docs/research-extension.md) — architecture, pipeline, how to run it, the frontend.
- [docs/modelsync-integration.md](docs/modelsync-integration.md) — contract → code mapping and acceptance criteria → tests.
- [docs/context-selection.md](docs/context-selection.md) — the selection algorithm, footprints, hubs, incremental index, known misses.
- [docs/core-semantics.md](docs/core-semantics.md) — native operations, compensation, the merge transaction.
- [docs/live-runs.md](docs/live-runs.md) — running live experiments from the frontend: connection, plan, budgets, sessions, what protects the key.
- [docs/optimization-v3.md](docs/optimization-v3.md) — the work after the first live pilot: canonical scoring, repair and the strict profile gate, change bundles, the hybrid selector, compact context and packing, bounded retrieval, requirement-guided decisions, new fixtures, and the offline results.
- [docs/optimization-acceptance.md](docs/optimization-acceptance.md) — requirement → test mapping for that work, the commands run with their results, and what was not done.
- [docs/evaluation-protocol.md](docs/evaluation-protocol.md) — cases, arms, metrics, budgets and sessions, the offline runs and how to read them.
- [docs/original-cases.md](docs/original-cases.md) — the published MODELS 2025 cases: adapter rules, native encoding, oracles, findings, the `reference-original` arm.
- [docs/repository-delta-report.md](docs/repository-delta-report.md) — requirement matrix, commands and results of the latest phase, the paper table.
- [docs/modelset-applicability.md](docs/modelset-applicability.md) — Ecore applicability of the native representation on ModelSet v0.9.4.
- [docs/decisions.md](docs/decisions.md) · [docs/implementation-status.md](docs/implementation-status.md) — decisions, deviations, what is done and what is blocked.
- [AGENTS.md](AGENTS.md) — rules for changing this repository.
- [research/](research/) — the research kit (specification, prompts, schemas, fixtures), lexicon, verified source lock, dataset manifest, the prepared pilot, result sets.

## Running the server

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/).

```bash
dotnet run --project src/ModelSync.Server/ModelSync.Server.csproj
```

- gRPC endpoint: `http://localhost:5001` (HTTP/2 without TLS)
- Web frontend: `http://localhost:5000` — a static single-page app (no build
  step) with ten pages:

  | Page | Shows |
  |---|---|
  | Overview | workspaces with ahead/behind state, operation counts, the analysis pipeline at a glance |
  | Editor | two workspaces side by side: create, reset and delete workspaces; edit elements, types and every property kind; see the conflicts between them; update and commit; one-click conflict recipes ([docs/workspace-editor.md](docs/workspace-editor.md)) |
  | Operation tree | the tree as one lane per workspace; resolution operations as diamonds |
  | Models | a workspace's model compared element by element with another; tombstones on demand |
  | Conflict awareness | pairwise conflict matrix across all workspaces, before anyone merges |
  | Merge workbench | merge a workspace deciding conflict by conflict, confirm semantic candidates, preview, publish atomically |
  | Pipeline lab | one built-in case in a sandbox: interaction graph, candidates, context payloads, findings, plans, transaction, oracle and score |
  | Benchmark | the offline experiment with coverage/token charts, outcome breakdown and per-run tables |
  | Live runs | experiments against a real model from the browser: connection (Anthropic, OpenAI or Azure OpenAI; API key, model, effort), offline plan, budgets, start with confirmation, progress, sessions to open, repeat or resume; a free rehearsal with the mock provider ([docs/live-runs.md](docs/live-runs.md)) |
  | State space | every state two workspaces and the public branch can reach within a depth bound; each replica with its tombstones, pending conflicts, next actions; the oracle on one state or on all |

- JSON APIs: `/api/overview`, `/api/tree`, `/api/workspaces`,
  `/api/model/{workspace}`, `/api/conflicts?a=P&b=A`, `/api/awareness`,
  `POST /api/workspaces/{workspace}/update|commit`, the editor's
  `POST /api/workspaces`, `DELETE /api/workspaces/{workspace}`,
  `POST /api/workspaces/{workspace}/operations|reset`, `/api/editor/{workspace}`,
  `/api/editor-recipes`, then `/api/research/*`, `/api/live/*` (local machine
  only), `/api/exploration/*`, `/health`.
- Demo data (opt-in, seeded through the regular workspace API, only into an
  empty server): `--seed-demo` (or `MODELSYNC_SEED_DEMO=1`) loads the research
  scenario — a Car Power Window class model where "bob" has committed and
  "alice" still has to merge; `--seed-components` loads the earlier small
  component scenario. Both can also be loaded from the Overview page.

## Trying it without a client

Open `http://localhost:5000` → **Editor**. Create two workspaces, add an
element in one, commit it and update the other; then change the same thing
on both sides — the conflict appears between the panes — commit one side and
update the other with the winner of your choice. *Create a conflict with one
click* prepares twelve typical situations (same value, delete against modify,
same list position, moved or removed list anchor, …). Every edit is one
native operation through the same service an SDK client uses.
See [docs/workspace-editor.md](docs/workspace-editor.md).

## Research CLI

```bash
alias msr='dotnet run --project src/ModelSync.Research.Cli --'
msr cases                                  # built-in synthetic cases
msr resolve ov4 --decider abstain          # whole pipeline on one case
msr context ov4 --radius 1 --payload       # candidates and the exact context payload
msr benchmark run --cases all --out results/offline-mock
msr benchmark plan --cases controls        # dry run: calls and tokens an experiment would send at most
msr smoke                                  # selector parity with the research kit

# optimization arms (opt-in; the six default arms are unchanged) — see docs/optimization-v3.md
msr benchmark select --cases all --methods operation-guided,operation-guided-typed   # selection, context, packing: no provider
msr benchmark run --cases all --methods operation-guided-typed --profile-gate strict --repair dependency-aware --out results/typed-mock
msr benchmark resolve --cases requirements --verbose        # decision strategies without a model, on oracle-derived groups
msr benchmark rescore research/results/live-pilot-v1/pilot-03-combined --out results/rescore   # each conflict counted once
msr benchmark plan --config research/experiments/optimization-pilot.json                      # the prepared pilot: plan only

export MODELSYNC_ORIGINAL_CASES=/path/to/llm-model-conflict-analysis   # a clone, outside this repository
msr sources verify                         # recompute hashes against research/sources.lock.json
msr original verify --verbose              # import the ten published cases, check the round trip
msr benchmark run --cases original --scoped-token-cap 32768 --out results/original-mock

export MODELSYNC_MODELSET_DIR=/path/to/dir # holds modelset.zip and modelset-dataset-0.9.4.zip
msr coverage --output results/modelset --mode full
```

Everything is offline and uses a mock provider unless `--provider live --live`
and an explicit budget are given — or a live run is started from the
frontend's *Live runs* page, which asks for the same and a confirmation
([docs/live-runs.md](docs/live-runs.md)). A run directory is an append-only session:
it is never overwritten (`--resume` continues it). The built-in cases are
self-authored and synthetic; the published benchmark cases and the ModelSet
corpus are read from local copies and are not included here. The only live
results are the owner's pilot, started from the *Live runs* page and archived as
development evidence in `research/results/live-pilot-v1/`; no agent working on
this repository has made a live call, and none of the optimization arms has been
run against a model. See
[docs/evaluation-protocol.md](docs/evaluation-protocol.md).

## Using the SDK

```csharp
using ModelSync.Core;
using ModelSync.Sdk;

// Two engineers, each in a private workspace.
await using var alice = await WorkspaceSession.ConnectAsync("http://localhost:5001", "alice");
await using var bob   = await WorkspaceSession.ConnectAsync("http://localhost:5001", "bob");

// Alice models a metamodel and an instance — types are elements too.
var classType = await alice.CreateElementAsync();
await alice.SetPropertyAsync(classType, "name", PropertyValue.String("Class"));
var monitor = await alice.CreateElementAsync(typeId: classType);
await alice.SetPropertyAsync(monitor, "name", PropertyValue.String("HeartbeatMonitor"));
await alice.AppendListItemAsync(monitor, "methods", PropertyValue.String("measureHeartbeat"));
await alice.CommitAsync();                       // push to the public workspace

var update = await bob.UpdateAsync();            // pull -> replica now has everything
// bob.Model is a full local replica (ModelState), rebuilt purely from operations.

// Concurrent conflicting edits:
await alice.SetPropertyAsync(monitor, "name", PropertyValue.String("scanHeartbeat"));
await bob.SetPropertyAsync(monitor, "name", PropertyValue.String("sampleHeartbeat"));
await alice.CommitAsync();

// Awareness: the server knows the two workspaces collide before any sync.
var brewing = await bob.GetConflictsWithAsync("alice");

// Bob must update before committing; conflicts are resolved deterministically.
var result = await bob.UpdateAsync(ResolutionStrategy.ChildWins);
foreach (var conflict in result.Conflicts)
    Console.WriteLine(conflict);                 // REAL MMC [SingleValue] ...
await bob.CommitAsync();
await alice.UpdateAsync();                       // everyone converged
```

## Conflict handling

Detection compares the public delta (parent) with the private delta (child)
below their branching point, keyed per property semantics:

| Category | Key | REAL when | Resolution |
|---|---|---|---|
| Single value | element + property | different values set, or set vs unset | winner's operation re-executed |
| Element existence | element | delete vs concurrent modify/resurrect | binary: delete re-asserted, or inverted into a resurrecting create (property changes are always kept) |
| Set membership | element + property + value | never (add/remove of the same member is a pseudo conflict, but non-commutative — a resolution still enforces the winner) | winner re-executed |
| Map entry | element + property + key | different values for the same key, put vs remove | winner re-executed |
| List order | element + property + anchor / item id | two inserts at the same anchor, or the same item at different anchors | winner's insert **and its follower chain** re-executed (the winner ends up first) |
| List anchor deleted | insert whose anchor was removed concurrently | always | algorithmic, no choice: insert re-anchored to the closest alive predecessor |
| List anchor moved | insert whose anchor item was moved concurrently | always | algorithmic, no choice: the dependent insert (and its followers) re-executed so it follows the anchor |

Strategies: `ChildWins` (default — the updating workspace) or `ParentWins`
(the public side). Pseudo conflicts (identical outcomes, delete-delete, …)
are reported for awareness but need no resolution.

Detection classifies each branch by its **net effect** — the last surviving
operation per element, property slot, set member, map key and list item — so
superseded intermediate steps ("set then unset", "insert then remove", a move
of the same item) never produce phantom conflicts, matching the thesis rule
*Delete ≙ (Modify\*) Delete*.

Element deletion is *soft*: a delete hides the element, operations from
history still replay onto it, and a later create with the same id resurrects
it with its retained properties. For list items, delete always wins.

## Tests

```bash
dotnet test
```

The suite (723 tests; 6 of them need the external inputs and are reported as
skipped without them; 129 of them belong to the optimization work —
`tests/ModelSync.Tests/Optimization/` and the extended leakage and live-page
tests) covers the synchronization engine (229 tests), the
research extension including the original-case adapter and the evaluation
hardening (243 tests, see
[docs/modelsync-integration.md](docs/modelsync-integration.md)) and the
corpus evaluation (80 tests), plus 14 tests of the state-space explorer, its
oracle library and their server API, 17 tests of the workspace editor's
API and its conflict recipes, and 11 tests of the live-run page's API and the OpenAI
provider (mock provider and a stub transport; no test contacts a model). For the engine:

- model/state semantics incl. tombstoned lists and resurrect behavior,
- operation tree branching, LCA, path computation and re-attachment,
- the complete conflict-classification catalog (REAL/PSEUDO × MMC/DMC/MDC/DDC
  per property type),
- synchronization scenarios mirroring the thesis running examples (including
  the list POC outcomes `[A,X,U,V,B,C]` / `[A,U,V,X,B,C]`),
- a **school management use-case** (`SchoolScenarioTests`): a registrar and the
  teachers' office collaboratively build the metamodel (School / Teacher /
  Student / Course) and its instances through the star topology, exercising
  every property kind — singles, subject sets, office-hour maps and an ordered
  waiting list (≤ 3 entries),
- a pairwise **state-space exploration oracle**: all combinations of concurrent
  atomic edits on both sides, for both strategies, asserting convergence of
  public, both privates and a fresh replayed checkout,
- a **bounded state-space exploration** (`DeepStateSpaceExplorationTests`,
  `StateSpaceOracleLibraryTests`): from the base state, every enabled action
  (every insert position, every removal, every set/map/single edit, element
  delete/recreate, plus commit and update with both strategies) is explored
  breadth-first up to a depth bound; states are deduplicated
  by a canonical signature, classified as in-sync / diverged / conflicted, and
  from *every* reachable state a full synchronization round must converge all
  replicas under both winner strategies (see
  [docs/list-synchronization.md](docs/list-synchronization.md) for the list
  merge algorithm this validates),
- end-to-end tests: real gRPC server with two connected clients (Alice & Bob)
  editing metamodel + model concurrently, updating, committing, streaming
  public operations and querying awareness,
- **property-based randomized tests** (`RandomizedConvergenceTests`): three
  private workspaces issue random operations over all property kinds with
  random update/commit interleavings and random winner strategies (fixed
  seeds, reproducible); after a final sync round all replicas and a fresh
  replay must agree on the complete state — soft-deleted elements, tombstone
  values and full list chains included,
- regression tests from an adversarial audit: branching follower chains,
  multiple competing inserts at one anchor, moved anchors, delete-then-
  resurrect nets, superseded-operation classification, awareness cache
  invalidation, and resurrect-after-divergent-tombstone-edits rounds.

For the research extension (`tests/ModelSync.Tests/Research/`):

- ports of the research kit's reference tests for selector, decision gate and
  scorer on the kit's own fixtures, including all 36 rows of its smoke report,
- selection and context on the native engine: static seeds, same-owner
  candidates without a native conflict, ownership/inheritance traversal, hubs,
  dependency distance, locality limits, state-based baselines, byte-stable
  payloads, external-reference marking, budget overflow, oracle isolation,
- batch = incremental candidate selection at every prefix and under random edits,
- the native integration acceptance criteria: side choices for rename/rename,
  delete/modify and competing list inserts; compensation and abstention for
  semantic groups; mixed groups; nine distinct failure paths that change
  nothing; stale and duplicate publishes; history retention; equality with the
  native update for all-LEFT / all-RIGHT; convergence of every merge,
- the offline benchmark end to end, the seeded generator, reports and the
  recorded-provider replay,
- the core extension point (`Freeze`, `ApplyMergeTransaction`).

## State-space exploration and its oracle

The explorer enumerates every state two private workspaces and the public
branch can reach within a depth bound — by every enabled edit, commit and
update — and deduplicates them by a signature that includes tombstones. The
oracle (`StateSpaceOracle`) then checks every state: is it reproducible and
well-formed, and does one full synchronization round from there bring every
replica to the same model under both winner strategies, tombstones included,
and stay there? The same oracle runs in three places:

- **In the frontend** — page *State space* (`#/exploration`): the whole graph,
  each state with all three replicas (deleted elements and tombstoned list
  items shown), pending conflicts, the path that reaches it and the actions
  that leave it; the oracle runs on the selected state as you walk, and
  *Run all checks* runs it on every state. Graph (DOT, Mermaid) and verdict
  (JSON) can be downloaded.
- **On the command line**:

  ```bash
  dotnet run --project src/ModelSync.Exploration -- all --out docs/figures            # graphs
  dotnet run --project src/ModelSync.Exploration -- all --out /tmp/space --check      # + verdicts, exit 1 on a failure
  dot -Tpdf docs/figures/state-space-paper-list.dot -o state-space.pdf                # needs graphviz
  ```
- **In the test suite** — `StateSpaceOracleLibraryTests` (every scenario, and
  the explorer itself against a brute-force enumeration) next to the original
  `DeepStateSpaceExplorationTests`.

| Scenario | Default depth | States | Transitions | Oracle |
|---|---:|---:|---:|---|
| `paper-list` — one list, one item per side (figure-sized) | 4 | 39 | 54 | 39 / 39 pass |
| `lifecycle` — delete, re-create, set and unset on one element | 4 | 352 | 628 | 352 / 352 pass |
| `list` — one list, two items against one, every position | 6 | 601 | 1 021 | 601 / 601 pass |
| `mixed` — single value, set, map, list and lifecycle together | 3 | 1 995 | 4 380 | 1 995 / 1 995 pass |

The search is breadth-first, so the exploration is complete *within its
bound*: it contains every state reachable in at most that many actions (a
test compares it with a brute-force enumeration). States reached at the depth
limit are checked like any other, but their successors are not enumerated
(they are shown as the frontier), and an exploration cut short by the
expansion cap is reported as truncated. At the scenarios' maximum depths
(up to 13,749 states and 247,482 checks for `mixed` at depth 4) every state
passes as well; figures, method and limits are in
[docs/state-space-evaluation.md](docs/state-space-evaluation.md), the verdict
files in `research/results/state-space-v1/`. Nodes are coloured by synchronization
state (in sync / diverged / conflicted); `†` marks tombstones, `×` a deleted
element.

## Benchmarks

```bash
dotnet run -c Release --project benchmarks/ModelSync.Benchmarks              # full run
dotnet run -c Release --project benchmarks/ModelSync.Benchmarks -- --job short --filter '*Detect*'
```

Three suites produce the scalability curves of the approach: conflict
detection is linear in the two deltas (never in total history), a full
update/commit round is linear in the concurrent edit count, and fresh checkout
(history replay) is linear in history length — the known non-incremental cost
of the operation-based representation.

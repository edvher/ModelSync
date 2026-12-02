# State-space evaluation of the synchronization engine

How the engine's central claim — *every replica converges, tombstones
included, whatever the interleaving of edits, commits and updates* — is
checked by enumerating states instead of sampling them, and how to look at
the result in the frontend, on the command line and in the test suite.

This is evidence about the **native engine** (`ModelSync.Core`). The research
layer, its pipeline and any model provider are not involved.

Related: [list-synchronization.md](list-synchronization.md) (the list
algorithm and the figure-sized graph), [conflict-catalog.md](conflict-catalog.md)
(every conflict and its outcome), [decisions.md](decisions.md) D28 and D29.

## What is explored

One public branch `P` and two private workspaces `A` and `B` around it, all
working on one shared element. From a start state, **every enabled action**
is taken, and from each state reached again every enabled action, up to a
depth bound:

- every edit a scenario allows on either side (below),
- `update` of a workspace that is behind the public head — once per winner
  strategy (`ChildWins`, `ParentWins`) when the pending update carries a
  conflict that needs a resolution, once otherwise,
- `commit` of a workspace that is ahead and not behind (the only case in
  which the engine commits: fast-forward).

Two action paths that lead to the same situation are one state. A state's
signature is canonical and complete: the model of every replica **with its
tombstones** (soft-deleted elements, the values kept under them, removed list
items in their chain position) plus how far each branch is ahead of and
behind the public head. Two replicas that only look the same are different
states.

Each state is classified as

| Kind | Meaning |
|---|---|
| in sync | every branch sits on the public head |
| diverged | a branch is ahead or behind, and the native detector reports no conflict |
| conflicted | an update pending in some workspace would meet a conflict |

### Scenarios

| Scenario | Start | Edits per side | What it is for |
|---|---|---|---|
| `paper-list` | an empty list | insert one own item at any position, remove it | the figure-sized graph in [list-synchronization.md](list-synchronization.md) |
| `lifecycle` | element `e` with single value `s` | delete `e`, re-create it, set `s`, unset `s` | soft deletion, resurrection, values under a tombstone, delete/modify conflicts |
| `list` | an empty list | A inserts up to two items, B one; every position, every removal | concurrent inserts at one anchor, deleted and moved anchors |
| `mixed` | `e` with a single value, a set, a map and a list | single, set, map and list edits, delete and re-create | every property kind at once and their combinations |

Lists are bounded to three alive items. A move needs no action of its own: it
is a removal followed by an insert of the same item.

## The search and what "complete" means

The search is **breadth-first**. Every state is first reached by a shortest
action path, and it is expanded exactly when that path is shorter than the
depth bound. The graph therefore contains *every* state reachable in at most
`depth` actions.

Three things are reported instead of being hidden:

- **Frontier.** States first reached at the depth bound are checked like any
  other state, but their successors are not enumerated. The counts below
  include them and name them.
- **Truncation.** Each scenario also has an expansion cap (25,000 states). A
  search that hits it is marked `truncated` in the result, on the page and in
  the verdict file. None of the runs below is truncated.
- **The bound itself.** Complete within the bound is not complete. Nothing
  here says anything about states that need more actions, more than two
  private workspaces, more than one element or longer lists; the randomized
  property tests (`RandomizedConvergenceTests`, three workspaces, random
  interleavings) cover some of that ground by sampling.

Completeness within the bound is itself tested:
`TheExplorer_FindsExactlyTheStatesReachableWithinTheBound` enumerates every
action sequence up to the bound by brute force, without deduplication, and
requires the set of states it meets to equal the explorer's
(`paper-list` depth 5, `lifecycle` depth 4, `list` depth 4, `mixed` depth 2).
`ADeeperBound_OnlyAddsStates_AndACappedSearchSaysSo` checks that a larger
bound never loses a state and that a capped search reports itself.

> **A defect that was found and fixed here.** Until this change the explorer
> was a bounded depth-first search that expanded a state only on its first
> visit. A state first reached exactly at the depth bound was then never
> expanded, even when a shorter path reached it later, so states within the
> bound could go missing. At the default depths the state counts were not
> affected (`lifecycle` lacked 4 transitions); at larger depths they were:
> `lifecycle` depth 6 showed 773 states where 2,129 are reachable, and `mixed`
> depth 4 lacked 36 transitions. No state that was checked ever failed — the
> defect was in what was enumerated, not in the engine. The brute-force test
> above exists because of it. See D29.

## The oracle

`StateSpaceOracle` (`src/ModelSync.Exploration/StateSpaceOracle.cs`) is the
one definition of the checks. A state is identified by its action path and is
always checked by **replaying that path into fresh services**, so a verdict
never depends on what was explored before.

It asks two questions. About the state as it stands — is it reproducible and
well-formed? And about its future — from here, does one full synchronization
round (update A, commit A, update B, commit B, update A) bring every replica
to the same model, under each winner strategy, and stay there?

| Invariant | Scope | What must hold |
|---|---|---|
| `replay-deterministic` | state | Replaying the action path twice gives the same state, tombstones included. |
| `in-sync-means-identical` | state | If no branch is ahead or behind, the public model and every private model are identical, tombstones included. |
| `chains-well-formed` | state | In every replica every list chain has unique item ids and at most the bounded number of alive items. |
| `round-completes` | sync round | Update A, commit A, update B, commit B, update A all succeed. |
| `replicas-converge` | sync round | After the round the public model and every private model are identical, tombstones included. |
| `fresh-replay-equal` | sync round | A fresh checkout — a pure replay of the public history — equals the public model. |
| `heads-aligned` | sync round | After the round no branch is ahead of or behind the public branch. |
| `no-residual-conflicts` | sync round | After the round the detector reports no conflict for any workspace. |
| `list-invariants` | sync round | The converged model's lists have unique alive item ids and respect the bound. |
| `round-is-stable` | sync round | A second round changes nothing. |
| `strategies-agree-without-conflict` | state | When no conflict met during the round needs a winner, both strategies converge to the same model. |

The seven round invariants are checked once per winner strategy, the four
state invariants once: 18 checks per state. A failed check carries the
differences it found as readable lines and the action path that reproduces
the state. The oracle uses only the public API of `ModelService` and changes
nothing in the engine. An invariant is not weakened to make a state pass; a
failure is a finding about the engine.

## Results

Command (run on this change, .NET SDK 10.0.115; exit code 0 in every case —
`--check` exits 1 if any state fails):

```bash
dotnet run --project src/ModelSync.Exploration -- all --out <dir> --check              # default depths
dotnet run --project src/ModelSync.Exploration -- <scenario> --depth <n> --out <dir> --check
```

| Scenario | Depth | States | Transitions | In sync | Diverged | Conflicted | Frontier | Checks | States passing |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| `paper-list` | 4 (default) | 39 | 54 | 5 | 30 | 4 | 21 | 702 | 39 / 39 |
| `paper-list` | 7 | 285 | 520 | 11 | 228 | 46 | 118 | 5,130 | 285 / 285 |
| `lifecycle` | 4 (default) | 352 | 628 | 8 | 244 | 100 | 238 | 6,336 | 352 / 352 |
| `lifecycle` | 6 | 2,129 | 4,978 | 8 | 1,237 | 884 | 1,200 | 38,322 | 2,129 / 2,129 |
| `list` | 6 (default) | 601 | 1,021 | 15 | 522 | 64 | 380 | 10,818 | 601 / 601 |
| `list` | 7 | 1,532 | 2,815 | 25 | 1,305 | 202 | 931 | 27,576 | 1,532 / 1,532 |
| `mixed` | 3 (default) | 1,995 | 4,380 | 15 | 1,912 | 68 | 1,756 | 35,910 | 1,995 / 1,995 |
| `mixed` | 4 | 13,749 | 34,850 | 88 | 12,163 | 1,498 | 11,754 | 247,482 | 13,749 / 13,749 |

None of the eight explorations is truncated. The largest one takes about a
second to explore and under four seconds to check on the machine used.

Conflicts met by pending updates, per scenario (same at both depths unless
noted):

| Scenario | Conflict categories | Merge types |
|---|---|---|
| `paper-list` | ListOrder; at depth 7 also ListAnchorDeleted | MMC; at depth 7 also DMC, MDC, DDC |
| `lifecycle` | SingleValue, ElementExistence | MMC, DMC, MDC, DDC |
| `list` | ListOrder, ListAnchorDeleted, ListAnchorMoved | MMC, DMC, MDC, DDC |
| `mixed` | SingleValue, ElementExistence, SetMembership, MapEntry, ListOrder, ListAnchorDeleted | MMC, DMC, MDC, DDC |

`ListAnchorMoved` is reached by `list` only; together the scenarios reach
all seven categories of the [conflict catalog](conflict-catalog.md).

The verdict files of these eight runs are archived in
`research/results/state-space-v1/` (`default-depth/`, `max-depth/`): counts,
passed and failed checks per invariant, conflict coverage, failures with
their paths, and pass/fail per state. They contain two timing fields and are
otherwise deterministic.

## Using it

### In the frontend

```bash
dotnet run --project src/ModelSync.Server      # http://localhost:5000  →  Evaluation · State space
```

![The state-space page: lifecycle scenario, a conflicted state selected](figures/state-space-page.png)

- **Scenario and depth** select the space; the depth is limited per scenario
  (7, 6, 7 and 4) so that the page stays interactive.
- **The graph** shows every state, in columns by the number of actions from
  the start. Colour and shape give the kind; frontier states are paler; a
  state with a failed check gets a red outline. *Highlight* filters by kind,
  by frontier and by failure.
- **Clicking a state** shows a shortest path to it (each step clickable,
  *Step back*, *Start*), the three replicas with deleted elements and
  tombstoned list items, the conflicts the native detector reports for a
  pending update, every enabled action with the state it leads to, and the
  states it is reached from.
- **The oracle runs on the selected state** as you walk: the four state
  checks, then for each winner strategy the steps of the synchronization
  round, its seven checks and the converged model.
- **Run all checks** runs the oracle on every state and lists passed and
  failed checks per invariant; failures link to their states.
- **DOT**, **Mermaid** and **Verdict JSON** download the graph and the
  verdict.

The address carries scenario, depth and state
(`#/exploration?scenario=lifecycle&depth=4&node=S40`), so a state can be
linked. State numbers are stable for one scenario and depth; the durable
identity of a state is its action path.

### On the command line

```bash
dotnet run --project src/ModelSync.Exploration -- all --out docs/figures               # DOT + Mermaid graphs
dotnet run --project src/ModelSync.Exploration -- all --out /tmp/space --check         # + verdict files; exit 1 on a failure
dotnet run --project src/ModelSync.Exploration -- lifecycle --depth 6 --out /tmp/space --check
dot -Tpdf docs/figures/state-space-paper-list.dot -o state-space.pdf                   # needs graphviz
```

`--depth` is not limited on the command line; the expansion cap still
applies and a truncated run says so.

### Through the server API

| Request | Returns |
|---|---|
| `GET /api/exploration/scenarios` | scenarios with default and maximum depth, the invariants |
| `GET /api/exploration/graph?scenario=&depth=` | nodes (kind, depth, expanded or frontier, tombstones), transitions, counts, conflict coverage, truncation |
| `GET /api/exploration/state?scenario=&depth=&node=` | one state: path, replicas with tombstones, pending conflicts, next actions, predecessors |
| `POST /api/exploration/check?scenario=&depth=&node=` | the oracle's verdict on one state |
| `POST /api/exploration/check-all?scenario=&depth=` | the verdict on the whole space |
| `GET /api/exploration/export?scenario=&depth=&format=dot\|mermaid\|verdict` | downloads |

The endpoints are read-only with respect to the server's own workspaces:
every exploration runs in its own in-memory services.

### In the test suite

| Test class | What it does |
|---|---|
| `StateSpaceOracleLibraryTests` | every scenario at its default depth through `StateSpaceOracle.CheckAll`; completeness of the explorer against brute force; monotonicity and truncation; path replay; tombstone-exact comparison; that the oracle does fail when an invariant is broken; the server endpoints |
| `DeepStateSpaceExplorationTests` | the earlier tests: the same explorer with a convergence check written independently of the oracle library, and the conflict-coverage assertions |
| `StateSpaceOracleTests` | pairwise combinations of concurrent atomic edits, both strategies |
| `RandomizedConvergenceTests` | three private workspaces, random operations and interleavings, fixed seeds |

### Reproducing one state in code

```csharp
var scenario = ExplorationScenarios.ByName("lifecycle");
var verdict  = StateSpaceOracle.Check(scenario, new[] { "A:delete", "B:delete", "A:commit" });
// verdict.Passed, verdict.FailedChecks, verdict.Strategies[i].Checks / .Steps
```

## Limits

- Two private workspaces, one element, lists of at most three alive items,
  and the depth bounds above.
- One synchronization round order (A first). The round is run under both
  winner strategies, not under every order of updates and commits — other
  orders are themselves paths in the explored space, and each state on them
  is checked.
- The oracle states convergence and well-formedness. It does not judge
  whether a resolution is the *intended* one; expected outcomes per conflict
  are the subject of the conflict-catalog tests.
- No schema, containment or multiplicity rule is checked: the core has none.
- Nothing here involves the research pipeline or a model provider.

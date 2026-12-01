# List synchronization: conflicts and resolutions

This document explains how ModelSync keeps *ordered lists* convergent across
the star topology, under the one hard rule of the whole system: **a workspace
can only ever change by executing new incremental operations**. There is no
state upload, no "overwrite with my copy" — every fix, including conflict
resolution, must itself be an operation appended to a branch.

## The setting

- One **public workspace** `P` and any number of private workspaces. The
  operation history is a single growing **tree**: the main branch is `P`,
  every other branch is one private workspace.
- **Update** = pull: the private branch replays the public delta since the
  branching point (LCA), is re-attached onto the public head, and appends
  **resolution operations** for every non-commutative conflict.
- **Commit** = push (fast-forward only): the public branch replays the private
  delta — which is exactly *the private operations concatenated with their
  resolutions* — and the public head moves to the private head.
- A model **is** the replay of its branch: checking out any workspace fresh
  and replaying its path from the root must reproduce the live state
  operation by operation.

## Why lists are the hard part

Single values, sets and maps are *keyed* slots: the last writer of a key wins,
so one re-executed winner operation per contested key restores convergence.
Lists are different — an insert's meaning depends on its *position*, and
positions are expressed relative to other items that may themselves be
inserted, moved or removed concurrently.

## Representation: stable ids, anchors, tombstones

Three representation choices make deterministic list merging possible:

1. **Stable item ids.** Every list item gets an id at insert time that never
   changes, independent of value and position. Operations reference ids, not
   indexes — an index would silently point at a different item after a
   concurrent edit.
2. **Anchor-based inserts.** `InsertListItem(item, value, after)` places the
   item *after* an anchor item (`after = null` means the head). Executing an
   insert whose item already exists **relinks (moves)** it behind the anchor
   and re-asserts its value. Re-execution is therefore not a duplicate — it is
   a deterministic "put it back here", which is exactly what a resolution
   needs.
3. **Tombstones.** Removing an item only marks its node deleted; the node
   stays in the chain. Later operations anchored on the removed item stay
   executable (they land after the tombstone, i.e. at its old position), and a
   re-inserted removed item stays dead — **delete always wins** for list
   items, on every replica, in every replay order.

## Detection: net effects, then three questions

When a workspace updates, the public delta and the private delta since the
LCA are each indexed by their **net effect** — the last surviving operation
per element, per keyed slot, and per list item (the thesis rule
*Delete ≙ Modify\* Delete*: a branch is classified by where it ended up, not
by every intermediate step). Net inserts are additionally grouped by their
anchor. A removed item whose position still carries surviving followers (a
"carrier") keeps competing at its anchor so those followers aren't orphaned.

Detection then joins the two indexes and asks, in O(n + m):

| Question | Conflict | Class |
|---|---|---|
| Did both sides net-operate on the **same item**? | insert/move vs. insert/move: same anchor & value → pseudo; otherwise a real binary choice. Insert vs. remove → pseudo (delete wins, commutative under tombstones). Remove vs. remove → pseudo. | `ListOrder` |
| Did both sides net-insert **different items at the same anchor**? | The interleaving is ambiguous — a real choice between "my sequence first" and "yours first". | `ListOrder` |
| Did one side insert **after an item the other side removed or moved**? | The dependent insert must follow its anchor's fate; no winner to pick, but a merge action is required. | `ListAnchorDeleted` / `ListAnchorMoved` |

## Resolution: re-execute the winner's closure

A resolution is never a diff of states — it is a set of **new operations**
(clones of existing ones, marked as resolutions) appended to the updating
branch. Because inserting an existing item *moves* it, re-executing an insert
sequence deterministically re-asserts that sequence's order on any replica,
regardless of what happened in between. Concretely:

- **Same anchor, competing inserts** — take the winner side (child or parent
  by strategy) and re-execute its whole **anchor group closure**: the winner's
  inserts at that anchor *plus every insert transitively anchored behind
  them*, in the winner delta's original order. Re-executing the closure and
  not just one operation is what keeps whole inserted sequences (`U, V`
  behind `X`) intact — this reproduces the thesis POC outcomes
  `[A, X, U, V, B, C]` (parent wins) and `[A, U, V, X, B, C]` (child wins).
- **Anchor deleted** — the dependent insert is kept, re-anchored onto the
  **closest alive predecessor** of the tombstoned anchor (or the head), and
  its follower chain is re-executed behind it. Position is preserved as
  closely as the surviving items allow.
- **Anchor moved** — the dependent insert and its followers are re-executed
  unchanged; since the anchor has a new position, re-execution makes the
  dependents follow it there.
- **Same item, placed differently** — re-execute the winning insert (with its
  followers); the losing placement is overridden because re-execution moves
  the item.
- **Insert vs. remove of the same item** — nothing to append: tombstones make
  the pair commutative and the removal wins by construction.

## Why every replica converges

The updating workspace's branch, after update, reads:

```
public history · re-executed local delta · resolutions
```

and this concatenation is *the* canonical order everywhere:

- the **updating workspace's live model** applies the public delta, then
  re-executes its own delta, then applies the resolutions — so its state
  equals its branch replay exactly;
- on **commit**, the public workspace executes the same local delta and the
  same resolutions on top of the same public history;
- every **other workspace** receives that history through its own later
  update;
- a **fresh checkout** replays the branch literally.

Same operations, same order, deterministic execution — same state. The
re-execution step is essential: the updating workspace executed its own edits
*before* it saw the public delta, but the branch says they come *after*.
Re-executing them (a no-op for commutative edits, a deterministic re-assertion
otherwise) realigns the live model with the replay order; the resolutions then
have the final word on every contested slot. This invariant is exercised by
`DeepStateSpaceExplorationTests` and `StateSpaceOracleLibraryTests`, which
from every state of a bounded list/star configuration reachable within the
depth bound (every insert position, every
removal, every commit/update interleaving, both winner strategies) asserts
that the public model, all private models and a fresh replay are identical —
including soft-deleted elements and tombstone state.

## The pipeline at a glance

```mermaid
flowchart TD
  classDef detect fill:#e8eefc,stroke:#3b5bdb,color:#1c2f66;
  classDef real fill:#f9d7d7,stroke:#c62828,color:#4a1414;
  classDef merge fill:#fdf3d0,stroke:#b58900,color:#4a3d10;
  classDef conv fill:#d5f0d9,stroke:#2e7d32,color:#1b3a1f;

  D0["update(W): index the public delta and W's delta by NET effect<br/>last surviving op per element, slot and list item<br/>(Delete ≙ Modify* Delete; carriers keep removed anchors competing)"]:::detect
  D1{"Both sides netted<br/>the SAME list item?"}:::detect
  D2{"Different items inserted<br/>at the SAME anchor?"}:::detect
  D3{"Insert anchored on an item the<br/>other side removed or moved?"}:::detect

  R1["insert vs remove → delete wins (tombstone, commutative)<br/>ins vs ins, same anchor &amp; value → pseudo, ignore<br/>ins vs ins otherwise → REAL choice:<br/>re-execute the winner's insert + its follower chain"]:::real
  R2["REAL order conflict:<br/>re-execute the winner side's whole anchor-group closure —<br/>its inserts at that anchor plus every insert<br/>transitively anchored behind them, in delta order"]:::real
  R3["MERGE, strategy-independent:<br/>anchor deleted → keep the dependent insert, re-anchor it to the<br/>closest alive predecessor, re-execute its followers<br/>anchor moved → re-execute dependent + followers to follow it"]:::merge

  C["Append the resolutions to W's branch:<br/>branch = public history · re-executed local delta · resolutions"]:::conv
  X["commit(W): the public branch replays the same concatenation.<br/>Every replica executes the same sequence → convergence,<br/>tombstones included"]:::conv

  D0 --> D1 --> R1 --> C
  D0 --> D2 --> R2 --> C
  D0 --> D3 --> R3 --> C
  C --> X
```

## The thesis POC, step by step

Concurrent inserts at the same anchor: Alice (parent side, commits first)
inserts `X` after `A`; Bob (child side) inserts the sequence `U, V` after `A`.
Both sequences survive — the winner strategy only decides which sequence sits
directly behind the contested anchor:

```mermaid
flowchart LR
  classDef state fill:#e8eefc,stroke:#3b5bdb,color:#1c2f66;
  classDef confl fill:#f9d7d7,stroke:#c62828,color:#4a1414;
  classDef done fill:#d5f0d9,stroke:#2e7d32,color:#1b3a1f;

  B0["public base<br/>&#91;A B C&#93;"]:::state
  P1["Alice: ins X after A<br/>&#91;A X B C&#93;<br/>commit → public"]:::state
  C1["Bob: ins U after A, ins V after U<br/>&#91;A U V B C&#93;"]:::state
  M["Bob updates:<br/>replay public Δ, re-execute own Δ<br/>REAL list-order conflict:<br/>anchor group of A = {X} vs {U}"]:::confl
  W1["ChildWins resolution:<br/>re-execute U@A · V@U (Bob's closure)<br/>&#91;A U V X B C&#93;"]:::done
  W2["ParentWins resolution:<br/>re-execute X@A (Alice's closure)<br/>&#91;A X U V B C&#93;"]:::done

  B0 --> P1 --> M
  B0 --> C1 --> M
  M -->|child wins| W1
  M -->|parent wins| W2
```

Because executing an insert of an existing item *moves* it, the winner-closure
re-execution produces the same final order on Bob's replica, on the public
branch after Bob commits, on Alice's replica after her next update, and in any
fresh replay — these are the two outcomes `[A,U,V,X,B,C]` / `[A,X,U,V,B,C]`
asserted by `SyncScenarioTests`.

## The explored list state space

The transition system below is **generated** by the exploration tool from the
paper-sized scenario (public list starts empty, Alice can add `x`, Bob can add
`y`, depth 4): 39 reachable states, 54 transitions. Green = in sync, yellow =
diverged (a commit/update is required to merge), red = conflicted (a
resolution — a winner choice — is required to rejoin). `†` marks tombstones:
states that differ only in tombstones are distinct because tombstones anchor
future inserts. Regenerate with:

```bash
dotnet run --project src/ModelSync.Exploration -- all --out docs/figures
# paper figures: dot -Tpdf docs/figures/state-space-paper-list.dot -o figure.pdf
```

The full graphs (601 list states, 1 995 mixed-cardinality states) are too
large to stay readable in the repository; the command above regenerates their
Graphviz DOT and Mermaid sources into `docs/figures/` in well under a second.
They can be explored interactively instead: the frontend's *State space* page
draws every state, shows each replica of a selected state with its tombstones,
and runs the oracle on it — see
[state-space-evaluation.md](state-space-evaluation.md).

The exploration is breadth-first: every state is first reached by a shortest
action path, so the graph contains exactly the states reachable within the
depth bound (states are numbered in the order they are first reached).

<!-- GENERATED: docs/figures/state-space-paper-list.mmd (front-matter stripped) -->
```mermaid
flowchart TD
  classDef insync fill:#d5f0d9,stroke:#2e7d32,color:#1b3a1f;
  classDef diverged fill:#fdf3d0,stroke:#b58900,color:#4a3d10;
  classDef conflicted fill:#f9d7d7,stroke:#c62828,color:#4a1414;
  S0["P:&#91;&#93; A:&#91;&#93; B:&#91;&#93;"]:::insync
  S1["P:&#91;&#93; A:&#91;x&#93;↑1↓0 B:&#91;&#93;"]:::diverged
  S2["P:&#91;&#93; A:&#91;&#93; B:&#91;y&#93;↑1↓0"]:::diverged
  S3["P:&#91;&#93; A:&#91;†x&#93;↑2↓0 B:&#91;&#93;"]:::diverged
  S4["P:&#91;&#93; A:&#91;x&#93;↑1↓0 B:&#91;y&#93;↑1↓0"]:::diverged
  S5["P:&#91;x&#93; A:&#91;x&#93; B:&#91;&#93;↑0↓1"]:::diverged
  S6["P:&#91;&#93; A:&#91;&#93; B:&#91;†y&#93;↑2↓0"]:::diverged
  S7["P:&#91;y&#93; A:&#91;&#93;↑0↓1 B:&#91;y&#93;"]:::diverged
  S8["P:&#91;&#93; A:&#91;†x&#93;↑2↓0 B:&#91;y&#93;↑1↓0"]:::diverged
  S9["P:&#91;†x&#93; A:&#91;†x&#93; B:&#91;&#93;↑0↓2"]:::diverged
  S10["P:&#91;&#93; A:&#91;x&#93;↑1↓0 B:&#91;†y&#93;↑2↓0"]:::diverged
  S11["P:&#91;x&#93; A:&#91;x&#93; B:&#91;y&#93;↑1↓1"]:::conflicted
  S12["P:&#91;y&#93; A:&#91;x&#93;↑1↓1 B:&#91;y&#93;"]:::conflicted
  S13["P:&#91;x&#93; A:&#91;†x&#93;↑1↓0 B:&#91;&#93;↑0↓1"]:::diverged
  S14["P:&#91;x&#93; A:&#91;x&#93; B:&#91;x&#93;"]:::insync
  S15["P:&#91;†y&#93; A:&#91;&#93;↑0↓2 B:&#91;†y&#93;"]:::diverged
  S16["P:&#91;y&#93; A:&#91;&#93;↑0↓1 B:&#91;†y&#93;↑1↓0"]:::diverged
  S17["P:&#91;y&#93; A:&#91;y&#93; B:&#91;y&#93;"]:::insync
  S18["P:&#91;&#93; A:&#91;†x&#93;↑2↓0 B:&#91;†y&#93;↑2↓0"]:::diverged
  S19["P:&#91;†x&#93; A:&#91;†x&#93; B:&#91;y&#93;↑1↓2"]:::diverged
  S20["P:&#91;y&#93; A:&#91;†x&#93;↑2↓1 B:&#91;y&#93;"]:::diverged
  S21["P:&#91;†x&#93; A:&#91;†x&#93; B:&#91;†x&#93;"]:::insync
  S22["P:&#91;x&#93; A:&#91;x&#93; B:&#91;†y&#93;↑2↓1"]:::diverged
  S23["P:&#91;†y&#93; A:&#91;x&#93;↑1↓2 B:&#91;†y&#93;"]:::diverged
  S24["P:&#91;x&#93; A:&#91;†x&#93;↑1↓0 B:&#91;y&#93;↑1↓1"]:::conflicted
  S25["P:&#91;x&#93; A:&#91;x&#93; B:&#91;y x&#93;↑2↓0"]:::diverged
  S26["P:&#91;x&#93; A:&#91;x&#93; B:&#91;x y&#93;↑2↓0"]:::diverged
  S27["P:&#91;y&#93; A:&#91;x&#93;↑1↓1 B:&#91;†y&#93;↑1↓0"]:::conflicted
  S28["P:&#91;y&#93; A:&#91;x y&#93;↑2↓0 B:&#91;y&#93;"]:::diverged
  S29["P:&#91;y&#93; A:&#91;y x&#93;↑2↓0 B:&#91;y&#93;"]:::diverged
  S30["P:&#91;x&#93; A:&#91;†x&#93;↑1↓0 B:&#91;x&#93;"]:::diverged
  S31["P:&#91;x&#93; A:&#91;x&#93; B:&#91;y x&#93;↑1↓0"]:::diverged
  S32["P:&#91;x&#93; A:&#91;x&#93; B:&#91;x y&#93;↑1↓0"]:::diverged
  S33["P:&#91;x&#93; A:&#91;x&#93; B:&#91;†x&#93;↑1↓0"]:::diverged
  S34["P:&#91;†y&#93; A:&#91;†y&#93; B:&#91;†y&#93;"]:::insync
  S35["P:&#91;y&#93; A:&#91;y&#93; B:&#91;†y&#93;↑1↓0"]:::diverged
  S36["P:&#91;y&#93; A:&#91;x y&#93;↑1↓0 B:&#91;y&#93;"]:::diverged
  S37["P:&#91;y&#93; A:&#91;y x&#93;↑1↓0 B:&#91;y&#93;"]:::diverged
  S38["P:&#91;y&#93; A:&#91;†y&#93;↑1↓0 B:&#91;y&#93;"]:::diverged
  S0 -->|"A:ins:x@head"| S1
  S0 -->|"B:ins:y@head"| S2
  S1 -->|"A:rm:x"| S3
  S1 -->|"B:ins:y@head"| S4
  S1 -->|"A:commit"| S5
  S2 -->|"A:ins:x@head"| S4
  S2 -->|"B:rm:y"| S6
  S2 -->|"B:commit"| S7
  S3 -->|"B:ins:y@head"| S8
  S3 -->|"A:commit"| S9
  S4 -->|"A:rm:x"| S8
  S4 -->|"B:rm:y"| S10
  S4 -->|"A:commit"| S11
  S4 -->|"B:commit"| S12
  S5 -->|"A:rm:x"| S13
  S5 -->|"B:ins:y@head"| S11
  S5 -->|"B:update"| S14
  S6 -->|"A:ins:x@head"| S10
  S6 -->|"B:commit"| S15
  S7 -->|"A:ins:x@head"| S12
  S7 -->|"B:rm:y"| S16
  S7 -->|"A:update"| S17
  S8 -->|"B:rm:y"| S18
  S8 -->|"A:commit"| S19
  S8 -->|"B:commit"| S20
  S9 -->|"B:ins:y@head"| S19
  S9 -->|"B:update"| S21
  S10 -->|"A:rm:x"| S18
  S10 -->|"A:commit"| S22
  S10 -->|"B:commit"| S23
  S11 -->|"A:rm:x"| S24
  S11 -->|"B:rm:y"| S22
  S11 -->|"B:update:child-wins"| S25
  S11 -->|"B:update:parent-wins"| S26
  S12 -->|"A:rm:x"| S20
  S12 -->|"B:rm:y"| S27
  S12 -->|"A:update:child-wins"| S28
  S12 -->|"A:update:parent-wins"| S29
  S13 -->|"B:ins:y@head"| S24
  S13 -->|"A:commit"| S9
  S13 -->|"B:update"| S30
  S14 -->|"A:rm:x"| S30
  S14 -->|"B:ins:y@head"| S31
  S14 -->|"B:ins:y@x"| S32
  S14 -->|"B:rm:x"| S33
  S15 -->|"A:ins:x@head"| S23
  S15 -->|"A:update"| S34
  S16 -->|"A:ins:x@head"| S27
  S16 -->|"A:update"| S35
  S16 -->|"B:commit"| S15
  S17 -->|"A:ins:x@head"| S36
  S17 -->|"A:ins:x@y"| S37
  S17 -->|"A:rm:y"| S38
  S17 -->|"B:rm:y"| S35
```

## See also

- [conflict-catalog.md](conflict-catalog.md) — every possible conflict of the
  current metamodel with its outcome per winning side.
- [architecture.md](architecture.md) — how clients, server, operation tree and
  the conflict machinery fit together.

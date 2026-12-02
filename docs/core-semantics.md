# Core semantics the research extension relies on

A reference of the native operations — what each does, when a *new* user
operation is accepted, how its effect can be compensated with other native
operations — and of the native conflict rules the extension consumes. The
complete conflict catalog with outcomes per winning side is in
[conflict-catalog.md](conflict-catalog.md); the list algorithm is in
[list-synchronization.md](list-synchronization.md).

## Replay rules

- A model is the replay of a branch. `ModelState.Apply` is **total**: history
  never fails, even on elements deleted in the meantime.
- Validation applies to **new user operations only** (`ModelService.Apply`):
  the target element must be alive (except for `CreateElement`), a list anchor
  must exist and be alive, a removed list item must exist and be alive.
- **Soft delete.** `DeleteElement` hides an element; its properties stay and
  history keeps applying to it. `CreateElement` with the same id resurrects it
  with its retained properties.
- **Lists.** Items have stable ids. An insert names its anchor item (`null` =
  head). A removal tombstones the node. Re-executing an insert for an existing
  item re-links (moves) it and never resurrects it: for list items, delete wins.
- **Order of a merged branch:** public history, then the re-executed private
  delta, then resolution operations. Every replica replays the same sequence,
  which is why replicas converge — a workspace-protocol property, not a CRDT proof.
  It is checked, tombstones included, on every state of bounded configurations:
  [state-space-evaluation.md](state-space-evaluation.md).
- **Removing a workspace** (`ModelService.RemoveWorkspace`) is not an
  operation and changes no model: the branch and its materialized model go,
  operations that only this branch held are dropped from the tree, and
  everything the public branch or another workspace replays stays. A later
  checkout of the same id starts at the public head.

## Operations and their compensation

"Compensation" is how the extension undoes the *effect* of a losing operation
without touching history: it appends ordinary operations that move the slot
to the value it has in a counterfactual replay without the losing operations
(`TransactionComposer`, `Slot.Diff`).

| Operation | Slot it writes | Effect | Compensation (actual → counterfactual) |
|---|---|---|---|
| `CreateElement` | element existence | creates, or resurrects a tombstone | `DeleteElement` when the element should not be alive |
| `DeleteElement` | element existence | soft-deletes | `CreateElement` (resurrect, with the counterfactual type) |
| `SetProperty` | single value | replaces the value | `SetProperty` with the counterfactual value, or `UnsetProperty` |
| `UnsetProperty` | single value | clears the value | `SetProperty` with the counterfactual value |
| `AddSetItem` | one set member | adds (idempotent) | `RemoveSetItem` |
| `RemoveSetItem` | one set member | removes | `AddSetItem` |
| `PutMapEntry` | one map key | sets the entry | `PutMapEntry` with the counterfactual value, or `RemoveMapEntry` |
| `RemoveMapEntry` | one map key | removes the entry | `PutMapEntry` |
| `InsertListItem` (new item) | one list item | inserts after the anchor | `RemoveListItem` |
| `InsertListItem` (existing item) | one list item | moves the item | `InsertListItem` after the counterfactual alive predecessor (re-link) |
| `RemoveListItem` | one list item | tombstones the item | **unsupported** — a removed item cannot be re-added under its identity |

Rules of the compensation generator:

1. **Dependency closure first.** If a losing operation created an element or
   inserted a list item, every later operation of the same branch that
   targets that element, references it, or anchors on that item loses with it
   (`EffectClosure`). Nothing that survives may point at something removed.
2. **Invisible slots are skipped.** When the counterfactual does not contain
   an element at all, deleting the element is the whole compensation; its
   property slots are not undone one by one.
3. **Native authority.** A slot that a native resolution operation of the same
   transaction already wrote is left to the native resolver.
4. **No approximation.** What cannot be expressed is reported as
   `UNSUPPORTED` and makes the plan infeasible. A mandatory group with no
   feasible plan blocks; a semantic group can still abstain.
5. **Checked on a scratch replay.** A composition that would introduce a
   visible reference to a non-alive element is `INVALID`; a composition whose
   independent replay does not reproduce its preview is rejected.

## Native conflicts as the extension sees them

`ConflictDetector.Detect(publicDelta, privateDelta)` compares net effects per
key in O(n + m) and classifies each pair by category, merge type
(MMC/DMC/MDC/DDC), severity (REAL/PSEUDO) and policy. The extension reads one
more thing off each conflict — what a decision has to do with it:

| `NativeDecisionNeed` | Native condition | Treatment |
|---|---|---|
| `None` | `RequiresResolution == false` (pseudo conflicts: both orders agree) | seeds a candidate; no operation, no decision |
| `Automatic` | `ListAnchorDeleted`, `ListAnchorMoved` — the resolver's repair is identical for both strategies | always generated, never asked |
| `Mandatory` | every other conflict that requires a resolution (single value, element existence, set membership, map entry, list order) | a LEFT or RIGHT decision is required; ABSTAIN is rejected |

Native conflicts are coupled into one decision group when they share an
operation (directly or through dependency closures), contend for the same
conflict key, or — for list conflicts — touch the same list.

## The merge transaction

`ModelService.ApplyMergeTransaction(workspace, transactionId, expectedWorkspaceHead, expectedPublicHead, resolutionOperations)`:

| Property | How |
|---|---|
| Same rebase as `Update` | both call `RebaseOntoPublic` (replay public delta, re-execute private delta, re-attach) |
| Fail closed on stale heads | heads are compared under the service lock; `Stale` changes nothing |
| No partial publish | every supplied operation is validated (flagged `IsResolution`, fresh unique id) before the first mutation |
| Idempotent | published transaction ids are remembered; a repeat returns `AlreadyApplied` and appends nothing |
| History only grows | original operations of both sides are retained unchanged; resolutions are appended |

The transaction id and the resolution operation ids are derived
deterministically from the pinned heads and the side choices, so the same
decisions on the same heads always produce the same operations.

## Limits of the core that matter for the study

- No ordered-set or bag semantics; no multiplicity bounds; no containment or
  opposite-reference declarations in the model itself.
- No value-only list operation and no explicit move operation (a move is a
  re-executed insert).
- No reference-integrity conflict in the native detector: deleting an element
  that the other side newly references is natively mergeable.
- Histories and tombstones grow without bound.
- Only LEFT/RIGHT strategies exist natively; "keep both and adapt" is not a
  native resolution.

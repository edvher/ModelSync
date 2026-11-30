# Operation-guided context selection

The new contribution: decide *which* concurrent changes to show an analyst
together, and *how little* of the model they need to see with them.

Code: `src/ModelSync.Research/Selection/` and `Context/`.

## Inputs

A `FrozenMerge` — base model M0, left model ML, right model MR at pinned
heads, the ordered operations OL and OR since the branching point, and the
native conflicts S — plus a `SelectionPolicy`. Nothing else. No case id, no
family label, no oracle can reach the selector.

## The union graph

`DependencyGraph.Build` unions the structural edges of M0, ML and MR
(tombstoned elements included) and, for operation-based arms, every reference
that appears in an operation of either branch (`left-ops` / `right-ops`).
Each edge keeps its direction, relation and the snapshots it was seen in.

| Edge kind | From | Direction | Traversed |
|---|---|---|---|
| Containment | a reference stored in a container property (`ownedElements`, `ownedAttributes`, …) or an owner property (`owner`) | container → child | yes |
| Reference | any other reference-valued property (`superClass`, `source`, `target`, `type`, `dependsOn`, …) | holder → target | yes |
| Type | `ElementTypeId` | element → type | only with `TraverseTypeEdges` |

ModelSync has no built-in containment flag, so the containment vocabulary is
part of the policy (`ContainerProperties`, `OwnerProperties`). Candidate
discovery walks edges in both directions; the payload keeps the real one.

## Footprints

`FootprintCalculator` replays each branch from the base and observes the model
right before and right after every operation. The direct footprint F(o) is:

- the target element (also the created or deleted id);
- its owners in the base, immediately before, immediately after, and at the
  branch head (so a `Create` whose element is attached two operations later
  still carries its owner);
- the element the operation references (its value);
- the reference it replaced or removed (pre-state endpoint);
- for a list insert, the element referenced by the anchor item.

Ownership is tracked incrementally during the replay, so the whole computation
is O(|base| + |OL| + |OR|).

## Candidate generation

`CandidateSelector.Select` is a port of the kit's reference `select`:

```text
select(left, right, edges, staticPairs, radius, hubs):
    graph    = undirected adjacency over edges, dropping every edge that touches a hub
    N(o)     = F(o) minus hubs, expanded through at most `radius` edges
    indexL   = element -> left units whose N contains it
    indexR   = element -> right units whose N contains it
    for element in indexL ∩ indexR:
        for (a, b) in indexL[element] × indexR[element]:
            reason = DIRECT_OVERLAP if element in F(a) and F(b) else NEIGHBORHOOD_OVERLAP
            join(a, b, reason, via = element)
    for (a, b) in staticPairs: join(a, b, STATIC)        # always, regardless of radius or hubs
    return connected components of the joined pairs, in deterministic order
```

Properties worth stating exactly:

- **Radius is an expansion bound per unit, not a pair distance.** Two
  neighbourhoods of radius k meet across paths of up to 2k edges. Radius 0
  still joins on shared direct footprints (same target, same owner, same
  endpoint).
- **Native conflicts always seed a candidate** — pseudo conflicts too.
- **A candidate is not a conflict** and not a decision group. It is an
  analysis task.
- **Determinism.** Candidate ids are hashes of the ordered unit ids; all
  output is sorted. The same merge yields byte-identical candidates and
  payloads on any machine (tested across two independent servers).

### Hubs

Without a hub rule, a package that owns everything joins every pair of
operations. Three general rules, all logged (`HUBS_EXCLUDED` event), none
case-specific:

1. **Namespace roots** (default on): a containment root that owns at least one
   element which is itself a container. A package owning classes is a hub; a
   class owning attributes never is.
2. **Degree threshold** (default off): any element with at least N traversable
   edges.
3. **Explicit hubs** from the policy.

Hubs are removed from joins only. They stay in the payload as evidence, and
`ExcludeNamespaceRoots = false` is the optional unfiltered mode.

## Study arms

| Arm | Evidence units | Seeds | Join | Elements in the task |
|---|---|---|---|---|
| `operation-guided` (proposed) | operations | native conflicts | footprint + neighbourhood | footprints and neighbourhoods of the component |
| `static-only` | operations | native conflicts | none | as above |
| `changed-only` | operations | – | one task with everything | directly changed elements |
| `operations-full` | operations | – | one task with everything | whole graph |
| `state-scoped` | state differences | state-derived | footprint + neighbourhood | as operation-guided |
| `state-full` | state differences | – | one task with everything | whole graph |

The state arms use `StateDiff`: the visible differences between M0 and a
branch head (element added/removed, property changed), with footprints from
state alone and three-way-diff seeds (same single-valued slot changed to
different values, or removed-versus-changed). They never see an operation, an
operation alias or an intermediate edit. Collections are compared member-wise,
as a state-based tool would. This is what lets the comparison separate
*selection* (operations-full vs operation-guided), *representation*
(state-full vs operations-full) and *the value of recorded history*
(state-scoped vs operation-guided).

For scoring, each state difference is mapped back (host side only) to the
operations that wrote its slot, so findings of every arm are normalized to
operation aliases.

## Context extraction

`ContextBuilder.Build` produces one immutable task per candidate:

```json
{
  "candidateId": "…", "heads": {"base": "…", "left": "…", "right": "…"},
  "representation": "operations",
  "selection": {"method": "operation-guided", "radius": 1, "reasons": ["DIRECT_OVERLAP"]},
  "requirements": ["…"],
  "elements": [{"id": "device", "base": {…}, "left": {…}, "right": "UNCHANGED"}],
  "edges": [{"source": "device", "relation": "ownedAttributes", "target": "attr-volts", "kind": "Containment", "snapshots": ["left"]}],
  "leftOperations": [{"id": "L-0004", "sequence": 4, "kind": "AddSetItem", "elementId": "device", "property": "ownedAttributes", "previous": "absent", "value": "ref:attr-volts", "provenance": "GENERATED"}],
  "rightOperations": [ … ],
  "externalReferences": [{"id": "pkg", "status": "OMITTED"}],
  "omitted": {"elements": 9, "leftEvidence": 0, "rightEvidence": 0}
}
```

Guarantees, each covered by a test:

- every operation id resolves to a pinned operation, in branch order;
- every referenced id is either defined in the task or listed under
  `externalReferences` as `OMITTED` (exists, not included) or `UNKNOWN` —
  nothing is dropped silently;
- deleted elements appear with `"alive": false`; unchanged branch states are
  the explicit marker `"UNCHANGED"`;
- native conflict hints appear only with `IncludeStaticHints`;
- no oracle field, case id, family label or expected side appears in any
  request of any arm (sentinel test over all six arms);
- canonical serialization (sorted keys) makes payload and hash byte-stable.

**Budget.** The token estimate is `characters / 4` plus a reserve for
instructions, lexicon and response. Scoped arms are held to
`MaxScopedInputTokens` (default 8 192); the full-context baselines are held to
the provider hard limit instead and are never truncated to the scoped cap. A
task that does not fit is `CONTEXT_LIMIT`: no call is made, nothing is
truncated, the candidate counts as not analysed and — under the default
policy — blocks the merge. Estimates and provider-reported usage are kept in
separate fields everywhere.

## Incremental index

`IncrementalCandidateIndex` keeps the adjacency, every unit's expanded
neighbourhood and the inverted element → unit indexes alive across arrivals:

| Event | Work done |
|---|---|
| unit added | one expansion, indexed |
| unit withdrawn | removed from the indexes and from every static pair |
| footprint changed | that unit re-expanded |
| edge (a, b) added or removed | exactly the units whose current neighbourhood contains a or b are re-expanded — no other unit can reach the edge within the radius |
| static pair added / withdrawn | seed list updated |
| hub set changed | **batch fallback**: adjacency and all expansions rebuilt (`FullRebuilds` counts it) |

`Candidates()` joins the maintained indexes and assembles candidates with the
same code as the batch selector, so results are identical by construction and
are additionally compared with a batch recomputation at **every prefix** of
interleaved histories (`NativeIncrementalSelection_EqualsBatch_AtEveryPrefix`)
and under 480 random arrivals, footprint changes, edge insertions/removals and
withdrawals (`PureIndex_EqualsBatch_UnderRandomEdits`).

**Scope of the claim.** The join is incremental. `IncrementalNativeSelector`
still derives footprints, the union graph and the native conflicts from a
frozen merge by replay, i.e. in batch. This supports a correctness claim, not
an end-to-end incremental performance claim.

## Known misses and limits

Selection by local structure is a heuristic. It is not a sound or complete
semantic candidate generator, and the cases are built to show where it stops:

| Case | What happens |
|---|---|
| `limit-disconnected-alias` | Two classes for the same concept with no structural link: missed at every radius; found only by `changed-only` and the full arms. |
| `dist-dependency-2` | An interaction three edges apart: missed at radius 1, found at radius 2. |
| `neg-benign-shared-owner` | A candidate without a conflict: the selector over-selects by design; precision is the analyst's job. |
| `net-zero-history` | A create-then-delete history: a candidate for operation arms, invisible to state arms. |
| `neg-hub-only` | Two additions joined only through the package: correctly not a candidate — unless hub exclusion is switched off. |

| `hist-detour` (vs `hist-direct`) | The same end states reached by a detour: both scoped arms cover the conflict; the operation arm selects more evidence and elements for the detour. |
| `hist-reference-roundtrip` | A reference redirected and restored: a candidate for operation arms for a conflict that does not exist; no candidate for state arms. |
| `orig-ov2` (original case) | The association-class branch's new class is connected to nothing but the package after the documented conversion loss: its conflict is missed by both scoped arms at every cap. |
| `orig-ov1-ov3-ov4-v2-*` (original cases) | The published model is small and dense: radius 1 yields one component with almost everything, which exceeds the default scoped cap (`CONTEXT_LIMIT`, run blocked). With a 32k cap the runs complete. |

Larger radii and disabled hub rules raise coverage and cost together; the
benchmark reports both. A missed candidate is a false negative in the
end-to-end score and stays in every denominator.

### What the histories add — as measured so far

Three comparisons now exist between the operation-based scoped arm and the
state-based scoped arm: the synthetic set, the history controls and the ten
original cases. In none of them does the operation-based arm cover a conflict
the state-based arm misses. What a history does add is evidence for edits
that left no trace in the end state — a wider scope on a detour, and
candidates (hence potential false positives) for round trips. That is the
honest state of the evidence: the contribution that the data supports is the
native, operation-based integration and the bounded context, not a detection
advantage of histories over state differences.

The containment vocabulary of `SelectionPolicy` is: `ownedElements`,
`ownedAttributes`, `ownedOperations`, `ownedLiterals`, `ownedEnds`,
`ownedGeneralizations` (the last one added for the original cases, whose
generalizations are elements of their own). It is part of the configuration
hash.

## Acceptance tests (specification §12, "New context module")

| Requirement | Test |
|---|---|
| static conflict always a candidate, any radius | `KnownStaticConflictAlwaysBecomesCandidate_RegardlessOfRadius` |
| same-owner additions with empty static result | `DifferentPropertyAdditionsUnderSameOwner_BecomeCandidate_WithEmptyStaticResult` |
| ownership and inheritance traversed with evidence | `OwnershipAndInheritanceRelationsAreTraversed_WithExplicitEvidence` |
| disjoint edits: no candidate; benign shared owner: candidate, not a conflict | `DisjointEdits_YieldNoCandidate_AndSayWhy`, `BenignSharedOwnerEdits_…` |
| pre-state/post-state dependencies, anchors | `PreStateAndPostStateDependencies_AreInFootprints`, `ListAnchorsAreInFootprints`, `DeletedElementsStayAvailableAsEvidence` |
| byte-stable output, every id resolves, no oracle leakage | `SameInput_ProducesByteStableContext`, `EverySelectedIdResolves_AndOutsideReferencesAreMarked`, `OracleAndCaseLabels_NeverAppearInAnyPrompt` |
| batch = incremental at every prefix; edge changes invalidate | `IncrementalSelectionTests` |
| token overflow, grouping, no silent dropping | `TokenOverflow_IsReportedAsContextLimit_NothingIsDroppedSilently`, `ContextLimit_BlocksTheMerge_AndIsNotTreatedAsNoConflict` |

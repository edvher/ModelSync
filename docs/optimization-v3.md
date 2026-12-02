# Optimization and research hardening (post-pilot, v3)

This document describes what was added after the owner's first live pilot: how
findings are counted, how a resolution is kept structurally valid, a compact
representation of changes, a second candidate selector, cost-aware requests,
requirement-guided decisions, and new benchmark fixtures. Each part is opt-in.
**The six arms of the first study, their prompts, schemas, payloads, config
hashes and results are unchanged**, and the native engine (`ModelSync.Core`)
was not touched.

What is measured here is offline: token *estimates*, candidate *coverage*,
mechanics on the mock provider, and replays of stored decisions. **No model was
called for any of it, and nothing in this document is a claim about detection
or decision quality of the new arms.** The requirement-to-test mapping, the
commands that were run and what was not done are in
[`optimization-acceptance.md`](optimization-acceptance.md).

## 1. Where the pilot left things

The pilot (`research/results/live-pilot-v1/`, 7 sessions, 619 runs, 703 calls,
frozen as development evidence) showed three things this work starts from:

| Observation | Consequence |
|---|---|
| A model often repeats the native conflicts it was shown; each repetition counted as a false positive. | Canonical findings (§2). |
| 158 of 619 merged runs introduced a violation of the structural profile — three shapes: an attribute created under a deleted class, an attribute with two owners, an operation left without an owner. | Dependency-aware repair and an opt-in strict gate (§3). |
| Low-level operations are verbose (a new attribute is four operations), and V1 candidates are connected components that can grow large. | Bundles (§4), a second selector (§5), compact context and packing (§6). |

## 2. Counting each conflict once (A1) and accounting for every call (A2)

**Canonical findings** (`FindingCanonicalizer`, rules `canonical-findings/1`). A
native conflict that needs a decision is one finding. A report the model labels
SYNTACTIC is folded into it only when its evidence contains exactly one native
pair; a SEMANTIC report is never folded into a native conflict; exact duplicates
(same kind, type, operations and elements) are one finding. Evidence is never
widened. The raw score is kept unchanged next to the canonical one
(`canonical.csv`, `benchmark rescore`).

On the pilot's combined session the difference is exactly the repeated native
conflicts: canonical false positives 12 → 0 for the four operation arms, 17 → 6
for `state-full`, 20 → 9 for `state-scoped`; true positives and false negatives
are unchanged (`research/results/live-pilot-v1-derived/`).

**Call accounting** (`CallAccounting`). Every call has a phase — DISCOVERY,
ANALYSIS, REFINEMENT, RETRIEVAL, RESOLUTION — and an estimate of where its
input goes: instructions, schema, lexicon, model fragments, change evidence,
plan context, requirements, retrieved context. Estimates are characters / 4 and
are never mixed with provider-reported counts; unknown usage is `null`.

## 3. Resolutions that stay structurally valid (E1, E2)

`ProfileRepair` runs inside `TransactionComposer`, on a scratch replay; it
appends native operations to the resolution and never edits history.

```
compose(frozen, groups, sides):
    preview  = native reconciliation with the chosen sides        # unchanged
    findings = violations(preview) classified as
               BASELINE | BRANCH_INHERITED | MERGE_INTRODUCED     # by replaying base, left, right
    queue    = MERGE_INTRODUCED violations whose element a decided group touched
    while queue and steps < bound:
        R1 created-and-stranded : element not in the base, every attach defeated by a
                                  decision, nothing alive refers to it  -> DeleteElement
        R2 moved-and-stranded   : element existed in the base           -> re-attach to its base owner
        R3 reference-to-removed : reference written in the merge to an element a decision
                                  removed                              -> restore base value / unset
        no rule applies         -> UNREPAIRED with the reason
        replay the compensation on the scratch state; re-validate
```

What the rules do not do: delete a pre-existing element, cascade across a
shared reference, resurrect a removed list item, or repair anything no decided
group caused. Three treatments are selectable (`--profile-gate`, `--repair`):

| Gate | Repair | Effect |
|---|---|---|
| report-only | none | The first study, bit for bit. |
| report-only | dependency-aware | Repairs are appended; nothing is refused. |
| strict | dependency-aware | A transaction that still has a merge-introduced violation is `PROFILE_REJECTED` and publishes nothing. |

`PROFILE_REJECTED` is a verdict about the declared profile, distinct from a
failed mandatory choice (`BLOCKED`); both are shown separately in reports and on
the page. An abstention on a semantic group stays valid; if the merged state
then violates the profile, the strict gate refuses publication — it does not
"repair" the semantic edits.

Replaying the pilot's stored decisions without a provider
(`benchmark replay-resolution`, 396 model-arm runs): report-only without repair
reproduces the stored result (90 runs with introduced violations); with repair
90 → 13 (77 repairs: 69 × R1, 8 × R2) at 409/409 preservation; strict with
repair publishes 383 and rejects 13 — the two-owner attribute where the group
was abstained — with 0 violations among the published.

*Not implemented:* bounded joint assignments over several coupled native
conflicts (E1, optional). A group is still decided all-LEFT or all-RIGHT.

## 4. Change bundles (B1)

`BundleView` (rules `change-bundles/1`) is a view derived from the frozen
histories — presentation only: replay, native conflict detection and merge
transactions keep using the original operations.

```
for branch in (left, right):
    replay from the base; for every operation record the slot content before and after
    effects = partition of the operations by slot identity:
              element existence | single value | set member | map key | list item
              (a delete of the element starts a new lifetime: writes across it are not folded)
    bundles = partition of the effects by causal relation the identities justify:
              S(x) : existence of x, the containment slots that name x (or x's owner property)
                     and, only if the branch created x, x's own initial properties
              V    : every other single-valued slot on its own
              C    : the member effects of one collection of an existing element
    dependencies (creates of referenced elements, list anchors) are links, never membership
assert: primary aliases of the bundles == the operations of the branch, each once
```

Kinds: `CREATE_ELEMENT`, `LIFECYCLE`, `MOVE`, `OWNERSHIP_CHANGE`,
`PROPERTY_UPDATE`, `COLLECTION_EDIT`. A containment slot that named two
different children is ambiguous and stays with its holder. Edits of one class
are never grouped merely because they share the class.

Two serializations: the **net effect** (first old value, last new value) and the
**event summary** (every operation with its pre- and post-state). Flags mark
what a net effect would hide — `NET_ZERO`, `INTERMEDIATE_VALUES`,
`TRANSIENT_REFERENCE`, `DELETE_RESTORE`, `CREATED_AND_DELETED`, `TOMBSTONE` — and
a flagged effect keeps its events in the net view. List items always keep item
identity and anchor. A net-zero effect is stated, not treated as a conflict.

Effects are citable (`LB3.2`), and so are bundles (`LB3`). Citing a bundle
stands for all of its effects and is recorded as `WholeBundleCited`, so that
compaction cannot make evidence look more precise than it is.

## 5. The hybrid selector (C)

`HybridSelector` is a second selector. `CandidateSelector` (V1) is untouched and
still matches the kit's reference results 36/36.

```
units  = bundles (or state differences for the state arm)
seeds  = native conflict pairs mapped to bundles         # score 1, any depth, across hubs, never pruned
reach(u) = bounded best-first search from u's seeds over the union graph:
           seeds   : the unit's element 1.0; owners and changed reference endpoints 0.9
           edges   : containment 0.9 · typed relation 0.8 · other reference 0.5
           through : multiply by specificity(node) = clamp(12 / degree, 0.5, 1)
           stop    : depth 2, score < 0.45, never through a hub
pairs  = for every node reached from both branches (inverted index, no Cartesian product over units):
           score = reach_L · reach_R · (1 if a unit is about the node, else specificity)
           a meeting at a hub that neither unit edits is NAMESPACE_ONLY (score 0)
       + lexical pairs (optional): IDF-weighted token similarity ≥ 0.34, top 3 per unit
       + validated global proposals (optional)
prune  = score < 0.40, or outside the top 8 weak pairs of both units  -> logged, counted
tasks  = connected components over STRONG pairs (native, same slot, same element, changed endpoint)
       + one task per meeting node for WEAK pairs (keeps one-to-many interactions together)
       + one task per lexical / global pair
       + each unit's dependencies; a task contained in another is dropped
```

Design points worth knowing:

- **A weak link never merges two regions.** Only strong interactions form
  components. A weak pair between two strong components gets a task of its own
  (`TASK_BRIDGE`).
- **An owner relation is weak.** Editing an element and editing something it
  owns are related through containment, not "the same target"; the first
  implementation treated them as strong and a package rename pulled every edit
  below the package into one task. Being in the same namespace relates nothing.
- **Roles are configuration.** Which relations are typed (`superClass`,
  `general`, `generalization`, `type`, `realizes`) is the modelling profile in
  `HybridPolicy`; an unknown relation is a generic reference.
- **Transient paths are marked.** A pair found only through an edge that existed
  inside a branch history is flagged as not present in a final snapshot.
- **Nothing is silent.** `SelectionTrace` records generated, kept and pruned
  pairs by reason, unexamined pairs at over-full nodes, seeds in tasks, the
  ranking and a bounded pruning log. The policy has a version
  (`hybrid-selection/1`) and a hash that enters the run identity.

Weights are heuristic ranking values chosen on the development cases, not
probabilities, and are frozen under that version.

**Lexical retrieval** tokenizes names and literal values (Unicode-normalized,
camelCase / snake_case / digit boundaries, lower case) and has no synonym list.
It finds `customerAddress` / `customer_address`; it does not find `Customer` /
`Client` (`limit-disconnected-alias` stays uncovered, as a test asserts).
Embedding retrieval is not implemented.

**Global discovery** (`operation-guided-global`): one inventory of all changes —
one line of facts per bundle, no model — is shown to the analyst, who proposes
groups of ids. A proposal is neither a finding nor a decision. The host checks
every id and both branches, rejects groups of more than eight changes per side,
and feeds accepted groups in as weak pairs. An inventory over budget is cut into
tiles; at most four tile pairs are examined and the rest is reported
(`DISCOVERY_TILED`, `DISCOVERY_PARTIAL`). A failed stage is `FAILED`; the run
continues with the structural and lexical candidates, never with the full model.

Worst case: the join at one node is |L|·|R| pairs, bounded to 24 × 24 examined
per node; dense cross-branch interaction is quadratic in the output, and the
number of tasks can exceed the number of changes (overlap).

## 6. Compact context, packing and retrieval (D)

**Protocol `analysis/2`** (`CompactContextBuilder`). A payload holds one or
several tasks over shared tables, each fact once: the changes of both branches
and the elements they concern. An element is given with its base content and,
per branch, `UNCHANGED`, `ABSENT`, or only what that branch changed. A
collection with more than 12 members is given by size and by the members that
are in the payload, with the number left out. There is no separate edge table:
relations are the reference-valued properties of the elements shown. Nothing is
removed to meet a cap — a payload over budget is `CONTEXT_LIMIT`.

**Evidence** (B2). A finding separates `conflictingEvidence` (the smallest set
of effects of each branch whose combination is incompatible) from
`supportingContext` and `uncertainEvidence`. Only conflicting evidence becomes
operations of the finding; the rest is recorded and never widens it. The host
validates every id against what *that task* supplied, the branch, the elements
and the category. An optional refinement pass (`--refine-evidence`, off) asks
once to narrow a broad finding; it can only use ids that were cited, and a
failed or unchanged refinement leaves the finding exactly as first reported.

**Packing** (D2): deterministic first-fit decreasing on estimated size into
requests of at most eight tasks. The output cap is per task. A pack is sent
once; any task without a valid answer is asked again alone, at most
`MaxRetries` times; a task that is not returned has no answer — never "no
conflict". The four arms that keep the V1 selector are sent unpacked, so that
they differ from their legacy arm in the representation only.

**Retrieval** (D3, `operation-guided-adaptive`): a task may be answered with
`NEED_CONTEXT` and a request — `elements`, `neighborsOf`, `historyOf`, `search`.
The host reads the pinned input only, rejects unknown ids, enforces 24 items, 2
rounds, 4 turns and 32,768 estimated tokens per task, and asks again. A repeated
request, a request that adds nothing, or a spent bound ends the task as
`INSUFFICIENT_CONTEXT`. There is no full-context fallback. This is a bounded
host-mediated loop, not autonomous planning.

## 7. Requirement-guided decisions (E3)

Opt-in protocol `decision/2`. The first decision contract stays the default.

- Each plan carries a host-computed summary: what it gives up, compensations
  and repairs, affected elements, the profile violations it would introduce,
  and whether each **executable requirement** holds on its preview. For a
  semantic group the same is given for *keeping both branches*, which is what
  an abstention amounts to.
- An executable requirement (`RequirementCheck`) is shared input — a rule both
  branches were given, shown to every arm as text — that the host can evaluate.
  It is not part of the oracle and names no expected side.
- A decision carries a reason code (`REQUIREMENT`, `PROFILE`, `ONLY_FEASIBLE`,
  `NO_PREFERENCE`; for an abstention `INSUFFICIENT_DOMAIN_INFORMATION`,
  `BOTH_PLAUSIBLE`, `NEITHER_FEASIBLE`, `REQUIREMENT_CONFLICT`). It is validated
  and set aside; the decision then passes the same `DecisionGate` as before.

**Strategies without a model** (`StrategyProvider`): `always-left`,
`always-right`, `random-feasible`, and `requirement-aware` — a plan is
acceptable when it is feasible, introduces no profile violation and meets every
executable requirement; exactly one acceptable plan is chosen; a semantic group
abstains when keeping both is acceptable; otherwise a stated fallback (fewest
given-up operations, LEFT on a tie) is taken and flagged as a policy. A
mandatory group is LEFT or RIGHT under every strategy.

The **resolution-only study** (`benchmark resolve`) gives every strategy the
same groups and plans. Its groups are oracle-derived and labelled so; nothing
in it counts as detected. On the seven requirement cases the rule alone meets 7
of 8 requirements (the eighth can be met by no plan), a fixed side 5 or 6;
exchanging the branches exchanges every requirement-decided side. Whatever a
model achieves with these inputs has to be compared with that rule, not with
nothing.

## 8. Benchmarks (G)

**History.** The three cases of the first history set are untouched (hashes
pinned in a test) and are not relabelled. Their expectation that `volts` alone
conflicts with `powerRating` assumed an equivalence no specification states; the
corrected pair uses both electrical attributes and a stated requirement.
`HistoryCasesV2` keeps two questions apart:

- *final-state conflict with history as context* — `hist2-direct`,
  `hist2-detour`: same end states, same expected conflict;
- *history-sensitive policy conflict* — `hist2-policy-violation`,
  `hist2-policy-clean`: identical branch-end states and identical policy text,
  different outcome of an executable trace predicate
  (`TracePredicates.ProtectedRemovedWhileDependentChanged`; concurrency is
  defined by ancestry); `hist2-netzero-no-policy` is the negative control.

A state arm receives byte-identical input for both traces (tested). That is an
information limit of the input, not a weakness of state-based versioning. A
history-sensitive violation cannot be undone by appended operations; these cases
measure detection only.

**Stress.** `StressGenerator` varies model size, changes per branch, planted
conflicts, dependency distance, density, shared type hubs, distractors next to
a conflict, lexical ambiguity and history length independently, in two domains
(class, component). The oracle is written from what is planted. Infeasible
combinations are rejected with the reason. A third domain with ordered children
(behaviour tree) is not generated.

**Arms.** Fifteen selectable arms; the default set is still the six legacy
ones.

| Arm | Selector | Representation | Extra stage |
|---|---|---|---|
| six legacy arms, `deterministic` | V1 / none | operations or state differences, protocol 1 | — |
| `operations-compact-full`, `changed-compact`, `operation-guided-compact` | V1 | bundles, `analysis/2`, unpacked | — |
| `state-compact` | V1 over state differences | state differences, `analysis/2` | — |
| `operation-guided-typed` | hybrid, structural only | bundles, packed | — |
| `operation-guided-hybrid` | hybrid + lexical | bundles, packed | — |
| `operation-guided-global` | hybrid + lexical + proposals | bundles, packed | global discovery |
| `operation-guided-adaptive` | hybrid + lexical | bundles, packed | bounded retrieval |
| `state-scoped-v2` | hybrid over state differences | state differences, packed | — |

The state arms never see an operation alias, a sequence number or an event
(tested); their alias mapping exists on the host for scoring only.

## 9. Offline results

All files are in `research/results/optimization-v3-offline/`; the tables are
built by `make_tables.py` from the raw files there.

### Representation and selection on the development cases

Selection only, 50 synthetic cases, 53 expected conflicts, estimates:

| Arm | Covered | Payload tokens | vs. legacy counterpart | Requests |
|---|---:|---:|---:|---:|
| `operations-full` | 53/53 | 260,767 | | 49 |
| `operations-compact-full` | 53/53 | 149,644 | −43 % | 49 |
| `changed-only` | 53/53 | 102,442 | | 49 |
| `changed-compact` | 53/53 | 59,180 | −42 % | 49 |
| `operation-guided` | 51/53 | 77,207 | | 47 |
| `operation-guided-compact` | 51/53 | 40,041 | −48 % | 47 |
| `operation-guided-typed` | 51/53 | 37,047 | −52 % | 45 |
| `operation-guided-hybrid` | 51/53 | 37,581 | −51 % | 45 |
| `state-scoped` | 51/53 | 81,145 | | 44 |
| `state-compact` | 51/53 | 48,957 | −40 % | 44 |
| `state-scoped-v2` | 51/53 | 62,983 | −22 % | 48 |

![Payload of four legacy arms and their compact counterparts](../research/results/optimization-v3-offline/figures/compaction-payload.svg)

Read with care:

- The saving is in the **payload**. `analysis/2` has a longer prompt and schema
  (about 1,530 estimated tokens per request against 1,200), so on these small
  cases the saving per *request* is smaller: `operation-guided` 133,466 →
  `operation-guided-typed` 105,897 (−21 %).
- Coverage does not change: the two conflicts V1 misses — a dependency three
  generic references away and two differently named classes for one concept —
  are missed by the hybrid selector as well.
- On the ten original cases (source-reconstructed, 19 expected conflicts, cap
  200,000) the hybrid arm covers 19/19 where V1 covers 18/19, and the smallest
  payload is `changed-compact` (24,872), below the typed selector (26,111).

### Scale

Generated cases, five seeds per point, every point in a process limited to a
4 GB heap and 180 s (`tables/scale.md`). Selected rows, payload in estimated
tokens per case:

| Point | `changed-only` | `operation-guided` (V1) | `changed-compact` | `operation-guided-typed` |
|---|---:|---:|---:|---:|
| 100 elements, 10 changes | 4,954 · 5/5 | **0/5** — all tasks over budget | 2,836 · 5/5 | 3,705 · 5/5 |
| 1,000 elements, 10 changes | 6,889 · 5/5 | 14,220 · 5/5 | 3,426 · 5/5 | 1,778 · 5/5 |
| 10,000 elements, 10 changes | 7,841 · 5/5 | 5,395 · 5/5 | 3,564 · 5/5 | 1,113 · 5/5 |
| 10,000 elements, 100 changes | 65,743 · 5/5 | **0/5** — over budget | 32,387 · 5/5 | 44,724 · 5/5 |
| 10,000 elements, 1,000 changes | **0/5** — over 200,000 | **out of memory** (5 of 5 seeds) | **0/5** — over 200,000 | 923,725 · 5/5 |
| 100 elements, 100 changes | 36,142 · 5/5 | **0/5** — over budget | 22,596 · 5/5 | 77,588 · 5/5 |
| 1,000 elements, 16 features per node | 7,826 · 5/5 | **0/5** — over budget | 2,975 · 5/5 | 3,174 · 5/5 |

![Estimated payload per case over model size](../research/results/optimization-v3-offline/figures/scale-payload.svg)

What this shows, and what it does not:

- **The V1 selector does not scale to the largest point.** At 10,000 elements
  and 1,000 changes per branch it exhausts a 4 GB heap after about 40 s on all
  five seeds (an earlier uncapped run of the whole design on the same 16 GB
  machine also ended out of memory). V1 was not modified — it is the
  first study's method — and the failure is recorded in `failures.csv`.
- **V1 candidates frequently exceed the 8,192-token request budget** on dense
  inputs; the task is then `CONTEXT_LIMIT` and its conflict is not analysed.
  The typed selector's local tasks stayed within the budget at every point.
- **Local tasks are not always cheaper.** When many changes sit in a small model
  (100 elements, 100 changes) overlapping tasks repeat evidence and the typed
  selector sends more than twice what `changed-only` sends. `changed-compact`
  is the smallest arm wherever everything fits one request. The predeclared
  remedy — an arm that chooses by input size — is **not implemented**.
- At 1,000 changes the typed selector is the only arm that produces analysable
  requests, but 923,725 estimated tokens per case is a cost, not a success.
- Wall time for freeze, selection, context and packing is below one second up
  to 10,000 elements with 100 changes and about 3.9 s at 1,000 changes — single
  runs without warm-up, an order of magnitude only. 100,000 elements were not
  run.

### Mechanics and resolution

On the mock provider all fifteen arms run, merge and converge on the 50
development cases (800 runs, mandatory groups accepted 12/12 in every arm, no
mandatory abstention) — `tables/mock-pipeline.md`. The mock flags every task it
is shown, so its "findings" are coverage and its false positives grow with the
number of tasks; those columns say nothing about a model.

In the resolution-only study on the 20 hand-written cases a fixed or random
side introduces 13 to 15 profile violations under the first study's treatment
(the requirement-aware rule none, because it abstains or avoids them); under the
strict gate with repair every strategy publishes all 20 with none
(`tables/resolution.md`).

## 10. Lexicon

The placeholder lexicon's descriptions contain examples that mirror benchmark
families (a flag against an enumeration, voltage and current against a power
rating, an inherited operation, a subtype attached at the wrong level, delete
against extend). `research/lexicon/category-only-lexicon-v1.json` has the same
six category ids with abstract definitions and no example; `--lexicon
category-only` selects it and enters the run identity. The audit is in
`research/lexicon/README.md`. The published lexicon is not in this repository.

## 11. Using it

```bash
# selection, context and packing without a provider
dotnet run --project src/ModelSync.Research.Cli -- benchmark select --cases all --methods operation-guided,operation-guided-typed --detail ov4
dotnet run --project src/ModelSync.Research.Cli -- benchmark select --cases stress --stress elements=1000,changes=10,conflicts=1 --direct

# an end-to-end rehearsal on the mock provider with the strict treatment
dotnet run --project src/ModelSync.Research.Cli -- benchmark run --cases all --methods operation-guided-typed \
    --profile-gate strict --repair dependency-aware --decision-protocol v2 --out <new directory>

# decisions without a model, on oracle-derived groups
dotnet run --project src/ModelSync.Research.Cli -- benchmark resolve --cases requirements --verbose

# stored sessions, offline
dotnet run --project src/ModelSync.Research.Cli -- benchmark rescore <session> --out <dir>
dotnet run --project src/ModelSync.Research.Cli -- benchmark replay-resolution <session> --profile-gate strict --repair dependency-aware --out <dir>

# the prepared pilot: plan only
dotnet run --project src/ModelSync.Research.Cli -- benchmark plan --config research/experiments/optimization-pilot.json
```

Options: `--packing none|first-fit-decreasing`, `--max-tasks-per-pack`,
`--event-view`, `--refine-evidence`, `--retrieval-rounds`, `--retrieval-turns`,
`--retrieval-input-cap`, `--discovery-in-adaptive`, `--max-discovery-calls`,
`--hybrid-depth`, `--hybrid-top-k`, `--lexical-top-k`, `--lexicon`,
`--decision-protocol`, `--profile-gate`, `--repair`, `--config FILE`.

The same arms and settings are on the **Live runs** page
(`docs/live-runs.md`): the optimization arms are a second, unticked row; the
page shows the versions and hashes a run is identified by and, for a session,
calls and estimated input per phase.

![The experiment card with the optimization arms and settings](figures/live-runs-optimization.png)

## 12. Versions and identity

| Artifact | Version | Enters a run's identity |
|---|---|---|
| Canonical finding rules | `canonical-findings/1` | no — a second view of stored runs |
| Structural profile | `uml-class-profile/1` | when the gate or repair is not the default |
| Bundle rules | `change-bundles/1` | for an optimization arm |
| Analysis protocol, prompt, schema | `analysis/2`, `research/contracts-v2/` | for an optimization arm; hashes in every manifest |
| Hybrid policy | `hybrid-selection/1` + policy hash | for an arm that uses the hybrid selector |
| Decision protocol | `decision/2` | when selected |
| Lexicon variant | `category-only` | when selected |

A setting added after the first study enters `ConfigHash` only when it differs
from its default, and a case field added later enters the case hash only when a
case has it. A stored session that used none of them keeps its identity and can
still be resumed.

## 13. Limits

- No live measurement of any new arm exists. Whether compact evidence, local
  tasks, packing, discovery or retrieval help or hurt a model's detection is
  unknown.
- Token figures are character-based estimates; no provider tokenizer is used.
- Weights and thresholds of the hybrid selector were chosen on the development
  cases and are not validated on held-out data. No held-out case set was built.
- Not implemented: an incremental dependency index (Phase F), joint assignments
  over coupled native conflicts, embedding retrieval, a size-aware arm that
  switches between `changed-compact` and the typed selector, a behaviour-tree
  domain, a 100,000-element run.
- The structural profile is one profile (class models). A resolution it accepts
  is structurally valid under that profile and nothing more.

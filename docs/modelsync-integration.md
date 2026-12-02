# ModelSync integration mapping

Phase 0 of the research kit asks for an audit of the existing repository and
an exact mapping from the contract's concepts to native files and symbols.
This is that mapping, followed by where each new contract interface lives and
which tests cover each native acceptance criterion.

## Audit of the existing engine (before the extension)

| Item | Finding |
|---|---|
| Language / build | C# on .NET 10, `ModelSync.sln`, xUnit. The extension keeps both. |
| Baseline | `dotnet test`: 223 tests, all passing, before any change. |
| Topology | Star: one public branch `P`, one branch per private workspace. A merge is always *private workspace × public branch*. |
| History | `OperationTree`: a tree of immutable `Operation`s; a model is the replay of a branch. |
| Merge | `ModelService.Update` (pull + detect + rebase + resolve) and `ModelService.Commit` (fast-forward only). |
| Resolution | One global `ResolutionStrategy` (`ChildWins` / `ParentWins`) per update. No per-conflict choice, no preview, no stale-head check — the gaps the extension point closes. |
| Deletion | Soft delete; history still replays onto tombstones; `CreateElement` with the same id resurrects. List items: delete always wins. |

## Native concepts

| Contract concept | Native symbol | File |
|---|---|---|
| Element, type | `ElementState` (`TypeId` references another element) | `src/ModelSync.Core/ElementState.cs` |
| Property, collection kinds | `PropertyState`, `PropertyCardinality` { Single, UnorderedSet, List, Map } | `src/ModelSync.Core/PropertyState.cs` |
| Value, element reference | `PropertyValue`, `ValueKind.Reference` | `src/ModelSync.Core/Values.cs` |
| Operation record | `Operation`, `OperationType` | `src/ModelSync.Core/Operations.cs` |
| Model snapshot | `ModelState` (alive view `Elements`, full view `AllElements` incl. tombstones) | `src/ModelSync.Core/ModelState.cs` |
| History, heads, base | `OperationTree` (`Head`, `Lca`, `PathBetween`, `PathFromRoot`, `Reattach`) | `src/ModelSync.Core/OperationTree.cs` |
| Workspace API | `ModelService` (`Checkout`, `Apply`, `Update`, `Commit`, `History`) | `src/ModelSync.Core/ModelService.cs` |
| Syntactic detector | `ConflictDetector.Detect(parentDelta, childDelta)` | `src/ModelSync.Core/ConflictDetector.cs` |
| Native conflict | `Conflict` (`Category`, `MergeType`, `Severity`, `Policy`, `RequiresResolution`, `ConflictKey`) | `src/ModelSync.Core/Conflicts.cs` |
| Native resolver | `ConflictResolver.CreateResolutions` | `src/ModelSync.Core/ConflictResolver.cs` |
| Incremental awareness | `ConflictAwarenessService` | `src/ModelSync.Core/ConflictAwarenessService.cs` |

Supported collection semantics, stated honestly against the specification's table:

| Spec kind | Native support |
|---|---|
| SINGLE | yes (`Single`) |
| SET | yes (`UnorderedSet`, membership by kind + content) |
| LIST | yes (`List`: stable item ids, anchors, tombstones; duplicates allowed) |
| MAP | yes (`Map`) |
| ORDERED_SET | **not supported** as a distinct kind (a list does not enforce uniqueness) |
| BAG | **not supported** |
| multiplicity bounds, containment flag, opposites | **not represented** in the core. Containment is declared to the selector by property name (`SelectionPolicy`). |

## Changes to existing code

The only changes to `ModelSync.Core` are additive, plus one behaviour-neutral
extraction:

| Change | File | Why |
|---|---|---|
| `ModelService` made `partial`; the rebase step of `Update` extracted into `RebaseOntoPublic` (same statements, same order) | `ModelService.cs`, `MergeTransaction.cs` | so `Update` and the new transaction share one rebase implementation |
| `ModelService.Freeze(workspace)` → `FrozenMergeState` | `MergeTransaction.cs` | read-only snapshot of exactly what `Update` would compute |
| `ModelService.ApplyMergeTransaction(workspace, transactionId, expectedHeads…, resolutionOperations)` | `MergeTransaction.cs` | atomic, head-pinned, idempotent publish of host-composed resolutions |
| `OperationTree.Contains(id)` | `OperationTree.cs` | reject duplicate operation ids before mutating |

Characterization: the 223 pre-existing tests still pass unchanged, and
`AllLeftOrAllRight_EqualsNativeUpdateWithTheSameStrategy` proves for every
built-in case that composing all-LEFT / all-RIGHT decisions through the new
path yields the same full state (tombstones included) as the native
`Update(ChildWins)` / `Update(ParentWins)`.

The repository-audit phase added **nothing to `ModelSync.Core`**. Its two
touches outside the research projects are a read-only subscriber count on the
server's `OperationHub` (used by one test to stop racing a live subscription)
and the default containment vocabulary of the research layer's
`SelectionPolicy`, which gained `ownedGeneralizations`.

Outside the core: the server's inline dashboard was replaced by the static
frontend, `--seed-demo` now seeds the research scenario (`--seed-components`
keeps the previous one), and the server gained the `/api/research/*` endpoints.

The workspace editor added one member to the core, again additive:
`ModelService.RemoveWorkspace` (with `OperationTree.RemoveBranch`), which
drops a private branch and the operations only that branch held. It appends
nothing and leaves every remaining replica and the public history unchanged
(`WorkspaceRemovalTests`, D30). Its endpoints (`EditorEndpoints`) and the
conflict recipes use only `Checkout`, `Apply`, `Update`, `Commit` and that
member.

The state-space evaluation added nothing to the core either: the oracle
library in `ModelSync.Exploration` uses only the public API of
`ModelService`. The server references that project and serves
`/api/exploration/*` for the frontend's state-space page
([state-space-evaluation.md](state-space-evaluation.md)).

## Contract interfaces → code

| Contract interface | Implementation |
|---|---|
| `freeze(workspaces)` | `ModelService.Freeze` + `MergeFreezer.Freeze` / `MergeFreezer.FromHistories` → `FrozenMerge` (`src/ModelSync.Research/Freezing/FrozenMerge.cs`) |
| `select(frozen, method, policy)` | `NativeSelector.Select` → `CandidateSelector.Select` (`Selection/`) |
| footprints, graph, hubs | `FootprintCalculator`, `DependencyGraph`, `SelectionPolicy` (`Selection/Structure.cs`) |
| state-derived differences | `StateDiff` (`Selection/Structure.cs`) |
| incremental index | `IncrementalCandidateIndex`, `IncrementalNativeSelector` (`Selection/`) |
| `buildContext(frozen, candidate)` | `ContextBuilder.Build` (`Context/ContextBuilder.cs`) |
| provider abstraction | `ILlmProvider`, `MockProvider`, `ScriptedProvider`, `RecordedProvider`, `RecordingProvider`, `CallLedger` (`Analysis/Llm.cs`); `AnthropicProvider` (`src/ModelSync.Research.Live/`) |
| prompts, schemas, lexicon | `ResearchContracts`, `Lexicon`, `JsonSchemaLite` (`Analysis/Contracts.cs`) — the kit files are embedded verbatim |
| `analyze(payload)` | `SemanticAnalyzer.AnalyzeAsync` (`Analysis/SemanticAnalyzer.cs`) |
| `group(...)` | `GroupBuilder.Build`, `EffectClosure` (`Resolution/DecisionGroups.cs`) |
| `enumeratePlans(group, frozen)` | `PlanGenerator`, `TransactionComposer`, `StructuralValidator` (`Resolution/Plans.cs`) |
| decision gate | `DecisionGate.Validate`, `DecisionGate.MergeGate` (`Resolution/DecisionGate.cs`) |
| `decide(group, plans)` | `Reconciler.DecideAsync`, `Reconciler.GateExternalDecision` (`Resolution/Reconciler.cs`) |
| `apply(decisions, frozen)` | `Reconciler.Compose`, `Reconciler.Apply` → `ModelService.ApplyMergeTransaction` |
| scorer | `EvidenceScorer` (`Evaluation/Scoring.cs`) |
| cases, oracle, generator | `BenchmarkCase`, `CaseOracle`, `SyntheticCaseLibrary`, `CaseGenerator` (`Evaluation/`) |
| runner, records, reports | `BenchmarkRunner`, `RunRecord`, `ReportWriter` (`Evaluation/`) |
| kit fixtures | `KitFixtures` (`Evaluation/KitFixtures.cs`) |
| CLI | `src/ModelSync.Research.Cli/Program.cs` (`modelsync-research`) |

The kit's Python reference (`reference/contracts.py`) is ported, not wrapped:
`select` → `CandidateSelector.Select`, `validate_decision` / `merge_gate` →
`DecisionGate`, `score` / `coverage` → `EvidenceScorer`. Parity is tested on
the kit's own fixtures, including all 36 rows of `smoke-results.json`.

## Native integration acceptance criteria → tests

All tests are in `tests/ModelSync.Tests/Research/` and run against the real
`ModelService`.

| # | Criterion (integration contract) | Tests |
|---|---|---|
| 1 | Existing tests pass; original history retained; actual native merge | the 223 legacy tests; `OriginalHistories_AreRetainedUnchanged_ResolutionsAreAppended`; `AllLeftOrAllRight_EqualsNativeUpdateWithTheSameStrategy` |
| 2 | rename/rename and delete/modify need side choices, both results visible | `RenameRename_RequiresASideChoice_AndBothChoicesAreVisible`, `DeleteModify_RequiresASideChoice_AndBothChoicesAreVisible` |
| 2 | invalid mandatory abstain leaves heads unchanged | `InvalidMandatoryAbstain_IsRejected_AndLeavesAllHeadsUnchanged` |
| 2 | ordered list under existing semantics, no index inference | `OrderedList_IsResolvedByStableItemIdentity_NotByIndex`, `AutomaticNativeRepairs_NeedNoDecision_ButAreAlwaysPartOfTheTransaction` |
| 3 | compatible additions on the same owner produce a candidate with empty static result | `DifferentPropertyAdditionsUnderSameOwner_BecomeCandidate_WithEmptyStaticResult` |
| 3 | LEFT/RIGHT compensation keeps independent edits and history | `SemanticLeft_…`, `SemanticRight_…`, `SemanticResolution_PreservesIndependentEditsOfBothBranches` |
| 3 | ABSTAIN: zero operations, both effects retained | `SemanticAbstain_CreatesZeroOperations_MergesBothEffects_AndRecordsTheFindingAsUnresolved` |
| 3 | semantic failure recorded distinctly | `SemanticFailure_IsRecordedDistinctly_FromAbstentionAndFromNoConflict` |
| 4 | mixed group forbids ABSTAIN | `MixedGroup_ForbidsAbstain` |
| 4 | overlapping plans, composition | `IndependentFindings_FormSeparateGroups_CoupledOnesAreMerged`, `SameDecisionsOnSameHeads_ProduceTheSameTransaction` |
| 4 | no possible mandatory plan blocks without publication | `NoFeasibleMandatoryPlan_BlocksBeforeAskingTheAnalyst` |
| 4 | stale, malformed, unknown plan, timeout, budget | `EveryFailurePath_IsDistinct_AndChangesNoModel` (9 paths), `BudgetExhaustion_…`, `StaleTransaction_IsNotPublished` |
| 4 | duplicate apply does not duplicate events | `DuplicateApply_DoesNotDuplicateEvents`, `RepeatedPublish_IsIdempotent` |
| 5 | six scenario families with exact provenance or explicit status | **Blocked for the originals** — only self-authored analogues exist (`SyntheticCaseLibrary`), labelled `SYNTHETIC_ANALOGUE`; see [implementation-status.md](implementation-status.md) |
| 6 | offline benchmark end to end, archived, tagged mock | `OfflineBenchmark_RunsEveryCaseAndArm_AndEveryMergeConverges`, `Reports_AreBuiltFromRunRecordsOnly_AndRoundTrip`; archive in `research/results/offline-mock-v1/` |

Selection and context acceptance tests (specification §12) are listed in
[context-selection.md](context-selection.md).

## Source-derived models and host-side validation

Added in the repository-audit phase, all outside the core:

| Concern | Code | Relation to native semantics |
|---|---|---|
| Original cases as native histories | `Original/UmlNativeEncoder.cs` | Ordinary operations (create, set, unset, add/remove set item, delete) with source GUIDs as element ids. Applied through checkout / apply / commit / update. No native rule is changed or bypassed; see [original-cases.md](original-cases.md). |
| Reconstruction check | `Original/OriginalCaseLibrary.cs` | Reads replayed `ModelState`s; compares their projection with the graph-level reconstruction. |
| Structural validation | `Validation/UmlProfileValidator.cs` | Reads a final `ModelState`; changes nothing and, by default, blocks nothing. |
| Experiment budget, durable sessions | `Analysis/Llm.cs` (`SharedBudget`), `Evaluation/RunStore.cs` | Around the pipeline; the transaction path is untouched. |

### What the structural validator checks — and what it does not

The core has no schema: it replays totally and enforces neither containment
nor multiplicity. That is native behaviour and is not changed. The validator
is a reader for models in the UML class-model profile (the original-case
encoding and the built-in cases):

| Check | Status |
|---|---|
| `containment-single-owner` — at most one owner | evaluated |
| `containment-acyclic` — no ownership cycle | evaluated |
| `containment-owner-present` — every element but a root package is owned | evaluated |
| `reference-endpoints` — references point at existing elements of an admissible kind (a container still listing a soft-deleted child is not counted) | evaluated |
| `generalization-acyclic` — no classifier is its own ancestor (both encodings) | evaluated |
| `multiplicity-bounds` — bounds well-formed, lower ≤ upper | evaluated |
| `members-distinguishable` — features of a classifier have distinct names per kind | evaluated |
| `association-end-opposites` | **not evaluated** — ends are properties of their association here |
| `collection-ordering-uniqueness` | **not evaluated** — no ordered or bag-valued feature is represented |
| `inherited-feature-restrictions` | **not evaluated** — needs authoritative requirements, which the sources lack |

This is a stated subset, not "UML validity". Only the final state is judged
(intermediate states of a replay may violate the rules), against its own
baseline: violations the base model already had are reported separately from
those a merge introduced. Nothing from an oracle and no requirement text is
used. Each run record carries the three lists; the checks do not gate
publication. Making them gate is a policy decision that has not been taken.

## Known gaps against the contract

Stated precisely so nothing is mistaken for done:

- **No reproduction of a published result.** The ten MODELS 2025 cases are
  imported and run through the pipeline with the mock provider; no model has
  been called. The published lexicon is used only by `reference-original`.
- **No live run.** The live provider is implemented and compiled, never
  executed. Whether the kit's schemas are accepted as-is by the provider's
  structured-output feature is untested.
- **`reference-original` builds prompts and parses published responses; it
  has not been run.**
- **No Arachne case studies.** The Ecore/ModelSet applicability evaluation is
  in a project of its own (`ModelSync.Research.Corpus`, Core only) and is
  described in [modelset-applicability.md](modelset-applicability.md). It
  measures the representation; it does not exercise concurrent edits or
  merges on imported metamodels.
- **No ordered-set or bag collection kind, and no enforcement of bounds,
  types, containment or opposites** in the core. Measured on ModelSet, not
  changed.
- **No agentic (tool-using) arm, no global-inventory arm.**
- **Footprint derivation is not incremental.** The candidate join is; the
  native adapter re-derives footprints, graph and native conflicts by replay
  on every update (see [context-selection.md](context-selection.md)).
- **Dependency-safe subdivision of an over-budget context is not implemented.**
  An over-budget task is reported as `CONTEXT_LIMIT` and blocks — which is
  what happens to the scoped arms on the larger original cases at the default cap.
- **Compensation cannot re-add a removed list item** (native semantics: delete
  wins). Such a plan is `UNSUPPORTED`, never approximated.
- **Structural validation is a subset and report-only** (table above). It
  does not gate a merge.
- **Compensation in the `state-scoped` arm can detach an added element
  without deleting it.** Observed with the mock on the synthetic set (66
  orphaned elements over 24 runs); reported by the validator, not fixed.

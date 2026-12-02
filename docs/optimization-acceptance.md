# Optimization v3 — acceptance record

What the specification asked for, which test or command shows it, what was
actually run with which result, and what was not done. Design and results are
in [`optimization-v3.md`](optimization-v3.md).

Tests are in `tests/ModelSync.Tests/Optimization/` unless a path is given. A
test name is a claim the test checks; where a claim is only partly covered, the
row says so.

## 1. Commands that were run

On the commit this document belongs to, Linux, .NET SDK 10.0.115, 4 CPUs,
16 GB. No provider was called by any of them; no API key was in the
environment.

| Command | Exit | Result |
|---|---:|---|
| `dotnet build` | 0 | 0 errors |
| `dotnet test` | 0 | 723 tests: 717 passed, 6 skipped (need the external inputs), 0 failed |
| `dotnet test` with `MODELSYNC_ORIGINAL_CASES` and `MODELSYNC_MODELSET_DIR` set | 0 | 723 passed, 0 skipped |
| `modelsync-research smoke` | 0 | 36/36 selector runs match the kit's reference results |
| `modelsync-research original verify` (with the checkout) | 0 | ten cases import and round-trip as before |
| `dotnet run --project src/ModelSync.Exploration -- all --out <dir> --check` | 0 | every scenario passes its oracle (last scenario: 1,995/1,995 states, 35,910 checks) |
| `benchmark run --cases all --out <new dir>` (six legacy arms, mock) | 0 | 350 runs merged; the per-arm table is identical, line for line, to the one recorded before any of this work |
| `benchmark run --cases all --methods <fifteen arms> --out …/mock-all` | 0 | 800 runs, all MERGED and converged |
| `benchmark select` on `all`, `history`, `history-v2`, `original` | 0 | `research/results/optimization-v3-offline/selection-*` |
| `run_stress.sh` (115 design points × 3 selector families, 5 seeds) | 0 | 970 rows; 5 processes failed OUT_OF_MEMORY (the V1 selector at 10,000 elements × 1,000 changes, every seed) and are in `failures.csv` |
| `benchmark resolve` on `requirements`, `requirements-swapped`, `library`, each report-only and strict | 0 | `…/resolution/` — no mandatory abstention in any |
| `benchmark rescore` / `benchmark replay-resolution` on the seven pilot sessions | 0 | `research/results/live-pilot-v1-derived/` (reproduced from the archive) |
| `benchmark plan --config research/experiments/optimization-pilot.json` | 0 | 54 runs, 62–257 calls, upper bound 3,153,472 tokens; fits the budget in the file |
| `python3 -I make_tables.py` | 0 | tables and figures rebuilt from the raw files |

An earlier attempt to run the whole stress design in one process ended with
exit code 134 (out of memory); a first version of `run_stress.sh` used a
reserved shell variable and measured nothing. Neither produced a figure that is
reported anywhere.

## 2. Mandatory gates

| Gate | Evidence |
|---|---|
| Legacy tests and native exploration invariants unchanged | Full suite green; `ModelSync.Core` has no change in this work; exploration `--check` exit 0. |
| Legacy arms reproducible | Mock table of `--cases all` identical to the pre-change baseline; smoke 36/36; `TheV1Selector_IsUntouched_ByTheNewArms`; `LegacyOptions_ChangeNothing_AndKeepTheirIdentity`; `WithoutTheProtocol_TheDecisionRequestIsTheFirstStudyContract`; `AnOptimizationSetting_EntersTheIdentityOfAnOptimizationArmOnly`; `ACaseWithoutExecutableRequirements_KeepsItsHash`; `TheFirstHistoryCases_AreUntouched_AndTheNewOnesAreSeparate` (hashes as archived). |
| Zero mandatory abstentions | `EveryOptimizationArm_RunsEndToEnd_OnTheMock_WithoutMandatoryAbstention`; `AReasonCode_IsValidated_AndAMandatoryGroupStillCannotAbstain`; `EveryStrategy_DecidesTheSameGroupsAndPlans_AndNoneAbstainsOnAMandatoryGroup`; 800 mock runs with mandatory accepted = expected; `benchmark resolve` exits 1 if one occurs. |
| Accepted transactions head-pinned, atomic, idempotent | `ARepairedTransaction_IsPinnedToItsHeads_Idempotent_AndRefusedWhenStale`, plus the unchanged reconciliation tests of the first study. |
| No original operation lost | `DeleteAgainstExtend_WhenTheDeleteWins_…` (losing operations stay in the branch history); `NativeConflicts_MapToEffectsOfBothBranches_AndReplayStillUsesTheOriginals`; convergence asserted in the end-to-end tests. |
| No newly introduced enforced violation in an accepted strict transaction | `TwoOwners_AreNotRepairedSilently_TheStrictGateRefusesAnAbstainedMerge_…`; `UnderTheStrictGateWithoutRepair_…`; `UnderTheStrictGate_AStrategyChoosesOnlyWhatTheProfileAccepts`; replay of the pilot: 0 violations among 383 published. |
| …and acceptance is not achieved by blocking | Publication rates are reported: pilot replay 383 of 396 published (13 `PROFILE_REJECTED`); resolution study 20/20 and 7/7 published under the strict gate; the live-page rehearsal under the strict gate merges all 27 model-arm runs. |
| No unauthorized deletion of independent effects | `APreExistingElementWhoseMoveLost_ReturnsToItsBaseOwner_AndIsNeverDeleted`; `DependentsOfAStrandedElement_FollowIt_UnrelatedElementsAreUntouched`; `AStrandedElementSomethingAliveStillNeeds_IsNotDeleted_…`; `WithoutADecisionThatExplainsIt_NothingIsRepaired`; preservation 409/409 in the pilot replay. |
| Deterministic canonical task and plan serialization | `TheView_IsDeterministic_AndItsSerializationIsByteStable`; `APayload_IsCanonical_SharesFactsOnce_…`; `Selection_IsDeterministic_IncludingRankingAndPruningLog`; `PackingIsFirstFitDecreasing_Deterministic_…`; `Canonicalization_IsDeterministic_…`; `Generation_IsDeterministic_…`. |
| No oracle leakage | `OracleAndCaseLabels_NeverAppearInAnyPrompt` and `NoPrompt_OfAnyArm_ContainsCaseLabelsPathsHashesOrOracleContent` now iterate over all fifteen arms with discovery and refinement switched on; `ProtocolTwo_GivesEveryPlanAnEffectSummary_AndNeverAnExpectedSide`; `TheStateCompactArm_NeverSeesOperationHistory`. |
| Budget and failure accounting consistent | `BudgetExhaustion_IsItsOwnStatus_ForEveryTaskOfThePack`; `Discovery_UnderAnExhaustedBudget_SendsNothing_…`; `ACallTheBudgetDidNotAllow_IsCountedAsNotSent_…`; `ATaskThePackDoesNotAnswer_IsAskedAgainAlone_AndOtherwiseStaysUnanswered`. |
| No unsupported capability silently approximated | `AnInfeasibleCombination_IsRejectedWithItsReason_…`; `ADenseOwner_IsCappedAndCounted_AndAnOversizedTaskIsAnExplicitLimit`; `DifferentWordsForOneConcept_AreNotFoundLexically_AndThatIsReported`; out-of-memory rows in `failures.csv`. |

## 3. Requirements by phase

### A — audit and scoring

| Requirement | Evidence |
|---|---|
| A1 a conflict is counted once; duplicates, native confirmations and disagreements are told apart | `CanonicalFindingTests` (9). Raw scores stay as they were. |
| A1 stored runs can be rescored, only against the case and oracle they ran on | `AStoredRun_IsRescoredOnlyWhenCaseAndOracleAreTheOnesItWasRunOn`; all 619 pilot runs rescored. |
| A2 calls by phase, input by component, estimates apart from provider counts | `CallAccountingTests` (6); `accounting.csv`; the phase trace on the live page. |

### B — compact representation

| Requirement | Evidence |
|---|---|
| Identity and alias preservation; union of primary aliases = all operations | `EveryOperation_OfEveryCase_BelongsToExactlyOneEffectOfOneBundle` (50 development cases, both history sets); also enforced on construction. |
| Deterministic serialization | `TheView_IsDeterministic_…`. |
| Native conflict mapping | `NativeConflicts_MapToEffectsOfBothBranches_…`. |
| Net-zero controls | `ANetZeroChange_IsExplicit_AndKeepsItsHistory`; `AReferenceRoundTrip_ShowsTheTransientEndpoint`. |
| Create / attach / rename / type / move | `ACreatedFeature_IsOneBundle_…`; `AMove_IsOneBundle_…`; `EditsOfOneClass_AreNotGrouped_…`; `ADependency_IsALinkBetweenBundles_NotMembership`. |
| Delete / restore | `DeleteAndRestore_IsOneLifecycleEffect_AndWritesAcrossItAreNotFolded`; `ACreatedAndDeletedElement_IsFlagged_NotDropped`. |
| Same-slot writes interleaved with independent writes | `SameSlotWrites_InterleavedWithIndependentWrites_AreOneEffect_InRecordedOrder`. |
| Distinct elements with the same name | `DistinctElementsWithTheSameName_StayDistinctBundles`. |
| Ordered duplicate list values and tombstones | `ListItems_KeepIdentityAnchorAndTombstone_EvenWithDuplicateValues`. |
| Compaction arms; a state arm never sees history | `ACompactArm_SelectsWhatItsLegacyArmSelects_ClosedOverBundles`; `TheStateCompactArm_NeverSeesOperationHistory`. |
| Explicit citation apart from inferred evidence | `ConflictingEvidence_IsKeptApartFromSupportAndDoubt`; `ACitedBundle_StandsForAllItsEffects_AndIsMarkedAsNotPinpointed`. |
| B2 host validation of ids, branch, kinds, cross-branch support | `InvalidEvidence_FailsClosed_AndIsNeverNoConflict`. |
| B2 optional bounded second pass | `Refinement_NarrowsOnlyWithinWhatWasCited_AndKeepsTheFirstPass`. Off by default; **no first-pass against refined metrics exist** — that needs a model. |
| B2 lexicon contamination audit, category-only variant | `research/lexicon/README.md`, `category-only-lexicon-v1.json`, `--lexicon category-only`. **Not compared on development cases with a model.** |

### C — hybrid selector

| Requirement | Evidence |
|---|---|
| Legacy V1 parity | smoke 36/36; `TheV1Selector_IsUntouched_ByTheNewArms`. |
| Mandatory seeds always present | `EveryNativeConflict_IsInATask_AtAnyDepth_AndAcrossHubs` (depth 0 and 2, top-K 1); `AConflictOnAHub_IsKept_…`. |
| Deterministic ties | `Selection_IsDeterministic_IncludingRankingAndPruningLog`. |
| Typed weights, configurable roles, transient paths | `RelationsAreWeightedByKind_AndAWeakChainIsPruned`; `AnUnknownRelation_IsAGenericReference_…`; `ATransientReference_JoinsTheUnits_…`. |
| Disconnected candidate recovery in a supported fixture | `ADisconnectedPair_WithSharedTokens_IsRecoveredByTheHybridArmOnly`; `Tokenization_…`. |
| A candidate is not a conflict | `ALexicalCandidate_IsATaskToLookAt_NotAConflict`. |
| No giant component from namespace-only chains | `NamespaceOnlyChains_FormNoTask`. |
| One-to-many evidence kept together | `AOneToManyInteraction_StaysInOneTask`. |
| Bridge interactions tracked | `AWeakLink_DoesNotMergeTwoRegions_ItGetsABridgeTask`. |
| A very dense component gives an explicit limit | `ADenseOwner_IsCappedAndCounted_AndAnOversizedTaskIsAnExplicitLimit`. |
| Global discovery: validation, malformed ids, budget, tiling | `AValidProposal_…`; `AnInvalidProposal_…` (5 cases); `Discovery_UnderAnExhaustedBudget_…`; `ALargeInventory_IsTiled_…`. |
| Original cases, with conversion loss accounted for | `selection-original/selection.csv` (counts only). The import report of the first study is unchanged. |
| Matched state arm | `TheStateArm_SeedsFromStateDifferencesOnly`. |
| Embedding retrieval | **Not implemented.** |

### D — context, packing, retrieval

| Requirement | Evidence |
|---|---|
| D1 shared facts once, omissions stated, nothing dropped to meet a cap | `APayload_IsCanonical_SharesFactsOnce_…`; `ALargeCollection_IsGivenBySizeAndRelevantMembers_NotInFull`. |
| D1 exact tokenizer where a provider has one | **Not implemented** — estimates are characters / 4 and labelled. |
| D2 first-fit decreasing, tasks validated independently, unreturned ≠ no conflict | `PackingIsFirstFitDecreasing_…`; `OnePack_WithSeveralConflicts_…`; `ATaskThePackDoesNotAnswer_…`; `OverlappingTasks_ReportingTheSameEvidence_KeepTheFirstReport`. |
| D2 packed against unpacked | `--packing none` exists and changes the plan; **no model comparison exists.** |
| D3 same input and script → same transcript; invalid ids rejected; bounded | `TheRetrievalLoop_ServesPinnedContext_AndTheSameScriptGivesTheSameTranscript`; `TheRetrievalLoop_IsBounded_AndEndsAsInsufficientContext` (3 behaviours); `OutsideTheAdaptiveArm_NeedContext_…`. |
| D3 `get_requirements` | Not a separate read: every requirement is in every payload (there is no safe filter). |

### E — resolution

| Requirement | Evidence |
|---|---|
| Delete/modify, both choices | `DeleteAgainstExtend_WhenTheDeleteWins_…`, `…WhenTheExtensionWins_NothingNeedsRepair`. |
| Multi-owner | `TwoOwners_AreNotRepairedSilently_…`. |
| Ownerless operation | `APreExistingElementWhoseMoveLost_ReturnsToItsBaseOwner_…`; `AMovedPreExistingElement_GoesHome_OrIsReportedWhenItsHomeIsGone`. |
| Cascading dependents against an independent shared reference | `DependentsOfAStrandedElement_FollowIt_…`; `AStrandedElementSomethingAliveStillNeeds_…`; `AReferenceWrittenDuringTheMergeToARemovedElement_…`. |
| Stale heads, duplicate apply, nothing on a blocked merge | `ARepairedTransaction_IsPinnedToItsHeads_…`. |
| Valid under one profile, invalid under another | `TheSameMerge_IsValidUnderOneProfile_AndInvalidUnderAnother`. |
| Report-only fixtures unchanged | `AStoredRun_ReplayedUnderTheLegacyTreatment_ReproducesItself`; pilot replay. |
| E1 bounded joint assignments | **Not implemented** (optional). |
| E3 plan effect summaries without an expected side | `ProtocolTwo_GivesEveryPlanAnEffectSummary_AndNeverAnExpectedSide`. |
| E3 LEFT-only, RIGHT-only, both valid, both invalid, no preference, benign | `TheRequirementAwareRule_DecidesByRequirements_AndMarksItsFallback` (6 cases); `CompatibleChanges_NeedNoDecision_AndAreBothKept`. |
| E3 position check | `ExchangingTheBranches_ExchangesARequirementDecision_…`. The fallback is positional by rule (LEFT on a tie) and flagged. |
| E3 no-model baseline | `TheRuleAlone_AlreadyMeetsTheDecidableRequirements_…`; `tables/resolution.md`. |

### F — incremental selection

**Not implemented.** The V1 incremental index of the first study is unchanged;
the hybrid selector is batch only. Timing figures in `tables/scale.md` are
batch, single runs.

### G — benchmarks

| Requirement | Evidence |
|---|---|
| G1 old cases keep hashes and scores | `TheFirstHistoryCases_AreUntouched_…` (hashes as in the archived manifests). |
| G1 matched traces: equal states, different oracle, no leak to state arms | `AMatchedPair_HasIdenticalBranchEndStates_…`; `TheTracePredicate_SeparatesTheMatchedTraces_…`; `AStateArm_ReceivesIdenticalInput_ForBothTraces_…`. |
| G2 factors, seeds, actual counts, rejected combinations | `Generation_IsDeterministic_AndRecordsTheActualCounts`; `AnInfeasibleCombination_IsRejectedWithItsReason_…`; five seeds per point in the archived design. |
| G2 oracle from what is planted; branch-local validity; preservation beyond ELEMENT_ALIVE | `APlantedConflict_IsRealInTheMerge_AndEachBranchAloneIsValid` (2 domains × distances); `ANegativeControl_HasNoPlantedIncompatibility`; `HistoryLength_GrowsTheHistory_NotTheNetChange`. |
| G2 sizes 100 … 100,000 | 100, 1,000 and 10,000 were run. **100,000 was not run.** |
| G2 several domains | class and component. **Behaviour tree not generated.** |
| G3 every arm selectable from CLI and live page | `--methods`; `TheOptimizationArms_AndTheirSettings_AreSelectable_PlannedAndRehearsed` (`tests/ModelSync.Tests/LiveRunPageTests.cs`). |
| G3 requirement-aware deterministic baseline | `DecisionStrategies.RequirementAware`, `benchmark resolve`. |
| G4 offline plan of a development pilot, no execution | `research/experiments/optimization-pilot.json`, `optimization-pilot/plan.json`. **Not run.** |
| G4 held-out case set, frozen V2 policy, final evaluation | **Not done.** Nothing here is held out; the policy version is frozen on development data only. |
| Tables and figures | `research/results/optimization-v3-offline/tables/`, `figures/` — selection, scale, mechanics, resolution. A token-against-recall frontier needs recall, which needs a model: **the frontier exists only for the six legacy arms of the pilot; for the new arms only tokens and coverage exist.** |

## 4. Owner decisions that remain

1. Whether to run the prepared development pilot
   (`research/experiments/optimization-pilot.json`): provider, model, effort and
   the budget in the file. Nothing was run.
2. Whether the typed/hybrid policy `hybrid-selection/1` is to be frozen as is,
   and which held-out cases a final evaluation uses.
3. Whether the strict gate with repair, the decision protocol 2 and the
   category-only lexicon become part of the main treatment or stay ablations.
4. Whether the size-aware arm (choose `changed-compact` when everything fits one
   request, the typed selector otherwise) and the incremental index are wanted.
5. Carried over: the published lexicon in controlled arms, the
   `reference-original` arm, the licence of the benchmark repository.

## 5. Secrets and restricted material

The diff of this work was searched for key-shaped strings (`sk-`, `api_key`
assignments, bearer headers) and for content of the benchmark repository: none.
`selection-original/` holds case ids and counts only; its trace file was not
written (`--summary-only`). Requests are not captured in any archived session.

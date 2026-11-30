using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Research;

/// <summary>
/// The native integration acceptance criteria of the integration contract,
/// executed against the real <see cref="ModelService"/> — no reference mock
/// of the merge engine is involved anywhere.
/// </summary>
public class NativeReconciliationTests
{
    // ---------------------------------------------------------------- criterion 1: history

    [Theory]
    [InlineData("ov1", MockDecider.PreferLeft)]
    [InlineData("ov4", MockDecider.PreferRight)]
    [InlineData("combined-4c-4n", MockDecider.PreferLeft)]
    public async Task OriginalHistories_AreRetainedUnchanged_ResolutionsAreAppended(string caseId, MockDecider decider)
    {
        var definition = Lab.Case(caseId);
        var (runtime, trace) = await Lab.Run(caseId, decider: decider);
        Assert.Equal("APPLIED", trace.Apply!.Status);

        var history = runtime.Service.History(CaseRuntime.LeftWorkspace);
        var originals = definition.Case.BaseOperations.Select(o => o with { WorkspaceId = CaseRuntime.SeedWorkspace })
            .Concat(definition.Case.RightOperations.Select(o => o with { WorkspaceId = CaseRuntime.RightWorkspace }))
            .Concat(definition.Case.LeftOperations.Select(o => o with { WorkspaceId = CaseRuntime.LeftWorkspace }))
            .ToList();

        // Every original operation is still there, field for field, in canonical order ...
        Assert.Equal(originals, history.Take(originals.Count));
        // ... followed only by resolution operations.
        var appended = history.Skip(originals.Count).ToList();
        Assert.All(appended, op => Assert.True(op.IsResolution));
        Assert.Equal(trace.Transaction.Operations.Select(o => o.Id), appended.Select(o => o.Id));
    }

    // ---------------------------------------------------------------- criterion 2: native conflicts need side choices

    [Fact]
    public async Task RenameRename_RequiresASideChoice_AndBothChoicesAreVisible()
    {
        var (leftRun, leftTrace) = await Lab.Run("syn-rename-rename", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft);
        var group = Assert.Single(leftTrace.Groups);
        Assert.Equal(GroupKind.Syntactic, group.Kind);
        Assert.Equal("ElectricDevice", Lab.Single(Lab.LeftModel(leftRun), "device", "name"));

        var (rightRun, _) = await Lab.Run("syn-rename-rename", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferRight);
        Assert.Equal("PoweredDevice", Lab.Single(Lab.LeftModel(rightRun), "device", "name"));
    }

    [Fact]
    public async Task DeleteModify_RequiresASideChoice_AndBothChoicesAreVisible()
    {
        var (leftRun, leftTrace) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft);
        Assert.Equal(GroupKind.Syntactic, Assert.Single(leftTrace.Groups).Kind);
        Assert.False(Lab.Alive(Lab.LeftModel(leftRun), "heater")); // the delete wins

        var (rightRun, _) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferRight);
        var model = Lab.LeftModel(rightRun);
        Assert.True(Lab.Alive(model, "heater"));                    // native recreation, not a destructive undo
        Assert.True(Lab.Owns(model, "heater", "ownedAttributes", "attr-wattage"));
    }

    [Fact]
    public async Task OrderedList_IsResolvedByStableItemIdentity_NotByIndex()
    {
        var (leftRun, leftTrace) = await Lab.Run("syn-list-order", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft);
        var (rightRun, _) = await Lab.Run("syn-list-order", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferRight);
        Assert.Equal(ConflictCategory.ListOrder, Assert.Single(Assert.Single(leftTrace.Groups).MandatoryConflicts).Native.Category);

        var leftWins = Lab.List(Lab.LeftModel(leftRun), "controller", "steps");
        var rightWins = Lab.List(Lab.LeftModel(rightRun), "controller", "steps");
        Assert.Equal(new[] { "initialize", "selfCheck", "log", "run" }, leftWins);
        Assert.Equal(new[] { "initialize", "log", "selfCheck", "run" }, rightWins);
    }

    [Fact]
    public async Task InvalidMandatoryAbstain_IsRejected_AndLeavesAllHeadsUnchanged()
    {
        var provider = new HybridProvider(payload => HybridProvider.Ok(HybridProvider.Decision(payload, "ABSTAIN", null)),
            MockAnalyst.NoConflict);
        var definition = Lab.Case("syn-rename-rename");
        var runtime = CaseRuntime.Materialize(definition.Case);
        var before = Lab.Heads(runtime);
        var beforeHash = StateHasher.HistoryHash(Lab.LeftModel(runtime));

        var trace = await new ResearchPipeline(provider).RunAsync(runtime.Service, CaseRuntime.LeftWorkspace, new PipelineOptions());

        var decision = Assert.Single(trace.Decisions);
        Assert.Equal(DecisionStatuses.MandatoryAbstainRejected, decision.Status);
        Assert.Equal(2, decision.Attempts); // retried once within the bound, never accepted
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status);
        Assert.Equal("BLOCKED", trace.Apply!.Status);
        Assert.Equal(before, Lab.Heads(runtime));
        Assert.Equal(beforeHash, StateHasher.HistoryHash(Lab.LeftModel(runtime)));
    }

    // ---------------------------------------------------------------- criterion 3: semantic groups

    [Fact]
    public async Task SemanticLeft_CompensatesTheRightEffect_AndKeepsEverythingElse()
    {
        var (runtime, trace) = await Lab.Run("ov4", decider: MockDecider.PreferLeft);
        Assert.Equal(GroupKind.Semantic, Assert.Single(trace.Groups).Kind);

        var model = Lab.LeftModel(runtime);
        Assert.True(Lab.Alive(model, "attr-volts"));
        Assert.True(Lab.Alive(model, "attr-amperes"));
        Assert.False(Lab.Alive(model, "attr-power"));
        Assert.False(Lab.Owns(model, "device", "ownedAttributes", "attr-power")); // no dangling containment left behind
        Assert.Empty(StructuralValidator.DanglingReferences(model));
    }

    [Fact]
    public async Task SemanticRight_CompensatesTheLeftEffect()
    {
        var (runtime, _) = await Lab.Run("ov4", decider: MockDecider.PreferRight);
        var model = Lab.LeftModel(runtime);
        Assert.False(Lab.Alive(model, "attr-volts"));
        Assert.False(Lab.Alive(model, "attr-amperes"));
        Assert.True(Lab.Alive(model, "attr-power"));
    }

    [Fact]
    public async Task SemanticAbstain_CreatesZeroOperations_MergesBothEffects_AndRecordsTheFindingAsUnresolved()
    {
        var (runtime, trace) = await Lab.Run("ov4", decider: MockDecider.AbstainWhenAllowed);

        var decision = Assert.Single(trace.Decisions);
        Assert.Equal(DecisionStatuses.SemanticAbstain, decision.Status);
        Assert.Null(decision.PlanId);
        Assert.Equal(TransactionStatuses.Ready, trace.Transaction.Status); // abstention does not block
        Assert.Empty(trace.Transaction.Operations);                        // zero resolution operations
        Assert.Single(trace.Transaction.UnresolvedFindingIds);             // recorded, not claimed safe
        Assert.Equal("APPLIED", trace.Apply!.Status);

        var model = Lab.LeftModel(runtime);
        Assert.All(new[] { "attr-volts", "attr-amperes", "attr-power" }, id => Assert.True(Lab.Alive(model, id)));
    }

    [Fact]
    public async Task SemanticResolution_PreservesIndependentEditsOfBothBranches()
    {
        // Scoped candidates: the unrelated additions are in no finding, so no side choice can touch them.
        foreach (var decider in new[] { MockDecider.PreferLeft, MockDecider.PreferRight })
        {
            var (runtime, trace) = await Lab.Run("combined-4c-4n", decider: decider);
            Assert.Equal("APPLIED", trace.Apply!.Status);
            var model = Lab.LeftModel(runtime);
            Assert.All(new[] { "noise-l1", "noise-l2", "noise-r1", "noise-r2" }, id => Assert.True(Lab.Alive(model, id)));
        }
    }

    [Fact]
    public async Task SemanticFailure_IsRecordedDistinctly_FromAbstentionAndFromNoConflict()
    {
        var malformed = new HybridProvider(_ => LlmResponse.Ok("{ not json"));
        var (runtime, trace) = await Lab.Run("ov4", provider: malformed);
        Assert.Equal(DecisionStatuses.InvalidSchema, Assert.Single(trace.Decisions).Status);
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status); // default research policy
        Assert.False(Lab.Alive(Lab.LeftModel(runtime), "attr-power"));

        // The separately labelled operational arm merges, but says what really happened.
        var (skipRuntime, skipTrace) = await Lab.Run("ov4", provider: new HybridProvider(_ => LlmResponse.Ok("{ not json")),
            configure: o => o with { Reconciler = o.Reconciler with { SemanticFailurePolicy = SemanticFailurePolicy.SkipSemanticOnError } });
        Assert.Equal(TransactionStatuses.Ready, skipTrace.Transaction.Status);
        Assert.Equal(DecisionStatuses.NotAnalyzed, skipTrace.Transaction.GroupOutcomes.Values.Single());
        Assert.True(skipTrace.Transaction.OperationalFallbackUsed);
        Assert.Empty(skipTrace.Transaction.Operations);
        Assert.Single(skipTrace.Transaction.UnresolvedFindingIds);
        Assert.True(Lab.Alive(Lab.LeftModel(skipRuntime), "attr-power"));

        // NO_CONFLICT and INSUFFICIENT_CONTEXT are different answers again.
        var (_, none) = await Lab.Run("ov4", analyst: MockAnalyst.NoConflict);
        Assert.True(Assert.Single(none.Analyses).IsNoConflict);
        var (_, insufficient) = await Lab.Run("ov4", analyst: MockAnalyst.InsufficientContext);
        Assert.Equal(AnalysisStatus.InsufficientContext, Assert.Single(insufficient.Analyses).Status);
        Assert.False(Assert.Single(insufficient.Analyses).IsNoConflict);
    }

    // ---------------------------------------------------------------- criterion 4: mixed groups and failure paths

    [Fact]
    public async Task MixedGroup_ForbidsAbstain()
    {
        var provider = new HybridProvider(payload => HybridProvider.Ok(HybridProvider.Decision(payload, "ABSTAIN", null)));
        var (runtime, trace) = await Lab.Run("ov1", provider: provider);

        Assert.Equal(GroupKind.Mixed, Assert.Single(trace.Groups).Kind);
        Assert.Equal(DecisionStatuses.MandatoryAbstainRejected, Assert.Single(trace.Decisions).Status);
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status);
        Assert.True(Lab.Alive(runtime.Service.GetModel(ModelService.PublicWorkspaceId), "heater")); // nothing published

        // The mandatory and the semantic request use different prompts and schemas.
        Assert.Contains(provider.Requests, r => r.Purpose == LlmPurposes.MandatoryDecision &&
                                                r.SchemaName == ResearchContracts.MandatoryDecisionSchema);
        Assert.DoesNotContain(provider.Requests, r => r.Purpose == LlmPurposes.SemanticDecision);
    }

    public static IEnumerable<object[]> FailurePaths() => new[]
    {
        new object[] { "unknown-plan", DecisionStatuses.InvalidPlan },
        new object[] { "wrong-side-plan", DecisionStatuses.InvalidPlan },
        new object[] { "raw-operations", DecisionStatuses.InvalidSchema },
        new object[] { "malformed", DecisionStatuses.InvalidSchema },
        new object[] { "stale-heads", DecisionStatuses.Stale },
        new object[] { "unknown-group", DecisionStatuses.UnknownGroup },
        new object[] { "timeout", LlmErrors.Timeout },
        new object[] { "refusal", LlmErrors.Refusal },
        new object[] { "provider-error", LlmErrors.ProviderError }
    };

    [Theory]
    [MemberData(nameof(FailurePaths))]
    public async Task EveryFailurePath_IsDistinct_AndChangesNoModel(string failure, string expectedStatus)
    {
        LlmResponse Decide(JsonObject payload)
        {
            var good = HybridProvider.Decision(payload, "LEFT", HybridProvider.PlanId(payload, "LEFT"));
            switch (failure)
            {
                case "unknown-plan": good["planId"] = "p-does-not-exist"; break;
                case "wrong-side-plan": good["planId"] = HybridProvider.PlanId(payload, "RIGHT"); break;
                case "raw-operations": good["operations"] = new JsonArray(new JsonObject { ["type"] = "DeleteElement", ["elementId"] = "device" }); break;
                case "malformed": return LlmResponse.Ok("LEFT, obviously");
                case "stale-heads": good["expectedHeads"] = new JsonObject { ["left"] = "old", ["right"] = "old" }; break;
                case "unknown-group": good["groupId"] = "g-other"; break;
                case "timeout": return LlmResponse.Fail(LlmErrors.Timeout, "no answer");
                case "refusal": return LlmResponse.Fail(LlmErrors.Refusal, "declined");
                case "provider-error": return LlmResponse.Fail(LlmErrors.ProviderError, "503");
            }

            return HybridProvider.Ok(good);
        }

        var runtime = CaseRuntime.Materialize(Lab.Case("syn-rename-rename").Case);
        var heads = Lab.Heads(runtime);
        var trace = await new ResearchPipeline(new HybridProvider(Decide, MockAnalyst.NoConflict))
            .RunAsync(runtime.Service, CaseRuntime.LeftWorkspace, new PipelineOptions());

        Assert.Equal(expectedStatus, Assert.Single(trace.Decisions).Status);
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status);
        Assert.Empty(trace.Transaction.Operations);
        Assert.Equal(heads, Lab.Heads(runtime));
        Assert.Equal("ElectricDevice", Lab.Single(Lab.LeftModel(runtime), "device", "name")); // own edit only, no merge
    }

    [Fact]
    public async Task BudgetExhaustion_IsAnExecutionFailure_NotANoConflictResult()
    {
        // One call allowed: the analysis uses it, the mandatory decision cannot be asked.
        var (runtime, trace) = await Lab.Run("syn-rename-rename", analyst: MockAnalyst.NoConflict,
            configure: o => o with { Budget = new LlmBudget(MaxCalls: 1) });
        Assert.Equal(LlmErrors.BudgetExhausted, Assert.Single(trace.Decisions).Status);
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status);
        Assert.Contains(trace.Calls, c => c.Error == LlmErrors.BudgetExhausted); // recorded, not hidden

        // No budget at all: the candidate is not analysed and the merge is blocked.
        var (_, none) = await Lab.Run("ov4", configure: o => o with { Budget = new LlmBudget(MaxCalls: 0) });
        Assert.Equal(AnalysisStatus.BudgetExhausted, Assert.Single(none.Analyses).Status);
        Assert.Equal(TransactionStatuses.Blocked, none.Transaction.Status);
        _ = runtime;
    }

    [Fact]
    public async Task AnalystCitingUnknownEvidence_IsRejected_NotTrusted()
    {
        var provider = new ScriptedProvider(request =>
        {
            var payload = JsonNode.Parse(request.DataMessages[^1])!;
            return LlmResponse.Ok(new JsonObject
            {
                ["candidateId"] = payload["candidateId"]!.GetValue<string>(),
                ["status"] = "ANALYZED",
                ["findings"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "SEMANTIC", ["lexiconType"] = "DOMAIN_OVERLAP",
                    ["leftOperationIds"] = new JsonArray("L-9999"), // fabricated id
                    ["rightOperationIds"] = new JsonArray("R-0001"),
                    ["elementIds"] = new JsonArray("device"),
                    ["rationale"] = "made up"
                })
            }.ToJsonString());
        });

        var (_, trace) = await Lab.Run("ov4", provider: provider);
        var analysis = Assert.Single(trace.Analyses);
        Assert.Equal(AnalysisStatus.InvalidEvidence, analysis.Status);
        Assert.Empty(analysis.Findings);
        Assert.Equal(2, analysis.Attempts);
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status);
    }

    [Fact]
    public async Task StaleTransaction_IsNotPublished()
    {
        var (runtime, trace) = await Lab.Run("ov4", configure: o => o with { Publish = false });
        Assert.Equal(TransactionStatuses.Ready, trace.Transaction.Status);

        // The workspace moves on after the freeze.
        runtime.Service.Apply(CaseRuntime.LeftWorkspace, Op.Set("switch", "name", "Toggle", CaseRuntime.LeftWorkspace));
        var heads = Lab.Heads(runtime);

        var outcome = Reconciler.Apply(runtime.Service, trace.Frozen, trace.Transaction);
        Assert.Equal("STALE", outcome.Status);
        Assert.Equal(heads, Lab.Heads(runtime));
        Assert.False(Lab.Alive(Lab.LeftModel(runtime), "attr-power")); // the public delta was not even pulled
    }

    [Fact]
    public async Task DuplicateApply_DoesNotDuplicateEvents()
    {
        var (runtime, trace) = await Lab.Run("ov4", configure: o => o with { Publish = false });

        Assert.Equal("APPLIED", Reconciler.Apply(runtime.Service, trace.Frozen, trace.Transaction).Status);
        var history = runtime.Service.History(CaseRuntime.LeftWorkspace).Select(o => o.Id).ToList();

        Assert.Equal("ALREADY_APPLIED", Reconciler.Apply(runtime.Service, trace.Frozen, trace.Transaction).Status);
        Assert.Equal(history, runtime.Service.History(CaseRuntime.LeftWorkspace).Select(o => o.Id));
        Assert.Equal(history.Count, history.Distinct().Count());
    }

    [Fact]
    public async Task SameDecisionsOnSameHeads_ProduceTheSameTransaction()
    {
        var (_, first) = await Lab.Run("combined-4c-4n", configure: o => o with { Publish = false });
        var (_, second) = await Lab.Run("combined-4c-4n", configure: o => o with { Publish = false });
        Assert.Equal(first.Transaction.Id, second.Transaction.Id);
        Assert.Equal(first.Transaction.Operations.Select(o => (o.Id, o.ToString())), second.Transaction.Operations.Select(o => (o.Id, o.ToString())));
        Assert.Equal(first.Transaction.PreviewLogicalHash, second.Transaction.PreviewLogicalHash);
    }

    // ---------------------------------------------------------------- plans

    [Fact]
    public void PlansAreSideChoicesForTheGroupOnly_WithStableRevisionBoundIds()
    {
        var frozen = CaseRuntime.Materialize(Lab.Case("combined-2c-2n").Case).Freeze();
        var groups = GroupBuilder.Build(frozen, Array.Empty<Finding>());
        var group = Assert.Single(groups); // only the delete/modify conflict is mandatory
        var plans = PlanGenerator.Enumerate(frozen, groups, group);

        Assert.Equal(new[] { "LEFT", "RIGHT" }, plans.Select(p => p.Side));
        Assert.All(plans, p => Assert.True(p.Feasible));
        Assert.All(plans, p => Assert.Equal(frozen.Heads, p.Heads));
        Assert.NotEqual(plans[0].Id, plans[1].Id);
        Assert.NotEqual(plans[0].PreviewHash, plans[1].PreviewHash);
        // A plan leaves every operation outside the group alone.
        Assert.All(plans, p => Assert.True(p.PreservedOperationCount >= frozen.LeftOps.Count + frozen.RightOps.Count - 4));
        Assert.Equal(plans.Select(p => p.Id), PlanGenerator.Enumerate(frozen, groups, group).Select(p => p.Id));
    }

    [Fact]
    public void RestoringARemovedListItem_IsUnsupported_NotFaked()
    {
        // Left removes a list item; a finding blames that removal; RIGHT would have to re-add the item.
        var baseOps = new[] { Op.Create("doc"), Op.Insert("doc", "lines", "i1", "first", null), Op.Insert("doc", "lines", "i2", "second", "i1") };
        var left = new[] { Op.RemoveItem("doc", "lines", "i2") };
        var right = new[] { Op.Set("doc", "title", "Report") };
        var frozen = MergeFreezer.FromHistories(baseOps, left, right);
        Assert.Empty(frozen.NativeConflicts);

        var finding = new Finding("f-1", "c-1", "SEMANTIC", "UNKNOWN", new[] { "L-0001" }, new[] { "R-0001" }, new[] { "doc" }, "test",
            new[] { "L-0001" }, new[] { "R-0001" });
        var groups = GroupBuilder.Build(frozen, new[] { finding });
        var plans = PlanGenerator.Enumerate(frozen, groups, Assert.Single(groups));

        var rightPlan = plans.Single(p => p.Side == "RIGHT");
        Assert.Equal(PlanStatus.Unsupported, rightPlan.Status);
        Assert.Empty(rightPlan.ResolutionOperations);
        Assert.Equal(PlanStatus.Feasible, plans.Single(p => p.Side == "LEFT").Status); // undoing the title is expressible
    }

    [Fact]
    public async Task NoFeasibleMandatoryPlan_BlocksBeforeAskingTheAnalyst()
    {
        // A mixed group whose compensation is unsupported on BOTH sides cannot be decided at all.
        var baseOps = new[]
        {
            Op.Create("doc"), Op.Set("doc", "title", "Draft"),
            Op.Insert("doc", "lines", "i1", "first", null), Op.Insert("doc", "lines", "i2", "second", "i1"),
            Op.Insert("doc", "notes", "n1", "a", null)
        };
        var service = new ModelService();
        service.Checkout("seed");
        foreach (var op in baseOps)
        {
            service.Apply("seed", op);
        }

        service.Commit("seed");
        service.Checkout("left");
        service.Checkout("right");
        service.Apply("left", Op.Set("doc", "title", "Left title"));
        service.Apply("left", Op.RemoveItem("doc", "lines", "i2"));
        service.Apply("right", Op.Set("doc", "title", "Right title"));
        service.Apply("right", Op.RemoveItem("doc", "notes", "n1"));
        service.Commit("right");

        // The analyst blames both removals together with the title conflict.
        var provider = new HybridProvider(payload => HybridProvider.Ok(HybridProvider.Decision(payload, "LEFT", HybridProvider.PlanId(payload, "LEFT"))));
        var heads = service.Tree.Head("left");
        var trace = await new ResearchPipeline(provider).RunAsync(service, "left",
            new PipelineOptions { Method = SelectionMethods.ChangedOnly });

        var group = Assert.Single(trace.Groups);
        Assert.Equal(GroupKind.Mixed, group.Kind);
        Assert.All(trace.Plans[group.Id], p => Assert.Equal(PlanStatus.Unsupported, p.Status));
        Assert.Equal(DecisionStatuses.NoFeasiblePlan, Assert.Single(trace.Decisions).Status);
        Assert.DoesNotContain(provider.Requests, r => r.Purpose != LlmPurposes.Analysis); // never asked
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status);
        Assert.Equal(heads, service.Tree.Head("left"));
    }

    [Fact]
    public void DanglingReferenceCheck_FindsVisibleReferencesToRemovedElements()
    {
        var model = new ModelState("m");
        model.ApplyAll(new[]
        {
            Op.Create("a"), Op.Create("b"),
            new Operation { Id = Guid.NewGuid(), Type = OperationType.SetProperty, ElementId = "a", PropertyName = "uses", Value = PropertyValue.Reference("b") },
            new Operation { Id = Guid.NewGuid(), Type = OperationType.SetProperty, ElementId = "a", PropertyName = "type", Value = PropertyValue.Reference("String") }
        });
        Assert.Empty(StructuralValidator.DanglingReferences(model)); // free-form identifiers are not elements

        model.Apply(Op.Delete("b"));
        Assert.Equal(new[] { "a.uses → b" }, StructuralValidator.DanglingReferences(model));
    }

    // ---------------------------------------------------------------- characterization against the native engine

    /// <summary>
    /// Deciding every mandatory group for the same side is exactly the native
    /// <see cref="ModelService.Update"/> with the corresponding strategy — the
    /// extension composes native resolutions, it does not replace them.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllCases))]
    public async Task AllLeftOrAllRight_EqualsNativeUpdateWithTheSameStrategy(string caseId)
    {
        foreach (var (decider, strategy) in new[]
                 {
                     (MockDecider.PreferLeft, ResolutionStrategy.ChildWins), (MockDecider.PreferRight, ResolutionStrategy.ParentWins)
                 })
        {
            var native = CaseRuntime.Materialize(Lab.Case(caseId).Case);
            native.Service.Update(CaseRuntime.LeftWorkspace, strategy);

            var (runtime, trace) = await Lab.Run(caseId, analyst: MockAnalyst.NoConflict, decider: decider);
            Assert.True(trace.Apply!.Published || trace.Apply.Status == "UP_TO_DATE", trace.Apply.Status);
            Assert.Equal(StateHasher.HistoryHash(Lab.LeftModel(native)), StateHasher.HistoryHash(Lab.LeftModel(runtime)));
        }
    }

    /// <summary>Preview, published model, replay and all synchronized replicas agree.</summary>
    [Theory]
    [MemberData(nameof(AllCases))]
    public async Task PublishedMergeEqualsPreview_AndAllWorkspacesConverge(string caseId)
    {
        foreach (var decider in new[] { MockDecider.PreferLeft, MockDecider.PreferRight, MockDecider.AbstainWhenAllowed })
        {
            var (runtime, trace) = await Lab.Run(caseId, decider: decider);
            Assert.Equal(TransactionStatuses.Ready, trace.Transaction.Status);
            if (trace.Apply!.Status == "APPLIED")
            {
                Assert.Equal(trace.Transaction.PreviewLogicalHash, StateHasher.LogicalHash(Lab.LeftModel(runtime)));
            }

            // Replaying the branch from scratch reproduces the live model (including tombstones).
            var replay = new ModelState("replay");
            replay.ApplyAll(runtime.Service.History(CaseRuntime.LeftWorkspace));
            Assert.Equal(StateHasher.HistoryHash(replay), StateHasher.HistoryHash(Lab.LeftModel(runtime)));

            var (logical, history) = runtime.Synchronize();
            Assert.Single(logical.Values.Distinct());
            Assert.Single(history.Values.Distinct());
        }
    }

    public static IEnumerable<object[]> AllCases() => SyntheticCaseLibrary.All().Select(c => new object[] { c.Case.Id });
}

/// <summary>Decision grouping: what is decided together, and what kind the host assigns.</summary>
public class DecisionGroupTests
{
    private static Finding Finding(string id, string[] left, string[] right) =>
        new(id, "c", "SEMANTIC", "UNKNOWN", left, right, Array.Empty<string>(), "test", left, right);

    [Fact]
    public void GroupKind_IsAssignedByTheHost_FromNativeConflictsOnly()
    {
        var frozen = CaseRuntime.Materialize(Lab.Case("ov1").Case).Freeze();
        Assert.Equal(GroupKind.Syntactic, Assert.Single(GroupBuilder.Build(frozen, Array.Empty<Finding>())).Kind);

        // A finding that touches the conflicting operations joins the group and makes it MIXED — whatever the analyst called it.
        var conflict = Assert.Single(frozen.NativeConflicts);
        var mixed = GroupBuilder.Build(frozen, new[] { Finding("f", new[] { conflict.LeftOperationId }, new[] { conflict.RightOperationId }) });
        Assert.Equal(GroupKind.Mixed, Assert.Single(mixed).Kind);
        Assert.True(Assert.Single(mixed).IsMandatory);
    }

    [Fact]
    public void IndependentFindings_FormSeparateGroups_CoupledOnesAreMerged()
    {
        var frozen = CaseRuntime.Materialize(Lab.Case("combined-4c-4n").Case).Freeze();
        string Left(string text) => frozen.LeftOps.Single(o => o.Native.ToString().Contains(text)).Id;
        string Right(string text) => frozen.RightOps.Single(o => o.Native.ToString().Contains(text)).Id;

        // Two findings on unrelated operations stay apart; a third sharing an operation with the first is coupled to it.
        var a = Finding("a", new[] { Left("+= attr-volts") }, new[] { Right("+= attr-power") });
        var b = Finding("b", new[] { Left("opwindow.superClass") }, new[] { Right("sunroof.superClass") });
        var c = Finding("c", new[] { Left("+= attr-volts") }, new[] { Right("+= attr-kind") });
        var semantic = GroupBuilder.Build(frozen, new[] { a, b, c }).Where(g => g.Kind == GroupKind.Semantic).ToList();

        Assert.Equal(2, semantic.Count);
        Assert.Contains(semantic, g => g.Findings.Select(f => f.Id).OrderBy(x => x).SequenceEqual(new[] { "a", "c" }));
        Assert.Contains(semantic, g => g.Findings.Count == 1 && g.Findings[0].Id == "b");
    }

    [Fact]
    public void DependencyClosure_PullsInWhatOnlyMakesSenseWithTheRejectedEdit()
    {
        var frozen = CaseRuntime.Materialize(Lab.Case("ov3").Case).Freeze();
        // Reject only the creation of the enumeration: its literals' attachment and the attribute typed by it depend on it.
        var create = frozen.RightOps.First(o => o.Native.ElementId == "enum-motortype" && o.Native.Type == OperationType.CreateElement);
        var closure = EffectClosure.Compute(frozen, Branch.Right, new[] { create.Id }).Select(o => o.Native.ToString()).ToList();

        Assert.Contains(closure, text => text.Contains("enum-motortype.ownedLiterals"));
        Assert.Contains(closure, text => text.Contains("attr-kind.type"));
        Assert.Contains(closure, text => text.Contains("pkg.ownedElements"));
        Assert.DoesNotContain(closure, text => text.StartsWith("Create attr-kind", StringComparison.Ordinal)); // independent of the enum's existence
    }

    [Fact]
    public void AutomaticNativeRepairs_NeedNoDecision_ButAreAlwaysPartOfTheTransaction()
    {
        // Left inserts after an item that right removes: the native resolver re-anchors, no side choice exists.
        var baseOps = new[] { Op.Create("doc"), Op.Insert("doc", "lines", "i1", "first", null), Op.Insert("doc", "lines", "i2", "second", "i1") };
        var left = new[] { Op.Insert("doc", "lines", "i3", "third", "i2") };
        var right = new[] { Op.RemoveItem("doc", "lines", "i2") };
        var frozen = MergeFreezer.FromHistories(baseOps, left, right);

        var conflict = Assert.Single(frozen.NativeConflicts);
        Assert.Equal(NativeDecisionNeed.Automatic, conflict.Need);
        Assert.Empty(GroupBuilder.Build(frozen, Array.Empty<Finding>()));

        var composition = TransactionComposer.Compose(frozen, Array.Empty<DecisionGroup>(), new Dictionary<string, string>());
        Assert.NotEmpty(composition.Operations);
        Assert.Equal(new[] { "first", "third" }, composition.FinalState.GetElement("doc")!.GetProperty("lines")!.ListItems.Select(i => i.Value.Content));
    }
}

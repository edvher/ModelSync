using ModelSync.Core;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using ModelSync.Research.Validation;
using ModelSync.Tests.Research;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>
/// E — dependency-aware resolution planning: what a decision leaves behind is repaired with
/// native operations where that follows from the decision, refused where it does not, and the
/// strict gate publishes nothing the merge itself made invalid. Legacy options change nothing.
/// </summary>
public class ProfileRepairTests
{
    private static readonly ProfileOptions Strict = ProfileOptions.StrictWithRepair;

    private static Func<PipelineOptions, PipelineOptions> With(ProfileOptions profile) => o => o with { Profile = profile };

    private static IReadOnlyList<string> Introduced(CaseRuntime runtime, PipelineTrace trace) =>
        UmlProfileValidator.Compare(trace.Frozen.Base, Lab.LeftModel(runtime)).Introduced;

    // ------------------------------------------------------------------ the three families seen in the pilot

    [Fact]
    public async Task DeleteAgainstExtend_WhenTheDeleteWins_TheAttributeCreatedUnderTheClassGoesWithIt()
    {
        // Legacy: the delete wins, the attribute the other side created stays alive without an owner.
        var (legacyRuntime, legacy) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft);
        Assert.Equal("APPLIED", legacy.Apply!.Status);
        Assert.Contains(Introduced(legacyRuntime, legacy), v => v.Contains("attr-wattage") && v.Contains("no owner"));
        Assert.Empty(legacy.Transaction.Repairs);
        Assert.Null(legacy.Transaction.Profile);

        var (runtime, trace) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft, configure: With(Strict));
        Assert.Equal("APPLIED", trace.Apply!.Status);
        var model = Lab.LeftModel(runtime);
        Assert.False(Lab.Alive(model, "heater"));
        Assert.False(Lab.Alive(model, "attr-wattage"));
        Assert.Empty(Introduced(runtime, trace));

        var step = Assert.Single(trace.Transaction.Repairs);
        Assert.Equal("R1-created-and-stranded", step.Rule);
        Assert.Equal("attr-wattage", step.ElementId);
        Assert.Equal(Assert.Single(trace.Groups).Id, step.GroupId);
        Assert.Contains(trace.Transaction.Operations, op => op.Type == OperationType.DeleteElement && op.ElementId == "attr-wattage" && op.IsResolution);

        // Nothing of the original history is lost: the losing operations are still on the branch.
        var history = runtime.Service.History(CaseRuntime.LeftWorkspace);
        Assert.Contains(history, op => op.Type == OperationType.CreateElement && op.ElementId == "attr-wattage" && !op.IsResolution);
        Assert.Contains(history, op => op.Type == OperationType.AddSetItem && op.ElementId == "heater" && !op.IsResolution);
        Assert.Equal(1, runtime.Synchronize().Logical.Values.Distinct().Count());
    }

    [Fact]
    public async Task DeleteAgainstExtend_WhenTheExtensionWins_NothingNeedsRepair()
    {
        var (runtime, trace) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferRight, configure: With(Strict));
        var model = Lab.LeftModel(runtime);
        Assert.Equal("APPLIED", trace.Apply!.Status);
        Assert.True(Lab.Alive(model, "heater"));
        Assert.True(Lab.Owns(model, "heater", "ownedAttributes", "attr-wattage"));
        Assert.Empty(trace.Transaction.Repairs);
        Assert.Empty(Introduced(runtime, trace));
    }

    [Fact]
    public async Task UnderTheStrictGateWithoutRepair_TheSideThatStrandsTheAttributeIsNotOffered_AndTheMandatoryChoiceStillHappens()
    {
        var strictOnly = new ProfileOptions(ProfileGate.Strict, RepairPolicy.None);
        var (runtime, trace) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft, configure: With(strictOnly));

        var plans = Assert.Single(trace.Plans).Value;
        var left = plans.Single(p => p.Side == Sides.Left);
        Assert.Equal(PlanStatus.Invalid, left.Status);
        Assert.StartsWith("PROFILE:", left.StatusDetail);
        Assert.True(plans.Single(p => p.Side == Sides.Right).Feasible);

        // The decider wanted LEFT; it is not feasible, so the feasible side is chosen — a mandatory group never abstains.
        var decision = Assert.Single(trace.Decisions);
        Assert.Equal(Sides.Right, decision.Decision);
        Assert.Equal(DecisionStatuses.Accepted, decision.Status);
        Assert.Equal("APPLIED", trace.Apply!.Status);
        Assert.Empty(Introduced(runtime, trace));
    }

    [Fact]
    public async Task TwoOwners_AreNotRepairedSilently_TheStrictGateRefusesAnAbstainedMerge_AndADecisionResolvesIt()
    {
        // Abstained: both branches' moves are merged, the attribute has two owners.
        var (legacyRuntime, legacy) = await Lab.Run("ov2", decider: MockDecider.AbstainWhenAllowed);
        Assert.Equal("APPLIED", legacy.Apply!.Status);
        Assert.Contains(Introduced(legacyRuntime, legacy), v => v.Contains("attr-spec") && v.Contains("owned by"));

        var (runtime, trace) = await Lab.Run("ov2", decider: MockDecider.AbstainWhenAllowed, configure: With(Strict));
        var before = Lab.Heads(runtime);
        Assert.Equal(TransactionStatuses.ProfileRejected, trace.Transaction.Status);
        Assert.Equal("BLOCKED", trace.Apply!.Status);
        Assert.Empty(trace.Transaction.Operations);
        Assert.Empty(trace.Transaction.Repairs); // an abstention is not repaired behind the analyst's back
        Assert.Contains(trace.Transaction.Issues, i => i.StartsWith("PROFILE_VIOLATION:") && i.Contains("attr-spec"));
        Assert.Contains(trace.Decisions, d => d.Status == DecisionStatuses.SemanticAbstain); // the abstention itself stays a valid answer
        Assert.Equal(before, Lab.Heads(runtime)); // nothing was published

        foreach (var decider in new[] { MockDecider.PreferLeft, MockDecider.PreferRight })
        {
            var (decidedRuntime, decided) = await Lab.Run("ov2", decider: decider, configure: With(Strict));
            Assert.Equal("APPLIED", decided.Apply!.Status);
            Assert.Empty(Introduced(decidedRuntime, decided));
            var owners = new[] { "ac-supply", "cspec", "controller" }.Count(o => Lab.Owns(Lab.LeftModel(decidedRuntime), o, "ownedAttributes", "attr-spec"));
            Assert.Equal(1, owners);
        }
    }

    [Fact]
    public void APreExistingElementWhoseMoveLost_ReturnsToItsBaseOwner_AndIsNeverDeleted()
    {
        // What the live pilot produced on this case: a finding that cites the attachment to the new owner
        // (L-0002) but not the detachment from the old one (L-0001), decided for the right side.
        var runtime = CaseRuntime.Materialize(Lab.Case("v1").Case);
        var frozen = runtime.Freeze();
        Assert.Equal("Add device.ownedOperations += op-maxpower", frozen.Find("L-0002")!.Native.ToString());
        var finding = new Finding("f-1", "c-1", "SEMANTIC", "UNKNOWN", new[] { "L-0002" }, new[] { "R-0003" }, new[] { "device", "sensor" }, "r",
            new[] { "L-0002" }, new[] { "R-0003" });
        var groups = GroupBuilder.Build(frozen, new[] { finding });
        var sides = groups.ToDictionary(g => g.Id, _ => Sides.Right);

        // Legacy: the attachment is compensated, the detachment stays — the operation has no owner.
        var legacy = TransactionComposer.Compose(frozen, groups, sides);
        Assert.Contains(UmlProfileValidator.Compare(frozen.Base, legacy.FinalState).Introduced, v => v.Contains("op-maxpower") && v.Contains("no owner"));

        var repaired = TransactionComposer.Compose(frozen, groups, sides, true, Strict);
        var step = Assert.Single(repaired.Repairs);
        Assert.Equal("R2-moved-and-stranded", step.Rule);
        Assert.Equal("Add motor.ownedOperations += op-maxpower", step.Operation);
        var model = repaired.FinalState;
        Assert.NotNull(model.GetElement("op-maxpower"));
        Assert.True(Lab.Owns(model, "motor", "ownedOperations", "op-maxpower"));
        Assert.False(Lab.Owns(model, "device", "ownedOperations", "op-maxpower"));
        Assert.Empty(repaired.Profile!.MergeIntroduced);
        Assert.Empty(UmlProfileValidator.Compare(frozen.Base, model).Introduced);
    }

    // ------------------------------------------------------------------ what follows from a decision and what does not

    /// <summary>pkg owns cls and other. Left deletes cls; right builds under it.</summary>
    private static (FrozenMerge Frozen, IReadOnlyList<DecisionGroup> Groups) DeleteAgainst(params Operation[] right)
    {
        var frozen = MergeFreezer.FromHistories(
            new[]
            {
                Op.Create("pkg", "Package"), Op.Create("cls", "Class"), Op.Create("other", "Class"), Op.Create("old", "Attribute"),
                Op.AddSet("pkg", "ownedElements", "cls") with { Value = PropertyValue.Reference("cls") },
                Op.AddSet("pkg", "ownedElements", "other") with { Value = PropertyValue.Reference("other") },
                Op.AddSet("other", "ownedAttributes", "old") with { Value = PropertyValue.Reference("old") }
            },
            new[] { Op.Delete("cls") },
            right);
        return (frozen, GroupBuilder.Build(frozen, Array.Empty<Finding>()));
    }

    private static Operation Attach(string owner, string property, string child) =>
        Op.AddSet(owner, property, child) with { Value = PropertyValue.Reference(child) };

    private static Composition ComposeDeleteWins(FrozenMerge frozen, IReadOnlyList<DecisionGroup> groups, ProfileOptions? profile = null) =>
        TransactionComposer.Compose(frozen, groups, groups.ToDictionary(g => g.Id, _ => Sides.Left), includeAutomatic: true, profile ?? Strict);

    [Fact]
    public void DependentsOfAStrandedElement_FollowIt_UnrelatedElementsAreUntouched()
    {
        var (frozen, groups) = DeleteAgainst(
            Op.Create("attr", "Attribute"), Attach("cls", "ownedAttributes", "attr"),
            Op.Create("lit", "Literal"), Attach("attr", "ownedLiterals", "lit"),
            Op.Set("other", "name", "Renamed"));

        var composition = ComposeDeleteWins(frozen, groups);

        Assert.Equal(new[] { "attr", "lit" }, composition.Repairs.Select(r => r.ElementId));
        Assert.All(composition.Repairs, r => Assert.Equal("R1-created-and-stranded", r.Rule));
        Assert.Empty(composition.Unrepaired);
        Assert.Empty(composition.Profile!.MergeIntroduced);
        var final = composition.FinalState;
        Assert.Null(final.GetElement("attr"));
        Assert.Null(final.GetElement("lit"));
        // Independent effects of both branches and everything that was there before are as they were.
        Assert.Equal("Renamed", final.GetElement("other")!.GetProperty("name")!.SingleValue!.Content);
        Assert.NotNull(final.GetElement("old"));
        Assert.True(final.GetElement("other")!.GetProperty("ownedAttributes")!.ContainsSetValue(PropertyValue.Reference("old")));
        Assert.True(final.GetElement("pkg")!.GetProperty("ownedElements")!.ContainsSetValue(PropertyValue.Reference("other")));
    }

    [Fact]
    public void AStrandedElementSomethingAliveStillNeeds_IsNotDeleted_ThePlanIsRefusedWithTheReason()
    {
        var (frozen, groups) = DeleteAgainst(
            Op.Create("attr", "Attribute"), Attach("cls", "ownedAttributes", "attr"),
            Op.Set("other", "key", "attr") with { Value = PropertyValue.Reference("attr") }); // a surviving element refers to it

        var composition = ComposeDeleteWins(frozen, groups);

        Assert.Empty(composition.Repairs);
        var unrepaired = Assert.Single(composition.Unrepaired);
        Assert.Equal("attr", unrepaired.ElementId);
        Assert.Contains("other.key", unrepaired.Reason);
        Assert.NotNull(composition.FinalState.GetElement("attr")); // never deleted on a guess

        var plans = PlanGenerator.Enumerate(frozen, groups, Assert.Single(groups), Strict);
        var deleteSide = plans.Single(p => p.Side == Sides.Left);
        Assert.Equal(PlanStatus.Invalid, deleteSide.Status);
        Assert.Contains("still referenced", deleteSide.StatusDetail);
        Assert.True(plans.Single(p => p.Side == Sides.Right).Feasible);
    }

    [Fact]
    public void AReferenceWrittenDuringTheMergeToARemovedElement_ReturnsToItsBaseValue_AnOlderOneIsLeftAlone()
    {
        var (frozen, groups) = DeleteAgainst(
            Op.Set("cls", "name", "Extended"), // the existence conflict
            Op.Set("other", "partner", "cls") with { Value = PropertyValue.Reference("cls") });

        var composition = ComposeDeleteWins(frozen, groups);
        var step = Assert.Single(composition.Repairs);
        Assert.Equal("R3-reference-to-removed", step.Rule);
        Assert.Null(composition.FinalState.GetElement("other")!.GetProperty("partner")?.SingleValue);

        // The same reference, but already in the base: the deleting branch left it dangling on its own — not the merge's to repair.
        var inherited = MergeFreezer.FromHistories(
            new[] { Op.Create("cls", "Class"), Op.Create("other", "Class"), Op.Set("other", "partner", "cls") with { Value = PropertyValue.Reference("cls") } },
            new[] { Op.Delete("cls") },
            new[] { Op.Set("cls", "name", "Extended") });
        var inheritedGroups = GroupBuilder.Build(inherited, Array.Empty<Finding>());
        var untouched = ComposeDeleteWins(inherited, inheritedGroups);
        Assert.Empty(untouched.Repairs);
        Assert.Empty(untouched.Profile!.MergeIntroduced); // the dangling reference exists in the left branch alone
        Assert.NotEmpty(untouched.Profile.BranchInherited);
    }

    [Fact]
    public void AMovedPreExistingElement_GoesHome_OrIsReportedWhenItsHomeIsGone()
    {
        // Right moves the pre-existing attribute "old" from other to cls; left deletes cls.
        var (frozen, groups) = DeleteAgainst(
            Op.RemoveSet("other", "ownedAttributes", "old") with { Value = PropertyValue.Reference("old") },
            Attach("cls", "ownedAttributes", "old"));
        var composition = ComposeDeleteWins(frozen, groups);
        Assert.Equal("R2-moved-and-stranded", Assert.Single(composition.Repairs).Rule);
        Assert.NotNull(composition.FinalState.GetElement("old"));
        Assert.True(composition.FinalState.GetElement("other")!.GetProperty("ownedAttributes")!.ContainsSetValue(PropertyValue.Reference("old")));

        // If the base owner is gone as well (deleted without conflict by the left branch), nothing safe remains.
        var noHome = MergeFreezer.FromHistories(
            new[]
            {
                Op.Create("cls", "Class"), Op.Create("other", "Class"), Op.Create("old", "Attribute"),
                Op.AddSet("other", "ownedAttributes", "old") with { Value = PropertyValue.Reference("old") }
            },
            new[] { Op.Delete("cls"), Op.Delete("other") },
            new[]
            {
                Op.RemoveSet("other", "ownedAttributes", "old") with { Value = PropertyValue.Reference("old") },
                Attach("cls", "ownedAttributes", "old")
            });
        var noHomeGroups = GroupBuilder.Build(noHome, Array.Empty<Finding>());
        var stuck = TransactionComposer.Compose(noHome, noHomeGroups, noHomeGroups.ToDictionary(g => g.Id, _ => Sides.Left), true, Strict);
        Assert.NotNull(stuck.FinalState.GetElement("old")); // not deleted
        Assert.Contains(stuck.Unrepaired, u => u.ElementId == "old" && u.Reason.Contains("not alive"));
    }

    [Fact]
    public void WithoutADecisionThatExplainsIt_NothingIsRepaired()
    {
        // No side chosen for the existence conflict: the stranded attribute is nobody's consequence yet.
        var (frozen, groups) = DeleteAgainst(Op.Create("attr", "Attribute"), Attach("cls", "ownedAttributes", "attr"));
        var undecided = TransactionComposer.Compose(frozen, groups, new Dictionary<string, string>(), true, Strict);
        Assert.Empty(undecided.Repairs);
        Assert.Empty(undecided.Operations);
        Assert.NotEmpty(undecided.Profile!.MergeIntroduced); // reported, and the strict gate would refuse it
    }

    // ------------------------------------------------------------------ profiles, legacy, publication

    [Fact]
    public void TheSameMerge_IsValidUnderOneProfile_AndInvalidUnderAnother()
    {
        var (frozen, groups) = DeleteAgainst(Op.Create("attr", "Attribute"), Attach("cls", "ownedAttributes", "attr"));
        var sides = groups.ToDictionary(g => g.Id, _ => Sides.Left);
        var reportOnly = new ProfileOptions(ProfileGate.Strict, RepairPolicy.None);

        var classProfile = TransactionComposer.Compose(frozen, groups, sides, true, reportOnly, new SelectionPolicy());
        Assert.Contains(classProfile.Profile!.MergeIntroduced, v => v.Contains("attr") && v.Contains("no owner"));

        // A profile in which attributes are not contained by anything declares no such rule.
        var loose = new SelectionPolicy { ContainerProperties = new HashSet<string>(StringComparer.Ordinal) { "ownedElements" } };
        var looseProfile = TransactionComposer.Compose(frozen, groups, sides, true, reportOnly, loose);
        Assert.DoesNotContain(looseProfile.Profile!.MergeIntroduced, v => v.Contains(" attr ") && v.Contains("no owner") && v.Contains("containment-owner-present: Attribute"));
    }

    [Fact]
    public void LegacyOptions_ChangeNothing_AndKeepTheirIdentity()
    {
        var (frozen, groups) = DeleteAgainst(Op.Create("attr", "Attribute"), Attach("cls", "ownedAttributes", "attr"));
        var sides = groups.ToDictionary(g => g.Id, _ => Sides.Left);
        var legacy = TransactionComposer.Compose(frozen, groups, sides);
        var explicitLegacy = TransactionComposer.Compose(frozen, groups, sides, true, new ProfileOptions());
        Assert.Equal(StateHasher.HistoryHash(legacy.FinalState), StateHasher.HistoryHash(explicitLegacy.FinalState));
        Assert.Null(legacy.Profile);
        Assert.Empty(legacy.Repairs);

        // Plan ids of the legacy treatment are the ones stored sessions carry; another treatment is another plan.
        var group = Assert.Single(groups);
        var legacyPlan = PlanGenerator.Enumerate(frozen, groups, group).First();
        Assert.Equal("p-" + Canonical.ShortHash(new[] { group.Id, Sides.Left, frozen.Heads.Left, frozen.Heads.Right }, 16), legacyPlan.Id);
        Assert.NotEqual(legacyPlan.Id, PlanGenerator.Enumerate(frozen, groups, group, Strict).First().Id);

        // The configuration hash of an experiment that does not use the new options is the old one.
        var options = new PipelineOptions();
        Assert.Equal(options.ConfigHash, (options with { Profile = new ProfileOptions() }).ConfigHash);
        Assert.NotEqual(options.ConfigHash, (options with { Profile = Strict }).ConfigHash);
        Assert.NotEqual(options.ConfigHash, (options with { Reconciler = new ReconcilerOptions(MaxOutputTokens: 4096) }).ConfigHash);
        Assert.Equal(options.ConfigHash, (options with { Reconciler = new ReconcilerOptions(MaxOutputTokens: 1024) }).ConfigHash);
    }

    [Fact]
    public async Task ARepairedTransaction_IsPinnedToItsHeads_Idempotent_AndRefusedWhenStale()
    {
        var (runtime, trace) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft, configure: With(Strict));
        Assert.Equal("APPLIED", trace.Apply!.Status);
        var after = runtime.Service.History(CaseRuntime.LeftWorkspace).Count;

        Assert.Equal("ALREADY_APPLIED", Reconciler.Apply(runtime.Service, trace.Frozen, trace.Transaction).Status);
        Assert.Equal(after, runtime.Service.History(CaseRuntime.LeftWorkspace).Count);

        // A transaction composed against heads that moved on changes nothing.
        var (staleRuntime, stale) = await Lab.Run("ov1", analyst: MockAnalyst.NoConflict, decider: MockDecider.PreferLeft,
            configure: o => o with { Profile = Strict, Publish = false });
        staleRuntime.Service.Apply(CaseRuntime.LeftWorkspace, Op.Create("late"));
        var heads = Lab.Heads(staleRuntime);
        Assert.Equal("STALE", Reconciler.Apply(staleRuntime.Service, stale.Frozen, stale.Transaction).Status);
        Assert.Equal(heads, Lab.Heads(staleRuntime));
    }

    [Fact]
    public async Task ARunRecord_SaysWhichTreatmentItUsed_AndWhatWasRepairedOrRefused()
    {
        var runner = new BenchmarkRunner(() => new MockProvider(MockAnalyst.NoConflict, MockDecider.PreferLeft));
        var config = new ExperimentConfig { Options = new PipelineOptions { Profile = Strict } };
        var (record, _, _) = await runner.RunDetailedAsync(SyntheticCaseLibrary.Find("ov1")!, SelectionMethods.OperationGuided, config, 1);
        Assert.Equal("STRICT", record.ProfileGate);
        Assert.Equal("DEPENDENCY_AWARE", record.RepairPolicy);
        Assert.Single(record.Repairs);
        Assert.Empty(record.StructuralIntroducedViolations!);
        Assert.False(record.ProfileRejected);
        Assert.Equal(1, record.MandatoryAccepted);

        var legacy = (await new BenchmarkRunner(() => new MockProvider(MockAnalyst.NoConflict, MockDecider.PreferLeft))
            .RunDetailedAsync(SyntheticCaseLibrary.Find("ov1")!, SelectionMethods.OperationGuided, new ExperimentConfig(), 1)).Record;
        Assert.Equal("REPORT_ONLY", legacy.ProfileGate);
        Assert.Empty(legacy.Repairs);
        Assert.NotEmpty(legacy.StructuralIntroducedViolations!);
    }

    [Fact]
    public void AStoredRun_ReplayedUnderTheLegacyTreatment_ReproducesItself()
    {
        // The replay is only worth something if, with nothing changed, it gives back what was stored.
        var definition = SyntheticCaseLibrary.Find("ov1")!;
        var runner = new BenchmarkRunner(() => new MockProvider(MockAnalyst.NoConflict, MockDecider.PreferLeft));
        var stored = runner.RunDetailedAsync(definition, SelectionMethods.OperationGuided, new ExperimentConfig(), 1).Result.Record;
        CaseDefinition? Find(string id) => id == "ov1" ? definition : null;

        var same = Assert.Single(ResolutionReplay.Replay(new[] { stored }, Find, new ProfileOptions()));
        Assert.Equal(ResolutionReplay.Replayed, same.Status);
        Assert.True(same.Published);
        Assert.Equal(stored.StructuralIntroducedViolations, same.IntroducedViolations);
        Assert.Equal(stored.PreservationHeld, same.PreservationHeld);

        var repaired = Assert.Single(ResolutionReplay.Replay(new[] { stored }, Find, Strict));
        Assert.True(repaired.Published);
        Assert.Empty(repaired.IntroducedViolations);
        Assert.Single(repaired.Repairs);

        Assert.Equal(ResolutionReplay.Unavailable, Assert.Single(ResolutionReplay.Replay(new[] { stored with { OracleHash = "other" } }, Find, Strict)).Status);
    }
}

using ModelSync.Core;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>
/// G — the new fixtures: matched history traces whose only difference is the history, and the
/// seeded stress generator whose oracle is written from what is planted.
/// </summary>
public class BenchmarkFixtureTests
{
    private static FrozenMerge Freeze(CaseDefinition definition) => CaseRuntime.Materialize(definition.Case).Freeze();

    private static CaseDefinition History(string id) => HistoryCasesV2.All().Single(c => c.Case.Id == id);

    // ------------------------------------------------------------------ history, version 2

    [Fact]
    public void TheFirstHistoryCases_AreUntouched_AndTheNewOnesAreSeparate()
    {
        // The archived experiments are defined over these three cases; their content must not move.
        Assert.Equal(new[] { "hist-direct", "hist-detour", "hist-reference-roundtrip" }, SyntheticCaseLibrary.History().Select(c => c.Case.Id));
        // Case and oracle hashes as recorded in the archived sessions (research/results/history-mock-v1, live-pilot-v1).
        Assert.Equal(new[]
        {
            ("67f8a4540135531224980e53f3deb2620f076d51f6eba586324980184c4739d0", "4c6bb5589e6a07bfa1222ec91b3d64fdaaa296aeba941817d0b5fd1cea1c5ba4"),
            ("6b37e484fde84ec4817ffe98773fb7c6d877a823bb593efcf112a7774140a463", "93a0bc653a93cc8864f73055449ea15a582213e50ec68812dab21f9b7900c79a"),
            ("c4d2b8e3a2d9a558ad5d8d7e642443b4e83a4fd1222e688ce6d52f0b7f22ea55", "806ca1392d128dd43f9a0e68dbbb66355a719a94e4b45d531066bc8c0673d622")
        }, SyntheticCaseLibrary.History().Select(c => (c.Case.ContentHashV2, c.Oracle.Hash)));
        Assert.Empty(SyntheticCaseLibrary.All().Select(c => c.Case.Id).Intersect(HistoryCasesV2.All().Select(c => c.Case.Id)));
        Assert.Empty(SyntheticCaseLibrary.History().Select(c => c.Case.Id).Intersect(HistoryCasesV2.All().Select(c => c.Case.Id)));
        Assert.All(HistoryCasesV2.All(), c => Assert.StartsWith("hist2-", c.Case.Id));
    }

    [Theory]
    [InlineData("hist2-direct", "hist2-detour")]
    [InlineData("hist2-policy-violation", "hist2-policy-clean")]
    public void AMatchedPair_HasIdenticalBranchEndStates_AndIdenticalRequirements(string first, string second)
    {
        var a = Freeze(History(first));
        var b = Freeze(History(second));
        Assert.Equal(StateHasher.LogicalHash(a.Base), StateHasher.LogicalHash(b.Base));
        Assert.Equal(StateHasher.LogicalHash(a.Left), StateHasher.LogicalHash(b.Left));
        Assert.Equal(StateHasher.LogicalHash(a.Right), StateHasher.LogicalHash(b.Right));
        Assert.Equal(History(first).Case.Requirements, History(second).Case.Requirements);
        // The histories do differ — that is the point of the pair.
        Assert.NotEqual(a.LeftOps.Count, b.LeftOps.Count);
    }

    [Fact]
    public void TheTracePredicate_SeparatesTheMatchedTraces_AndAgreesWithTheOracles()
    {
        var violation = History("hist2-policy-violation");
        var found = Assert.Single(TracePredicates.ProtectedRemovedWhileDependentChanged(Freeze(violation)));
        Assert.Equal((Branch.Left, "iface", "pwindow"), (found.Branch, found.ProtectedElement, found.DependentElement));
        var expected = Assert.Single(violation.Oracle.Conflicts);
        Assert.Equal(expected.Left, found.RemovalOperationIds);
        Assert.Equal(expected.Right, found.DependentOperationIds);

        Assert.Empty(TracePredicates.ProtectedRemovedWhileDependentChanged(Freeze(History("hist2-policy-clean"))));
        Assert.Empty(History("hist2-policy-clean").Oracle.Conflicts);

        // The same trace on an element no rule protects: nothing to report, and no requirement is given.
        Assert.Empty(TracePredicates.ProtectedRemovedWhileDependentChanged(Freeze(History("hist2-netzero-no-policy"))));
        Assert.Empty(History("hist2-netzero-no-policy").Oracle.Conflicts);
        Assert.Empty(History("hist2-netzero-no-policy").Case.Requirements);
    }

    [Fact]
    public void AStateArm_ReceivesIdenticalInput_ForBothTraces_AnOperationArmDoesNot()
    {
        IReadOnlyList<string> Payloads(string caseId, string method)
        {
            var definition = History(caseId);
            var frozen = Freeze(definition);
            var selection = NativeSelector.Select(frozen, method);
            var context = new ContextPolicy { Requirements = definition.Case.Requirements };
            var tasks = SelectionMethods.IsV2(method)
                ? new CompactContextBuilder(frozen, selection, context).BuildAll()
                : new ContextBuilder(frozen, selection, context).BuildAll();
            // Heads are identities of the histories, not content: they are the one field that must differ.
            return tasks.Select(t => System.Text.RegularExpressions.Regex.Replace(t.PayloadJson, "\"heads\":\\{[^}]*\\}", "\"heads\":{}")
                .Replace(t.CandidateId, "<task>")).ToList();
        }

        foreach (var method in SelectionMethods.Known.Where(SelectionMethods.IsStateBased))
        {
            // An information limit of the input: the same bytes, whatever happened on the way.
            Assert.Equal(Payloads("hist2-policy-violation", method), Payloads("hist2-policy-clean", method));
        }

        foreach (var method in new[] { SelectionMethods.OperationGuided, SelectionMethods.OperationGuidedCompact, SelectionMethods.OperationGuidedTyped })
        {
            Assert.NotEqual(Payloads("hist2-policy-violation", method), Payloads("hist2-policy-clean", method));
        }

        // The compact view does not hide the removal: it is a flagged lifecycle effect with its events.
        var view = BundleView.Build(Freeze(History("hist2-policy-violation")));
        var lifecycle = view.Of(Branch.Left).SelectMany(b => b.Effects).Single(e => e.Kind == EffectKinds.Lifecycle);
        Assert.Contains(EffectFlags.DeleteRestore, lifecycle.Flags);
        Assert.NotNull(BundleSerializer.Net(view.Bundle(lifecycle.BundleId)!)["effects"]![0]!["events"]);
    }

    [Fact]
    public async Task TheHistoryCases_RunEndToEnd_AndTheirPreservationHolds()
    {
        var result = await new BenchmarkRunner(() => new MockProvider(MockAnalyst.NoConflict))
            .RunExperimentAsync(new ExperimentConfig { Methods = new[] { SelectionMethods.OperationGuidedTyped, SelectionMethods.StateScopedV2 } }, HistoryCasesV2.All());
        Assert.All(result.Runs, r => Assert.Equal("MERGED", r.Status));
        Assert.All(result.Runs, r => Assert.True(r.Converged));
        Assert.All(result.Runs, r => Assert.Empty(r.PreservationFailures));
    }

    // ------------------------------------------------------------------ stress generator

    [Fact]
    public void Generation_IsDeterministic_AndRecordsTheActualCounts()
    {
        var factors = new StressFactors(Elements: 500, ChangesPerBranch: 30, Conflicts: 3, Seed: 7);
        var a = StressGenerator.Generate(factors);
        var b = StressGenerator.Generate(factors);
        Assert.Equal(a.Case.ContentHashV2, b.Case.ContentHashV2);
        Assert.Equal(a.Oracle.Hash, b.Oracle.Hash);
        Assert.NotEqual(a.Case.ContentHashV2, StressGenerator.Generate(factors with { Seed = 8 }).Case.ContentHashV2);

        var frozen = MergeFreezer.FromHistories(a.Case.BaseOperations, a.Case.LeftOperations, a.Case.RightOperations);
        Assert.Equal(frozen.Base.AllElements.Count.ToString(), a.Case.Factors["actualBaseElements"]);
        Assert.InRange(frozen.Base.AllElements.Count, 450, 520);
        Assert.Equal(a.Case.LeftOperations.Count.ToString(), a.Case.Factors["actualLeftOperations"]);
        Assert.Equal(30, BundleView.Build(frozen).Of(Branch.Left).Count());
        Assert.Equal(30, BundleView.Build(frozen).Of(Branch.Right).Count());
        Assert.Equal(3, a.Oracle.Conflicts.Count);
        Assert.Equal(CaseProvenance.Generated, a.Case.Provenance);
    }

    [Theory]
    [InlineData("class", 0)]
    [InlineData("class", 2)]
    [InlineData("component", 0)]
    [InlineData("component", 1)]
    public void APlantedConflict_IsRealInTheMerge_AndEachBranchAloneIsValid(string domain, int distance)
    {
        for (var seed = 1; seed <= 5; seed++)
        {
            var definition = StressGenerator.Generate(new StressFactors(domain, Elements: 400, ChangesPerBranch: 12, Conflicts: 2, DependencyDistance: distance, Seed: seed));
            var frozen = MergeFreezer.FromHistories(definition.Case.BaseOperations, definition.Case.LeftOperations, definition.Case.RightOperations);

            // The unrelated changes never conflict natively: the only expected conflicts are the planted ones.
            Assert.Empty(frozen.NativeConflicts);
            Assert.Equal(2, definition.Oracle.Conflicts.Count);
            foreach (var conflict in definition.Oracle.Conflicts)
            {
                Assert.All(conflict.Left, alias => Assert.NotNull(frozen.Find(alias)));
                Assert.All(conflict.Right, alias => Assert.NotNull(frozen.Find(alias)));
                Assert.All(conflict.Left, alias => Assert.Equal(Branch.Left, frozen.Find(alias)!.Branch));
            }

            var merged = frozen.ReplayMerged();
            foreach (var constraint in definition.Oracle.SemanticConstraints)
            {
                // Branch-local validity: each side alone satisfies the constraint; together they do not.
                Assert.True(AssertionEvaluator.Holds(constraint, frozen.Left, new SelectionPolicy()));
                Assert.True(AssertionEvaluator.Holds(constraint, frozen.Right, new SelectionPolicy()));
                Assert.False(AssertionEvaluator.Holds(constraint, merged, new SelectionPolicy()));
            }

            Assert.Equal(distance == 0 ? 2 : 0, definition.Oracle.SemanticConstraints.Count);
            // Independent effects are checked by owner and value, not by existence alone.
            Assert.NotEmpty(definition.Oracle.Preserve);
            Assert.All(definition.Oracle.Preserve, p => Assert.True(AssertionEvaluator.Holds(p, merged, new SelectionPolicy()), p.Description));
            Assert.Contains(definition.Oracle.Preserve, p => p.Kind == "OWNED_BY");
        }
    }

    [Fact]
    public void ANegativeControl_HasNoPlantedIncompatibility()
    {
        for (var seed = 1; seed <= 5; seed++)
        {
            var definition = StressGenerator.Generate(new StressFactors(Elements: 400, ChangesPerBranch: 25, Conflicts: 0, HistoryFactor: 2, Seed: seed));
            var frozen = MergeFreezer.FromHistories(definition.Case.BaseOperations, definition.Case.LeftOperations, definition.Case.RightOperations);
            Assert.Empty(definition.Oracle.Conflicts);
            Assert.Empty(frozen.NativeConflicts);
        }
    }

    [Fact]
    public void AnInfeasibleCombination_IsRejectedWithItsReason_NotBentIntoShape()
    {
        var tooMany = Assert.Throws<ArgumentException>(() => StressGenerator.Generate(new StressFactors(Elements: 100, ChangesPerBranch: 100, Conflicts: 8)));
        Assert.Contains("relation chains", tooMany.Message);
        Assert.Contains("Infeasible", Assert.Throws<ArgumentException>(() => StressGenerator.Generate(new StressFactors(ChangesPerBranch: 2, Conflicts: 3))).Message);
        Assert.Contains("distance", Assert.Throws<ArgumentException>(() => StressGenerator.Generate(new StressFactors(DependencyDistance: 9))).Message);
        Assert.Contains("Unknown domain", Assert.Throws<ArgumentException>(() => StressGenerator.Generate(new StressFactors(Domain: "behaviour-tree"))).Message);

        var (feasible, rejected) = StressGenerator.Design(new[] { 1, 2, 3, 4, 5 }, maxElements: 10_000);
        Assert.Equal(5, rejected.Count); // the infeasible corner, once per seed, with a reason
        Assert.All(rejected, r => Assert.Contains("relation chains", r.Reason));
        Assert.All(feasible.GroupBy(f => f with { Seed = 0 }), g => Assert.Equal(5, g.Count()));
        Assert.DoesNotContain(feasible, f => f.Elements > 10_000);
    }

    [Fact]
    public void HistoryLength_GrowsTheHistory_NotTheNetChange()
    {
        var plain = StressGenerator.Generate(new StressFactors(Elements: 400, ChangesPerBranch: 40, Conflicts: 0, HistoryFactor: 0, Seed: 3));
        var longer = StressGenerator.Generate(new StressFactors(Elements: 400, ChangesPerBranch: 40, Conflicts: 0, HistoryFactor: 4, Seed: 3));
        Assert.True(longer.Case.LeftOperations.Count > plain.Case.LeftOperations.Count);

        var a = MergeFreezer.FromHistories(plain.Case.BaseOperations, plain.Case.LeftOperations, plain.Case.RightOperations);
        var b = MergeFreezer.FromHistories(longer.Case.BaseOperations, longer.Case.LeftOperations, longer.Case.RightOperations);
        Assert.Equal(StateHasher.LogicalHash(a.Left), StateHasher.LogicalHash(b.Left));
        // The compact view carries the same number of changes; the extra writes are events of existing effects.
        Assert.Equal(BundleView.Build(a).Of(Branch.Left).Count(), BundleView.Build(b).Of(Branch.Left).Count());
        Assert.Contains(BundleView.Build(b).Of(Branch.Left).SelectMany(x => x.Effects), e => e.Flags.Contains(EffectFlags.IntermediateValues));
    }

    [Fact]
    public void TheDirectFreeze_GivesTheSameSelection_AsReplayingThroughTheService()
    {
        var definition = StressGenerator.Generate(new StressFactors(Elements: 300, ChangesPerBranch: 15, Conflicts: 2, Seed: 2));
        foreach (var method in new[] { SelectionMethods.OperationGuided, SelectionMethods.OperationGuidedTyped, SelectionMethods.StateScopedV2 })
        {
            var viaService = SelectionStudy.Run(definition, method, new PipelineOptions());
            var direct = SelectionStudy.Run(definition, method, new PipelineOptions(), direct: true);
            Assert.Equal(viaService.Candidates, direct.Candidates);
            Assert.Equal(viaService.EstimatedPayloadTokens, direct.EstimatedPayloadTokens);
            Assert.Equal(viaService.Coverage.Covered, direct.Coverage.Covered);
            Assert.Equal(viaService.NativeConflicts, direct.NativeConflicts);
        }
    }
}

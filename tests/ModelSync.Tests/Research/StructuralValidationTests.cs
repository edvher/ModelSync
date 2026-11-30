using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Selection;
using ModelSync.Research.Validation;
using Xunit;

namespace ModelSync.Tests.Research;

/// <summary>The host-side structural validator: a stated subset, outside the core, report-only.</summary>
public class StructuralValidationTests
{
    private static ModelState Replay(params IEnumerable<Operation>[] histories)
    {
        var state = new ModelState("validation");
        foreach (var history in histories)
        {
            state.ApplyAll(history);
        }

        return state;
    }

    private static CaseBuilder Start()
    {
        var builder = new CaseBuilder("structure", "F", "t", "d", CaseProvenance.SyntheticControl);
        SyntheticCaseLibrary.BaseModel(builder.Base);
        return builder;
    }

    private static StructuralCheck Check(StructuralReport report, string id) => report.Checks.Single(c => c.Id == id);

    [Fact]
    public void TheBuiltInBaseModel_SatisfiesEveryEvaluatedCheck_AndNamesTheOnesItDoesNotEvaluate()
    {
        var report = UmlProfileValidator.Validate(Replay(Start().Base.Operations));

        Assert.DoesNotContain(report.Checks, c => c.Status == CheckStatus.Violated);
        Assert.Equal(7, report.Checks.Count(c => c.Status == CheckStatus.Satisfied));
        Assert.Equal(new[] { "association-end-opposites", "collection-ordering-uniqueness", "inherited-feature-restrictions" },
            report.Checks.Where(c => c.Status == CheckStatus.NotEvaluated).Select(c => c.Id).ToArray());
        Assert.All(report.Checks.Where(c => c.Status == CheckStatus.NotEvaluated), c => Assert.False(string.IsNullOrEmpty(c.Reason)));
    }

    [Fact]
    public void TwoIndividuallyValidBranches_CanCombineIntoAnOwnershipViolation()
    {
        // Each branch moves the attribute to one new owner; together it has two.
        var builder = Start();
        builder.Left.Class("left-home", "LeftHome", "pkg");
        builder.Left.RemoveRef("controller", "ownedAttributes", "attr-spec");
        builder.Left.AddRef("left-home", "ownedAttributes", "attr-spec");
        builder.Right.Class("right-home", "RightHome", "pkg");
        builder.Right.RemoveRef("controller", "ownedAttributes", "attr-spec");
        builder.Right.AddRef("right-home", "ownedAttributes", "attr-spec");
        var c = builder.Build().Case;

        var baseline = Replay(c.BaseOperations);
        Assert.Empty(UmlProfileValidator.Validate(Replay(c.BaseOperations, c.LeftOperations)).Violations);
        Assert.Empty(UmlProfileValidator.Validate(Replay(c.BaseOperations, c.RightOperations)).Violations);

        var merged = Replay(c.BaseOperations, c.RightOperations, c.LeftOperations);
        var comparison = UmlProfileValidator.Compare(baseline, merged);
        Assert.Empty(comparison.Baseline);
        var violation = Assert.Single(comparison.Introduced);
        Assert.StartsWith("containment-single-owner", violation, StringComparison.Ordinal);
        Assert.Contains("attr-spec", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoIndividuallyValidBranches_CanCombineIntoIndistinguishableMembers()
    {
        var builder = Start();
        builder.Left.Attribute("attr-left", "voltage", "Integer", "device");
        builder.Right.Attribute("attr-right", "voltage", "Float", "device");
        var c = builder.Build().Case;

        Assert.Empty(UmlProfileValidator.Validate(Replay(c.BaseOperations, c.LeftOperations)).Violations);
        Assert.Empty(UmlProfileValidator.Validate(Replay(c.BaseOperations, c.RightOperations)).Violations);
        var merged = UmlProfileValidator.Validate(Replay(c.BaseOperations, c.RightOperations, c.LeftOperations));
        Assert.Equal(CheckStatus.Violated, Check(merged, "members-distinguishable").Status);
        Assert.Contains("voltage", Assert.Single(Check(merged, "members-distinguishable").Violations), StringComparison.Ordinal);
    }

    [Fact]
    public void DanglingEndpoints_Cycles_Bounds_AndOrphans_AreFound()
    {
        var builder = Start();
        var w = builder.Left;
        w.Delete("motor");                                   // the association 'drives' now points at a deleted class
        w.SetRef("device", "superClass", "pwindow");         // ...
        w.SetRef("window", "superClass", "device");          // device -> pwindow -> window -> device
        w.Set("attr-spec", "lower", "3");
        w.Set("attr-spec", "upper", "1");
        w.Create("stray", "Attribute");                      // created, never attached
        w.Set("stray", "name", "stray");
        w.SetRef("attr-spec", "type", "pkg");                // a package is not a type
        var c = builder.Build().Case;

        var report = UmlProfileValidator.Validate(Replay(c.BaseOperations, c.LeftOperations));
        Assert.Contains(Check(report, "reference-endpoints").Violations, v => v.Contains("motor (deleted)", StringComparison.Ordinal));
        Assert.Contains(Check(report, "reference-endpoints").Violations, v => v.Contains("is not a classifier", StringComparison.Ordinal));
        Assert.Equal(3, Check(report, "generalization-acyclic").Violations.Count);
        Assert.Contains(Check(report, "multiplicity-bounds").Violations, v => v.Contains("lower above upper", StringComparison.Ordinal));
        Assert.Contains(Check(report, "containment-owner-present").Violations, v => v.Contains("stray", StringComparison.Ordinal));
        // The deleted class's own operation is still alive and now has no owner.
        Assert.Contains(Check(report, "containment-owner-present").Violations, v => v.Contains("op-maxpower", StringComparison.Ordinal));
    }

    [Fact]
    public void BaselineViolations_AreNotBlamedOnTheMerge()
    {
        var builder = Start();
        builder.Base.Create("stray", "Attribute");
        builder.Left.Class("extra", "Extra", "pkg");
        var c = builder.Build().Case;

        var comparison = UmlProfileValidator.Compare(Replay(c.BaseOperations), Replay(c.BaseOperations, c.LeftOperations));
        Assert.Single(comparison.Baseline);
        Assert.Empty(comparison.Introduced);
        Assert.Equal(3, comparison.NotEvaluated.Count);
    }

    [Fact]
    public async Task ARun_ReportsIntroducedViolations_WithoutChangingTheMergeOrTheCore()
    {
        // The OV2 analogue leaves the attribute with two owners when both sides are kept.
        var definition = Lab.Case("ov2");
        var runner = new BenchmarkRunner(() => new MockProvider(MockAnalyst.FlagEveryCandidate, MockDecider.AbstainWhenAllowed));
        var (abstained, _, _) = await runner.RunAsync(definition, SelectionMethods.OperationsFull, new ExperimentConfig(), 1);

        Assert.Equal("MERGED", abstained.Status); // report-only: the validator blocks nothing
        Assert.Empty(abstained.StructuralBaselineViolations!);
        Assert.Contains(abstained.StructuralIntroducedViolations!, v => v.StartsWith("containment-single-owner", StringComparison.Ordinal));
        Assert.Equal(3, abstained.StructuralNotEvaluated!.Count);

        // Choosing a side removes the double ownership.
        var decided = new BenchmarkRunner(() => new MockProvider(MockAnalyst.FlagEveryCandidate, MockDecider.PreferLeft));
        var (left, _, _) = await decided.RunAsync(definition, SelectionMethods.OperationsFull, new ExperimentConfig(), 1);
        Assert.DoesNotContain(left.StructuralIntroducedViolations!, v => v.StartsWith("containment-single-owner", StringComparison.Ordinal));

        // A run that did not merge makes no structural claim at all.
        var blocked = new ExperimentConfig
        {
            Options = new ModelSync.Research.Pipeline.PipelineOptions
            {
                Context = new ModelSync.Research.Context.ContextPolicy { MaxScopedInputTokens = 50, MaxFullInputTokens = 50 }
            }
        };
        var (none, _, _) = await decided.RunAsync(definition, SelectionMethods.OperationsFull, blocked, 1);
        Assert.NotEqual("MERGED", none.Status);
        Assert.Null(none.StructuralIntroducedViolations);
    }
}

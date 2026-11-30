using System.Text.Json.Nodes;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Research;

/// <summary>
/// Ports of the research kit's executable reference tests
/// (<c>research/llm-conflict-management/tests/test_reference.py</c>) against
/// the C# selector, decision gate and scorer, run on the kit's own fixtures.
/// Test names mirror the Python originals one to one.
/// </summary>
public class KitSelectorTests
{
    private static readonly string Kit = KitFixtures.LocateKit(AppContext.BaseDirectory)
        ?? throw new InvalidOperationException("Research kit fixtures not found.");

    private static (IReadOnlyList<Candidate> Candidates, KitFixture Fixture, CoverageScore Coverage) Run(
        string name, string method = SelectionMethods.OperationGuided, int radius = 1)
    {
        var fixture = KitFixtures.Load(Path.Combine(Kit, "fixtures", name));
        var candidates = KitFixtures.Select(fixture, method, radius);
        return (candidates, fixture, KitFixtures.Coverage(fixture, candidates));
    }

    [Fact]
    public void StaticAlwaysSeeded()
    {
        var (candidates, _, coverage) = Run("syntactic", SelectionMethods.StaticOnly, 0);
        Assert.Equal(1.0, coverage.Recall);
        Assert.NotEmpty(candidates[0].MandatoryPairs);
    }

    [Fact]
    public void SemanticWithoutStatic()
    {
        Assert.Equal(0.0, Run("shared-owner", SelectionMethods.StaticOnly).Coverage.Recall);
        var (candidates, _, coverage) = Run("shared-owner", radius: 0);
        Assert.Equal(1.0, coverage.Recall);
        Assert.Empty(candidates[0].MandatoryPairs);
    }

    [Fact]
    public void DistantRelation()
    {
        Assert.Equal(0.0, Run("dependency", radius: 0).Coverage.Recall);
        Assert.Equal(1.0, Run("dependency", radius: 1).Coverage.Recall);
    }

    [Fact]
    public void DisconnectedLimitAndGlobal()
    {
        Assert.Equal(0.0, Run("disconnected", radius: 3).Coverage.Recall);
        Assert.Equal(1.0, Run("disconnected", SelectionMethods.ChangedOnly).Coverage.Recall);
    }

    [Fact]
    public void BenignCandidateNotConflict()
    {
        var (candidates, fixture, coverage) = Run("benign");
        Assert.Single(candidates);
        Assert.Empty(fixture.Oracle);
        Assert.Null(coverage.Recall);
    }

    [Fact]
    public void HubExclusion() => Assert.Empty(Run("hub").Candidates);

    [Fact]
    public void Determinism()
    {
        var fixture = KitFixtures.Load(Path.Combine(Kit, "fixtures", "dependency"));
        var forward = CandidateSelector.Select(fixture.Left, fixture.Right, fixture.Edges, fixture.StaticPairs);
        var reversed = CandidateSelector.Select(fixture.Left, fixture.Right, fixture.Edges.Reverse().ToList(), fixture.StaticPairs);
        Assert.Equal(
            forward.Select(c => (c.Id, string.Join(",", c.Elements), string.Join(",", c.Reasons))),
            reversed.Select(c => (c.Id, string.Join(",", c.Elements), string.Join(",", c.Reasons))));
    }

    [Fact]
    public void DuplicateIdsRejected()
    {
        var op = new SelectorOperation("x", Array.Empty<string>());
        Assert.Throws<ArgumentException>(() => CandidateSelector.Select(new[] { op }, new[] { op }, Array.Empty<SelectorEdge>()));
    }

    [Fact]
    public void InvalidRadiusMethodAndStaticPairAreRejected()
    {
        var l = new[] { new SelectorOperation("l", new[] { "a" }) };
        var r = new[] { new SelectorOperation("r", new[] { "a" }) };
        Assert.Throws<ArgumentException>(() => CandidateSelector.Select(l, r, Array.Empty<SelectorEdge>(), radius: -1));
        Assert.Throws<ArgumentException>(() => CandidateSelector.Select(l, r, Array.Empty<SelectorEdge>(), method: "nope"));
        Assert.Throws<ArgumentException>(() => CandidateSelector.Select(l, r, Array.Empty<SelectorEdge>(), new[] { ("r", "l") }));
    }

    /// <summary>The candidate id is the same hash the Python reference computes (sha256 of the canonical [left, right] ids).</summary>
    [Fact]
    public void CandidateIdMatchesReferenceHashScheme()
    {
        var candidate = Assert.Single(Run("shared-owner").Candidates);
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("[[\"l1\"],[\"r1\"]]"))).ToLowerInvariant()[..24];
        Assert.Equal(expected, candidate.Id);
    }

    /// <summary>All 36 selector runs of the kit's offline smoke report are reproduced exactly.</summary>
    [Fact]
    public void SmokeMatrixMatchesKitReferenceResults()
    {
        var rows = KitFixtures.Smoke(Kit);
        var reference = JsonNode.Parse(File.ReadAllText(Path.Combine(Kit, "smoke-results.json")))!["results"]!.AsArray();
        Assert.Equal(36, reference.Count);
        Assert.Equal(reference.Count, rows.Count);

        foreach (var expected in reference)
        {
            var row = rows.Single(r => r.Case == expected!["case"]!.GetValue<string>() &&
                                       r.Method == expected["method"]!.GetValue<string>() &&
                                       r.Radius == expected["radius"]!.GetValue<int>());
            Assert.Equal(expected!["candidate_count"]!.GetValue<int>(), row.CandidateCount);
            Assert.Equal(expected["coverage"]!["covered"]!.GetValue<int>(), row.Covered);
            Assert.Equal(expected["coverage"]!["expected"]!.GetValue<int>(), row.Expected);
        }
    }
}

/// <summary>Ports of the kit's <c>DecisionTests</c>.</summary>
public class KitDecisionGateTests
{
    private const string Left = "l1";
    private const string Right = "r1";

    private static GateGroup Group(string kind = "SYNTACTIC") => new("g", kind, Left, Right, new[]
    {
        new GatePlan("p", "LEFT", true), new GatePlan("q", "RIGHT", false)
    });

    private static JsonObject Decision(string decision = "LEFT", string? planId = "p") => new()
    {
        ["groupId"] = "g",
        ["expectedHeads"] = new JsonObject { ["left"] = Left, ["right"] = Right },
        ["decision"] = decision,
        ["planId"] = planId,
        ["rationale"] = "test"
    };

    private static IReadOnlyDictionary<string, JsonNode?> For(JsonNode decision) =>
        new Dictionary<string, JsonNode?> { ["g"] = decision };

    [Fact]
    public void Binary() => Assert.Equal("ACCEPTED", DecisionGate.Validate(Group(), Decision(), Left, Right));

    [Theory]
    [InlineData("SYNTACTIC")]
    [InlineData("MIXED")]
    public void MandatoryAbstain(string kind)
    {
        var decision = Decision("ABSTAIN", null);
        Assert.Equal("MANDATORY_ABSTAIN_REJECTED", DecisionGate.Validate(Group(kind), decision, Left, Right));
        Assert.Equal("BLOCKED", DecisionGate.MergeGate(new[] { Group(kind) }, For(decision), Left, Right).Verdict);
    }

    [Fact]
    public void SemanticAbstain()
    {
        var (verdict, outcomes) = DecisionGate.MergeGate(new[] { Group("SEMANTIC") }, For(Decision("ABSTAIN", null)), Left, Right);
        Assert.Equal("READY_FOR_NATIVE_PREVIEW", verdict);
        Assert.Equal("SEMANTIC_ABSTAIN", outcomes["g"]);
    }

    [Fact]
    public void Infeasible() => Assert.Equal("INFEASIBLE", DecisionGate.Validate(Group(), Decision("RIGHT", "q"), Left, Right));

    [Fact]
    public void Stale() => Assert.Equal("STALE", DecisionGate.Validate(Group(), Decision(), "new", Right));

    [Fact]
    public void Missing() =>
        Assert.Equal("BLOCKED", DecisionGate.MergeGate(new[] { Group() }, new Dictionary<string, JsonNode?>(), Left, Right).Verdict);

    [Fact]
    public void WrongPlan() => Assert.Equal("INVALID_PLAN", DecisionGate.Validate(Group(), Decision("LEFT", "q"), Left, Right));

    [Fact]
    public void RawOperationsRejected()
    {
        var decision = Decision();
        decision["operations"] = new JsonArray();
        Assert.Equal("INVALID_SCHEMA", DecisionGate.Validate(Group(), decision, Left, Right));
    }

    [Fact]
    public void FurtherGateRules()
    {
        // ABSTAIN with a plan id, an unknown side, an unknown group, an empty plan id and a decision for a group that does not exist.
        Assert.Equal("INVALID_PLAN", DecisionGate.Validate(Group("SEMANTIC"), Decision("ABSTAIN", "p"), Left, Right));
        Assert.Equal("INVALID_DECISION", DecisionGate.Validate(Group(), Decision("BOTH"), Left, Right));
        var other = Decision();
        other["groupId"] = "other";
        Assert.Equal("UNKNOWN_GROUP", DecisionGate.Validate(Group(), other, Left, Right));
        Assert.Equal("INVALID_PLAN", DecisionGate.Validate(Group(), Decision("LEFT", ""), Left, Right));
        Assert.Equal("BLOCKED", DecisionGate.MergeGate(new[] { Group() },
            new Dictionary<string, JsonNode?> { ["g"] = Decision(), ["ghost"] = Decision() }, Left, Right).Verdict);
    }
}

/// <summary>Ports of the kit's <c>ScorerTests</c>.</summary>
public class KitScorerTests
{
    private static readonly string Kit = KitFixtures.LocateKit(AppContext.BaseDirectory)!;

    private static IReadOnlyList<EvidenceItem> Oracle(string name) =>
        KitFixtures.Load(Path.Combine(Kit, "fixtures", name)).Oracle;

    [Fact]
    public void Duplicates()
    {
        var expected = Oracle("shared-owner");
        var score = EvidenceScorer.Score(expected, expected.Concat(expected).ToList());
        Assert.Equal((1, 1, 0), (score.Tp, score.Fp, score.Fn));
    }

    [Fact]
    public void Miss() => Assert.Equal(1, EvidenceScorer.Score(Oracle("shared-owner"), Array.Empty<EvidenceItem>()).Fn);

    [Fact]
    public void Negative() => Assert.Null(EvidenceScorer.Score(Array.Empty<EvidenceItem>(), Array.Empty<EvidenceItem>()).F1);

    [Fact]
    public void MatchingNotGreedy()
    {
        static EvidenceItem E(params string[] left) => new("SEMANTIC", "T", left, new[] { "r" }, Array.Empty<string>());
        var expected = new[] { E("a"), E("b") };
        var observed = new[] { E("a", "b"), E("a") };
        Assert.Equal(2, EvidenceScorer.Score(expected, observed).Tp);
    }

    [Fact]
    public void ClassAware()
    {
        var expected = Oracle("shared-owner");
        var observed = new[] { expected[0] with { Type = "wrong" } };
        Assert.Equal(1, EvidenceScorer.Score(expected, observed).Tp);
        Assert.Equal(0, EvidenceScorer.Score(expected, observed, classAware: true).Tp);
    }

    [Fact]
    public void NegativeCaseFindingsAreFalsePositives()
    {
        var finding = new EvidenceItem("SEMANTIC", "T", new[] { "l1" }, new[] { "r1" }, new[] { "device" });
        var score = EvidenceScorer.Score(Array.Empty<EvidenceItem>(), new[] { finding });
        Assert.Equal((0, 1, 0), (score.Tp, score.Fp, score.Fn));
        Assert.Equal(0.0, score.Precision);
        Assert.Null(score.Recall);
    }
}

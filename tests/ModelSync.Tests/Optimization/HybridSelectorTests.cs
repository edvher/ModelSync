using System.Text.Json.Nodes;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Selection;
using ModelSync.Tests.Research;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>
/// C — the hybrid selector (V2): typed, bounded, ranked and logged; native seeds are never
/// lost; weak links never merge regions; a candidate is a task to look at, never a conflict.
/// </summary>
public class HybridSelectorTests
{
    private static CaseBuilder Model(string id = "hybrid-test")
    {
        var b = new CaseBuilder(id, "TEST", "hybrid test", "self-authored", CaseProvenance.SyntheticControl);
        b.Base.Package("pkg", "Root");
        // The package is a namespace hub by the general rule (a root that owns a container) — as in any real model.
        b.Base.Class("anchor", "Anchor", "pkg");
        b.Base.Attribute("anchor-id", "id", "Integer", "anchor");
        return b;
    }

    private static FrozenMerge Freeze(CaseBuilder b) =>
        MergeFreezer.FromHistories(b.Base.Operations, b.Left.Operations, b.Right.Operations);

    private static IEnumerable<CaseDefinition> EveryCase() =>
        SyntheticCaseLibrary.All().Concat(SyntheticCaseLibrary.History()).Concat(CaseGenerator.Matrix(42));

    private static string Shape(SelectionResult s) => string.Join("\n", s.Candidates.Select(c =>
        $"{c.Id}|{string.Join(",", c.Left)}|{string.Join(",", c.Right)}|{string.Join(",", c.Elements)}|{string.Join(",", c.Reasons)}")) +
        "\n" + string.Join("\n", s.Trace!.Ranking.Select(p => $"{p.Left}>{p.Right}:{p.Score}:{string.Join("+", p.Kinds)}:{p.Via}:{p.Kept}:{p.Pruned}")) +
        "\n" + string.Join("\n", s.Trace.PruningLog);

    private static bool Together(SelectionResult selection, string leftOperation, string rightOperation) => selection.Candidates.Any(c =>
        selection.SourceOperations(c, Branch.Left).Contains(leftOperation) && selection.SourceOperations(c, Branch.Right).Contains(rightOperation));

    // ------------------------------------------------------------------ V1 stays V1

    [Fact]
    public void TheV1Selector_IsUntouched_ByTheNewArms()
    {
        // The V1 arms are still exactly the six of the first study, and selecting with a V2 arm
        // in between does not change what a V1 arm selects.
        Assert.Equal(new[] { "state-full", "operations-full", "state-scoped", "static-only", "changed-only", "operation-guided" }, SelectionMethods.All);
        Assert.Empty(SelectionMethods.All.Intersect(SelectionMethods.V2));
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            foreach (var method in SelectionMethods.All)
            {
                var before = NativeSelector.Select(frozen, method);
                NativeSelector.Select(frozen, SelectionMethods.OperationGuidedHybrid);
                var after = NativeSelector.Select(frozen, method);
                Assert.Equal(before.Candidates.Select(c => c.Id), after.Candidates.Select(c => c.Id));
                Assert.Null(before.Trace);
                Assert.Null(before.Bundles);
            }
        }
    }

    // ------------------------------------------------------------------ seeds

    [Fact]
    public void EveryNativeConflict_IsInATask_AtAnyDepth_AndAcrossHubs()
    {
        var seeds = 0;
        foreach (var definition in EveryCase())
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            foreach (var depth in new[] { 0, 2 })
            {
                var selection = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped, hybrid: new HybridPolicy { MaxDepth = depth, TopKPerUnit = 1 });
                foreach (var conflict in frozen.NativeConflicts)
                {
                    seeds++;
                    Assert.True(Together(selection, conflict.LeftOperationId, conflict.RightOperationId), $"{definition.Case.Id} depth {depth} {conflict.Id}");
                }

                Assert.Equal(selection.Trace!.Seeds, selection.Trace.SeedsInTasks);
                Assert.DoesNotContain(selection.Events, e => e.StartsWith("SEED_NOT_IN_TASK"));
            }
        }

        Assert.True(seeds > 0);
    }

    [Fact]
    public void AConflictOnAHub_IsKept_AlthoughNothingIsJoinedThroughTheHub()
    {
        var b = Model();
        b.Base.Class("a", "Alpha", "pkg");
        b.Base.Class("z", "Zeta", "pkg");
        var left = b.Left.Set("pkg", "name", "Core");
        var right = b.Right.Set("pkg", "name", "Kernel");
        b.Left.Set("a", "documentation", "left note");
        b.Right.Set("z", "documentation", "right note");
        var frozen = Freeze(b);
        var selection = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped);

        Assert.Contains("pkg", selection.Hubs);
        Assert.True(Together(selection, left, right));
        // The two documentation edits meet only at the package: namespace-only, pruned and logged.
        Assert.False(Together(selection, "L-0002", "R-0002"));
        Assert.True(selection.Trace!.PairsPruned.GetValueOrDefault("NAMESPACE_ONLY") > 0);
        Assert.Contains(selection.Trace.PruningLog, l => l.StartsWith("NAMESPACE_ONLY"));
    }

    [Fact]
    public void Selection_IsDeterministic_IncludingRankingAndPruningLog()
    {
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            foreach (var method in new[] { SelectionMethods.OperationGuidedTyped, SelectionMethods.OperationGuidedHybrid, SelectionMethods.StateScopedV2 })
            {
                var a = NativeSelector.Select(CaseRuntime.Materialize(definition.Case).Freeze(), method);
                var b = NativeSelector.Select(CaseRuntime.Materialize(definition.Case).Freeze(), method);
                Assert.Equal(Shape(a), Shape(b));
                Assert.Equal(a.Trace!.PolicyHash, b.Trace!.PolicyHash);
            }
        }
    }

    // ------------------------------------------------------------------ typed, bounded traversal

    [Fact]
    public void RelationsAreWeightedByKind_AndAWeakChainIsPruned()
    {
        var b = Model();
        b.Base.Class("base", "Base", "pkg");
        b.Base.Class("derived", "Derived", "pkg", super: "base");
        b.Base.Class("far1", "FarOne", "pkg");
        b.Base.Class("far2", "FarTwo", "pkg");
        b.Base.SetRef("derived", "uses", "far1");
        b.Base.SetRef("far1", "uses", "far2");
        var onBase = b.Left.Set("base", "documentation", "contract changed");
        var onDerived = b.Right.Set("derived", "documentation", "relies on the contract");
        var onFar = b.Right.Set("far2", "documentation", "two generic hops away");
        var selection = HybridSelector.Select(Freeze(b), SelectionMethods.OperationGuidedTyped);

        // Inheritance is a typed relation (0.8): kept, as a weak interaction.
        var typed = selection.Trace!.Ranking.Single(p => p.Kept && p.Kinds.Contains(InteractionKinds.TypedPath));
        Assert.Equal(0.8, typed.Score);
        Assert.Equal(new[] { "derived -superClass-> base" }, typed.Path.Where(s => s.Contains("->")));
        Assert.True(Together(selection, onBase, onDerived));

        // base ← derived → far1 → far2: typed · generic · generic is far below the reach bound.
        Assert.False(Together(selection, onBase, onFar));
        Assert.DoesNotContain(selection.Trace.Ranking, p => p.Kept && p.Score < new HybridPolicy().MinPairScore);
    }

    [Fact]
    public void AnUnknownRelation_IsAGenericReference_AndTheRoleMappingIsConfiguration()
    {
        var b = Model();
        b.Base.Class("a", "Alpha", "pkg");
        b.Base.Class("z", "Zeta", "pkg");
        b.Base.SetRef("a", "collaboratesWith", "z");
        b.Left.Set("a", "documentation", "left");
        b.Right.Set("z", "documentation", "right");
        var frozen = Freeze(b);

        var generic = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped).Trace!.Ranking.Single();
        Assert.Equal((0.5, true), (generic.Score, generic.Kinds.Contains(InteractionKinds.ReferencePath)));

        var mapped = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped,
            hybrid: new HybridPolicy { TypedRelations = new HashSet<string> { "collaboratesWith" } }).Trace!.Ranking.Single();
        Assert.Equal((0.8, true), (mapped.Score, mapped.Kinds.Contains(InteractionKinds.TypedPath)));
        Assert.NotEqual(new HybridPolicy().Hash, new HybridPolicy { TypedRelations = new HashSet<string> { "collaboratesWith" } }.Hash);
    }

    [Fact]
    public void ATransientReference_JoinsTheUnits_AndIsMarkedAsNotInAFinalSnapshot()
    {
        var b = Model();
        b.Base.Class("a", "Alpha", "pkg");
        b.Base.Class("z", "Zeta", "pkg");
        b.Base.Class("home", "Home", "pkg");
        b.Base.SetRef("a", "uses", "home");
        b.Left.SetRef("a", "uses", "z");     // points to z for a while …
        b.Left.SetRef("a", "uses", "home");  // … and returns
        var right = b.Right.Set("z", "documentation", "changed meanwhile");
        var frozen = Freeze(b);

        var selection = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped);
        Assert.True(Together(selection, "L-0001", right));
        Assert.True(selection.Trace!.Ranking.Single(p => p.Kept).Transient);

        // The state arm sees no difference on the left at all: an information limit, stated as such.
        var state = HybridSelector.Select(frozen, SelectionMethods.StateScopedV2);
        Assert.Empty(state.Candidates);
        Assert.Contains(state.Events, e => e.StartsWith("NO_CANDIDATE"));
    }

    // ------------------------------------------------------------------ local tasks

    [Fact]
    public void AOneToManyInteraction_StaysInOneTask()
    {
        var definition = Lab.Case("ov4");
        var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
        var selection = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped);
        var expected = definition.Oracle.Conflicts.Single();

        var task = Assert.Single(selection.Candidates, c =>
            expected.Left.All(selection.SourceOperations(c, Branch.Left).Contains) && expected.Right.All(selection.SourceOperations(c, Branch.Right).Contains));
        Assert.Contains("TASK_NEIGHBOURHOOD", task.Reasons);
        Assert.Equal(2, selection.PresentedIds(task, Branch.Left).Count); // both left additions, not two singleton pairs
    }

    [Fact]
    public void AWeakLink_DoesNotMergeTwoRegions_ItGetsABridgeTask()
    {
        var b = Model();
        b.Base.Class("x", "Xenon", "pkg");
        b.Base.Class("y", "Yttrium", "pkg", super: "x");
        b.Base.Class("far", "Faraway", "pkg");
        // Region X is a strong component of four units that reaches out to "far":
        // both rename x; left makes "far" refer to x; right renames "far".
        var lx = b.Left.Set("x", "name", "XenonLeft");
        var rx = b.Right.Set("x", "name", "XenonRight");
        var lfar = b.Left.SetRef("far", "watches", "x");
        var rfar = b.Right.Set("far", "watches", "nothing");
        // Region Y: both rename y. Only the inheritance edge y → x links the regions — a weak link.
        var ly = b.Left.Set("y", "name", "YttriumLeft");
        var ry = b.Right.Set("y", "name", "YttriumRight");
        var selection = HybridSelector.Select(Freeze(b), SelectionMethods.OperationGuidedTyped,
            hybrid: new HybridPolicy { GenericReference = 0.3 }); // generic references are not followed here

        // Both regions keep their seeds, and the weak link has its own task with the cross pairs.
        Assert.True(Together(selection, lx, rx));
        Assert.True(Together(selection, lfar, rfar));
        Assert.True(Together(selection, ly, ry));
        Assert.True(Together(selection, lx, ry));
        Assert.True(selection.Trace!.BridgeTasks >= 1);
        Assert.Contains(selection.Candidates, c => c.Reasons.Contains("TASK_BRIDGE"));

        // The far end of region X is strongly connected to x, but nothing links it to region Y:
        // no task puts it next to region Y, although X and Y are linked.
        Assert.False(Together(selection, ly, rfar));
        var strong = Assert.Single(selection.Candidates, c => c.Reasons.Contains("TASK_STRONG"));
        Assert.Contains(rfar, selection.SourceOperations(strong, Branch.Right));
        Assert.DoesNotContain(ly, selection.SourceOperations(strong, Branch.Left));
        Assert.DoesNotContain(ry, selection.SourceOperations(strong, Branch.Right));
    }

    [Fact]
    public void NamespaceOnlyChains_FormNoTask()
    {
        var b = Model();
        for (var i = 0; i < 6; i++)
        {
            b.Left.Class($"l{i}", $"LeftThing{i}", "pkg");
            b.Right.Class($"r{i}", $"RightItem{i}", "pkg");
        }

        var selection = HybridSelector.Select(Freeze(b), SelectionMethods.OperationGuidedTyped);
        Assert.Empty(selection.Candidates);
        Assert.Equal(36, selection.Trace!.PairsPruned["NAMESPACE_ONLY"]);
        Assert.Contains(selection.Events, e => e.StartsWith("NO_CANDIDATE"));
        Assert.Equal(12, selection.Trace.UnitsWithoutTask);
    }

    [Fact]
    public void ADenseOwner_IsCappedAndCounted_AndAnOversizedTaskIsAnExplicitLimit()
    {
        var b = Model();
        b.Base.Class("dense", "Dense", "pkg");
        for (var i = 0; i < 40; i++)
        {
            b.Left.Attribute($"l{i:D2}", $"leftField{i}", "Integer", "dense");
            b.Right.Attribute($"r{i:D2}", $"rightField{i}", "Integer", "dense");
        }

        var frozen = Freeze(b);
        var selection = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped);
        var trace = selection.Trace!;

        // 40 × 40 units meet at the owner: only a bounded part is examined, the rest is counted, never hidden.
        Assert.True(trace.UnexaminedPairs > 0);
        Assert.Contains(selection.Events, e => e.StartsWith("PAIRS_UNEXAMINED"));
        Assert.Contains(trace.PruningLog, l => l.StartsWith("PAIR_CAP: dense"));
        Assert.True(trace.PairsKept.Values.Sum() <= 2 * 40 * new HybridPolicy().TopKPerUnit);
        Assert.Equal(trace.RankingTotal, trace.PairsKept.Values.Sum() + trace.PairsPruned.Where(p => p.Key != "NAMESPACE_ONLY").Sum(p => p.Value));

        // With a small budget the task does not fit: it is CONTEXT_LIMIT, not a silently trimmed payload.
        var tight = new CompactContextBuilder(frozen, selection, new ContextPolicy { MaxScopedInputTokens = 2048 + 300 }).BuildAll();
        Assert.Contains(tight, t => t.Status == ContextStatus.ContextLimit);
        Assert.Empty(new CompactContextBuilder(frozen, selection, new ContextPolicy { MaxScopedInputTokens = 2048 + 300 })
            .PackAll(tight, PackingModes.FirstFitDecreasing, 8).SelectMany(p => p.TaskIds).Intersect(tight.Where(t => t.Status == ContextStatus.ContextLimit).Select(t => t.CandidateId)));
    }

    // ------------------------------------------------------------------ lexical retrieval

    [Fact]
    public void Tokenization_SplitsCaseSnakeDigitsAndDiacritics_WithoutSynonyms()
    {
        Assert.Equal(new[] { "customer", "address" }, Lexical.Tokens("customerAddress"));
        Assert.Equal(new[] { "customer", "address" }, Lexical.Tokens("customer_address"));
        Assert.Equal(new[] { "customer", "address" }, Lexical.Tokens("Customer-Address"));
        Assert.Equal(new[] { "max", "power", "12" }, Lexical.Tokens("maxPower12"));
        Assert.Equal(new[] { "große", "tur" }.Select(t => t.Normalize(System.Text.NormalizationForm.FormKD).Replace("̈", "")), Lexical.Tokens("Große_Tür"));
        Assert.Empty(Lexical.Tokens("customer").Intersect(Lexical.Tokens("client")));
        Assert.False(Lexical.IsContent("ref:customer"));
        Assert.False(Lexical.IsContent("present"));
    }

    [Fact]
    public void ADisconnectedPair_WithSharedTokens_IsRecoveredByTheHybridArmOnly()
    {
        var b = Model();
        b.Base.Class("billing", "Billing", "pkg");
        b.Base.Class("shipping", "Shipping", "pkg");
        var left = b.Left.Attribute("l-addr", "customerAddress", "String", "billing");
        var right = b.Right.Attribute("r-addr", "customer_address", "String", "shipping");
        b.Left.Attribute("l-other", "invoiceTotal", "Integer", "billing");
        b.Right.Attribute("r-other", "parcelWeight", "Integer", "shipping");
        var frozen = Freeze(b);

        Assert.False(Together(HybridSelector.Select(frozen, SelectionMethods.OperationGuidedTyped), left[0], right[0]));
        Assert.False(Together(NativeSelector.Select(frozen, SelectionMethods.OperationGuided), left[0], right[0]));

        var hybrid = HybridSelector.Select(frozen, SelectionMethods.OperationGuidedHybrid);
        Assert.True(Together(hybrid, left[0], right[0]));
        var task = Assert.Single(hybrid.Candidates);
        Assert.Contains(InteractionKinds.Lexical, task.Reasons);
        Assert.Contains("TASK_LEXICAL", task.Reasons);
        // Unrelated additions are not pulled in by the lexical pair.
        Assert.False(Together(hybrid, left[0], "R-0005"));
        Assert.False(Together(hybrid, "L-0005", right[0]));
    }

    [Fact]
    public void DifferentWordsForOneConcept_AreNotFoundLexically_AndThatIsReported()
    {
        var definition = Lab.Case("limit-disconnected-alias");
        var record = SelectionStudy.Run(definition, SelectionMethods.OperationGuidedHybrid, new PipelineOptions());
        Assert.Equal(0, record.Coverage.Covered);
        Assert.Equal(new[] { "truth-alias" }, record.Coverage.MissedIds);
        Assert.Contains(record.Events, e => e.StartsWith("NO_CANDIDATE"));
    }

    [Fact]
    public async Task ALexicalCandidate_IsATaskToLookAt_NotAConflict()
    {
        var b = Model("lexical-negative");
        b.Base.Class("billing", "Billing", "pkg");
        b.Base.Class("shipping", "Shipping", "pkg");
        b.Left.Attribute("l-addr", "customerAddress", "String", "billing");
        b.Right.Attribute("r-addr", "customer_address", "String", "shipping");
        var runtime = CaseRuntime.Materialize(b.Build().Case);
        var trace = await new ResearchPipeline(new MockProvider(MockAnalyst.NoConflict)).RunAsync(runtime.Service, CaseRuntime.LeftWorkspace,
            new PipelineOptions { Method = SelectionMethods.OperationGuidedHybrid }, Provenance.Generated);

        Assert.Single(trace.Selection.Candidates);
        Assert.Empty(trace.Findings);
        Assert.Empty(trace.Groups);
        Assert.True(trace.Apply!.Published);
    }

    // ------------------------------------------------------------------ the matched state arm

    [Fact]
    public void TheStateArm_SeedsFromStateDifferencesOnly()
    {
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            var selection = HybridSelector.Select(frozen, SelectionMethods.StateScopedV2);
            Assert.Null(selection.Bundles);
            Assert.Equal("state-differences", selection.Trace!.BundleVersion);
            Assert.Equal(StateDiff.StaticPairs(
                StateDiff.Compute(frozen, Branch.Left, selection.Policy), StateDiff.Compute(frozen, Branch.Right, selection.Policy)).Count, selection.Trace.Seeds);
            Assert.DoesNotContain(selection.Graph.Edges, e => e.Snapshots.Any(s => s.EndsWith("-ops")));
        }
    }

    // ------------------------------------------------------------------ global discovery

    private static async Task<PipelineTrace> RunGlobal(CaseBuilder b, Func<JsonNode, string> discovery, LlmBudget? budget = null, ContextPolicy? context = null)
    {
        var runtime = CaseRuntime.Materialize(b.Build().Case);
        var mock = new MockProvider(MockAnalyst.NoConflict);
        var provider = new ScriptedProvider(request => request.Purpose == LlmPurposes.Discovery
            ? LlmResponse.Ok(discovery(JsonNode.Parse(request.DataMessages[^1])!))
            : mock.CompleteAsync(request).Result);
        return await new ResearchPipeline(provider).RunAsync(runtime.Service, CaseRuntime.LeftWorkspace,
            new PipelineOptions { Method = SelectionMethods.OperationGuidedGlobal, Budget = budget ?? new LlmBudget(), Context = context ?? new ContextPolicy() },
            Provenance.Generated);
    }

    private static CaseBuilder Aliases()
    {
        var b = Model("global-test");
        b.Left.Class("customer", "Customer", "pkg");
        b.Right.Class("client", "Client", "pkg");
        b.Left.Class("invoice", "Invoice", "pkg");
        b.Right.Class("parcel", "Parcel", "pkg");
        return b;
    }

    [Fact]
    public async Task AValidProposal_BecomesATask_AndTheCallIsCountedAsDiscovery()
    {
        var trace = await RunGlobal(Aliases(), inventory =>
        {
            var left = inventory["inventory"]!["left"]!.AsArray().Single(l => l!["element"]!.GetValue<string>() == "customer")!["id"]!.GetValue<string>();
            var right = inventory["inventory"]!["right"]!.AsArray().Single(l => l!["element"]!.GetValue<string>() == "client")!["id"]!.GetValue<string>();
            return $"{{\"groups\":[{{\"left\":[\"{left}\"],\"right\":[\"{right}\"],\"note\":\"may be one concept\"}}]}}";
        });

        var task = Assert.Single(trace.Selection.Candidates);
        Assert.Contains(InteractionKinds.Global, task.Reasons);
        Assert.Equal(new[] { "customer" }, trace.Selection.PresentedIds(task, Branch.Left).Select(id => trace.Selection.Bundles!.Bundle(id)!.ElementId));
        var discovery = trace.Selection.Trace!.Discovery!;
        Assert.Equal(("COMPLETE", 1, 1, 0), (discovery.Status, discovery.Proposed, discovery.Accepted, discovery.Rejected));
        Assert.Single(trace.Calls, c => c.Phase == CallPhases.Discovery);
        // The inventory holds no model: only one line of facts per change.
        var call = trace.Calls.Single(c => c.Phase == CallPhases.Discovery);
        Assert.Equal(0, call.EstimatedComponents!.ModelFragments);
        // A proposal is not a finding.
        Assert.Empty(trace.Findings);
    }

    [Theory]
    [InlineData("{\"groups\":[{\"left\":[\"LB99\"],\"right\":[\"RB1\"],\"note\":\"invented\"}]}", "DISCOVERY_REJECTED")]
    [InlineData("{\"groups\":[{\"left\":[\"RB1\"],\"right\":[\"LB1\"],\"note\":\"swapped\"}]}", "DISCOVERY_REJECTED")]
    [InlineData("{\"groups\":[{\"left\":[],\"right\":[\"RB1\"],\"note\":\"one-sided\"}]}", "DISCOVERY_REJECTED")]
    [InlineData("not json at all", "DISCOVERY_FAILED")]
    [InlineData("{\"groups\":\"none\"}", "DISCOVERY_FAILED")]
    public async Task AnInvalidProposal_IsRejected_AndAFailedStageIsReported_NotReplaced(string answer, string expectedEvent)
    {
        var trace = await RunGlobal(Aliases(), _ => answer);
        var discovery = trace.Selection.Trace!.Discovery!;
        Assert.Contains(discovery.Events, e => e.StartsWith(expectedEvent));
        Assert.Equal(0, discovery.Accepted);
        Assert.Equal(expectedEvent == "DISCOVERY_FAILED" ? "FAILED" : "COMPLETE", discovery.Status);
        // No task is invented from a bad proposal, and nothing falls back to the full model.
        Assert.Empty(trace.Selection.Candidates);
        Assert.DoesNotContain(trace.Calls, c => c.Purpose == LlmPurposes.Analysis);
        Assert.True(trace.Apply!.Published);
    }

    [Fact]
    public async Task Discovery_UnderAnExhaustedBudget_SendsNothing_AndKeepsTheNativeSeeds()
    {
        var b = Aliases();
        b.Base.Class("shared", "Shared", "pkg");
        b.Left.Set("shared", "name", "SharedLeft");
        b.Right.Set("shared", "name", "SharedRight");
        var trace = await RunGlobal(b, _ => throw new InvalidOperationException("must not be called"), new LlmBudget(MaxCalls: 0));

        Assert.Equal("FAILED", trace.Selection.Trace!.Discovery!.Status);
        Assert.Contains(trace.Selection.Trace.Discovery.Events, e => e.Contains(LlmErrors.BudgetExhausted));
        Assert.Equal(trace.Selection.Trace.Seeds, trace.Selection.Trace.SeedsInTasks);
        Assert.Contains(trace.Selection.Candidates, c => c.Reasons.Contains(InteractionKinds.Native));
    }

    [Fact]
    public async Task ALargeInventory_IsTiled_AndUnexaminedTilePairsAreReported()
    {
        var b = Model("global-large");
        for (var i = 0; i < 60; i++)
        {
            b.Left.Class($"l{i:D2}", $"LeftConcept{i}", "pkg");
            b.Right.Class($"r{i:D2}", $"RightConcept{i}", "pkg");
        }

        var requests = 0;
        var trace = await RunGlobal(b, _ =>
        {
            requests++;
            return "{\"groups\":[]}";
        }, context: new ContextPolicy { MaxScopedInputTokens = 2048 + 1200 });

        var discovery = trace.Selection.Trace!.Discovery!;
        Assert.Equal("PARTIAL", discovery.Status);
        Assert.True(discovery.TilePairs > new OptimizationOptions().MaxDiscoveryCalls);
        Assert.Equal(new OptimizationOptions().MaxDiscoveryCalls, discovery.TilePairsExamined);
        Assert.Equal(discovery.TilePairsExamined, requests);
        Assert.Contains(discovery.Events, e => e.StartsWith("DISCOVERY_TILED") && e.Contains("can be missed"));
        Assert.Contains(discovery.Events, e => e.StartsWith("DISCOVERY_PARTIAL"));
    }
}

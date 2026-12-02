using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Research;

/// <summary>
/// Acceptance tests of the new context module (specification §12, "New
/// context module") on the native engine: every test freezes a real merge of
/// a real <see cref="ModelService"/>.
/// </summary>
public class NativeSelectionTests
{
    private static FrozenMerge Freeze(string caseId) => CaseRuntime.Materialize(Lab.Case(caseId).Case).Freeze();

    private static SelectionResult Select(string caseId, string method = SelectionMethods.OperationGuided, int radius = 1) =>
        NativeSelector.Select(Freeze(caseId), method, new SelectionPolicy { Radius = radius });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void KnownStaticConflictAlwaysBecomesCandidate_RegardlessOfRadius(int radius)
    {
        foreach (var method in new[] { SelectionMethods.StaticOnly, SelectionMethods.OperationGuided })
        {
            var selection = Select("syn-rename-rename", method, radius);
            var candidate = Assert.Single(selection.Candidates);
            Assert.Contains(SelectionReasons.Static, candidate.Reasons);
            Assert.Single(candidate.MandatoryPairs);
        }
    }

    [Fact]
    public void DifferentPropertyAdditionsUnderSameOwner_BecomeCandidate_WithEmptyStaticResult()
    {
        var frozen = Freeze("ov4");
        Assert.Empty(frozen.NativeConflicts); // natively mergeable

        Assert.Empty(NativeSelector.Select(frozen, SelectionMethods.StaticOnly).Candidates);
        var candidate = Assert.Single(NativeSelector.Select(frozen, SelectionMethods.OperationGuided, new SelectionPolicy { Radius = 0 }).Candidates);
        Assert.Empty(candidate.MandatoryPairs);
        Assert.Contains(SelectionReasons.DirectOverlap, candidate.Reasons);
        Assert.Contains(candidate.Pairs, p => p.Via.Contains("device")); // the shared owner is the explicit evidence
    }

    [Theory]
    [InlineData("ov2", "attr-spec")] // ownership moved on both sides
    [InlineData("v1", "device")]     // inheritance / pulled-up operation
    [InlineData("v2", "window")]     // shared superclass
    public void OwnershipAndInheritanceRelationsAreTraversed_WithExplicitEvidence(string caseId, string via)
    {
        var selection = Select(caseId);
        Assert.Contains(selection.Candidates, c => c.Pairs.Any(p => p.Via.Contains(via)));
        var oracle = Lab.Case(caseId).Oracle.Conflicts.Select(c => c.ToEvidence()).ToList();
        var evidence = selection.Candidates.Select(c => new EvidenceItem("", null, c.Left, c.Right, c.Elements)).ToList();
        Assert.Equal(1.0, EvidenceScorer.Coverage(oracle, evidence).Recall);
    }

    [Fact]
    public void DisjointEdits_YieldNoCandidate_AndSayWhy()
    {
        var selection = Select("neg-disjoint");
        Assert.Empty(selection.Candidates);
        Assert.Contains(selection.Events, e => e.StartsWith("NO_CANDIDATE", StringComparison.Ordinal));
    }

    [Fact]
    public void BenignSharedOwnerEdits_YieldCandidate_ButSelectorNeverLabelsAConflict()
    {
        var candidate = Assert.Single(Select("neg-benign-shared-owner").Candidates);
        Assert.Empty(candidate.MandatoryPairs);
        Assert.DoesNotContain(SelectionReasons.Static, candidate.Reasons);
    }

    [Fact]
    public void NamespaceRootIsAHub_ButOrdinaryOwnersAreNot()
    {
        var hubOnly = Select("neg-hub-only");
        Assert.Contains("pkg", hubOnly.Hubs);
        Assert.DoesNotContain("device", hubOnly.Hubs);
        Assert.Empty(hubOnly.Candidates);
        Assert.Contains(hubOnly.Events, e => e.StartsWith("HUBS_EXCLUDED", StringComparison.Ordinal)); // logged, never silent

        // The optional unfiltered mode joins through the package.
        var unfiltered = NativeSelector.Select(Freeze("neg-hub-only"), SelectionMethods.OperationGuided,
            new SelectionPolicy { ExcludeNamespaceRoots = false });
        Assert.Single(unfiltered.Candidates);
    }

    [Theory]
    [InlineData("dist-dependency-1", 0, false)]
    [InlineData("dist-dependency-1", 1, true)]
    [InlineData("dist-dependency-2", 1, false)]
    [InlineData("dist-dependency-2", 2, true)]
    public void DependencyDistance_IsBoundedByRadius(string caseId, int radius, bool covered)
    {
        var selection = Select(caseId, radius: radius);
        var oracle = Lab.Case(caseId).Oracle.Conflicts.Select(c => c.ToEvidence()).ToList();
        var evidence = selection.Candidates.Select(c => new EvidenceItem("", null, c.Left, c.Right, c.Elements)).ToList();
        Assert.Equal(covered ? 1.0 : 0.0, EvidenceScorer.Coverage(oracle, evidence).Recall);
    }

    [Fact]
    public void LocalityLimit_DisconnectedDuplicateConcept_IsMissedLocally_AndFoundGlobally()
    {
        var oracle = Lab.Case("limit-disconnected-alias").Oracle.Conflicts.Select(c => c.ToEvidence()).ToList();
        double? Coverage(string method, int radius) => EvidenceScorer.Coverage(oracle,
            Select("limit-disconnected-alias", method, radius).Candidates
                .Select(c => new EvidenceItem("", null, c.Left, c.Right, c.Elements)).ToList()).Recall;

        Assert.Equal(0.0, Coverage(SelectionMethods.OperationGuided, 3));
        Assert.Equal(1.0, Coverage(SelectionMethods.ChangedOnly, 1));
        Assert.Equal(1.0, Coverage(SelectionMethods.OperationsFull, 1));
    }

    [Fact]
    public void PreStateAndPostStateDependencies_AreInFootprints()
    {
        var frozen = Freeze("ov2");
        var footprints = FootprintCalculator.Compute(frozen, new SelectionPolicy());

        // Removing spec from the controller: target, the removed child (pre-state endpoint) ...
        var removal = frozen.LeftOps.First(o => o.Native.Type == OperationType.RemoveSetItem);
        Assert.Contains("controller", footprints[removal.Id]);
        Assert.Contains("attr-spec", footprints[removal.Id]);

        // ... and creating an attribute elsewhere carries its owner at the branch head.
        var ov4 = Freeze("ov4");
        var create = ov4.LeftOps.First(o => o.Native.Type == OperationType.CreateElement);
        Assert.Contains("device", FootprintCalculator.Compute(ov4, new SelectionPolicy())[create.Id]);
    }

    [Fact]
    public void ListAnchorsAreInFootprints()
    {
        var baseOps = new[]
        {
            Op.Create("playlist"), Op.Create("song-a"), Op.Create("song-b"),
            Ref(OperationType.InsertListItem, "playlist", "tracks", "song-a", item: "i1", after: null)
        };
        var left = new[] { Ref(OperationType.InsertListItem, "playlist", "tracks", "song-b", item: "i2", after: "i1") };
        var frozen = MergeFreezer.FromHistories(baseOps, left, Array.Empty<Operation>());

        var footprint = FootprintCalculator.Compute(frozen, new SelectionPolicy())["L-0001"];
        Assert.Contains("song-a", footprint); // the element behind the anchor item
        Assert.Contains("song-b", footprint); // the inserted reference
    }

    [Fact]
    public void DeletedElementsStayAvailableAsEvidence()
    {
        var frozen = Freeze("ov1");
        var selection = NativeSelector.Select(frozen, SelectionMethods.OperationGuided);
        var task = new ContextBuilder(frozen, selection).Build(Assert.Single(selection.Candidates));
        var heater = JsonNode.Parse(task.PayloadJson)!["elements"]!.AsArray().Single(e => e!["id"]!.GetValue<string>() == "heater")!;

        Assert.True(heater["base"]!["alive"]!.GetValue<bool>());
        Assert.False(heater["left"]!["alive"]!.GetValue<bool>());       // tombstone, explicitly marked
        Assert.Contains("attr-wattage", heater["right"]!["properties"]!["ownedAttributes"]!.GetValue<string>());
    }

    [Fact]
    public void StateScoped_SeesNoNetEffectHistory_OperationGuidedDoes()
    {
        Assert.Single(Select("net-zero-history", SelectionMethods.OperationGuided).Candidates);

        var state = Select("net-zero-history", SelectionMethods.StateScoped);
        Assert.Empty(state.Candidates);
        Assert.DoesNotContain(state.Units, u => u.Branch == Branch.Left); // create-then-delete leaves no state difference
    }

    [Fact]
    public void StateBasedArms_DoNotUseRecordedHistory()
    {
        var selection = Select("ov2", SelectionMethods.StateScoped);
        Assert.All(selection.Units, u => Assert.Null(u.Operation));
        Assert.All(selection.Graph.Edges, e => Assert.DoesNotContain(e.Snapshots, s => s.EndsWith("-ops", StringComparison.Ordinal)));

        var task = new ContextBuilder(Freeze("ov2"), selection).BuildAll();
        Assert.All(task, t =>
        {
            var payload = JsonNode.Parse(t.PayloadJson)!.AsObject();
            Assert.Equal("state-differences", payload["representation"]!.GetValue<string>());
            Assert.False(payload.ContainsKey("leftOperations"));
            Assert.DoesNotContain("L-0", t.PayloadJson); // no operation alias leaks into a state-based prompt
        });
    }

    [Fact]
    public void ChangedOnlyAndFullArms_SendOneTaskWithAllEvidence()
    {
        foreach (var method in new[] { SelectionMethods.ChangedOnly, SelectionMethods.OperationsFull })
        {
            var selection = Select("combined-4c-4n", method);
            var candidate = Assert.Single(selection.Candidates);
            Assert.Equal(selection.Units.Count, candidate.Left.Count + candidate.Right.Count);
        }

        var changed = Assert.Single(Select("combined-4c-4n", SelectionMethods.ChangedOnly).Candidates);
        var full = Assert.Single(Select("combined-4c-4n", SelectionMethods.OperationsFull).Candidates);
        Assert.True(full.Elements.Count > changed.Elements.Count); // full context includes unchanged structure
    }

    private static Operation Ref(OperationType type, string element, string property, string target, string? item = null, string? after = null) => new()
    {
        Id = Guid.NewGuid(), Type = type, ElementId = element, PropertyName = property,
        Value = PropertyValue.Reference(target), ItemId = item, AfterItemId = after
    };
}

/// <summary>Context extraction: determinism, completeness, budget and oracle isolation.</summary>
public class ContextBuilderTests
{
    private static IReadOnlyList<ContextTask> Tasks(string caseId, string method, ContextPolicy? policy = null)
    {
        var frozen = CaseRuntime.Materialize(Lab.Case(caseId).Case).Freeze();
        return new ContextBuilder(frozen, NativeSelector.Select(frozen, method), policy).BuildAll();
    }

    [Theory]
    [InlineData(SelectionMethods.OperationGuided)]
    [InlineData(SelectionMethods.StateScoped)]
    [InlineData(SelectionMethods.OperationsFull)]
    public void SameInput_ProducesByteStableContext(string method)
    {
        // Two independent servers, two independent replays: the payload bytes are identical.
        var first = Tasks("combined-4c-4n", method);
        var second = Tasks("combined-4c-4n", method);
        Assert.NotEmpty(first);
        Assert.Equal(first.Select(t => t.PayloadJson), second.Select(t => t.PayloadJson));
        Assert.Equal(first.Select(t => t.PayloadHash), second.Select(t => t.PayloadHash));
    }

    [Fact]
    public void EverySelectedIdResolves_AndOutsideReferencesAreMarked()
    {
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
            var selection = NativeSelector.Select(frozen, SelectionMethods.OperationGuided);
            foreach (var task in new ContextBuilder(frozen, selection).BuildAll())
            {
                var payload = JsonNode.Parse(task.PayloadJson)!;
                var defined = payload["elements"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToHashSet();
                var external = payload["externalReferences"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToHashSet();

                foreach (var side in new[] { "leftOperations", "rightOperations" })
                {
                    foreach (var op in payload[side]!.AsArray())
                    {
                        Assert.NotNull(frozen.Find(op!["id"]!.GetValue<string>())); // pinned operation
                        var target = op["elementId"]!.GetValue<string>();
                        Assert.True(defined.Contains(target) || external.Contains(target), $"{definition.Case.Id}: {target} unresolved");
                        if (op["value"]?.GetValue<string>() is { } value && value.StartsWith("ref:", StringComparison.Ordinal))
                        {
                            Assert.True(defined.Contains(value[4..]) || external.Contains(value[4..]), $"{definition.Case.Id}: {value} dropped");
                        }
                    }
                }

                // Branch order is preserved inside a task.
                var sequences = payload["leftOperations"]!.AsArray().Select(o => o!["sequence"]!.GetValue<int>()).ToList();
                Assert.Equal(sequences.OrderBy(s => s), sequences);
            }
        }
    }

    [Fact]
    public void TokenOverflow_IsReportedAsContextLimit_NothingIsDroppedSilently()
    {
        var tiny = new ContextPolicy { MaxScopedInputTokens = 100, ReservedTokens = 50 };
        var task = Assert.Single(Tasks("ov4", SelectionMethods.OperationGuided, tiny));
        Assert.Equal(ContextStatus.ContextLimit, task.Status);

        // The full-context baseline is not truncated to the scoped cap.
        Assert.Equal(ContextStatus.Ready, Assert.Single(Tasks("ov4", SelectionMethods.OperationsFull, tiny)).Status);
    }

    [Fact]
    public async Task ContextLimit_BlocksTheMerge_AndIsNotTreatedAsNoConflict()
    {
        var (runtime, trace) = await Lab.Run("ov4", configure: o => o with
        {
            Context = o.Context with { MaxScopedInputTokens = 100, ReservedTokens = 50 }
        });

        Assert.Equal(AnalysisStatus.ContextLimit, Assert.Single(trace.Analyses).Status);
        Assert.Empty(trace.Calls); // no call was made for a task that does not fit
        Assert.Equal(TransactionStatuses.Blocked, trace.Transaction.Status);
        Assert.False(Lab.Alive(Lab.LeftModel(runtime), "attr-power")); // nothing was merged
    }

    [Fact]
    public void StaticHints_AreOnlyIncludedOnRequest()
    {
        Assert.DoesNotContain("nativeConflicts", Assert.Single(Tasks("ov1", SelectionMethods.OperationGuided)).PayloadJson);
        var hinted = Assert.Single(Tasks("ov1", SelectionMethods.OperationGuided, new ContextPolicy { IncludeStaticHints = true }));
        Assert.Contains("NATIVE_SYNTACTIC_DETECTOR", hinted.PayloadJson);
    }

    /// <summary>
    /// Oracle isolation: nothing from an oracle — conflict ids, notes, lexicon
    /// labels chosen by the oracle, case id, family or title — reaches any
    /// request of any arm.
    /// </summary>
    [Fact]
    public async Task OracleAndCaseLabels_NeverAppearInAnyPrompt()
    {
        const string sentinel = "ORACLE-SENTINEL-7f3a";
        var builder = new CaseBuilder("sentinel-case-id", "SENTINEL-FAMILY", "Sentinel title text", "Sentinel description text",
            CaseProvenance.SyntheticControl);
        SyntheticCaseLibrary.BaseModel(builder.Base);
        var volts = builder.Left.Attribute("attr-volts", "volts", "Integer", "device");
        var power = builder.Right.Attribute("attr-power", "powerRating", "Integer", "device");
        builder.Left.Set("device", "name", "ElectricDevice");
        builder.Right.Set("device", "name", "PoweredDevice");
        builder.Expect($"truth-{sentinel}", "SEMANTIC", "EQUIVALENT_DOMAIN_KNOWLEDGE", new[] { volts[3] }, new[] { power[3] },
            new[] { "device" }, allowedSides: new[] { "LEFT" }, note: sentinel);
        builder.Constraint(new OracleAssertion("ELEMENT_ABSENT", sentinel, "attr-power", ConflictId: $"truth-{sentinel}"));
        var definition = builder.Build();

        foreach (var method in SelectionMethods.Known)
        {
            var provider = new HybridProvider(payload =>
                HybridProvider.Ok(HybridProvider.Decision(payload, "LEFT", HybridProvider.PlanId(payload, "LEFT"))));
            var runtime = CaseRuntime.Materialize(definition.Case);
            await new ModelSync.Research.Pipeline.ResearchPipeline(provider).RunAsync(runtime.Service, CaseRuntime.LeftWorkspace,
                new ModelSync.Research.Pipeline.PipelineOptions
                {
                    Method = method,
                    Context = new ContextPolicy { IncludeStaticHints = true },
                    // Every optional stage of the optimization arms is switched on, so that its prompt is checked too.
                    Optimization = new ModelSync.Research.Pipeline.OptimizationOptions
                    {
                        DiscoveryInAdaptive = true,
                        Refinement = new ModelSync.Research.Analysis.RefinementOptions(Enabled: true, AboveEffectsPerSide: 0)
                    }
                });

            Assert.NotEmpty(provider.Requests);
            foreach (var request in provider.Requests)
            {
                var text = request.SystemPrompt + string.Join("\n", request.DataMessages);
                foreach (var forbidden in new[] { sentinel, "truth-", "sentinel-case-id", "SENTINEL-FAMILY", "Sentinel title", "Sentinel description" })
                {
                    Assert.DoesNotContain(forbidden, text);
                }
            }
        }
    }
}

/// <summary>Batch and incremental candidate selection agree at every prefix.</summary>
public class IncrementalSelectionTests
{
    private static string Shape(IEnumerable<Candidate> candidates) => string.Join("\n", candidates.Select(c =>
        $"{c.Id}|{string.Join(",", c.Left)}|{string.Join(",", c.Right)}|{string.Join(",", c.Elements)}|{string.Join(",", c.Reasons)}|" +
        string.Join(";", c.MandatoryPairs) + "|" + string.Join(";", c.Pairs.Select(p => $"{p.Left}>{p.Right}:{string.Join("+", p.Reasons)}:{string.Join("+", p.Via)}"))));

    [Theory]
    [InlineData("combined-4c-4n", 1)]
    [InlineData("combined-4c-4n", 2)]
    [InlineData("ov2", 1)]
    [InlineData("syn-list-order", 0)]
    public void NativeIncrementalSelection_EqualsBatch_AtEveryPrefix(string caseId, int radius)
    {
        var @case = Lab.Case(caseId).Case;
        var policy = new SelectionPolicy { Radius = radius };
        var incremental = new IncrementalNativeSelector(policy);

        // Interleave arrivals: left, right, left, right, ... until both histories are complete.
        int left = 0, right = 0, prefixes = 0;
        while (left < @case.LeftOperations.Count || right < @case.RightOperations.Count)
        {
            if (left < @case.LeftOperations.Count && (left <= right || right == @case.RightOperations.Count))
            {
                left++;
            }
            else
            {
                right++;
            }

            var frozen = MergeFreezer.FromHistories(@case.BaseOperations,
                @case.LeftOperations.Take(left).ToList(), @case.RightOperations.Take(right).ToList());
            var batch = NativeSelector.Select(frozen, SelectionMethods.OperationGuided, policy).Candidates;
            Assert.Equal(Shape(batch), Shape(incremental.Update(frozen)));
            prefixes++;
        }

        Assert.Equal(@case.LeftOperations.Count + @case.RightOperations.Count, prefixes);
        Assert.True(incremental.Index.ExpansionsComputed > 0);
    }

    /// <summary>Randomized arrivals, footprint changes, edge insertions/removals and withdrawals on the pure index.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 1)]
    public void PureIndex_EqualsBatch_UnderRandomEdits(int seed, int radius)
    {
        var random = new Random(seed);
        var nodes = Enumerable.Range(0, 14).Select(i => $"n{i}").ToArray();
        var hubs = new[] { "n0" };
        var index = new IncrementalCandidateIndex(radius, hubs);

        var left = new List<SelectorOperation>();
        var right = new List<SelectorOperation>();
        var edges = new List<SelectorEdge>();
        var statics = new List<(string, string)>();
        var next = 0;

        string[] Footprint() => Enumerable.Range(0, random.Next(1, 3)).Select(_ => nodes[random.Next(nodes.Length)]).Distinct().ToArray();

        for (var step = 0; step < 120; step++)
        {
            switch (random.Next(7))
            {
                case 0 or 1:
                {
                    var isLeft = random.Next(2) == 0;
                    var op = new SelectorOperation($"{(isLeft ? "l" : "r")}{next++}", Footprint());
                    (isLeft ? left : right).Add(op);
                    index.AddOperation(isLeft, op);
                    break;
                }
                case 2:
                {
                    var edge = new SelectorEdge(nodes[random.Next(nodes.Length)], nodes[random.Next(nodes.Length)]);
                    if (edge.Source != edge.Target && !edges.Any(e => (e.Source == edge.Source && e.Target == edge.Target) || (e.Source == edge.Target && e.Target == edge.Source)))
                    {
                        edges.Add(edge);
                        index.AddEdge(edge.Source, edge.Target);
                    }

                    break;
                }
                case 3 when edges.Count > 0:
                {
                    var edge = edges[random.Next(edges.Count)];
                    edges.Remove(edge);
                    index.RemoveEdge(edge.Source, edge.Target);
                    break;
                }
                case 4 when left.Count + right.Count > 0:
                {
                    var list = left.Count > 0 && (right.Count == 0 || random.Next(2) == 0) ? left : right;
                    var position = random.Next(list.Count);
                    var id = list[position].Id;
                    list.RemoveAt(position);
                    statics.RemoveAll(p => p.Item1 == id || p.Item2 == id);
                    index.Withdraw(id);
                    break;
                }
                case 5 when left.Count > 0 && right.Count > 0:
                {
                    var pair = (left[random.Next(left.Count)].Id, right[random.Next(right.Count)].Id);
                    if (!statics.Contains(pair))
                    {
                        statics.Add(pair);
                        index.AddStaticPair(pair.Item1, pair.Item2);
                    }

                    break;
                }
                case 6 when left.Count > 0:
                {
                    var position = random.Next(left.Count);
                    left[position] = new SelectorOperation(left[position].Id, Footprint());
                    index.UpdateFootprint(left[position].Id, left[position].Footprint);
                    break;
                }
            }

            var batch = CandidateSelector.Select(left, right, edges, statics, radius, hubs);
            Assert.Equal(Shape(batch), Shape(index.Candidates()));
        }
    }

    [Fact]
    public void ChangingHubs_IsADocumentedBatchFallback()
    {
        var index = new IncrementalCandidateIndex(1);
        index.AddOperation(true, new SelectorOperation("l", new[] { "a", "pkg" }));
        index.AddOperation(false, new SelectorOperation("r", new[] { "b", "pkg" }));
        Assert.Single(index.Candidates());

        index.SetHubs(new[] { "pkg" });
        Assert.Equal(1, index.FullRebuilds);
        Assert.Empty(index.Candidates());
    }
}

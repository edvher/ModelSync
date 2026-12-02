using System.Text.Json;
using ModelSync.Core;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Research;

/// <summary>The offline benchmark end to end: runner, independent scorer, generator and reports.</summary>
public class BenchmarkTests
{
    private static async Task<ExperimentResult> RunAsync(IReadOnlyList<CaseDefinition> cases, ExperimentConfig? config = null,
        MockAnalyst analyst = MockAnalyst.FlagEveryCandidate, MockDecider decider = MockDecider.PreferLeft) =>
        await new BenchmarkRunner(() => new MockProvider(analyst, decider)).RunExperimentAsync(config ?? new ExperimentConfig(), cases);

    [Fact]
    public async Task OfflineBenchmark_RunsEveryCaseAndArm_AndEveryMergeConverges()
    {
        var cases = SyntheticCaseLibrary.All();
        var result = await RunAsync(cases);

        // Full denominator: every case × (six arms + deterministic baseline), nothing dropped.
        Assert.Equal(cases.Count * (SelectionMethods.All.Count + 1), result.Runs.Count);
        Assert.All(result.Runs, r => Assert.Equal("MERGED", r.Status));
        Assert.All(result.Runs, r => Assert.True(r.Converged, r.RunId));
        Assert.All(result.Runs, r => Assert.True(r.HistoryHashEqual, r.RunId));

        // Offline means offline: every record is tagged mock (or "none" for the no-LLM baseline).
        Assert.Equal(ProviderModes.Mock, result.ProviderMode);
        Assert.All(result.Runs, r => Assert.Contains(r.ProviderMode, new[] { ProviderModes.Mock, "none" }));
        Assert.All(result.Runs, r => Assert.Null(r.InputTokensTotal)); // unknown usage is null, never zero
        Assert.All(result.Calls, c => Assert.Equal(ProviderModes.Mock, c.Call.ProviderMode));
    }

    [Fact]
    public async Task CandidateCoverage_SeparatesTheArms_AsTheSelectionRulesPredict()
    {
        var result = await RunAsync(SyntheticCaseLibrary.All());
        IReadOnlyList<string> Missed(string method) => result.Runs.Where(r => r.Method == method)
            .SelectMany(r => r.Coverage!.MissedIds.Select(id => $"{r.CaseId}:{id}")).OrderBy(x => x, StringComparer.Ordinal).ToList();

        // Full-evidence arms see everything.
        Assert.Empty(Missed(SelectionMethods.OperationsFull));
        Assert.Empty(Missed(SelectionMethods.ChangedOnly));
        Assert.Empty(Missed(SelectionMethods.StateFull));

        // The proposed arm misses exactly the two predeclared locality counterexamples (radius 1).
        Assert.Equal(new[] { "dist-dependency-2:truth-dist2", "limit-disconnected-alias:truth-alias" }, Missed(SelectionMethods.OperationGuided));

        // Static seeds alone cover only the syntactic conflicts: every semantic conflict is a blind spot.
        var staticRuns = result.Runs.Where(r => r.Method == SelectionMethods.StaticOnly).ToList();
        Assert.Equal(7, staticRuns.Sum(r => r.Coverage!.Covered));
        Assert.Equal(23, staticRuns.Sum(r => r.Coverage!.Expected));
    }

    [Fact]
    public async Task MissedCandidates_AreFalseNegatives_AndNegativesContributeFalsePositives()
    {
        var result = await RunAsync(SyntheticCaseLibrary.All());
        RunRecord Run(string caseId, string method) => result.Runs.Single(r => r.CaseId == caseId && r.Method == method);

        // A conflict that was never selected can never be detected: it stays in the denominator as FN.
        var missed = Run("limit-disconnected-alias", SelectionMethods.OperationGuided);
        Assert.Equal((0, 0, 1), (missed.DetectionCombined!.Tp, missed.DetectionCombined.Fp, missed.DetectionCombined.Fn));
        Assert.Equal(0.0, missed.DetectionCombined.Recall);

        // The flag-everything mock produces a false positive on the benign shared-owner case; ratios without a denominator are null.
        var benign = Run("neg-benign-shared-owner", SelectionMethods.OperationGuided);
        Assert.Equal((0, 1, 0), (benign.DetectionCombined!.Tp, benign.DetectionCombined.Fp, benign.DetectionCombined.Fn));
        Assert.Null(benign.DetectionCombined.Recall);
        Assert.Null(benign.Coverage!.Recall);

        // No candidate, no call, no finding.
        var disjoint = Run("neg-disjoint", SelectionMethods.OperationGuided);
        Assert.Equal(0, disjoint.CandidateCount);
        Assert.Equal(0, disjoint.CallCount);
        Assert.Contains(disjoint.SelectionEvents, e => e.StartsWith("NO_CANDIDATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NativeAndAnalystDetection_AreReportedSeparately()
    {
        var result = await RunAsync(new[] { Lab.Case("ov1"), Lab.Case("ov4") });
        var ov1 = result.Runs.Single(r => r.CaseId == "ov1" && r.Method == SelectionMethods.OperationGuided);
        Assert.Equal(1, ov1.DetectionNative!.Tp); // the syntactic conflict is found by the native detector ...
        Assert.Equal(0, ov1.DetectionLlm!.Tp);    // ... and is not credited to the analyst
        Assert.Equal(1, ov1.MandatoryExpected);
        Assert.Equal(1, ov1.MandatoryAccepted);

        var ov4 = result.Runs.Single(r => r.CaseId == "ov4" && r.Method == SelectionMethods.OperationGuided);
        Assert.Equal(0, ov4.DetectionNative!.Tp);
        Assert.Equal(1, ov4.DetectionLlm!.Tp);
        Assert.Equal(0, ov4.DetectionClassAware!.Tp); // the mock reports UNKNOWN, so class-aware matching fails

        // The fixed-policy native baseline never sees the semantic conflict.
        var baseline = result.Runs.Single(r => r.CaseId == "ov4" && r.Method == BenchmarkRunner.DeterministicMethod);
        Assert.Equal(1, baseline.DetectionCombined!.Fn);
        Assert.Equal(0, baseline.CallCount);
    }

    [Fact]
    public async Task SemanticOutcomes_AreVerifiedOnlyWhereAnExecutableConstraintExists()
    {
        OutcomeCheck Check(ExperimentResult result, string caseId) =>
            result.Runs.Single(r => r.CaseId == caseId && r.Method == SelectionMethods.OperationGuided).OutcomeChecks.Single();

        var cases = new[] { Lab.Case("ov2"), Lab.Case("ov4"), Lab.Case("v1") };
        var left = await RunAsync(cases);
        Assert.Equal("VERIFIED_OK", Check(left, "ov2").Verification); // spec has a single owner again
        Assert.Equal("VERIFIED_OK", Check(left, "v1").Verification);  // the sensor no longer exposes getMaxPower()
        Assert.Equal("UNVERIFIED", Check(left, "ov4").Verification);  // no executable constraint: no invented winner

        var right = await RunAsync(cases, decider: MockDecider.PreferRight);
        Assert.Equal("VERIFIED_OK", Check(right, "ov2").Verification);
        Assert.Equal("VERIFIED_OK", Check(right, "v1").Verification);

        // Abstaining is valid merge behaviour, but the conflict stays unresolved — and the constraint really is violated.
        var abstain = await RunAsync(cases, decider: MockDecider.AbstainWhenAllowed);
        Assert.All(cases, c => Assert.Equal("UNRESOLVED", Check(abstain, c.Case.Id).Verification));
        Assert.All(abstain.Runs.Where(r => r.Method == SelectionMethods.OperationGuided), r => Assert.Equal(1, r.SemanticAbstained));
        Assert.All(abstain.Runs.Where(r => r.Method == SelectionMethods.OperationGuided), r => Assert.Equal(1, r.UnresolvedFindings));
    }

    [Fact]
    public async Task OverBroadFindings_CostIndependentChanges_AndThePreservationMetricShowsIt()
    {
        var result = await RunAsync(new[] { Lab.Case("combined-4c-4n") });
        RunRecord Run(string method) => result.Runs.Single(r => r.Method == method);

        // Scoped tasks: unrelated additions are in no finding and survive any side choice.
        Assert.Equal(Run(SelectionMethods.OperationGuided).PreservationChecked, Run(SelectionMethods.OperationGuided).PreservationHeld);

        // One whole-model task flagged as a single conflict: choosing LEFT discards the right side's unrelated additions.
        var full = Run(SelectionMethods.OperationsFull);
        Assert.True(full.PreservationHeld < full.PreservationChecked);
        Assert.Contains(full.PreservationFailures, f => f.Contains("noise-r"));
    }

    [Fact]
    public async Task RadiusAblation_RecoversTheLongDependency()
    {
        var config = new ExperimentConfig
        {
            Methods = new[] { SelectionMethods.OperationGuided },
            IncludeDeterministicBaseline = false,
            Options = new ModelSync.Research.Pipeline.PipelineOptions { Selection = new SelectionPolicy { Radius = 2 } }
        };
        var result = await RunAsync(new[] { Lab.Case("dist-dependency-2") }, config);
        Assert.Equal(1.0, Assert.Single(result.Runs).Coverage!.Recall);
    }

    [Fact]
    public async Task ScopedSelection_UsesFewerEstimatedTokens_ThanFullContext_OnNoisyModels()
    {
        var cases = new[] { CaseGenerator.Generate("OV4", extraElements: 40, extraOperationsPerBranch: 8, seed: 42) };
        var summary = ReportWriter.Summarize(await RunAsync(cases));
        var guided = summary.Methods.Single(m => m.Method == SelectionMethods.OperationGuided);
        var full = summary.Methods.Single(m => m.Method == SelectionMethods.OperationsFull);

        Assert.Equal(1.0, guided.CandidateCoverage);
        Assert.True(guided.EstimatedInputTokens < full.EstimatedInputTokens / 2,
            $"guided {guided.EstimatedInputTokens} vs full {full.EstimatedInputTokens}");
        Assert.True(guided.EstimatedInputSavingsVsOperationsFull > 0.5);
        Assert.Null(guided.ReportedInputTokens); // estimates and provider-reported usage are never mixed
    }

    [Fact]
    public void Generator_IsDeterministicPerSeed_AndKeepsThePlantedConflict()
    {
        var first = CaseGenerator.Matrix(42);
        var second = CaseGenerator.Matrix(42);
        var other = CaseGenerator.Matrix(43);

        Assert.Equal(30, first.Count);
        Assert.Equal(first.Select(c => c.Case.ContentHash), second.Select(c => c.Case.ContentHash));
        Assert.NotEqual(first.Select(c => c.Case.ContentHash), other.Select(c => c.Case.ContentHash));
        Assert.All(first, c => Assert.Equal(CaseProvenance.Generated, c.Case.Provenance));

        // Noise changes neither the planted conflict nor its evidence.
        foreach (var family in new[] { "OV1", "OV2", "OV3", "OV4", "V1", "V2" })
        {
            var plain = SyntheticCaseLibrary.Isolated().Single(c => c.Case.Family == family).Oracle.Conflicts.Single();
            foreach (var variant in first.Where(c => c.Case.Family == family))
            {
                var planted = variant.Oracle.Conflicts.Single();
                Assert.Equal(plain.Type, planted.Type);
                Assert.Equal(plain.Elements, planted.Elements);
                Assert.Equal(plain.Left, planted.Left);
            }
        }
    }

    [Fact]
    public async Task GeneratedVariants_KeepCoverage_WhileNoiseGrows()
    {
        var result = await RunAsync(CaseGenerator.Matrix(42), new ExperimentConfig
        {
            Methods = new[] { SelectionMethods.OperationGuided, SelectionMethods.OperationsFull },
            IncludeDeterministicBaseline = false
        });

        Assert.All(result.Runs, r => Assert.Equal("MERGED", r.Status));
        Assert.All(result.Runs, r => Assert.Equal(1.0, r.Coverage!.Recall));
        Assert.All(result.Runs.Where(r => r.Method == SelectionMethods.OperationGuided),
            r => Assert.Equal(r.PreservationChecked, r.PreservationHeld));
    }

    [Fact]
    public void LibraryCases_ReplayToTheSameStateEveryTime_AndAreHonestlyLabelled()
    {
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            var first = CaseRuntime.Materialize(definition.Case).Freeze();
            var second = CaseRuntime.Materialize(definition.Case).Freeze();
            Assert.Equal(ModelSync.Research.Resolution.StateHasher.HistoryHash(first.Left), ModelSync.Research.Resolution.StateHasher.HistoryHash(second.Left));
            Assert.Equal(first.Heads, second.Heads);

            // Branch replay equals live editing: the frozen snapshot is the workspace model.
            var runtime = CaseRuntime.Materialize(definition.Case);
            Assert.Equal(ModelSync.Research.Resolution.StateHasher.HistoryHash(runtime.Service.GetModel(CaseRuntime.LeftWorkspace)),
                ModelSync.Research.Resolution.StateHasher.HistoryHash(runtime.Freeze().Left));

            Assert.StartsWith("SYNTHETIC", definition.Case.Provenance); // never presented as an upstream artifact
            Assert.All(definition.Oracle.Conflicts, c =>
            {
                Assert.All(c.Left, id => Assert.NotNull(first.Find(id)));
                Assert.All(c.Right, id => Assert.NotNull(first.Find(id)));
            });
        }
    }

    [Fact]
    public async Task Reports_AreBuiltFromRunRecordsOnly_AndRoundTrip()
    {
        var directory = Path.Combine(Path.GetTempPath(), "modelsync-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            var result = await RunAsync(SyntheticCaseLibrary.Isolated());
            var summary = ReportWriter.Write(directory, result);

            foreach (var file in new[] { "runs.jsonl", "calls.jsonl", "metrics.csv", "coverage.csv", "summary.json", "manifest.json" })
            {
                Assert.True(File.Exists(Path.Combine(directory, file)), file);
            }

            // The summary can be rebuilt from runs.jsonl alone.
            var runs = File.ReadLines(Path.Combine(directory, "runs.jsonl"))
                .Select(line => JsonSerializer.Deserialize<RunRecord>(line, Canonical.Json)!).ToList();
            Assert.Equal(result.Runs.Count, runs.Count);
            var rebuilt = ReportWriter.Summarize(result.Config.ExperimentId, result.ProviderMode, result.Model, runs);
            Assert.Equal(JsonSerializer.Serialize(summary, Canonical.Json), JsonSerializer.Serialize(rebuilt, Canonical.Json));

            // Mock results are labelled as such, with prompt/schema/lexicon hashes for provenance.
            var manifest = File.ReadAllText(Path.Combine(directory, "manifest.json"));
            Assert.Contains("\"providerMode\": \"mock\"", manifest);
            Assert.Contains("MOCK provider", manifest);
            Assert.Contains("prompts/semantic-analysis.md", manifest);
            Assert.Contains("SYNTHETIC_ANALOGUE", manifest);
            Assert.Equal(result.Runs.Count + 1, File.ReadAllLines(Path.Combine(directory, "metrics.csv")).Length);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RecordedProvider_ReplaysCapturedResponses_AndFailsLoudlyOnAMiss()
    {
        var file = Path.Combine(Path.GetTempPath(), "modelsync-recording-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            // Capture a run (here: of the mock), then replay it without the original provider.
            var captured = await new BenchmarkRunner(() => new RecordingProvider(new MockProvider(), file))
                .RunExperimentAsync(new ExperimentConfig { Methods = new[] { SelectionMethods.OperationGuided }, IncludeDeterministicBaseline = false },
                    new[] { Lab.Case("ov4") });
            var replayed = await new BenchmarkRunner(() => new RecordedProvider(file))
                .RunExperimentAsync(new ExperimentConfig { Methods = new[] { SelectionMethods.OperationGuided }, IncludeDeterministicBaseline = false },
                    new[] { Lab.Case("ov4") });

            Assert.Equal(ProviderModes.Recorded, replayed.ProviderMode);
            Assert.Equal(captured.Runs.Single().ResolutionOperationIds, replayed.Runs.Single().ResolutionOperationIds);

            // A request that was never recorded is an error, not a silent fallback.
            var miss = await new BenchmarkRunner(() => new RecordedProvider(file))
                .RunExperimentAsync(new ExperimentConfig { Methods = new[] { SelectionMethods.OperationGuided }, IncludeDeterministicBaseline = false },
                    new[] { Lab.Case("ov3") });
            Assert.Equal("BLOCKED", miss.Runs.Single().Status);
            Assert.Contains(miss.Calls, c => c.Call.Error == LlmErrors.RecordingMissing);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void EmbeddedContracts_AreTheKitArtifacts_AndTheLexiconIsMarkedAsPlaceholder()
    {
        var kit = KitFixtures.LocateKit(AppContext.BaseDirectory)!;
        Assert.Equal(File.ReadAllText(Path.Combine(kit, "schemas", "analysis.schema.json")), ResearchContracts.Read(ResearchContracts.AnalysisSchema));
        Assert.Equal(File.ReadAllText(Path.Combine(kit, "prompts", "mandatory-resolution.md")), ResearchContracts.Read(ResearchContracts.MandatoryPrompt));

        var lexicon = Lexicon.Default();
        Assert.Contains("PLACEHOLDER", lexicon.Status);
        Assert.True(lexicon.IsKnownType("DOMAIN_OVERLAP"));
        Assert.True(lexicon.IsKnownType(Lexicon.Unknown));
        Assert.False(lexicon.IsKnownType("MADE_UP"));
    }
}

/// <summary>Characterization of the core extension point used by the research layer.</summary>
public class MergeTransactionTests
{
    private static ModelService Diverged()
    {
        var service = new ModelService();
        service.Checkout("seed");
        service.Apply("seed", Op.Create("e", ws: "seed"));
        service.Apply("seed", Op.Set("e", "name", "base", "seed"));
        service.Commit("seed");
        service.Checkout("left");
        service.Checkout("right");
        service.Apply("left", Op.Set("e", "name", "left", "left"));
        service.Apply("right", Op.Set("e", "name", "right", "right"));
        service.Commit("right");
        return service;
    }

    private static Operation Resolution(string value) =>
        Op.Set("e", "name", value, "left") with { IsResolution = true };

    [Fact]
    public void Freeze_IsReadOnly_AndMatchesWhatUpdateWouldSee()
    {
        var service = Diverged();
        var heads = (service.Tree.Head("left"), service.Tree.Head(ModelService.PublicWorkspaceId));
        var nodes = service.Tree.Snapshot().Nodes.Count;

        var frozen = service.Freeze("left");

        Assert.Equal(heads, (service.Tree.Head("left"), service.Tree.Head(ModelService.PublicWorkspaceId)));
        Assert.Equal(nodes, service.Tree.Snapshot().Nodes.Count);
        Assert.Equal("left", service.GetModel("left").GetElement("e")!.GetProperty("name")!.SingleValue!.Content);
        Assert.Equal(2, frozen.BaseHistory.Count);
        Assert.Single(frozen.PublicDelta);
        Assert.Single(frozen.WorkspaceDelta);
        Assert.Single(frozen.Conflicts);
        Assert.Throws<InvalidOperationException>(() => service.Freeze(ModelService.PublicWorkspaceId));
    }

    [Fact]
    public void ApplyMergeTransaction_PublishesSuppliedResolutions_OnPinnedHeads()
    {
        var service = Diverged();
        var frozen = service.Freeze("left");

        var result = service.ApplyMergeTransaction("left", Guid.NewGuid(), frozen.WorkspaceHead, frozen.PublicHead, new[] { Resolution("decided") });

        Assert.Equal(MergeTransactionStatus.Applied, result.Status);
        Assert.Equal("decided", service.GetModel("left").GetElement("e")!.GetProperty("name")!.SingleValue!.Content);
        // History: base, public delta, re-attached private delta, resolution.
        Assert.Equal(new[] { "base", "right", "left", "decided" },
            service.History("left").Where(o => o.Type == OperationType.SetProperty).Select(o => o.Value!.Content));
        Assert.True(service.Commit("left").Success);
    }

    [Fact]
    public void StaleHeads_ChangeNothing()
    {
        var service = Diverged();
        var frozen = service.Freeze("left");
        service.Apply("left", Op.Set("e", "color", "red", "left")); // the workspace moves on
        var head = service.Tree.Head("left");

        var result = service.ApplyMergeTransaction("left", Guid.NewGuid(), frozen.WorkspaceHead, frozen.PublicHead, new[] { Resolution("decided") });

        Assert.Equal(MergeTransactionStatus.Stale, result.Status);
        Assert.Equal(head, service.Tree.Head("left"));
        Assert.Equal("left", service.GetModel("left").GetElement("e")!.GetProperty("name")!.SingleValue!.Content);
    }

    [Fact]
    public void RepeatedPublish_IsIdempotent()
    {
        var service = Diverged();
        var frozen = service.Freeze("left");
        var id = Guid.NewGuid();
        var operations = new[] { Resolution("decided") };

        Assert.Equal(MergeTransactionStatus.Applied, service.ApplyMergeTransaction("left", id, frozen.WorkspaceHead, frozen.PublicHead, operations).Status);
        var count = service.History("left").Count;
        Assert.Equal(MergeTransactionStatus.AlreadyApplied, service.ApplyMergeTransaction("left", id, frozen.WorkspaceHead, frozen.PublicHead, operations).Status);
        Assert.Equal(count, service.History("left").Count);
    }

    [Fact]
    public void InvalidOperations_AreRejectedBeforeAnyMutation()
    {
        var service = Diverged();
        var frozen = service.Freeze("left");
        var head = service.Tree.Head("left");
        var existing = service.History("left")[0];

        // Not flagged as a resolution, and an id that already exists in the tree.
        Assert.Throws<ArgumentException>(() => service.ApplyMergeTransaction("left", Guid.NewGuid(), frozen.WorkspaceHead, frozen.PublicHead,
            new[] { Op.Set("e", "name", "x", "left") }));
        Assert.Throws<ArgumentException>(() => service.ApplyMergeTransaction("left", Guid.NewGuid(), frozen.WorkspaceHead, frozen.PublicHead,
            new[] { existing with { IsResolution = true } }));

        Assert.Equal(head, service.Tree.Head("left")); // no partial publish
        Assert.Equal("left", service.GetModel("left").GetElement("e")!.GetProperty("name")!.SingleValue!.Content);
    }

    [Fact]
    public void NothingToMerge_IsReportedAsUpToDate()
    {
        var service = new ModelService();
        service.Checkout("left");
        service.Apply("left", Op.Create("e", ws: "left"));
        var frozen = service.Freeze("left");

        var result = service.ApplyMergeTransaction("left", Guid.NewGuid(), frozen.WorkspaceHead, frozen.PublicHead, Array.Empty<Operation>());
        Assert.Equal(MergeTransactionStatus.UpToDate, result.Status);
    }

    /// <summary>The refactored native Update still behaves exactly as before (same rebase helper, same result).</summary>
    [Fact]
    public void NativeUpdate_IsUnchangedByTheExtensionPoint()
    {
        var service = Diverged();
        var result = service.Update("left", ResolutionStrategy.ParentWins);
        Assert.Single(result.Conflicts);
        Assert.Single(result.ResolutionOperations);
        Assert.Equal("right", service.GetModel("left").GetElement("e")!.GetProperty("name")!.SingleValue!.Content);
    }
}

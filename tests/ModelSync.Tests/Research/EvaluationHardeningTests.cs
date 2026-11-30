using System.Text.Json.Nodes;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Research;

/// <summary>Evidence scoring beyond containment: alternatives, exact matching, localization.</summary>
public class EvidenceScoringTests
{
    private static EvidenceItem Truth(string id, string[] left, string[] right, string kind = "SEMANTIC") =>
        new(kind, "T", left, right, new[] { "e" }, id);

    private static EvidenceItem Finding(string[] left, string[] right, string kind = "SEMANTIC") =>
        new(kind, "T", left, right, new[] { "e", "f" });

    [Fact]
    public void AnAlternativeEvidenceSet_IsCredited_ButOnlyOnce()
    {
        var truth = Truth("t", new[] { "L-1" }, new[] { "R-1" }) with
        {
            Alternatives = new[] { new EvidenceAlternative(new[] { "L-1" }, new[] { "R-2", "R-3" }, new[] { "e" }) }
        };
        var expected = new[] { truth };

        Assert.Equal(1, EvidenceScorer.Score(expected, new[] { Finding(new[] { "L-1" }, new[] { "R-2", "R-3" }) }).Tp);
        Assert.Equal(0, EvidenceScorer.Score(expected, new[] { Finding(new[] { "L-1" }, new[] { "R-2" }) }).Tp); // half an alternative is nothing

        // Two findings, one through each evidence set: one conflict, one credit, one false positive.
        var both = EvidenceScorer.Score(expected, new[] { Finding(new[] { "L-1" }, new[] { "R-1" }), Finding(new[] { "L-1" }, new[] { "R-2", "R-3" }) });
        Assert.Equal((1, 1, 0), (both.Tp, both.Fp, both.Fn));

        Assert.Equal(1, EvidenceScorer.Coverage(expected, new[] { new EvidenceItem("", null, new[] { "L-1" }, new[] { "R-3", "R-2" }, new[] { "e" }) }).Covered);
    }

    [Fact]
    public void ABroadFinding_Matches_ButItsLocalizationShowsWhatItIs()
    {
        var expected = new[] { Truth("t", new[] { "L-1" }, new[] { "R-1" }) };
        var broad = new[] { Finding(new[] { "L-1", "L-2", "L-3", "L-4" }, new[] { "R-1", "R-2", "R-3", "R-4" }) };
        var precise = new[] { Finding(new[] { "L-1" }, new[] { "R-1" }) };

        // The continuity metric credits both.
        Assert.Equal(1, EvidenceScorer.Score(expected, broad).Tp);
        Assert.Equal(1, EvidenceScorer.Score(expected, precise).Tp);

        // The stricter sensitivity variant credits only the finding that cites exactly the evidence.
        Assert.Equal(0, EvidenceScorer.Score(expected, broad, exact: true).Tp);
        Assert.Equal(1, EvidenceScorer.Score(expected, precise, exact: true).Tp);

        var loose = EvidenceScorer.Localization(expected, broad, EvidenceScorer.ScoreWithMatches(expected, broad).Matches);
        Assert.Equal((1, 0.25, 1.0, 0.25, 0), (loose.MatchedPairs, loose.Precision, loose.Recall, loose.Jaccard, loose.ExactMatches));
        var tight = EvidenceScorer.Localization(expected, precise, EvidenceScorer.ScoreWithMatches(expected, precise).Matches);
        Assert.Equal((1.0, 1.0, 1), (tight.Precision, tight.Jaccard, tight.ExactMatches));

        // Nothing matched: ratios are undefined, not zero.
        var none = EvidenceScorer.Localization(expected, Array.Empty<EvidenceItem>(), new Dictionary<int, int>());
        Assert.Null(none.Precision);
        Assert.Null(none.Jaccard);
    }

    [Fact]
    public void DuplicateFindings_AreFalsePositives_AndLocalizationAggregatesFromRawCounts()
    {
        var expected = new[] { Truth("t", new[] { "L-1" }, new[] { "R-1" }) };
        var twice = new[] { Finding(new[] { "L-1" }, new[] { "R-1" }), Finding(new[] { "L-1" }, new[] { "R-1" }) };
        var score = EvidenceScorer.Score(expected, twice);
        Assert.Equal((1, 1), (score.Tp, score.Fp));

        var a = new LocalizationScore(1, 1.0, 1.0, 1.0, 1, SharedOperations: 2, CitedOperations: 2, ExpectedOperations: 2, JaccardSum: 1.0);
        var b = new LocalizationScore(1, 0.25, 1.0, 0.25, 0, SharedOperations: 2, CitedOperations: 8, ExpectedOperations: 2, JaccardSum: 0.25);
        var sum = LocalizationScore.Sum(new LocalizationScore?[] { a, b, null });
        Assert.Equal((2, 0.4, 1.0, 0.625, 1), (sum.MatchedPairs, sum.Precision, sum.Recall, sum.Jaccard, sum.ExactMatches));
    }

    [Fact]
    public async Task ARun_ReportsNativeAnalystAndSemanticOnlyFiguresSeparately()
    {
        // combined-2c-2n plants one native (syntactic) and one semantic conflict.
        var definition = Lab.Case("combined-2c-2n");
        var runner = new BenchmarkRunner(() => new MockProvider());
        var (record, _, _) = await runner.RunAsync(definition, SelectionMethods.OperationsFull, new ExperimentConfig(), 1);

        Assert.Equal(definition.Oracle.Conflicts.Count, record.ExpectedConflicts);
        Assert.Equal(definition.Oracle.Conflicts.Count(c => c.Kind == "SEMANTIC"), record.SemanticExpected);
        Assert.True(record.SemanticExpected > 0);

        // A native detection is never an analyst success: the analyst-only score is computed from findings alone.
        Assert.Equal(record.NativeMandatory, record.DetectionNative!.Tp + record.DetectionNative.Fp);
        Assert.True(record.SemanticRecalledLlm <= record.SemanticExpected);
        Assert.True(record.SemanticRecalledCombined >= record.SemanticRecalledLlm);

        // The mock analyst cites everything it is shown: matched, but never exact — the sensitivity variant shows it.
        Assert.True(record.DetectionLlm!.Tp > 0);
        Assert.Equal(0, record.DetectionLlmExact!.Tp);
        Assert.True(record.LocalizationLlm!.Precision < 1.0);
        Assert.Equal(0, record.LocalizationLlm.ExactMatches);

        // Attempted, ready and served coverage coincide here because every task fitted and was answered.
        Assert.Equal(record.Coverage!.Covered, record.CoverageAttempted!.Covered);
        Assert.Equal(record.Coverage.Covered, record.CoverageServed!.Covered);
        Assert.Equal(ExecutionStatuses.Complete, record.Execution);
    }

    [Fact]
    public async Task EvidenceThatWasSelectedButNeverServed_IsAnAttemptNotACoverage()
    {
        var definition = Lab.Case("ov4");
        var runner = new BenchmarkRunner(() => new MockProvider());
        var tiny = new ExperimentConfig
        {
            Options = new ModelSync.Research.Pipeline.PipelineOptions
            {
                Context = new ModelSync.Research.Context.ContextPolicy { MaxScopedInputTokens = 50, MaxFullInputTokens = 50 }
            }
        };
        var (record, _, _) = await runner.RunAsync(definition, SelectionMethods.OperationGuided, tiny, 1);

        Assert.Equal(1, record.CoverageAttempted!.Covered); // selection found it
        Assert.Equal(0, record.Coverage!.Covered);          // the context did not fit
        Assert.Equal(0, record.CoverageServed!.Covered);    // nobody analysed it
        Assert.Equal(ExecutionStatuses.Blocked, record.Execution);
        Assert.Equal(1, record.DetectionCombined!.Fn);      // an end-to-end false negative, not a "no conflict"
    }
}

/// <summary>Case and oracle identities.</summary>
public class CaseIdentityTests
{
    private static CaseBuilder Sample(string provenance = CaseProvenance.SyntheticControl)
    {
        var builder = new CaseBuilder("identity", "F", "title", "description", provenance);
        builder.Base.Package("p", "P");
        builder.Left.Class("a", "A", "p");
        builder.Right.Class("b", "B", "p");
        builder.Factor("k", "v");
        return builder;
    }

    [Fact]
    public void TheStructuredHash_IsAFullSha256_AndStableAcrossProcesses()
    {
        var hash = Sample().Build().Case.ContentHashV2;
        Assert.Matches("^[0-9a-f]{64}$", hash);
        // Pinned literal: the serialization must not depend on the process, the culture or dictionary order.
        Assert.Equal(PinnedSampleHash, hash);
        Assert.Equal(hash, Sample().Build().Case.ContentHashV2);
    }

    // Computed once from the definition above; any change to the canonical form must be deliberate and versioned.
    private const string PinnedSampleHash = "6e06745ee622380544d1acdb4103f53c0724a82cc802a84649ba068629a5c6e8";

    [Fact]
    public void MovingAnOperationToTheOtherBranch_ChangesTheIdentity()
    {
        var original = Sample().Build().Case;
        // The same operations, with the left branch's operations handed to the right branch and vice versa.
        var swapped = original with { LeftOperations = original.RightOperations, RightOperations = original.LeftOperations };
        Assert.NotEqual(original.ContentHashV2, swapped.ContentHashV2);

        // One operation moved from left to right: same multiset of operations, different case.
        var moved = original with
        {
            LeftOperations = original.LeftOperations.Skip(1).ToList(),
            RightOperations = original.RightOperations.Append(original.LeftOperations[0]).ToList()
        };
        Assert.NotEqual(original.ContentHashV2, moved.ContentHashV2);

        // The legacy hash concatenates the three lists and cannot always tell such cases apart.
        var baseToLeft = original with
        {
            BaseOperations = original.BaseOperations.SkipLast(1).ToList(),
            LeftOperations = original.LeftOperations.Prepend(original.BaseOperations[^1]).ToList()
        };
        Assert.Equal(original.ContentHash, baseToLeft.ContentHash);
        Assert.NotEqual(original.ContentHashV2, baseToLeft.ContentHashV2);
    }

    [Fact]
    public void TheSameOperationOnBothBranches_IsNotTheSameAsOnOne()
    {
        var original = Sample().Build().Case;
        var duplicated = original with { RightOperations = original.RightOperations.Concat(original.LeftOperations).ToList() };
        Assert.NotEqual(original.ContentHashV2, duplicated.ContentHashV2);
    }

    [Fact]
    public void FactorsProvenanceAndRequirements_ArePartOfTheIdentity_PresentationIsNot()
    {
        var original = Sample().Build().Case;
        Assert.NotEqual(original.ContentHashV2, Sample().Factor("k", "w").Build().Case.ContentHashV2);
        Assert.NotEqual(original.ContentHashV2, Sample().Factor("sourceSha256", "abc").Build().Case.ContentHashV2);
        Assert.NotEqual(original.ContentHashV2, Sample(CaseProvenance.Generated).Build().Case.ContentHashV2);
        Assert.NotEqual(original.ContentHashV2, Sample().Requirement("r").Build().Case.ContentHashV2);
        Assert.Equal(original.ContentHashV2, (original with { Title = "another title", Description = "another description" }).ContentHashV2);
    }

    [Fact]
    public void TheOracle_HasItsOwnHash_AndNeverEntersTheCaseHash()
    {
        var plain = Sample().Build();
        var withOracle = Sample().Expect("truth-x", "SEMANTIC", "T", new[] { "L-0001" }, new[] { "R-0001" }, new[] { "p" }).Build();
        Assert.Equal(plain.Case.ContentHashV2, withOracle.Case.ContentHashV2);
        Assert.NotEqual(plain.Oracle.Hash, withOracle.Oracle.Hash);
        Assert.Matches("^[0-9a-f]{64}$", withOracle.Oracle.Hash);

        var alternative = Sample().Expect("truth-x", "SEMANTIC", "T", new[] { "L-0001" }, new[] { "R-0001" }, new[] { "p" })
            .OrEvidence(new[] { "L-0002" }, new[] { "R-0001" }, new[] { "p" }).Build();
        Assert.NotEqual(withOracle.Oracle.Hash, alternative.Oracle.Hash);
    }

    [Fact]
    public void LegacyHashes_AreUnchanged_SoEarlierResultsStayComparable()
    {
        string? root = null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ModelSync.sln")))
            {
                root = directory.FullName;
                break;
            }
        }

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(root!, "research", "results", "offline-mock-v1", "manifest.json")))!;
        var recorded = manifest["cases"]!.AsArray().ToDictionary(c => c!["id"]!.GetValue<string>(), c => c!["hash"]!.GetValue<string>());
        var current = SyntheticCaseLibrary.All().Concat(CaseGenerator.Matrix(42)).ToDictionary(c => c.Case.Id, c => c.Case.ContentHash);

        Assert.Equal(recorded.Count, current.Count);
        Assert.All(recorded, pair => Assert.Equal(pair.Value, current[pair.Key]));
    }
}

/// <summary>Experiment-wide budget, durable records, resume and the offline plan.</summary>
public class ExperimentExecutionTests
{
    /// <summary>Counts every request that actually reaches the provider.</summary>
    private sealed class CountingProvider : ILlmProvider
    {
        private readonly MockProvider _inner;
        private readonly Action<int>? _onCall;

        public CountingProvider(MockAnalyst analyst = MockAnalyst.FlagEveryCandidate, Action<int>? onCall = null)
        {
            _inner = new MockProvider(analyst);
            _onCall = onCall;
        }

        public static int Sent;
        public string Mode => ProviderModes.Mock;
        public string? Model => null;

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref Sent);
            _onCall?.Invoke(count);
            cancellationToken.ThrowIfCancellationRequested();
            return _inner.CompleteAsync(request, cancellationToken);
        }
    }

    private static ExperimentConfig Config(string id, LlmBudget? experimentBudget = null) => new()
    {
        ExperimentId = id,
        Methods = new[] { SelectionMethods.OperationsFull },
        IncludeDeterministicBaseline = false,
        ExperimentBudget = experimentBudget
    };

    private static string TempDirectory() => Path.Combine(Path.GetTempPath(), "modelsync-store-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task TheExperimentBudget_CannotBeBypassed_ByAddingCases()
    {
        var cases = SyntheticCaseLibrary.Isolated();
        Assert.True(cases.Count >= 6);
        CountingProvider.Sent = 0;

        // Every run has its own generous budget; the experiment as a whole may send three calls.
        var result = await new BenchmarkRunner(() => new CountingProvider())
            .RunExperimentAsync(Config("budget", new LlmBudget(MaxCalls: 3, MaxTotalTokens: 10_000_000)), cases);

        Assert.Equal(3, CountingProvider.Sent);
        Assert.Equal(cases.Count, result.PlannedRuns);
        Assert.Equal(cases.Count, result.Runs.Count); // nothing is dropped from the denominator
        Assert.Contains(result.Runs, r => r.Execution == ExecutionStatuses.NotRunBudget && r.Status == "NOT_RUN" && r.CallCount == 0);
        Assert.DoesNotContain(result.Runs, r => r.Execution == ExecutionStatuses.NotRunBudget && r.Converged == true);
        // A call refused by the budget is recorded as such and was never sent.
        Assert.All(result.Calls.Where(c => c.Call.Error == LlmErrors.BudgetExhausted), c => Assert.Null(c.Call.RawResponse));

        // The token limit binds in the same way.
        CountingProvider.Sent = 0;
        var byTokens = await new BenchmarkRunner(() => new CountingProvider())
            .RunExperimentAsync(Config("budget-tokens", new LlmBudget(MaxCalls: 1000, MaxTotalTokens: 1)), cases);
        Assert.Equal(0, CountingProvider.Sent);
        Assert.Equal(cases.Count, byTokens.Runs.Count);
    }

    [Fact]
    public async Task ThePlan_IsComputedWithoutAnyCall_AndBoundsWhatARunSends()
    {
        var cases = SyntheticCaseLibrary.Isolated();
        var config = Config("plan");
        CountingProvider.Sent = 0;

        var plan = ExperimentPlanner.Plan(config, cases);
        Assert.Equal(0, CountingProvider.Sent);
        Assert.Equal(cases.Count, plan.PlannedRuns);
        Assert.True(plan.DetectionInputTokens > 0);
        Assert.Null(plan.FitsExperimentBudget);
        Assert.Empty(plan.RunsExceedingPerRunBudget);

        // An analyst that reports nothing sends exactly the planned minimum; one that flags everything stays below the maximum.
        var quiet = await new BenchmarkRunner(() => new CountingProvider(MockAnalyst.NoConflict)).RunExperimentAsync(config, cases);
        Assert.Equal(plan.MinCalls, quiet.Runs.Sum(r => (long)r.CallCount));
        // The plan's detection estimate includes the fixed reserve per task, so it bounds the requests' own estimates.
        Assert.True(plan.DetectionInputTokens >= quiet.Calls.Where(c => c.Call.Purpose == LlmPurposes.Analysis).Sum(c => (long)c.Call.EstimatedInputTokens));
        var loud = await new BenchmarkRunner(() => new CountingProvider()).RunExperimentAsync(config, cases);
        Assert.InRange(loud.Runs.Sum(r => (long)r.CallCount), plan.MinCalls, plan.MaxCalls);

        var capped = ExperimentPlanner.Plan(config with { ExperimentBudget = new LlmBudget(1, 1) }, cases);
        Assert.False(capped.FitsExperimentBudget);
    }

    [Fact]
    public async Task Records_AreAppended_AndAnInterruptedSessionResumesWithoutRepeatingFinishedRuns()
    {
        var cases = SyntheticCaseLibrary.Isolated();
        var config = Config("resume");
        var directory = TempDirectory();
        var identity = ExperimentIdentity.Of(config, cases, ProviderModes.Mock, null);

        // Session 1 is interrupted on its third provider call.
        using var cancellation = new CancellationTokenSource();
        CountingProvider.Sent = 0;
        var store = RunStore.Open(directory, identity, resume: false);
        var first = await new BenchmarkRunner(() => new CountingProvider(onCall: n =>
        {
            if (n == 3)
            {
                cancellation.Cancel();
            }
        })).RunExperimentAsync(config, cases, cancellation.Token, store);

        Assert.Single(first.Runs, r => r.Execution == ExecutionStatuses.Interrupted);
        Assert.True(first.Runs.Count < first.PlannedRuns);
        var linesAfterFirst = File.ReadAllLines(store.RunsPath);
        Assert.Equal(first.Runs.Count, linesAfterFirst.Length);

        // The directory is never overwritten: a second session must ask to resume.
        Assert.Throws<InvalidOperationException>(() => RunStore.Open(directory, identity, resume: false));

        // Session 2 resumes: finished runs are taken over, the interrupted one and the rest are executed.
        var resumed = RunStore.Open(directory, identity, resume: true);
        var finished = first.Runs.Count(r => r.Execution != ExecutionStatuses.Interrupted);
        Assert.Equal(first.Runs.Count, resumed.Completed.Count);
        CountingProvider.Sent = 0;
        var second = await new BenchmarkRunner(() => new CountingProvider())
            .RunExperimentAsync(config, cases, default, resumed, resumed.Completed, resumed.CarriedCalls, resumed.CarriedTokens);

        Assert.Equal(finished, second.ResumedRuns);
        Assert.Equal(second.PlannedRuns, second.Runs.Count);
        Assert.All(second.Runs, r => Assert.Equal(ExecutionStatuses.Complete, r.Execution));

        // Append-only: the first session's lines are still there, byte for byte, including the interruption.
        var linesAfterSecond = File.ReadAllLines(resumed.RunsPath);
        Assert.Equal(linesAfterFirst, linesAfterSecond.Take(linesAfterFirst.Length));
        Assert.Equal(linesAfterFirst.Length + (second.PlannedRuns - finished), linesAfterSecond.Length);
        Assert.Contains(RunStore.ReadRuns(resumed.RunsPath), r => r.Execution == ExecutionStatuses.Interrupted);

        // Reports are rebuilt from the records: the last record per run id counts.
        var effective = RunStore.ReadEffectiveRuns(resumed.RunsPath);
        Assert.Equal(second.PlannedRuns, effective.Count);
        Assert.All(effective, r => Assert.Equal(ExecutionStatuses.Complete, r.Execution));
        Assert.Equal(effective.Select(r => r.RunId), effective.Select(r => r.RunId).Distinct());
    }

    [Fact]
    public async Task ARunThatStartedAndLeftNoRecord_IsFoundAsInterrupted_AndExecutedAgain()
    {
        var cases = SyntheticCaseLibrary.Isolated().Take(2).ToList();
        var config = Config("crash");
        var directory = TempDirectory();
        var identity = ExperimentIdentity.Of(config, cases, ProviderModes.Mock, null);

        var store = RunStore.Open(directory, identity, resume: false);
        var crashed = BenchmarkRunner.RunId(config, cases[0].Case, SelectionMethods.OperationsFull, 1);
        store.Started(crashed); // the process dies here: no record, no "finished" line

        var resumed = RunStore.Open(directory, identity, resume: true);
        Assert.Equal(new[] { crashed }, resumed.InterruptedRunIds);
        Assert.Empty(resumed.Completed);

        var result = await new BenchmarkRunner(() => new MockProvider()).RunExperimentAsync(config, cases, default, resumed, resumed.Completed);
        Assert.Equal(2, result.Runs.Count);
        Assert.Equal(0, result.ResumedRuns);
        Assert.Contains("interrupted", File.ReadAllText(Path.Combine(directory, "journal.jsonl")));
    }

    [Fact]
    public void AResume_IsRefused_WhenTheExperimentIsNotTheSame()
    {
        var cases = SyntheticCaseLibrary.Isolated();
        var config = Config("identity");
        var directory = TempDirectory();
        RunStore.Open(directory, ExperimentIdentity.Of(config, cases, ProviderModes.Mock, null), resume: false);

        // Another definition, another case set, another provider mode, another model: each is a new experiment.
        Assert.Throws<InvalidOperationException>(() => RunStore.Open(directory,
            ExperimentIdentity.Of(config with { Repetitions = 2 }, cases, ProviderModes.Mock, null), resume: true));
        Assert.Throws<InvalidOperationException>(() => RunStore.Open(directory,
            ExperimentIdentity.Of(config, cases.Take(3).ToList(), ProviderModes.Mock, null), resume: true));
        Assert.Throws<InvalidOperationException>(() => RunStore.Open(directory,
            ExperimentIdentity.Of(config, cases, ProviderModes.Live, "some-model"), resume: true));
        Assert.Throws<InvalidOperationException>(() => RunStore.Open(directory,
            ExperimentIdentity.Of(config with { ExperimentBudget = new LlmBudget(5, 5) }, cases, ProviderModes.Mock, null), resume: true));

        // The same experiment resumes; a later code commit is recorded, not refused.
        var again = RunStore.Open(directory, ExperimentIdentity.Of(config with { CodeCommit = "abc" }, cases, ProviderModes.Mock, null), resume: true);
        Assert.True(again.Resumed);

        // A directory with records but no identity is not appended to.
        var legacy = TempDirectory();
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "runs.jsonl"), "");
        Assert.Throws<InvalidOperationException>(() => RunStore.Open(legacy, ExperimentIdentity.Of(config, cases, ProviderModes.Mock, null), resume: true));
    }

    [Fact]
    public async Task SyntheticAndSourceDerivedCases_AreNeverRunInOneExperiment()
    {
        var synthetic = Lab.Case("ov1");
        var derived = synthetic with { Case = synthetic.Case with { Provenance = CaseProvenance.SourceReconstructed } };
        await Assert.ThrowsAsync<ArgumentException>(() => new BenchmarkRunner(() => new MockProvider())
            .RunExperimentAsync(Config("mixed"), new[] { synthetic, derived }));
    }

    [Fact]
    public async Task EveryRecord_CarriesItsIdentities_AndTheModelIdentityIsCheckedNotAssumed()
    {
        var definition = Lab.Case("ov1");
        var config = Config("identities") with { CodeCommit = "0123456789abcdef0123456789abcdef01234567" };
        var result = await new BenchmarkRunner(() => new MockProvider()).RunExperimentAsync(config, new[] { definition });

        var record = Assert.Single(result.Runs);
        Assert.Equal(definition.Case.ContentHashV2, record.CaseHashV2);
        Assert.Equal(definition.Oracle.Hash, record.OracleHash);
        Assert.Equal(config.CodeCommit, record.CodeCommit);
        Assert.Equal(1, record.ExecutionIndex);
        Assert.Null(record.ModelIdentityConfirmed); // a mock returns no model identifier: unknown, not "confirmed"
        Assert.Empty(record.ReturnedModels);
        Assert.Equal((definition.Case.ContentHashV2, definition.Oracle.Hash), result.CaseIdentities[definition.Case.Id]);

        // A provider that answers as another model than the one requested is recorded as a mismatch.
        var (mismatch, _, _) = await new BenchmarkRunner(() => new RenamingProvider()).RunAsync(definition, SelectionMethods.OperationsFull, config, 1);
        Assert.Equal("requested-model", mismatch.Model);
        Assert.Equal(new[] { "another-model" }, mismatch.ReturnedModels);
        Assert.False(mismatch.ModelIdentityConfirmed);
    }

    private sealed class RenamingProvider : ILlmProvider
    {
        private readonly MockProvider _inner = new();
        public string Mode => ProviderModes.Mock;
        public string? Model => "requested-model";

        public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            await _inner.CompleteAsync(request, cancellationToken) with { ModelIdentifier = "another-model" };
    }
}

/// <summary>History controls: what an operation history adds when the end states are the same.</summary>
public class HistoryControlTests
{
    private static string EndState(BenchmarkCase c, IEnumerable<ModelSync.Core.Operation> branch)
    {
        var state = new ModelSync.Core.ModelState("s");
        state.ApplyAll(c.BaseOperations);
        state.ApplyAll(branch);
        return ModelSync.Research.Resolution.StateHasher.LogicalHash(state);
    }

    [Fact]
    public void TheMatchedPair_HasIdenticalBranchEndStates_AndDifferentHistories()
    {
        var direct = Lab.Case("hist-direct").Case;
        var detour = Lab.Case("hist-detour").Case;

        Assert.Equal(EndState(direct, direct.LeftOperations), EndState(detour, detour.LeftOperations));
        Assert.Equal(EndState(direct, direct.RightOperations), EndState(detour, detour.RightOperations));
        Assert.NotEqual(direct.LeftOperations.Count, detour.LeftOperations.Count);

        // The history controls are not part of the set the earlier experiments are defined over.
        Assert.DoesNotContain(SyntheticCaseLibrary.All(), c => c.Case.Id.StartsWith("hist-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnTheMatchedPair_BothArmsCoverTheConflict_AndTheDetourOnlyCostsTheOperationArm()
    {
        var runner = new BenchmarkRunner(() => new MockProvider());
        async Task<RunRecord> Run(string caseId, string method) =>
            (await runner.RunAsync(Lab.Case(caseId), method, new ExperimentConfig(), 1)).Record;

        var operationDirect = await Run("hist-direct", SelectionMethods.OperationGuided);
        var operationDetour = await Run("hist-detour", SelectionMethods.OperationGuided);
        var stateDirect = await Run("hist-direct", SelectionMethods.StateScoped);
        var stateDetour = await Run("hist-detour", SelectionMethods.StateScoped);

        // The conflict is a property of the end states: every arm covers it in both histories.
        Assert.All(new[] { operationDirect, operationDetour, stateDirect, stateDetour }, r => Assert.Equal(1, r.Coverage!.Covered));

        // The state-based arm cannot tell the two histories apart; the operation-based arm sees
        // the detour and pays for it with more evidence and a wider element scope.
        Assert.Equal(stateDirect.SelectedEvidenceUnits, stateDetour.SelectedEvidenceUnits);
        Assert.Equal(stateDirect.SelectedElements, stateDetour.SelectedElements);
        Assert.True(operationDetour.SelectedEvidenceUnits > operationDirect.SelectedEvidenceUnits);
        Assert.True(operationDetour.SelectedElements >= operationDirect.SelectedElements);
    }

    [Fact]
    public async Task ARoundTripInOneBranch_GivesTheOperationArmACandidate_ForAConflictThatDoesNotExist()
    {
        var definition = Lab.Case("hist-reference-roundtrip");
        Assert.Empty(definition.Oracle.Conflicts);
        var runner = new BenchmarkRunner(() => new MockProvider());

        var state = (await runner.RunAsync(definition, SelectionMethods.StateScoped, new ExperimentConfig(), 1)).Record;
        var operation = (await runner.RunAsync(definition, SelectionMethods.OperationGuided, new ExperimentConfig(), 1)).Record;

        Assert.Equal(0, state.CandidateCount);     // nothing changed on the left as far as states can tell
        Assert.True(operation.CandidateCount > 0); // the history links the restored reference to the deleted class
        Assert.True(operation.DetectionLlm!.Fp > 0); // with an analyst that flags everything, that is a false positive
        Assert.Equal(0, state.DetectionLlm!.Fp);

        // The false candidate is not free: acted upon (the mock decider takes LEFT), it undoes the
        // right side's independent removal. The state-based arm, having nothing to act on, keeps both effects.
        Assert.Equal(state.PreservationChecked, state.PreservationHeld);
        Assert.True(operation.PreservationHeld < operation.PreservationChecked);

        // An analyst that does not flag the candidate leaves both effects intact in the operation arm too.
        var quiet = new BenchmarkRunner(() => new MockProvider(MockAnalyst.NoConflict));
        var calm = (await quiet.RunAsync(definition, SelectionMethods.OperationGuided, new ExperimentConfig(), 1)).Record;
        Assert.Equal(calm.PreservationChecked, calm.PreservationHeld);
        Assert.Equal(0, calm.DetectionLlm!.Fp);
    }
}

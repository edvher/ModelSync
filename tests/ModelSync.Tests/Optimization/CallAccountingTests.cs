using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Selection;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>A2 — what a run sent, by phase and by part of the request, with estimates and provider figures kept apart.</summary>
public class CallAccountingTests
{
    private static async Task<(RunRecord Record, PipelineTrace Trace)> Run(string caseId, string method, ILlmProvider? provider = null)
    {
        var runner = new BenchmarkRunner(() => provider ?? new MockProvider());
        var (record, trace, _) = await runner.RunDetailedAsync(SyntheticCaseLibrary.Find(caseId)!, method, new ExperimentConfig(), 1);
        return (record, trace!);
    }

    [Fact]
    public async Task TheComponentsOfACall_AddUpToItsEstimate_AndNameWhereTheInputGoes()
    {
        var (_, trace) = await Run("combined-4c-2n", SelectionMethods.OperationGuided);
        Assert.NotEmpty(trace.Calls);
        Assert.All(trace.Calls, call =>
        {
            Assert.NotNull(call.EstimatedComponents);
            Assert.Equal(call.EstimatedInputTokens, call.EstimatedComponents!.Total);
            Assert.True(call.EstimatedComponents.Instructions > 0);
            Assert.True(call.EstimatedComponents.Schema > 0);
            Assert.NotNull(call.MaxOutputTokens);
        });

        var analysis = trace.Calls.First(c => c.Purpose == LlmPurposes.Analysis);
        Assert.Equal(CallPhases.Analysis, analysis.Phase);
        Assert.True(analysis.EstimatedComponents!.Lexicon > 0);
        Assert.True(analysis.EstimatedComponents.ModelFragments > 0);
        Assert.True(analysis.EstimatedComponents.ChangeEvidence > 0);
        Assert.Equal(0, analysis.EstimatedComponents.PlanContext);

        var decision = trace.Calls.First(c => c.Purpose != LlmPurposes.Analysis);
        Assert.Equal(CallPhases.Resolution, decision.Phase);
        Assert.Equal(0, decision.EstimatedComponents!.Lexicon);
        Assert.True(decision.EstimatedComponents.PlanContext > 0);
    }

    [Fact]
    public async Task ARun_ReportsPhases_Tasks_AndHowMuchEvidenceWasRepeated()
    {
        var (record, trace) = await Run("combined-4c-2n", SelectionMethods.OperationGuided);
        var accounting = record.Accounting!;

        Assert.Equal(new[] { CallPhases.Analysis, CallPhases.Resolution }, accounting.Phases.Select(p => p.Phase));
        Assert.Equal(trace.Calls.Count, accounting.Phases.Sum(p => p.Calls));
        Assert.Equal(record.EstimatedInputTokensTotal, accounting.Phases.Sum(p => p.EstimatedInputTokens));
        Assert.Equal(record.EstimatedInputTokensTotal, accounting.EstimatedComponents.Total);
        Assert.Equal(trace.Tasks.Count, accounting.TasksSelected);
        Assert.True(accounting.TasksServed <= accounting.TasksInBudget && accounting.TasksInBudget <= accounting.TasksSelected);
        Assert.True(accounting.UniqueEvidenceServed <= accounting.EvidenceServed);
        Assert.True(accounting.CandidatePairs >= trace.Selection.Candidates.Count);
        Assert.Equal(3, accounting.TaskSizes.Count);

        // The mock reports no usage: provider figures are unknown, not zero.
        Assert.All(accounting.Phases, p =>
        {
            Assert.Null(p.ReportedInputTokens);
            Assert.Null(p.ReasoningTokens);
            Assert.Null(p.CachedInputTokens);
        });
    }

    private sealed class UsageProvider(ILlmProvider inner) : ILlmProvider
    {
        public string Mode => inner.Mode;
        public string? Model => inner.Model;

        public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            var response = await inner.CompleteAsync(request, cancellationToken);
            return response with { Usage = new LlmUsage(1000, 300, 400) { ReasoningTokens = 250 } };
        }
    }

    [Fact]
    public async Task ProviderFigures_AreSummedAsReported_AndCachedInputIsNotAddedASecondTime()
    {
        var (record, trace) = await Run("ov4", SelectionMethods.OperationGuided, new UsageProvider(new MockProvider()));
        var calls = trace.Calls.Count;
        Assert.Equal(1000 * calls, record.InputTokensTotal);
        Assert.Equal(1000L * calls, record.Accounting!.Phases.Sum(p => p.ReportedInputTokens));
        Assert.Equal(400L * calls, record.Accounting.Phases.Sum(p => p.CachedInputTokens));
        Assert.Equal(250L * calls, record.Accounting.Phases.Sum(p => p.ReasoningTokens));
        Assert.Equal(300L * calls, record.Accounting.Phases.Sum(p => p.ReportedOutputTokens));
    }

    [Fact]
    public async Task ACallTheBudgetDidNotAllow_IsCountedAsNotSent_AndAddsNoInput()
    {
        var runner = new BenchmarkRunner(() => new MockProvider());
        var config = new ExperimentConfig { Options = new PipelineOptions { Budget = new LlmBudget(1, 1_000_000) } };
        var (record, _, _) = await runner.RunDetailedAsync(SyntheticCaseLibrary.Find("combined-4c-2n")!, SelectionMethods.OperationGuided, config, 1);

        var accounting = record.Accounting!;
        Assert.Equal(1, accounting.Phases.Sum(p => p.Calls - p.NotSentForBudget));
        Assert.True(accounting.Phases.Sum(p => p.NotSentForBudget) > 0);
        Assert.Equal(record.EstimatedInputTokensTotal, accounting.Phases.Sum(p => p.EstimatedInputTokens));
        Assert.Equal(1, accounting.TasksServed);
    }

    [Fact]
    public async Task RequestCapture_IsOffUnlessAsked_AndThenWritesEachRequestOnce()
    {
        var directory = Path.Combine(Path.GetTempPath(), "modelsync-capture-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Run("ov4", SelectionMethods.OperationGuided);
            Assert.False(Directory.Exists(directory));

            var (_, trace) = await Run("ov4", SelectionMethods.OperationGuided, new RequestCaptureProvider(new MockProvider(), directory));
            var files = Directory.GetFiles(directory);
            Assert.Equal(trace.Calls.Select(c => c.RequestHash).Distinct().Count(), files.Length);
            Assert.All(trace.Calls, c => Assert.Contains(files, f => Path.GetFileName(f) == $"{c.Purpose}-{c.RequestHash}.json"));
            Assert.Contains("\"system\"", File.ReadAllText(files[0]));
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
    public void AnAccountingRecordWrittenBeforePhasesExisted_StillReads()
    {
        var old = """{"callId":"call-0001","purpose":"semantic-analysis","subjectId":"c","providerMode":"live","model":"m","requestHash":"h","promptHash":"p","schemaName":"s","estimatedInputTokens":10,"inputTokens":12,"outputTokens":3,"cachedInputTokens":null,"latencyMs":5,"attempt":1,"error":null,"errorDetail":null,"finishReason":"stop","rawResponse":"{}","timestamp":"2026-12-01T00:00:00+00:00"}""";
        var call = System.Text.Json.JsonSerializer.Deserialize<CallRecord>(old, ModelSync.Research.Canonical.Json)!;
        Assert.Null(call.Phase);
        Assert.Null(call.EstimatedComponents);
        var accounting = RunAccounting.Of(new[] { call }, Array.Empty<ContextTask>(), Array.Empty<string>(), 0);
        Assert.Equal(CallPhases.Analysis, Assert.Single(accounting.Phases).Phase); // derived from the purpose
        Assert.Equal(12, accounting.Phases[0].ReportedInputTokens);
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelSync.Research.Analysis;

namespace ModelSync.Research.Evaluation;

/// <summary>
/// Aggregated metrics of one method over a set of runs. Every ratio states its
/// denominator; undefined ratios are null. Rates are micro-averaged (sums of
/// numerators over sums of denominators), so cases without expected conflicts
/// contribute their false positives without distorting recall.
/// </summary>
public sealed record MethodSummary
{
    public required string Method { get; init; }
    public required int Runs { get; init; }
    public required IReadOnlyDictionary<string, int> StatusCounts { get; init; }

    public required int ExpectedConflicts { get; init; }
    public required int CoveredConflicts { get; init; }
    /// <summary>Candidate coverage = covered / expected (all runs, misses stay in the denominator).</summary>
    public double? CandidateCoverage { get; init; }

    public required DetectionScore DetectionCombined { get; init; }
    public required DetectionScore DetectionLlm { get; init; }
    public required DetectionScore DetectionNative { get; init; }
    public required DetectionScore DetectionClassAware { get; init; }
    /// <summary>Findings reported on runs whose oracle expects no conflict.</summary>
    public required int FalsePositivesOnNegatives { get; init; }

    public required int MandatoryExpected { get; init; }
    public required int MandatoryDetected { get; init; }
    public required int MandatoryAccepted { get; init; }
    public required int SemanticGroups { get; init; }
    public required int SemanticExecuted { get; init; }
    public required int SemanticAbstained { get; init; }
    public required int SemanticErrors { get; init; }
    public required IReadOnlyDictionary<string, int> OutcomeVerification { get; init; }

    public required int Merged { get; init; }
    public required int Converged { get; init; }
    public required int PreservationChecked { get; init; }
    public required int PreservationHeld { get; init; }

    public required int Calls { get; init; }
    public required int Retries { get; init; }
    public required long EstimatedInputTokens { get; init; }
    public required int MaxCallEstimatedInputTokens { get; init; }
    /// <summary>Provider-reported input tokens; null when the provider reported none (mock).</summary>
    public long? ReportedInputTokens { get; init; }
    public long? ReportedOutputTokens { get; init; }
    /// <summary>1 − estimated input(method) / estimated input(operations-full), paired by case and repetition; null when unpaired.</summary>
    public double? EstimatedInputSavingsVsOperationsFull { get; init; }
    public double MedianTotalMs { get; init; }
}

/// <summary>The whole experiment in numbers, built from run records only.</summary>
public sealed record ExperimentSummary(
    string ExperimentId,
    string ProviderMode,
    string? Model,
    string Notice,
    int Cases,
    int Runs,
    IReadOnlyList<MethodSummary> Methods);

/// <summary>Builds summaries and writes the result files of an experiment.</summary>
public static class ReportWriter
{
    /// <summary>The fixed disclaimer attached to every summary so mock numbers cannot be mistaken for findings.</summary>
    public static string Notice(string providerMode) => providerMode switch
    {
        ProviderModes.Live => "Live model calls. Scope claims to the listed cases, model and configuration.",
        ProviderModes.Recorded => "Replayed recorded responses; not new model calls.",
        _ => "MOCK provider: mechanical stand-in policies, synthetic self-authored cases. These numbers exercise the pipeline and measure candidate selection; they say nothing about LLM detection or decision quality and do not test the paper's hypotheses."
    };

    /// <summary>Aggregates run records per method.</summary>
    public static ExperimentSummary Summarize(ExperimentResult result) =>
        Summarize(result.Config.ExperimentId, result.ProviderMode, result.Model, result.Runs);

    /// <summary>Aggregates run records per method (also used to rebuild a report from <c>runs.jsonl</c>).</summary>
    public static ExperimentSummary Summarize(string experimentId, string providerMode, string? model, IReadOnlyList<RunRecord> allRuns)
    {
        var reference = allRuns.Where(r => r.Method == Selection.SelectionMethods.OperationsFull)
            .ToDictionary(r => (r.CaseId, r.Repetition));

        var methods = new List<MethodSummary>();
        foreach (var group in allRuns.GroupBy(r => r.Method).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var runs = group.ToList();
            static DetectionScore Sum(IEnumerable<DetectionScore?> scores)
            {
                var list = scores.Where(s => s is not null).Select(s => s!).ToList();
                return DetectionScore.Of(list.Sum(s => s.Tp), list.Sum(s => s.Fp), list.Sum(s => s.Fn));
            }

            var expected = runs.Sum(r => r.Coverage?.Expected ?? 0);
            var covered = runs.Sum(r => r.Coverage?.Covered ?? 0);

            // Paired token comparison against the full-operations arm.
            long own = 0, full = 0;
            foreach (var run in runs)
            {
                if (reference.TryGetValue((run.CaseId, run.Repetition), out var other) && other.EstimatedInputTokensTotal > 0)
                {
                    own += run.EstimatedInputTokensTotal;
                    full += other.EstimatedInputTokensTotal;
                }
            }

            var totals = runs.Select(r => r.PhaseTimingsMs.GetValueOrDefault("total")).OrderBy(t => t).ToList();
            methods.Add(new MethodSummary
            {
                Method = group.Key,
                Runs = runs.Count,
                StatusCounts = runs.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
                ExpectedConflicts = expected,
                CoveredConflicts = covered,
                CandidateCoverage = expected == 0 ? null : (double)covered / expected,
                DetectionCombined = Sum(runs.Select(r => r.DetectionCombined)),
                DetectionLlm = Sum(runs.Select(r => r.DetectionLlm)),
                DetectionNative = Sum(runs.Select(r => r.DetectionNative)),
                DetectionClassAware = Sum(runs.Select(r => r.DetectionClassAware)),
                FalsePositivesOnNegatives = runs.Where(r => (r.DetectionCombined?.Tp ?? 0) + (r.DetectionCombined?.Fn ?? 0) == 0)
                    .Sum(r => r.DetectionCombined?.Fp ?? 0),
                MandatoryExpected = runs.Sum(r => r.MandatoryExpected),
                MandatoryDetected = runs.Sum(r => r.MandatoryDetected),
                MandatoryAccepted = runs.Sum(r => r.MandatoryAccepted),
                SemanticGroups = runs.Sum(r => r.SemanticGroups),
                SemanticExecuted = runs.Sum(r => r.SemanticExecuted),
                SemanticAbstained = runs.Sum(r => r.SemanticAbstained),
                SemanticErrors = runs.Sum(r => r.SemanticErrors),
                OutcomeVerification = runs.SelectMany(r => r.OutcomeChecks).GroupBy(c => c.Verification)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
                Merged = runs.Count(r => r.Status == "MERGED"),
                Converged = runs.Count(r => r.Converged == true),
                PreservationChecked = runs.Sum(r => r.PreservationChecked ?? 0),
                PreservationHeld = runs.Sum(r => r.PreservationHeld ?? 0),
                Calls = runs.Sum(r => r.CallCount),
                Retries = runs.Sum(r => r.RetryCount),
                EstimatedInputTokens = runs.Sum(r => (long)r.EstimatedInputTokensTotal),
                MaxCallEstimatedInputTokens = runs.Select(r => r.MaxCallEstimatedInputTokens).DefaultIfEmpty(0).Max(),
                ReportedInputTokens = runs.Any(r => r.InputTokensTotal is not null) ? runs.Sum(r => (long)(r.InputTokensTotal ?? 0)) : null,
                ReportedOutputTokens = runs.Any(r => r.OutputTokensTotal is not null) ? runs.Sum(r => (long)(r.OutputTokensTotal ?? 0)) : null,
                EstimatedInputSavingsVsOperationsFull = full == 0 || group.Key == BenchmarkRunner.DeterministicMethod ? null : 1.0 - (double)own / full,
                MedianTotalMs = totals.Count == 0 ? 0 : totals[totals.Count / 2]
            });
        }

        return new ExperimentSummary(experimentId, providerMode, model, Notice(providerMode),
            allRuns.Select(r => r.CaseId).Distinct(StringComparer.Ordinal).Count(), allRuns.Count, methods);
    }

    /// <summary>
    /// Writes <c>runs.jsonl</c>, <c>calls.jsonl</c>, <c>metrics.csv</c>,
    /// <c>coverage.csv</c>, <c>summary.json</c> and <c>manifest.json</c> into
    /// <paramref name="directory"/>. Reports are built from run records only.
    /// </summary>
    public static ExperimentSummary Write(string directory, ExperimentResult result)
    {
        Directory.CreateDirectory(directory);
        var summary = Summarize(result);

        File.WriteAllLines(Path.Combine(directory, "runs.jsonl"), result.Runs.Select(r => JsonSerializer.Serialize(r, Canonical.Json)));
        File.WriteAllLines(Path.Combine(directory, "calls.jsonl"), result.Calls.Select(c => JsonSerializer.Serialize(c, Canonical.Json)));
        File.WriteAllText(Path.Combine(directory, "summary.json"), JsonSerializer.Serialize(summary, Canonical.JsonIndented));
        File.WriteAllText(Path.Combine(directory, "metrics.csv"), MetricsCsv(result.Runs));
        File.WriteAllText(Path.Combine(directory, "coverage.csv"), CoverageCsv(result.Runs));

        var manifest = new
        {
            experimentId = result.Config.ExperimentId,
            providerMode = result.ProviderMode,
            model = result.Model,
            notice = summary.Notice,
            seed = result.Config.Seed,
            repetitions = result.Config.Repetitions,
            methods = result.Config.Methods,
            includeDeterministicBaseline = result.Config.IncludeDeterministicBaseline,
            radius = result.Config.Options.Selection.Radius,
            includeStaticHints = result.Config.Options.Context.IncludeStaticHints,
            semanticFailurePolicy = result.Config.Options.Reconciler.SemanticFailurePolicy.ToString(),
            budget = result.Config.Options.Budget,
            contractHashes = ResearchContracts.Hashes(),
            cases = result.Cases.Select(c => new { id = c.Id, hash = c.Hash, provenance = c.Provenance }),
            runCount = result.Runs.Count,
            callCount = result.Calls.Count,
            startedAt = result.StartedAt,
            finishedAt = result.FinishedAt
        };
        File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(manifest, Canonical.JsonIndented));
        return summary;
    }

    /// <summary>One row per run with the principal metrics (units in the header).</summary>
    public static string MetricsCsv(IEnumerable<RunRecord> runs)
    {
        var builder = new StringBuilder();
        builder.AppendLine(string.Join(",",
            "run_id", "case_id", "family", "provenance", "method", "repetition", "provider_mode", "status",
            "native_conflicts", "candidates", "selected_evidence", "total_evidence", "selected_elements", "total_elements",
            "expected_conflicts", "covered_conflicts", "tp_combined", "fp_combined", "fn_combined", "tp_llm", "fp_llm", "fn_llm",
            "mandatory_expected", "mandatory_accepted", "semantic_groups", "semantic_executed", "semantic_abstained",
            "converged", "preservation_held", "preservation_checked", "calls", "retries",
            "estimated_input_tokens", "max_call_estimated_input_tokens", "reported_input_tokens", "reported_output_tokens", "total_ms"));
        foreach (var r in runs)
        {
            builder.AppendLine(string.Join(",", new object?[]
            {
                r.RunId, r.CaseId, r.Family, r.SourceProvenance, r.Method, r.Repetition, r.ProviderMode, r.Status,
                r.NativeConflicts, r.CandidateCount, r.SelectedEvidenceUnits, r.TotalEvidenceUnits, r.SelectedElements, r.TotalElements,
                r.Coverage?.Expected, r.Coverage?.Covered, r.DetectionCombined?.Tp, r.DetectionCombined?.Fp, r.DetectionCombined?.Fn,
                r.DetectionLlm?.Tp, r.DetectionLlm?.Fp, r.DetectionLlm?.Fn,
                r.MandatoryExpected, r.MandatoryAccepted, r.SemanticGroups, r.SemanticExecuted, r.SemanticAbstained,
                r.Converged, r.PreservationHeld, r.PreservationChecked, r.CallCount, r.RetryCount,
                r.EstimatedInputTokensTotal, r.MaxCallEstimatedInputTokens, r.InputTokensTotal, r.OutputTokensTotal,
                r.PhaseTimingsMs.GetValueOrDefault("total")
            }.Select(Cell)));
        }

        return builder.ToString();
    }

    /// <summary>One row per run and expected conflict: was its evidence available to an analysis task?</summary>
    public static string CoverageCsv(IEnumerable<RunRecord> runs)
    {
        var builder = new StringBuilder();
        builder.AppendLine("run_id,case_id,method,conflict_id,covered,decision,verification");
        foreach (var r in runs)
        {
            foreach (var check in r.OutcomeChecks)
            {
                var covered = r.Coverage is null ? "" : (!r.Coverage.MissedIds.Contains(check.ConflictId)).ToString().ToLowerInvariant();
                builder.AppendLine(string.Join(",", new object?[] { r.RunId, r.CaseId, r.Method, check.ConflictId, covered, check.Decision, check.Verification }.Select(Cell)));
            }
        }

        return builder.ToString();
    }

    private static string Cell(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!.Contains(',') ? $"\"{value}\"" : value.ToString()!
    };
}

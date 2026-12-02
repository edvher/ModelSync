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
    /// <summary>Sensitivity variant: an observation must cite exactly an expected evidence set.</summary>
    public DetectionScore? DetectionLlmExact { get; init; }
    public DetectionScore? DetectionCombinedExact { get; init; }
    public LocalizationScore? LocalizationLlm { get; init; }
    public LocalizationScore? LocalizationCombined { get; init; }

    /// <summary>
    /// Canonical view (each conflict once, whoever reported it), over the runs that carry it. The raw
    /// scores above keep counting a native conflict the model repeats as a false positive.
    /// </summary>
    public DetectionScore? DetectionCombinedCanonical { get; init; }
    public DetectionScore? DetectionCombinedCanonicalExact { get; init; }
    /// <summary>Semantic conflicts only: raw model reports, and canonical semantic findings.</summary>
    public DetectionScore? SemanticRaw { get; init; }
    public DetectionScore? SemanticCanonical { get; init; }
    public LocalizationScore? LocalizationCanonical { get; init; }
    public int RunsWithCanonicalView { get; init; }
    public int RawReports { get; init; }
    public int CanonicalFindings { get; init; }
    public int DuplicateReports { get; init; }
    public int NativeConfirmations { get; init; }
    public int Disagreements { get; init; }
    public int AmbiguousReports { get; init; }
    public int UnmatchedSyntacticReports { get; init; }
    public int NearDuplicates { get; init; }

    /// <summary>Calls and tokens by phase, over the runs that carry the accounting.</summary>
    public IReadOnlyList<PhaseAccounting> Phases { get; init; } = Array.Empty<PhaseAccounting>();
    /// <summary>Estimated input by part of the request (estimates, not billed counts).</summary>
    public InputComponents? EstimatedComponents { get; init; }
    /// <summary>Evidence ids served to the analyst, counted per task, and each once.</summary>
    public int EvidenceServed { get; init; }
    public int UniqueEvidenceServed { get; init; }
    public int TasksSelected { get; init; }
    public int TasksInBudget { get; init; }
    public int TasksServed { get; init; }
    /// <summary>Expected conflicts covered by any selected candidate / by a task the analyst answered.</summary>
    public int AttemptedConflicts { get; init; }
    public int ServedConflicts { get; init; }
    public int SemanticExpected { get; init; }
    public int? SemanticRecalledLlm { get; init; }
    public int? SemanticRecalledCombined { get; init; }
    public double? SemanticRecallLlm { get; init; }
    public double? SemanticRecallCombined { get; init; }
    public int ExpectedArtifactObserved { get; init; }
    public int NativeMandatory { get; init; }
    public int NativeAutomatic { get; init; }
    public int NativePseudo { get; init; }
    /// <summary>Merged runs whose final model has structural violations the base model did not have, and how many violations.</summary>
    public int RunsWithIntroducedStructuralViolations { get; init; }
    public int IntroducedStructuralViolations { get; init; }
    public int BaselineStructuralViolations { get; init; }
    /// <summary>Runs by execution status (COMPLETE, BLOCKED, FAILED, NOT_RUN_BUDGET, INTERRUPTED).</summary>
    public IReadOnlyDictionary<string, int> ExecutionCounts { get; init; } = new Dictionary<string, int>();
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
    IReadOnlyList<MethodSummary> Methods)
{
    /// <summary>Provenance labels of the cases behind the numbers (one experiment never mixes synthetic and source-derived cases).</summary>
    public IReadOnlyList<string> Provenances { get; init; } = Array.Empty<string>();
}

/// <summary>Builds summaries and writes the result files of an experiment.</summary>
public static class ReportWriter
{
    /// <summary>The fixed disclaimer attached to every summary so mock numbers cannot be mistaken for findings.</summary>
    public static string Notice(string providerMode, IReadOnlyCollection<string>? provenances = null)
    {
        var sourceDerived = provenances is not null && provenances.Contains(CaseProvenance.SourceReconstructed);
        var cases = sourceDerived
            ? "Cases reconstructed from the published benchmark inputs through a loss-aware adapter (operation histories are reconstructed, not recorded)."
            : "Synthetic self-authored cases.";
        return providerMode switch
        {
            ProviderModes.Live => $"Live model calls. {cases} Scope claims to the listed cases, model and configuration.",
            ProviderModes.Recorded => $"Replayed recorded responses; not new model calls. {cases}",
            _ => $"MOCK provider: mechanical stand-in policies. {cases} These numbers exercise the pipeline and measure candidate selection; they say nothing about LLM detection or decision quality and do not test the paper's hypotheses."
        };
    }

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
            var canonical = runs.Where(r => r.Canonical is not null).Select(r => r.Canonical!).ToList();
            var accounting = runs.Where(r => r.Accounting is not null).Select(r => r.Accounting!).ToList();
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
                DetectionLlmExact = Sum(runs.Select(r => r.DetectionLlmExact)),
                DetectionCombinedExact = Sum(runs.Select(r => r.DetectionCombinedExact)),
                LocalizationLlm = LocalizationScore.Sum(runs.Select(r => r.LocalizationLlm)),
                LocalizationCombined = LocalizationScore.Sum(runs.Select(r => r.LocalizationCombined)),
                RunsWithCanonicalView = canonical.Count,
                DetectionCombinedCanonical = canonical.Count == 0 ? null : Sum(canonical.Select(c => c.DetectionCombined)),
                DetectionCombinedCanonicalExact = canonical.Count == 0 ? null : Sum(canonical.Select(c => c.DetectionCombinedExact)),
                SemanticRaw = canonical.Count == 0 ? null : Sum(canonical.Select(c => c.SemanticRaw)),
                SemanticCanonical = canonical.Count == 0 ? null : Sum(canonical.Select(c => c.SemanticCanonical)),
                LocalizationCanonical = canonical.Count == 0 ? null : LocalizationScore.Sum(canonical.Select(c => c.LocalizationCombined)),
                RawReports = canonical.Sum(c => c.RawReports),
                CanonicalFindings = canonical.Sum(c => c.CanonicalFindings),
                DuplicateReports = canonical.Sum(c => c.DuplicateReports),
                NativeConfirmations = canonical.Sum(c => c.NativeConfirmations),
                Disagreements = canonical.Sum(c => c.Disagreements),
                AmbiguousReports = canonical.Sum(c => c.AmbiguousReports),
                UnmatchedSyntacticReports = canonical.Sum(c => c.UnmatchedSyntacticReports),
                NearDuplicates = canonical.Sum(c => c.NearDuplicates),
                Phases = accounting.SelectMany(a => a.Phases).GroupBy(p => p.Phase).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new PhaseAccounting(g.Key, g.Sum(p => p.Calls), g.Sum(p => p.Retries), g.Sum(p => p.Failed), g.Sum(p => p.NotSentForBudget),
                        g.Sum(p => p.EstimatedInputTokens), SumKnown(g.Select(p => p.ReportedInputTokens)), SumKnown(g.Select(p => p.ReportedOutputTokens)),
                        SumKnown(g.Select(p => p.ReasoningTokens)), SumKnown(g.Select(p => p.CachedInputTokens)), g.Sum(p => p.LatencyMs))).ToList(),
                EstimatedComponents = accounting.Count == 0 ? null : InputComponents.Sum(accounting.Select(a => a.EstimatedComponents)),
                EvidenceServed = accounting.Sum(a => a.EvidenceServed),
                UniqueEvidenceServed = accounting.Sum(a => a.UniqueEvidenceServed),
                TasksSelected = accounting.Sum(a => a.TasksSelected),
                TasksInBudget = accounting.Sum(a => a.TasksInBudget),
                TasksServed = accounting.Sum(a => a.TasksServed),
                AttemptedConflicts = runs.Sum(r => r.CoverageAttempted?.Covered ?? 0),
                ServedConflicts = runs.Sum(r => r.CoverageServed?.Covered ?? 0),
                SemanticExpected = runs.Sum(r => r.SemanticExpected),
                SemanticRecalledLlm = runs.Any(r => r.SemanticRecalledLlm is not null) ? runs.Sum(r => r.SemanticRecalledLlm ?? 0) : null,
                SemanticRecalledCombined = runs.Any(r => r.SemanticRecalledCombined is not null) ? runs.Sum(r => r.SemanticRecalledCombined ?? 0) : null,
                SemanticRecallLlm = Ratio(runs.Where(r => r.SemanticRecalledLlm is not null).Sum(r => r.SemanticRecalledLlm ?? 0),
                    runs.Where(r => r.SemanticRecalledLlm is not null).Sum(r => r.SemanticExpected)),
                SemanticRecallCombined = Ratio(runs.Where(r => r.SemanticRecalledCombined is not null).Sum(r => r.SemanticRecalledCombined ?? 0),
                    runs.Where(r => r.SemanticRecalledCombined is not null).Sum(r => r.SemanticExpected)),
                ExpectedArtifactObserved = runs.Sum(r => r.ExpectedArtifactObserved),
                NativeMandatory = runs.Sum(r => r.NativeMandatory),
                NativeAutomatic = runs.Sum(r => r.NativeAutomatic),
                NativePseudo = runs.Sum(r => r.NativePseudo),
                RunsWithIntroducedStructuralViolations = runs.Count(r => r.StructuralIntroducedViolations?.Count > 0),
                IntroducedStructuralViolations = runs.Sum(r => r.StructuralIntroducedViolations?.Count ?? 0),
                BaselineStructuralViolations = runs.Sum(r => r.StructuralBaselineViolations?.Count ?? 0),
                ExecutionCounts = runs.GroupBy(r => r.Execution).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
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

        var provenances = allRuns.Select(r => r.SourceProvenance).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        return new ExperimentSummary(experimentId, providerMode, model, Notice(providerMode, provenances),
            allRuns.Select(r => r.CaseId).Distinct(StringComparer.Ordinal).Count(), allRuns.Count, methods)
        {
            Provenances = provenances
        };
    }

    private static double? Ratio(double numerator, double denominator) => denominator == 0 ? null : numerator / denominator;

    /// <summary>Sum of the known values; null when none is known (unknown usage is never reported as zero).</summary>
    private static long? SumKnown(IEnumerable<long?> values)
    {
        var known = values.Where(v => v is not null).Select(v => v!.Value).ToList();
        return known.Count == 0 ? null : known.Sum();
    }

    /// <summary>
    /// Writes <c>runs.jsonl</c>, <c>calls.jsonl</c>, <c>metrics.csv</c>,
    /// <c>coverage.csv</c>, <c>summary.json</c> and <c>manifest.json</c> into
    /// <paramref name="directory"/>. Reports are built from run records only.
    /// </summary>
    /// <param name="directory">Output directory.</param>
    /// <param name="result">The experiment result.</param>
    /// <param name="writeRecords">
    /// False when a <see cref="RunStore"/> already appended <c>runs.jsonl</c> and <c>calls.jsonl</c>
    /// during the session: the append-only records are then left untouched.
    /// </param>
    public static ExperimentSummary Write(string directory, ExperimentResult result, bool writeRecords = true)
    {
        Directory.CreateDirectory(directory);
        var summary = Summarize(result);

        if (writeRecords)
        {
            File.WriteAllLines(Path.Combine(directory, "runs.jsonl"), result.Runs.Select(r => JsonSerializer.Serialize(r, Canonical.Json)));
            File.WriteAllLines(Path.Combine(directory, "calls.jsonl"), result.Calls.Select(c => JsonSerializer.Serialize(c, Canonical.Json)));
        }

        File.WriteAllText(Path.Combine(directory, "summary.json"), JsonSerializer.Serialize(summary, Canonical.JsonIndented));
        File.WriteAllText(Path.Combine(directory, "metrics.csv"), MetricsCsv(result.Runs));
        File.WriteAllText(Path.Combine(directory, "coverage.csv"), CoverageCsv(result.Runs));
        File.WriteAllText(Path.Combine(directory, "canonical.csv"), CanonicalCsv(result.Runs));
        File.WriteAllText(Path.Combine(directory, "accounting.csv"), AccountingCsv(result.Runs));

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
            experimentBudget = result.Config.ExperimentBudget,
            definitionHash = result.Config.DefinitionHash,
            codeCommit = result.Config.CodeCommit,
            codeCommitNote = "HEAD of the checkout when the session ran; uncommitted changes are not detected.",
            contractHashes = ResearchContracts.Hashes(),
            hashSchemes = new
            {
                hash = "legacy v1: 64-bit hash over one concatenated operation list",
                hashV2 = "modelsync-case/2: SHA-256 over structured base/left/right arrays, requirements, provenance and factors",
                oracleHash = "modelsync-oracle/1: SHA-256 of the oracle; never part of the case hash"
            },
            cases = result.Cases.Select(c => new
            {
                id = c.Id,
                hash = c.Hash,
                hashV2 = result.CaseIdentities.TryGetValue(c.Id, out var identity) ? identity.CaseHashV2 : null,
                oracleHash = result.CaseIdentities.TryGetValue(c.Id, out identity) ? identity.OracleHash : null,
                provenance = c.Provenance
            }),
            plannedRuns = result.PlannedRuns,
            resumedRuns = result.ResumedRuns,
            executionCounts = result.Runs.GroupBy(r => r.Execution).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            runCount = result.Runs.Count,
            callCount = result.Calls.Count,
            startedAt = result.StartedAt,
            finishedAt = result.FinishedAt
        };
        File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(manifest, Canonical.JsonIndented));
        return summary;
    }

    /// <summary>
    /// The paper table: one row per experiment × case group × arm, built from run records only.
    /// Case groups are the provenance labels, with combined cases kept apart from isolated ones.
    /// Nothing is averaged across provenances. Ratios are printed as counts so that every
    /// denominator stays visible.
    /// </summary>
    public static string PaperTable(IEnumerable<RunRecord> allRuns)
    {
        static string Group(RunRecord r) => r.SourceProvenance + (r.Family == "COMBINED" ? " / combined" : "");
        var order = new[]
        {
            Selection.SelectionMethods.OperationsFull, Selection.SelectionMethods.StateFull, Selection.SelectionMethods.ChangedOnly,
            Selection.SelectionMethods.OperationGuided, Selection.SelectionMethods.StateScoped, Selection.SelectionMethods.StaticOnly,
            BenchmarkRunner.DeterministicMethod
        };
        var builder = new StringBuilder();
        builder.AppendLine("| Experiment | Case group | Cases | Arm | Provider | Complete / runs | Served coverage | Native detected / syntactic expected | Analyst semantic recalled / expected | Localization (op. precision) | Calls | Est. input tokens | Outcomes verified / unverified / abstained / undecided | Preservation held / checked | Introduced structural violations |");
        builder.AppendLine("|---|---|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var experiment in allRuns.GroupBy(r => r.ExperimentId).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            foreach (var group in experiment.GroupBy(Group).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var cases = group.Select(r => r.CaseId).Distinct(StringComparer.Ordinal).Count();
                foreach (var method in order)
                {
                    var runs = group.Where(r => r.Method == method).ToList();
                    if (runs.Count == 0)
                    {
                        continue;
                    }

                    var baseline = method == BenchmarkRunner.DeterministicMethod;
                    var expected = runs.Sum(r => r.ExpectedConflicts);
                    var semantic = runs.Sum(r => r.SemanticExpected);
                    var localization = LocalizationScore.Sum(runs.Select(r => r.LocalizationLlm));
                    var checks = runs.SelectMany(r => r.OutcomeChecks).GroupBy(c => c.Verification).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                    int Count(params string[] keys) => keys.Sum(k => checks.GetValueOrDefault(k));
                    var provider = runs.Select(r => r.ProviderMode).FirstOrDefault(m => m != "none") ?? "none";
                    builder.AppendLine(string.Join(" | ", new[]
                    {
                        "| " + experiment.Key, group.Key, cases.ToString(CultureInfo.InvariantCulture), method, provider,
                        $"{runs.Count(r => r.Execution == ExecutionStatuses.Complete)} / {runs.Count}",
                        baseline ? "n/a" : $"{runs.Sum(r => r.CoverageServed?.Covered ?? 0)} / {expected}",
                        $"{runs.Sum(r => r.DetectionNative?.Tp ?? 0)} / {expected - semantic}",
                        baseline ? "n/a" : $"{runs.Sum(r => r.SemanticRecalledLlm ?? 0)} / {semantic}",
                        localization.Precision is null ? "n/a" : (localization.Precision.Value * 100).ToString("F0", CultureInfo.InvariantCulture) + " %",
                        runs.Sum(r => r.CallCount).ToString(CultureInfo.InvariantCulture),
                        runs.Sum(r => (long)r.EstimatedInputTokensTotal).ToString(CultureInfo.InvariantCulture),
                        $"{Count("VERIFIED_OK")} / {Count("UNVERIFIED")} / {Count("UNRESOLVED")} / {Count("NOT_DECIDED", "NOT_MERGED", "VERIFIED_FAILED")}",
                        $"{runs.Sum(r => r.PreservationHeld ?? 0)} / {runs.Sum(r => r.PreservationChecked ?? 0)}",
                        runs.Sum(r => r.StructuralIntroducedViolations?.Count ?? 0).ToString(CultureInfo.InvariantCulture) + " |"
                    }));
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// One row per run: the raw combined score next to the canonical one, the semantic-only scores and
    /// the counts that explain the difference. A separate file, so the columns of <c>metrics.csv</c> stay as they were.
    /// </summary>
    public static string CanonicalCsv(IEnumerable<RunRecord> runs)
    {
        var builder = new StringBuilder();
        builder.AppendLine("run_id,case_id,method,repetition,rules,tp_raw,fp_raw,fn_raw,tp_canonical,fp_canonical,fn_canonical," +
                           "semantic_tp_raw,semantic_fp_raw,semantic_fn_raw,semantic_tp_canonical,semantic_fp_canonical,semantic_fn_canonical," +
                           "raw_reports,canonical_findings,duplicate_reports,native_confirmations,disagreements,ambiguous,unmatched_syntactic,near_duplicates");
        foreach (var r in runs)
        {
            var c = r.Canonical;
            builder.AppendLine(string.Join(",", r.RunId, r.CaseId, r.Method, r.Repetition, c?.Version ?? "UNAVAILABLE",
                r.DetectionCombined?.Tp, r.DetectionCombined?.Fp, r.DetectionCombined?.Fn,
                c?.DetectionCombined.Tp, c?.DetectionCombined.Fp, c?.DetectionCombined.Fn,
                c?.SemanticRaw.Tp, c?.SemanticRaw.Fp, c?.SemanticRaw.Fn, c?.SemanticCanonical.Tp, c?.SemanticCanonical.Fp, c?.SemanticCanonical.Fn,
                c?.RawReports, c?.CanonicalFindings, c?.DuplicateReports, c?.NativeConfirmations, c?.Disagreements, c?.AmbiguousReports, c?.UnmatchedSyntacticReports, c?.NearDuplicates));
        }

        return builder.ToString();
    }

    /// <summary>One row per run and phase: calls and tokens, estimates and provider figures in separate columns (empty = not reported).</summary>
    public static string AccountingCsv(IEnumerable<RunRecord> runs)
    {
        var builder = new StringBuilder();
        builder.AppendLine("run_id,case_id,method,repetition,phase,calls,retries,failed,not_sent_for_budget,estimated_input_tokens," +
                           "reported_input_tokens,reported_output_tokens,reasoning_tokens,cached_input_tokens,latency_ms,tasks_selected,tasks_in_budget,tasks_served,evidence_served,unique_evidence_served");
        foreach (var r in runs.Where(r => r.Accounting is not null))
        {
            var a = r.Accounting!;
            foreach (var p in a.Phases)
            {
                builder.AppendLine(string.Join(",", r.RunId, r.CaseId, r.Method, r.Repetition, p.Phase, p.Calls, p.Retries, p.Failed, p.NotSentForBudget, p.EstimatedInputTokens,
                    p.ReportedInputTokens, p.ReportedOutputTokens, p.ReasoningTokens, p.CachedInputTokens, p.LatencyMs,
                    a.TasksSelected, a.TasksInBudget, a.TasksServed, a.EvidenceServed, a.UniqueEvidenceServed));
            }
        }

        return builder.ToString();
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
            "estimated_input_tokens", "max_call_estimated_input_tokens", "reported_input_tokens", "reported_output_tokens", "total_ms",
            "execution", "case_hash_v2", "covered_attempted", "covered_served",
            "tp_llm_exact", "fp_llm_exact", "fn_llm_exact", "tp_combined_exact", "fp_combined_exact", "fn_combined_exact",
            "loc_pairs_llm", "loc_precision_llm", "loc_jaccard_llm", "loc_exact_llm",
            "semantic_expected", "semantic_recalled_llm", "semantic_recalled_combined",
            "native_mandatory", "native_automatic", "native_pseudo", "expected_artifact_observed",
            "structural_baseline_violations", "structural_introduced_violations"));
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
                r.PhaseTimingsMs.GetValueOrDefault("total"),
                r.Execution, r.CaseHashV2, r.CoverageAttempted?.Covered, r.CoverageServed?.Covered,
                r.DetectionLlmExact?.Tp, r.DetectionLlmExact?.Fp, r.DetectionLlmExact?.Fn,
                r.DetectionCombinedExact?.Tp, r.DetectionCombinedExact?.Fp, r.DetectionCombinedExact?.Fn,
                r.LocalizationLlm?.MatchedPairs, r.LocalizationLlm?.Precision, r.LocalizationLlm?.Jaccard, r.LocalizationLlm?.ExactMatches,
                r.SemanticExpected, r.SemanticRecalledLlm, r.SemanticRecalledCombined,
                r.NativeMandatory, r.NativeAutomatic, r.NativePseudo, r.ExpectedArtifactObserved,
                r.StructuralBaselineViolations?.Count, r.StructuralIntroducedViolations?.Count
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

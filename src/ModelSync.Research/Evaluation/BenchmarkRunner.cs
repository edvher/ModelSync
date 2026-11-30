using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Evaluation;

/// <summary>Compact per-candidate record kept in a run.</summary>
public sealed record CandidateSummary(
    string Id, IReadOnlyList<string> Left, IReadOnlyList<string> Right, int ElementCount,
    IReadOnlyList<string> Reasons, int MandatoryPairs, int EstimatedInputTokens, string ContextStatus, string AnalysisStatus, int Findings);

/// <summary>Compact per-plan record kept in a run.</summary>
public sealed record PlanSummary(string Id, string GroupId, string Side, string Status, int ResolutionOperations, string? Detail);

/// <summary>How the decision on one expected conflict compares with the oracle.</summary>
/// <param name="ConflictId">Oracle conflict id.</param>
/// <param name="GroupId">The decision group that governed it, if any.</param>
/// <param name="Decision">LEFT, RIGHT, ABSTAIN, or null when no decision covered the conflict.</param>
/// <param name="Allowed">Whether the executed side is among the allowed outcomes (null when nothing was executed).</param>
/// <param name="Verification">VERIFIED_OK, VERIFIED_FAILED, UNVERIFIED, UNRESOLVED (abstained), NOT_DECIDED or NOT_MERGED.</param>
public sealed record OutcomeCheck(string ConflictId, string? GroupId, string? Decision, bool? Allowed, string Verification);

/// <summary>
/// One line of <c>runs.jsonl</c>: the full record of one scenario × arm ×
/// repetition (spec §9). Token fields keep estimates and provider-reported
/// usage apart; unknown usage is null, never zero. Failed and blocked runs
/// are records like any other — nothing is dropped from a denominator.
/// </summary>
public sealed record RunRecord
{
    public required string RunId { get; init; }
    public required string ExperimentId { get; init; }
    public required string CaseId { get; init; }
    public required string CaseHash { get; init; }
    public required string Family { get; init; }
    public required string SourceProvenance { get; init; }
    public required IReadOnlyDictionary<string, string> Factors { get; init; }
    public required string Method { get; init; }
    public required int Repetition { get; init; }
    public required int Seed { get; init; }
    public required string ConfigHash { get; init; }
    public required string ProviderMode { get; init; }
    public string? Model { get; init; }
    public MergeHeads? Heads { get; init; }

    /// <summary>MERGED, BLOCKED, REJECTED, STALE or ERROR.</summary>
    public required string Status { get; init; }
    public string? ErrorCode { get; init; }

    // ---- native detection and selection
    public int NativeConflicts { get; init; }
    public int NativeMandatory { get; init; }
    public int CandidateCount { get; init; }
    public int TotalEvidenceUnits { get; init; }
    public int SelectedEvidenceUnits { get; init; }
    public int TotalElements { get; init; }
    public int SelectedElements { get; init; }
    public IReadOnlyList<CandidateSummary> Candidates { get; init; } = Array.Empty<CandidateSummary>();
    public IReadOnlyList<string> SelectionEvents { get; init; } = Array.Empty<string>();

    // ---- scoring against the independent oracle
    public CoverageScore? Coverage { get; init; }
    /// <summary>Raw analyst findings only.</summary>
    public DetectionScore? DetectionLlm { get; init; }
    /// <summary>Native syntactic detector only.</summary>
    public DetectionScore? DetectionNative { get; init; }
    /// <summary>The combined system (native conflicts plus analyst findings).</summary>
    public DetectionScore? DetectionCombined { get; init; }
    /// <summary>Combined system with class-aware (lexicon type) matching.</summary>
    public DetectionScore? DetectionClassAware { get; init; }
    public IReadOnlyList<Finding> Findings { get; init; } = Array.Empty<Finding>();
    public IReadOnlyDictionary<string, int> AnalysisStatusCounts { get; init; } = new Dictionary<string, int>();

    // ---- decisions and execution
    public int GroupCount { get; init; }
    public int MandatoryExpected { get; init; }
    public int MandatoryDetected { get; init; }
    public int MandatoryAccepted { get; init; }
    public int SemanticGroups { get; init; }
    public int SemanticExecuted { get; init; }
    public int SemanticAbstained { get; init; }
    public int SemanticErrors { get; init; }
    public int UnresolvedFindings { get; init; }
    public IReadOnlyList<DecisionRecord> Decisions { get; init; } = Array.Empty<DecisionRecord>();
    public IReadOnlyList<PlanSummary> Plans { get; init; } = Array.Empty<PlanSummary>();
    public string? TransactionStatus { get; init; }
    public IReadOnlyList<string> TransactionIssues { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ResolutionOperationIds { get; init; } = Array.Empty<string>();
    public string? ApplyStatus { get; init; }
    public bool OperationalFallbackUsed { get; init; }

    // ---- postconditions
    public IReadOnlyList<OutcomeCheck> OutcomeChecks { get; init; } = Array.Empty<OutcomeCheck>();
    public int? PreservationChecked { get; init; }
    public int? PreservationHeld { get; init; }
    public IReadOnlyList<string> PreservationFailures { get; init; } = Array.Empty<string>();
    public bool? Converged { get; init; }
    public bool? HistoryHashEqual { get; init; }
    public IReadOnlyDictionary<string, string>? FinalStateHashes { get; init; }

    // ---- cost
    public int CallCount { get; init; }
    public int RetryCount { get; init; }
    public int FallbackCount { get; init; }
    public int EstimatedInputTokensTotal { get; init; }
    public int MaxCallEstimatedInputTokens { get; init; }
    public int? InputTokensTotal { get; init; }
    public int? OutputTokensTotal { get; init; }
    public IReadOnlyDictionary<string, long> PhaseTimingsMs { get; init; } = new Dictionary<string, long>();
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset FinishedAt { get; init; }
}

/// <summary>A provider call tagged with the run it belongs to (one line of <c>calls.jsonl</c>).</summary>
public sealed record RunCall(string RunId, CallRecord Call);

/// <summary>Definition of an experiment (spec §8/§10). All defaults are offline.</summary>
public sealed record ExperimentConfig
{
    public string ExperimentId { get; init; } = "offline-mock";
    public IReadOnlyList<string> Methods { get; init; } = SelectionMethods.All;
    /// <summary>Also run the no-LLM native baseline with a fixed policy.</summary>
    public bool IncludeDeterministicBaseline { get; init; } = true;
    public int Repetitions { get; init; } = 1;
    public int Seed { get; init; } = 42;
    public PipelineOptions Options { get; init; } = new();
}

/// <summary>The outcome of an experiment: run records, call records and the frozen configuration.</summary>
public sealed record ExperimentResult(
    ExperimentConfig Config,
    string ProviderMode,
    string? Model,
    IReadOnlyList<RunRecord> Runs,
    IReadOnlyList<RunCall> Calls,
    IReadOnlyList<(string Id, string Hash, string Provenance)> Cases,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt);

/// <summary>
/// Runs benchmark cases end to end on the real native engine and scores them
/// against their independent oracles.
///
/// Oracle isolation is structural: the pipeline is called with the
/// <see cref="BenchmarkCase"/> only; the <see cref="CaseOracle"/> is first
/// touched in <see cref="Score"/>, after selection, analysis, decisions and
/// publication are complete.
/// </summary>
public sealed class BenchmarkRunner
{
    /// <summary>Method id of the no-LLM native baseline.</summary>
    public const string DeterministicMethod = "deterministic";

    private readonly Func<ILlmProvider> _providerFactory;
    private readonly Lexicon _lexicon;

    /// <param name="providerFactory">Creates a fresh provider per run (independent sessions, no cross-case memory).</param>
    /// <param name="lexicon">The lexicon used by every arm.</param>
    public BenchmarkRunner(Func<ILlmProvider> providerFactory, Lexicon? lexicon = null)
    {
        _providerFactory = providerFactory;
        _lexicon = lexicon ?? Lexicon.Default();
    }

    /// <summary>Runs every case × method × repetition. Execution order is shuffled by the seed to spread provider drift.</summary>
    public async Task<ExperimentResult> RunExperimentAsync(
        ExperimentConfig config, IReadOnlyList<CaseDefinition> cases, CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow;
        var methods = config.Methods.ToList();
        if (config.IncludeDeterministicBaseline)
        {
            methods.Add(DeterministicMethod);
        }

        var plan = (from definition in cases
                    from method in methods
                    from repetition in Enumerable.Range(1, config.Repetitions)
                    select (definition, method, repetition)).ToList();
        var random = new Random(config.Seed);
        var order = plan.OrderBy(_ => random.Next()).ToList();

        var runs = new List<RunRecord>();
        var calls = new List<RunCall>();
        string mode = ProviderModes.Mock;
        string? model = null;
        foreach (var (definition, method, repetition) in order)
        {
            var (record, runCalls, provider) = await RunAsync(definition, method, config, repetition, cancellationToken).ConfigureAwait(false);
            runs.Add(record);
            calls.AddRange(runCalls.Select(c => new RunCall(record.RunId, c)));
            if (provider is not null)
            {
                (mode, model) = (provider.Mode, provider.Model);
            }
        }

        // Records are stored in a stable order, independent of the execution order.
        var ordered = runs.OrderBy(r => r.CaseId, StringComparer.Ordinal).ThenBy(r => r.Method, StringComparer.Ordinal)
            .ThenBy(r => r.Repetition).ToList();
        return new ExperimentResult(config, mode, model, ordered, calls,
            cases.Select(c => (c.Case.Id, c.Case.ContentHash, c.Case.Provenance)).ToList(), started, DateTimeOffset.UtcNow);
    }

    /// <summary>Runs one case with one method.</summary>
    public async Task<(RunRecord Record, IReadOnlyList<CallRecord> Calls, ILlmProvider? Provider)> RunAsync(
        CaseDefinition definition, string method, ExperimentConfig config, int repetition, CancellationToken cancellationToken = default)
    {
        var (record, trace, provider) = await RunDetailedAsync(definition, method, config, repetition, cancellationToken).ConfigureAwait(false);
        return (record, trace?.Calls ?? Array.Empty<CallRecord>(), provider);
    }

    /// <summary>
    /// Runs one case with one method and also returns the full pipeline trace
    /// (null for the deterministic baseline and for failed runs). Used by the
    /// frontend's research lab to show every intermediate artifact next to the score.
    /// </summary>
    public async Task<(RunRecord Record, PipelineTrace? Trace, ILlmProvider? Provider)> RunDetailedAsync(
        CaseDefinition definition, string method, ExperimentConfig config, int repetition, CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow;
        var @case = definition.Case;
        var runId = $"{config.ExperimentId}/{@case.Id}/{method}/r{repetition}";
        var options = config.Options with
        {
            Method = method == DeterministicMethod ? SelectionMethods.StaticOnly : method,
            Context = config.Options.Context with { Requirements = @case.Requirements }
        };

        RunRecord Header(string status, string providerMode, string? model) => new()
        {
            RunId = runId,
            ExperimentId = config.ExperimentId,
            CaseId = @case.Id,
            CaseHash = @case.ContentHash,
            Family = @case.Family,
            SourceProvenance = @case.Provenance,
            Factors = @case.Factors,
            Method = method,
            Repetition = repetition,
            Seed = config.Seed,
            ConfigHash = options.ConfigHash,
            ProviderMode = providerMode,
            Model = model,
            Status = status,
            StartedAt = started,
            FinishedAt = DateTimeOffset.UtcNow
        };

        try
        {
            var runtime = CaseRuntime.Materialize(@case);
            if (method == DeterministicMethod)
            {
                return (Deterministic(definition, runtime, Header("MERGED", "none", null)), null, null);
            }

            var provider = _providerFactory();
            var pipeline = new ResearchPipeline(provider, _lexicon);
            var trace = await pipeline.RunAsync(runtime.Service, CaseRuntime.LeftWorkspace, options, Provenance.Generated, cancellationToken)
                .ConfigureAwait(false);
            var record = Score(definition, runtime, trace, Header("", provider.Mode, provider.Model));
            return (record with { FinishedAt = DateTimeOffset.UtcNow }, trace, provider);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            // A failed run stays in the result set with its reason.
            return (Header("ERROR", "none", null) with { ErrorCode = $"{ex.GetType().Name}: {ex.Message}" }, null, null);
        }
    }

    /// <summary>The fixed-policy native baseline: no selection, no analyst, <see cref="ModelService.Update"/> with child-wins.</summary>
    private static RunRecord Deterministic(CaseDefinition definition, CaseRuntime runtime, RunRecord header)
    {
        var frozen = runtime.Freeze();
        runtime.Service.Update(CaseRuntime.LeftWorkspace, ResolutionStrategy.ChildWins);
        var final = runtime.Service.GetModel(CaseRuntime.LeftWorkspace);
        var (logical, history) = runtime.Synchronize();

        var expected = definition.Oracle.Conflicts.Select(c => c.ToEvidence()).ToList();
        var native = NativeObservations(frozen);
        var (held, failures) = Preservation(definition, final);
        return header with
        {
            Heads = frozen.Heads,
            NativeConflicts = frozen.NativeConflicts.Count,
            NativeMandatory = frozen.NativeConflicts.Count(c => c.Need == NativeDecisionNeed.Mandatory),
            DetectionNative = EvidenceScorer.Score(expected, native),
            DetectionCombined = EvidenceScorer.Score(expected, native),
            DetectionClassAware = EvidenceScorer.Score(expected, native, classAware: true),
            MandatoryExpected = definition.Oracle.ExpectedMandatoryGroups,
            MandatoryDetected = frozen.NativeConflicts.Count(c => c.Need == NativeDecisionNeed.Mandatory),
            OutcomeChecks = definition.Oracle.Conflicts.Select(c => new OutcomeCheck(c.Id, null, null, null, "NOT_DECIDED")).ToList(),
            PreservationChecked = definition.Oracle.Preserve.Count,
            PreservationHeld = held,
            PreservationFailures = failures,
            Converged = logical.Values.Distinct().Count() == 1,
            HistoryHashEqual = history.Values.Distinct().Count() == 1,
            FinalStateHashes = logical,
            TransactionStatus = "NATIVE_UPDATE",
            ApplyStatus = "APPLIED",
            FinishedAt = DateTimeOffset.UtcNow
        };
    }

    /// <summary>Scores a finished pipeline trace against the oracle and finishes the native synchronization.</summary>
    private static RunRecord Score(CaseDefinition definition, CaseRuntime runtime, PipelineTrace trace, RunRecord header)
    {
        var oracle = definition.Oracle;
        var frozen = trace.Frozen;
        var expected = oracle.Conflicts.Select(c => c.ToEvidence()).ToList();

        // Coverage is measured on evidence that was actually serialized into a task.
        var taskEvidence = trace.Tasks.Where(t => t.Status == ContextStatus.Ready)
            .Select(t => new EvidenceItem("", null, t.LeftSourceOperationIds, t.RightSourceOperationIds, t.ElementIds, t.CandidateId)).ToList();
        var llm = trace.Findings.Select(f => new EvidenceItem(f.Kind, f.LexiconType, f.LeftOperationIds, f.RightOperationIds, f.ElementIds, f.Id)).ToList();
        var native = NativeObservations(frozen);
        var combined = native.Concat(llm).ToList();

        var published = trace.Apply?.Published == true || trace.Apply?.Status == "UP_TO_DATE";
        var status = published ? "MERGED" : trace.Apply?.Status == "STALE" ? "STALE" : trace.Transaction.Status;

        var final = runtime.Service.GetModel(CaseRuntime.LeftWorkspace);
        IReadOnlyDictionary<string, string>? logical = null;
        bool? converged = null, historyEqual = null;
        int? preservationHeld = null;
        IReadOnlyList<string> preservationFailures = Array.Empty<string>();
        if (published)
        {
            var hashes = runtime.Synchronize();
            logical = hashes.Logical;
            converged = hashes.Logical.Values.Distinct().Count() == 1;
            historyEqual = hashes.History.Values.Distinct().Count() == 1;
            (preservationHeld, preservationFailures) = Preservation(definition, final);
        }

        var sides = trace.Transaction.Sides;
        var decisionByGroup = trace.Decisions.ToDictionary(d => d.GroupId, StringComparer.Ordinal);
        var checks = new List<OutcomeCheck>();
        foreach (var conflict in oracle.Conflicts)
        {
            var allowed = oracle.AllowedOutcomes.First(o => o.ConflictId == conflict.Id);
            var group = trace.Groups.FirstOrDefault(g =>
                conflict.Left.All(g.LeftOperationIds.Contains) && conflict.Right.All(g.RightOperationIds.Contains));
            var decision = group is null ? null : decisionByGroup.GetValueOrDefault(group.Id);
            string verification;
            bool? isAllowed = null;
            if (group is null || decision is null || !decision.AllowsMerge)
            {
                verification = "NOT_DECIDED";
            }
            else if (!published)
            {
                verification = "NOT_MERGED";
            }
            else if (decision.Decision == Sides.Abstain)
            {
                verification = "UNRESOLVED"; // valid merge behaviour, not a resolution
            }
            else
            {
                isAllowed = allowed.AllowedSides.Contains(decision.Decision!);
                var constraints = oracle.SemanticConstraints.Where(c => c.ConflictId == conflict.Id).ToList();
                verification = !allowed.SemanticallyVerifiable || constraints.Count == 0
                    ? "UNVERIFIED"
                    : constraints.All(c => AssertionEvaluator.Holds(c, final, trace.Options.Selection)) && isAllowed == true
                        ? "VERIFIED_OK"
                        : "VERIFIED_FAILED";
            }

            checks.Add(new OutcomeCheck(conflict.Id, group?.Id, decision?.Decision, isAllowed, verification));
        }

        var analysisByCandidate = trace.Analyses.ToDictionary(a => a.CandidateId, StringComparer.Ordinal);
        var semanticGroups = trace.Groups.Where(g => !g.IsMandatory).ToList();
        var known = frozen.Base.AllElements.Keys.Concat(frozen.Left.AllElements.Keys).Concat(frozen.Right.AllElements.Keys)
            .Distinct(StringComparer.Ordinal).Count();

        return header with
        {
            Status = status,
            Heads = frozen.Heads,
            NativeConflicts = frozen.NativeConflicts.Count,
            NativeMandatory = frozen.NativeConflicts.Count(c => c.Need == NativeDecisionNeed.Mandatory),
            CandidateCount = trace.Selection.Candidates.Count,
            TotalEvidenceUnits = trace.Selection.Units.Count,
            SelectedEvidenceUnits = trace.Tasks.SelectMany(t => t.LeftEvidenceIds.Concat(t.RightEvidenceIds)).Distinct(StringComparer.Ordinal).Count(),
            TotalElements = known,
            SelectedElements = trace.Tasks.SelectMany(t => t.ElementIds).Distinct(StringComparer.Ordinal).Count(),
            Candidates = trace.Selection.Candidates.Zip(trace.Tasks).Select(pair => new CandidateSummary(
                pair.First.Id, pair.First.Left, pair.First.Right, pair.Second.ElementIds.Count, pair.First.Reasons,
                pair.First.MandatoryPairs.Count, pair.Second.EstimatedInputTokens, pair.Second.Status.ToString(),
                analysisByCandidate[pair.First.Id].Status.ToString(), analysisByCandidate[pair.First.Id].Findings.Count)).ToList(),
            SelectionEvents = trace.Selection.Events,
            Coverage = EvidenceScorer.Coverage(expected, taskEvidence),
            DetectionLlm = EvidenceScorer.Score(expected, llm),
            DetectionNative = EvidenceScorer.Score(expected, native),
            DetectionCombined = EvidenceScorer.Score(expected, combined),
            DetectionClassAware = EvidenceScorer.Score(expected, combined, classAware: true),
            Findings = trace.Findings,
            AnalysisStatusCounts = trace.Analyses.GroupBy(a => a.Status.ToString()).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            GroupCount = trace.Groups.Count,
            MandatoryExpected = oracle.ExpectedMandatoryGroups,
            MandatoryDetected = trace.Groups.Count(g => g.IsMandatory),
            MandatoryAccepted = trace.Groups.Count(g => g.IsMandatory &&
                decisionByGroup.GetValueOrDefault(g.Id)?.Status == DecisionStatuses.Accepted),
            SemanticGroups = semanticGroups.Count,
            SemanticExecuted = semanticGroups.Count(g => sides.ContainsKey(g.Id)),
            SemanticAbstained = semanticGroups.Count(g => decisionByGroup.GetValueOrDefault(g.Id)?.Status == DecisionStatuses.SemanticAbstain),
            SemanticErrors = semanticGroups.Count(g => decisionByGroup.GetValueOrDefault(g.Id)?.AllowsMerge != true),
            UnresolvedFindings = trace.Transaction.UnresolvedFindingIds.Count,
            Decisions = trace.Decisions,
            Plans = trace.Plans.Values.SelectMany(p => p).Select(p => new PlanSummary(
                p.Id, p.GroupId, p.Side, p.Status.ToString().ToUpperInvariant(), p.ResolutionOperations.Count, p.StatusDetail)).ToList(),
            TransactionStatus = trace.Transaction.Status,
            TransactionIssues = trace.Transaction.Issues,
            ResolutionOperationIds = trace.Transaction.Operations.Select(o => o.Id.ToString("N")).ToList(),
            ApplyStatus = trace.Apply?.Status,
            OperationalFallbackUsed = trace.Transaction.OperationalFallbackUsed,
            OutcomeChecks = checks,
            PreservationChecked = published ? oracle.Preserve.Count : null,
            PreservationHeld = preservationHeld,
            PreservationFailures = preservationFailures,
            Converged = converged,
            HistoryHashEqual = historyEqual,
            FinalStateHashes = logical,
            CallCount = trace.Calls.Count,
            RetryCount = trace.Calls.Count(c => c.Attempt > 1),
            FallbackCount = 0, // no fallback mode is implemented; a fallback would be counted here
            EstimatedInputTokensTotal = trace.Calls.Where(c => c.Error != LlmErrors.BudgetExhausted).Sum(c => c.EstimatedInputTokens),
            MaxCallEstimatedInputTokens = trace.Calls.Select(c => c.EstimatedInputTokens).DefaultIfEmpty(0).Max(),
            InputTokensTotal = trace.Calls.Any(c => c.InputTokens is not null) ? trace.Calls.Sum(c => c.InputTokens ?? 0) : null,
            OutputTokensTotal = trace.Calls.Any(c => c.OutputTokens is not null) ? trace.Calls.Sum(c => c.OutputTokens ?? 0) : null,
            PhaseTimingsMs = trace.PhaseTimingsMs
        };
    }

    /// <summary>The native detector's conflicts as observations (pseudo conflicts are not raised as conflicts).</summary>
    private static List<EvidenceItem> NativeObservations(FrozenMerge frozen) => frozen.NativeConflicts
        .Where(c => c.Need != NativeDecisionNeed.None)
        .Select(c => new EvidenceItem("SYNTACTIC", "CONTRADICTING_CHANGE",
            new[] { c.LeftOperationId }, new[] { c.RightOperationId }, c.ElementIds, c.Id)).ToList();

    private static (int Held, IReadOnlyList<string> Failures) Preservation(CaseDefinition definition, ModelState final)
    {
        var policy = new SelectionPolicy();
        var failures = definition.Oracle.Preserve.Where(a => !AssertionEvaluator.Holds(a, final, policy))
            .Select(a => a.Description).ToList();
        return (definition.Oracle.Preserve.Count - failures.Count, failures);
    }
}

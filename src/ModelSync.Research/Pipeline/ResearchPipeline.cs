using System.Diagnostics;
using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Freezing;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Pipeline;

/// <summary>Everything that configures one pipeline run. Logged (hashed) with every run record.</summary>
public sealed record PipelineOptions
{
    /// <summary>The study arm (see <see cref="SelectionMethods"/>).</summary>
    public string Method { get; init; } = SelectionMethods.OperationGuided;
    public SelectionPolicy Selection { get; init; } = new();
    public ContextPolicy Context { get; init; } = new();
    public AnalyzerOptions Analyzer { get; init; } = new();
    public ReconcilerOptions Reconciler { get; init; } = new();
    public LlmBudget Budget { get; init; } = new();

    /// <summary>
    /// Experiment-wide budget shared by all runs, if any. Runtime state, not
    /// configuration: its limits are part of the experiment identity, the
    /// instance itself is not hashed or serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SharedBudget? ExperimentBudget { get; init; }

    /// <summary>When false the pipeline stops after composing the transaction (preview only, nothing is published).</summary>
    public bool Publish { get; init; } = true;

    /// <summary>Profile handling of the resolution stage (legacy: report only, no repair).</summary>
    public ProfileOptions Profile { get; init; } = new();

    /// <summary>
    /// Stable hash of the configuration. Options added after the first experiments enter the hash
    /// only when they differ from their defaults, so the identity of a stored session whose
    /// configuration did not use them is unchanged.
    /// </summary>
    public string ConfigHash
    {
        get
        {
            var extensions = new SortedDictionary<string, object>(StringComparer.Ordinal);
            if (!Profile.IsLegacy)
            {
                extensions["profile"] = new { id = ProfileOptions.ProfileId, gate = Profile.Gate.ToString(), repair = Profile.Repair.ToString(), Profile.MaxRepairSteps };
            }

            if (Reconciler.MaxOutputTokens != new ReconcilerOptions().MaxOutputTokens)
            {
                extensions["resolutionMaxOutputTokens"] = Reconciler.MaxOutputTokens;
            }

            return extensions.Count == 0 ? LegacyConfigHash : Canonical.ShortHash(new { legacy = LegacyConfigHash, extensions }, 16);
        }
    }

    private string LegacyConfigHash => Canonical.ShortHash(new
    {
        Method,
        Selection.Radius,
        hubs = Selection.ExplicitHubs.OrderBy(h => h, StringComparer.Ordinal),
        Selection.ExcludeNamespaceRoots,
        Selection.HubDegreeThreshold,
        Selection.TraverseTypeEdges,
        containers = Selection.ContainerProperties.OrderBy(c => c, StringComparer.Ordinal),
        owners = Selection.OwnerProperties.OrderBy(c => c, StringComparer.Ordinal),
        Context.MaxScopedInputTokens,
        Context.MaxFullInputTokens,
        Context.IncludeStaticHints,
        Analyzer,
        Reconciler.MaxRetries,
        policy = Reconciler.SemanticFailurePolicy.ToString(),
        Budget
    }, 16);
}

/// <summary>
/// The complete, inspectable trace of one pipeline run — every intermediate
/// artifact from the frozen merge to the publish outcome. The frontend's
/// research lab renders exactly this object; the benchmark runner scores it.
/// </summary>
public sealed record PipelineTrace(
    PipelineOptions Options,
    FrozenMerge Frozen,
    SelectionResult Selection,
    IReadOnlyList<ContextTask> Tasks,
    IReadOnlyList<AnalysisOutcome> Analyses,
    IReadOnlyList<DecisionGroup> Groups,
    IReadOnlyDictionary<string, IReadOnlyList<ResolutionPlan>> Plans,
    IReadOnlyList<DecisionRecord> Decisions,
    MergeTransaction Transaction,
    ApplyOutcome? Apply,
    IReadOnlyList<CallRecord> Calls,
    IReadOnlyDictionary<string, long> PhaseTimingsMs)
{
    /// <summary>All validated findings of all candidates.</summary>
    public IReadOnlyList<Finding> Findings => Analyses.SelectMany(a => a.Findings).ToList();

    /// <summary>Candidates that could not be analysed, with the reason — they are never treated as safe.</summary>
    public IReadOnlyList<AnalysisOutcome> AnalysisFailures =>
        Analyses.Where(a => a.Status is not (AnalysisStatus.Analyzed or AnalysisStatus.InsufficientContext)).ToList();
}

/// <summary>
/// The end-to-end workflow of the paper proposal (§6.2):
/// <code>
/// freeze → select candidates → build contexts → analyse (stage 1)
///        → group → enumerate plans → decide (stage 2) → gate
///        → compose + preview + validate → publish atomically
/// </code>
/// The pipeline is a thin orchestrator: each step is a separately testable
/// component, and the only component that can change a model is the native
/// <see cref="ModelService"/> at the very end.
///
/// Failure policy: a candidate that could not be analysed (technical failure
/// or context limit) blocks the merge under the default research policy —
/// it is not silently treated as "no conflict". INSUFFICIENT_CONTEXT is an
/// explicit analyst answer and is recorded, not escalated. The labelled
/// skip-semantic-on-error arm lets natively mergeable edits through and
/// records the gap.
/// </summary>
public sealed class ResearchPipeline
{
    private readonly ILlmProvider _provider;
    private readonly Lexicon _lexicon;

    public ResearchPipeline(ILlmProvider provider, Lexicon? lexicon = null)
    {
        _provider = provider;
        _lexicon = lexicon ?? Lexicon.Default();
    }

    /// <summary>Runs the pipeline for the pending merge of one private workspace.</summary>
    public async Task<PipelineTrace> RunAsync(
        ModelService service, string workspaceId, PipelineOptions options,
        string provenance = Provenance.Recorded, CancellationToken cancellationToken = default)
    {
        var timings = new Dictionary<string, long>(StringComparer.Ordinal);
        var watch = Stopwatch.StartNew();
        T Timed<T>(string phase, Func<T> step)
        {
            var start = watch.ElapsedMilliseconds;
            var result = step();
            timings[phase] = watch.ElapsedMilliseconds - start;
            return result;
        }

        var frozen = Timed("freeze", () => MergeFreezer.Freeze(service, workspaceId, provenance));
        var selection = Timed("select", () => NativeSelector.Select(frozen, options.Method, options.Selection));
        var tasks = Timed("context", () => new ContextBuilder(frozen, selection, options.Context).BuildAll());

        var ledger = new CallLedger(_provider, options.Budget, options.ExperimentBudget);
        var analyzer = new SemanticAnalyzer(ledger, _lexicon, options.Analyzer);
        var analyses = new List<AnalysisOutcome>();
        var analysisStart = watch.ElapsedMilliseconds;
        foreach (var task in tasks)
        {
            analyses.Add(await analyzer.AnalyzeAsync(task, selection, cancellationToken).ConfigureAwait(false));
        }

        timings["analyze"] = watch.ElapsedMilliseconds - analysisStart;

        var findings = analyses.SelectMany(a => a.Findings).ToList();
        var groups = Timed("group", () => GroupBuilder.Build(frozen, findings));
        var plans = Timed("plan", () => PlanGenerator.EnumerateAll(frozen, groups, options.Profile, options.Selection));

        var reconciler = new Reconciler(ledger, options.Reconciler with
        {
            Requirements = options.Context.Requirements, Profile = options.Profile, Policy = options.Selection
        });
        var decideStart = watch.ElapsedMilliseconds;
        var decisions = await reconciler.DecideAsync(frozen, groups, plans, cancellationToken).ConfigureAwait(false);
        timings["decide"] = watch.ElapsedMilliseconds - decideStart;

        var transaction = Timed("compose", () => reconciler.Compose(frozen, groups, decisions));

        // Candidates that were never analysed are not evidence of safety.
        var unanalysed = analyses.Where(a => a.Status is not (AnalysisStatus.Analyzed or AnalysisStatus.InsufficientContext)).ToList();
        if (unanalysed.Count > 0 && options.Reconciler.SemanticFailurePolicy == SemanticFailurePolicy.Block &&
            transaction.Status == TransactionStatuses.Ready)
        {
            transaction = transaction with
            {
                Status = TransactionStatuses.Blocked,
                Operations = Array.Empty<Operation>(),
                PreviewLogicalHash = null,
                Issues = unanalysed.Select(a => $"candidate {a.CandidateId}: {a.Status}").ToList()
            };
        }
        else if (unanalysed.Count > 0 && transaction.Status == TransactionStatuses.Ready)
        {
            transaction = transaction with { OperationalFallbackUsed = true };
        }

        ApplyOutcome? apply = null;
        if (options.Publish)
        {
            apply = Timed("apply", () => Reconciler.Apply(service, frozen, transaction));
        }

        timings["total"] = watch.ElapsedMilliseconds;
        return new PipelineTrace(options, frozen, selection, tasks, analyses, groups, plans, decisions, transaction, apply,
            ledger.Calls, timings);
    }
}

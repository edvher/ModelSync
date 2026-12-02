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
    /// The lexicon variant given to the analyst: null for the lexicon the runner was constructed
    /// with (the placeholder by default), <c>category-only</c> for the variant without examples.
    /// </summary>
    public string? LexiconVariant { get; init; }

    /// <summary>The lexicon variant without examples (see <c>research/lexicon/README.md</c>).</summary>
    public const string CategoryOnlyLexicon = "category-only";

    /// <summary>Settings of the optimization arms. They have no effect on, and do not enter the identity of, a legacy arm.</summary>
    public OptimizationOptions Optimization { get; init; } = new();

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

            if (SelectionMethods.IsV2(Method))
            {
                extensions["optimization"] = Optimization.Identity(Method);
            }

            if (Reconciler.DecisionProtocol is not null)
            {
                extensions["decisionProtocol"] = Reconciler.DecisionProtocol;
            }

            if (LexiconVariant is not null)
            {
                extensions["lexicon"] = LexiconVariant;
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
/// Settings of the optimization arms (spec v3 §B–D). The defaults are the frozen development
/// policy <c>optimization/1</c>; every field is part of a run's configuration hash when — and
/// only when — the run uses an optimization arm.
/// </summary>
public sealed record OptimizationOptions
{
    /// <summary>How tasks are put into requests. The compact V1-selector arms are sent unpacked by <see cref="PackingFor"/>.</summary>
    public string Packing { get; init; } = PackingModes.FirstFitDecreasing;

    /// <summary>Tasks one request may hold.</summary>
    public int MaxTasksPerPack { get; init; } = 8;

    /// <summary>Weights and bounds of the hybrid selector.</summary>
    public HybridPolicy Hybrid { get; init; } = new();

    /// <summary>Bounds of the adaptive arm's context retrieval.</summary>
    public RetrievalPolicy Retrieval { get; init; } = new();

    /// <summary>Serialize every event of every effect instead of the net effect with flagged history.</summary>
    public bool EventView { get; init; }

    /// <summary>The optional evidence refinement pass.</summary>
    public RefinementOptions Refinement { get; init; } = new();

    /// <summary>Also run the global discovery stage in the adaptive arm (it always runs in the global arm).</summary>
    public bool DiscoveryInAdaptive { get; init; }

    /// <summary>Discovery calls per run (tile pairs examined).</summary>
    public int MaxDiscoveryCalls { get; init; } = 4;

    /// <summary>
    /// The packing that applies to an arm: the arms that keep the V1 selector send one request
    /// per task, so that they differ from their legacy counterpart in the representation only.
    /// </summary>
    public string PackingFor(string method) => SelectionMethods.UsesHybridSelector(method) ? Packing : PackingModes.None;

    /// <summary>True when the arm has a global discovery stage under these settings.</summary>
    public bool UsesDiscovery(string method) =>
        method == SelectionMethods.OperationGuidedGlobal || (method == SelectionMethods.OperationGuidedAdaptive && DiscoveryInAdaptive);

    /// <summary>What of these settings applies to an arm — and therefore identifies its runs.</summary>
    public object Identity(string method) => new
    {
        bundles = BundleView.Version,
        protocol = CompactContextBuilder.Protocol,
        packing = PackingFor(method),
        MaxTasksPerPack,
        hybrid = SelectionMethods.UsesHybridSelector(method) ? $"{HybridPolicy.Version}:{Hybrid.Hash}" : null,
        retrieval = method == SelectionMethods.OperationGuidedAdaptive ? Retrieval : null,
        EventView,
        refinement = Refinement.Enabled ? Refinement : null,
        discovery = UsesDiscovery(method) ? MaxDiscoveryCalls : (int?)null
    };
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
    /// <summary>The requests the tasks were sent in (optimization arms); empty for the legacy arms, where a task is a request.</summary>
    public IReadOnlyList<ContextPack> Packs { get; init; } = Array.Empty<ContextPack>();

    /// <summary>Findings of overlapping tasks that repeated earlier evidence and were not kept (optimization arms).</summary>
    public int DuplicateFindings { get; init; }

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
        var ledger = new CallLedger(_provider, options.Budget, options.ExperimentBudget);
        SelectionResult selection;
        IReadOnlyList<ContextTask> tasks;
        IReadOnlyList<ContextPack> packs = Array.Empty<ContextPack>();
        var analyses = new List<AnalysisOutcome>();
        var duplicates = 0;
        if (SelectionMethods.IsV2(options.Method))
        {
            // Optimization arms: bundles → (discovery) → selection → compact context → packs → protocol 2.
            var settings = options.Optimization;
            IReadOnlyList<GlobalProposal>? proposals = null;
            DiscoveryTrace? discovery = null;
            if (settings.UsesDiscovery(options.Method))
            {
                var discoverStart = watch.ElapsedMilliseconds;
                var view = BundleView.Build(frozen, options.Selection);
                (proposals, discovery) = await GlobalDiscovery.RunAsync(
                    ledger, frozen, view, options.Context, options.Analyzer, settings.MaxDiscoveryCalls, cancellationToken).ConfigureAwait(false);
                timings["discover"] = watch.ElapsedMilliseconds - discoverStart;
            }

            selection = Timed("select", () => SelectionMethods.UsesHybridSelector(options.Method)
                ? HybridSelector.Select(frozen, options.Method, options.Selection, settings.Hybrid, proposals, discovery)
                : NativeSelector.Select(frozen, options.Method, options.Selection));
            var retrieval = options.Method == SelectionMethods.OperationGuidedAdaptive ? settings.Retrieval : null;
            var builder = new CompactContextBuilder(frozen, selection, options.Context, settings.EventView, retrieval);
            var built = Timed("context", () => builder.BuildAll());
            packs = Timed("pack", () => builder.PackAll(built, settings.PackingFor(options.Method), settings.MaxTasksPerPack));

            var evidence = new EvidenceAnalyzer(ledger, _lexicon, options.Analyzer, builder, selection, retrieval, settings.Refinement);
            var start = watch.ElapsedMilliseconds;
            analyses.AddRange(await evidence.AnalyzeAsync(built, packs, cancellationToken).ConfigureAwait(false));
            timings["analyze"] = watch.ElapsedMilliseconds - start;
            tasks = evidence.FinalTasks;
            duplicates = evidence.DuplicateFindings;
        }
        else
        {
            selection = Timed("select", () => NativeSelector.Select(frozen, options.Method, options.Selection));
            tasks = Timed("context", () => new ContextBuilder(frozen, selection, options.Context).BuildAll());

            var analyzer = new SemanticAnalyzer(ledger, _lexicon, options.Analyzer);
            var analysisStart = watch.ElapsedMilliseconds;
            foreach (var task in tasks)
            {
                analyses.Add(await analyzer.AnalyzeAsync(task, selection, cancellationToken).ConfigureAwait(false));
            }

            timings["analyze"] = watch.ElapsedMilliseconds - analysisStart;
        }

        var findings = analyses.SelectMany(a => a.Findings).ToList();
        var groups = Timed("group", () => GroupBuilder.Build(frozen, findings));
        var plans = Timed("plan", () => PlanGenerator.EnumerateAll(frozen, groups, options.Profile, options.Selection));

        var reconciler = new Reconciler(ledger, options.Reconciler with
        {
            Requirements = options.Context.Requirements, Checks = options.Context.Checks, Profile = options.Profile, Policy = options.Selection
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
            ledger.Calls, timings) { Packs = packs, DuplicateFindings = duplicates };
    }
}

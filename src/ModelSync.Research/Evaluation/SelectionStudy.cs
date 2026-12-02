using System.Diagnostics;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Evaluation;

/// <summary>
/// One case under one arm, up to the point where a provider would be called: what was selected,
/// how large the requests would be, and — scored afterwards, against the oracle — which expected
/// conflicts have all their evidence inside one task.
/// </summary>
/// <param name="Coverage">Expected conflicts whose evidence is inside one task that fits the budget. Coverage is not detection.</param>
/// <param name="CoverageAttempted">The same, counting tasks over budget too.</param>
/// <param name="Requests">Requests the arm would send for analysis (packs).</param>
/// <param name="EstimatedPayloadTokens">Estimated tokens of all analysis payloads (characters / 4).</param>
/// <param name="EstimatedRequestTokens">Payloads plus, per request, instructions, schema and lexicon. The output reserve is not included.</param>
/// <param name="MaxRequestTokens">The largest single request.</param>
/// <param name="DiscoveryRun">False for an arm with a global discovery stage: selection-only does not call a provider, so that stage is not part of these figures.</param>
public sealed record SelectionRecord(
    string CaseId,
    string CaseHash,
    string Family,
    string Method,
    string ConfigHash,
    int LeftOperations,
    int RightOperations,
    int Elements,
    int Units,
    int Candidates,
    int CandidatePairs,
    int TasksInBudget,
    int ContextLimit,
    int Requests,
    int EvidenceInTasks,
    int UniqueEvidenceInTasks,
    int SelectedElements,
    long EstimatedPayloadTokens,
    long EstimatedRequestTokens,
    int MaxRequestTokens,
    CoverageScore Coverage,
    CoverageScore CoverageAttempted,
    int NativeConflicts,
    IReadOnlyList<string> Events,
    SelectionTrace? Trace,
    IReadOnlyDictionary<string, long> TimingsMs,
    bool DiscoveryRun);

/// <summary>
/// The selection-only study (spec v3 §G4.1): every case × arm through freeze, selection, context
/// and packing — no provider, no model call, no cost. The oracle is read only for the coverage
/// score, after the tasks are built.
/// </summary>
public static class SelectionStudy
{
    /// <summary>Runs one case under one arm.</summary>
    /// <param name="definition">The case.</param>
    /// <param name="method">The arm.</param>
    /// <param name="options">Pipeline options (the method in them is replaced).</param>
    /// <param name="lexicon">The lexicon whose size enters the request estimate.</param>
    /// <param name="direct">
    /// Freeze straight from the three histories instead of replaying the case through a
    /// <see cref="ModelSync.Core.ModelService"/>. Both give the same frozen merge (the native detector
    /// runs either way); the direct path skips the per-operation validation of new user operations
    /// and is what makes very large generated cases practical.
    /// </param>
    public static SelectionRecord Run(CaseDefinition definition, string method, PipelineOptions options, Lexicon? lexicon = null, bool direct = false)
    {
        lexicon ??= Lexicon.Default();
        options = options with { Method = method, Context = options.Context with { Requirements = definition.Case.Requirements } };
        var timings = new Dictionary<string, long>(StringComparer.Ordinal);
        var watch = Stopwatch.StartNew();
        T Timed<T>(string phase, Func<T> step)
        {
            var start = watch.Elapsed;
            var result = step();
            timings[phase] = (long)(watch.Elapsed - start).TotalMilliseconds;
            return result;
        }

        var frozen = direct
            ? Timed("freeze", () => MergeFreezer.FromHistories(definition.Case.BaseOperations, definition.Case.LeftOperations, definition.Case.RightOperations))
            : Timed("freeze", () => CaseRuntime.Materialize(definition.Case).Freeze());

        SelectionResult selection;
        IReadOnlyList<ContextTask> tasks;
        IReadOnlyList<int> requests;
        string prompt, schema;
        if (SelectionMethods.IsV2(method))
        {
            var settings = options.Optimization;
            selection = Timed("select", () => SelectionMethods.UsesHybridSelector(method)
                ? HybridSelector.Select(frozen, method, options.Selection, settings.Hybrid)
                : NativeSelector.Select(frozen, method, options.Selection));
            var builder = new CompactContextBuilder(frozen, selection, options.Context, settings.EventView,
                method == SelectionMethods.OperationGuidedAdaptive ? settings.Retrieval : null);
            tasks = Timed("context", () => builder.BuildAll());
            var packs = Timed("pack", () => builder.PackAll(tasks, settings.PackingFor(method), settings.MaxTasksPerPack));
            requests = packs.Select(p => p.EstimatedInputTokens - options.Context.ReservedTokens).ToList();
            prompt = ResearchContracts.Read(ResearchContracts.AnalysisPromptV2);
            schema = ResearchContracts.Read(ResearchContracts.AnalysisSchemaV2);
        }
        else
        {
            selection = Timed("select", () => NativeSelector.Select(frozen, method, options.Selection));
            tasks = Timed("context", () => new ContextBuilder(frozen, selection, options.Context).BuildAll());
            requests = tasks.Where(t => t.Status == ContextStatus.Ready).Select(t => t.EstimatedInputTokens - options.Context.ReservedTokens).ToList();
            prompt = ResearchContracts.Read(ResearchContracts.AnalysisPrompt);
            schema = ResearchContracts.Read(ResearchContracts.AnalysisSchema);
        }

        timings["total"] = watch.ElapsedMilliseconds;
        var overhead = TokenEstimator.Estimate(prompt) + TokenEstimator.Estimate(schema) + TokenEstimator.Estimate(lexicon.Json);

        // Only from here on is the oracle read.
        var expected = definition.Oracle.Conflicts.Select(c => c.ToEvidence()).ToList();
        EvidenceItem Evidence(ContextTask t) => new("", null, t.LeftSourceOperationIds, t.RightSourceOperationIds, t.ElementIds, t.CandidateId);
        var ready = tasks.Where(t => t.Status == ContextStatus.Ready).ToList();
        var evidence = ready.SelectMany(t => t.LeftEvidenceIds.Concat(t.RightEvidenceIds)).ToList();
        var known = frozen.Base.AllElements.Keys.Concat(frozen.Left.AllElements.Keys).Concat(frozen.Right.AllElements.Keys)
            .Distinct(StringComparer.Ordinal).Count();

        return new SelectionRecord(
            definition.Case.Id, definition.Case.ContentHashV2, definition.Case.Family, method, options.ConfigHash,
            frozen.LeftOps.Count, frozen.RightOps.Count, known, selection.Units.Count,
            selection.Candidates.Count, selection.Candidates.Sum(c => c.Pairs.Count),
            ready.Count, tasks.Count - ready.Count, requests.Count,
            evidence.Count, evidence.Distinct(StringComparer.Ordinal).Count(),
            ready.SelectMany(t => t.ElementIds).Distinct(StringComparer.Ordinal).Count(),
            requests.Sum(r => (long)r), requests.Sum(r => (long)r + overhead), requests.Select(r => r + overhead).DefaultIfEmpty(0).Max(),
            EvidenceScorer.Coverage(expected, ready.Select(Evidence).ToList()),
            EvidenceScorer.Coverage(expected, tasks.Select(Evidence).ToList()),
            frozen.NativeConflicts.Count, selection.Events, selection.Trace, timings,
            !options.Optimization.UsesDiscovery(method));
    }

    /// <summary>CSV of selection records, one line per case and arm.</summary>
    public static string Csv(IEnumerable<SelectionRecord> records)
    {
        var lines = new List<string>
        {
            "case_id,family,method,config_hash,left_ops,right_ops,elements,units,candidates,candidate_pairs,tasks_in_budget,context_limit,requests," +
            "evidence_in_tasks,unique_evidence_in_tasks,selected_elements,estimated_payload_tokens,estimated_request_tokens,max_request_tokens," +
            "expected,covered,covered_attempted,missed,native_conflicts,pairs_kept,pairs_pruned,pairs_unexamined,select_ms,context_ms,total_ms,discovery_run"
        };
        foreach (var r in records)
        {
            lines.Add(string.Join(",", new object?[]
            {
                r.CaseId, r.Family, r.Method, r.ConfigHash, r.LeftOperations, r.RightOperations, r.Elements, r.Units, r.Candidates, r.CandidatePairs,
                r.TasksInBudget, r.ContextLimit, r.Requests, r.EvidenceInTasks, r.UniqueEvidenceInTasks, r.SelectedElements,
                r.EstimatedPayloadTokens, r.EstimatedRequestTokens, r.MaxRequestTokens, r.Coverage.Expected, r.Coverage.Covered,
                r.CoverageAttempted.Covered, string.Join(" ", r.Coverage.MissedIds), r.NativeConflicts,
                r.Trace?.PairsKept.Values.Sum(), r.Trace?.PairsPruned.Values.Sum(), r.Trace?.UnexaminedPairs,
                r.TimingsMs.GetValueOrDefault("select"), r.TimingsMs.GetValueOrDefault("context"), r.TimingsMs.GetValueOrDefault("total"),
                r.DiscoveryRun ? "n/a" : "NOT_RUN"
            }.Select(v => v?.ToString() ?? "")));
        }

        return string.Join("\n", lines) + "\n";
    }
}

using System.Text.Json;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Freezing;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Evaluation;

/// <summary>Identity of a stored experiment session (the first line of defence against mixing runs).</summary>
/// <param name="ExperimentId">Experiment id.</param>
/// <param name="DefinitionHash">Hash of the experiment definition (<see cref="ExperimentConfig.DefinitionHash"/>).</param>
/// <param name="CasesHash">Hash over the sorted (case id, v2 case hash, oracle hash) triples.</param>
/// <param name="ProviderMode">mock, recorded or live — results of different modes are never stored together.</param>
/// <param name="Model">Requested model identifier, if any.</param>
/// <param name="CodeCommit">Commit of the code when the session was created.</param>
public sealed record ExperimentIdentity(string ExperimentId, string DefinitionHash, string CasesHash, string ProviderMode, string? Model, string? CodeCommit)
{
    public static ExperimentIdentity Of(ExperimentConfig config, IReadOnlyList<CaseDefinition> cases, string providerMode, string? model) => new(
        config.ExperimentId,
        config.DefinitionHash,
        Canonical.ShortHash(cases.OrderBy(c => c.Case.Id, StringComparer.Ordinal)
            .Select(c => new[] { c.Case.Id, c.Case.ContentHashV2, c.Oracle.Hash }).ToList(), 32),
        providerMode,
        model,
        config.CodeCommit);

    /// <summary>Whether a stored session may be continued under this identity (the code commit may differ and is reported).</summary>
    public bool Resumes(ExperimentIdentity stored) =>
        stored.ExperimentId == ExperimentId && stored.DefinitionHash == DefinitionHash && stored.CasesHash == CasesHash &&
        stored.ProviderMode == ProviderMode && stored.Model == Model;
}

/// <summary>
/// The durable, append-only store of an experiment session.
///
/// <list type="bullet">
/// <item><c>experiment.json</c> — the session identity; a resume with a different definition, case set, provider or model is refused.</item>
/// <item><c>journal.jsonl</c> — one line when a run starts and one when it has a record. A start without a finish is an interrupted run.</item>
/// <item><c>runs.jsonl</c>, <c>calls.jsonl</c> — appended and flushed after every run; never rewritten.
///   When a run is executed again (after an interruption or a spent budget) its new record is appended;
///   readers take the last record per run id and the earlier ones remain as history.</item>
/// </list>
///
/// Nothing here knows about providers or prompts: the store only persists what the runner produced.
/// </summary>
public sealed class RunStore : IRunSink
{
    private readonly string _directory;

    private RunStore(string directory, ExperimentIdentity identity, IReadOnlyDictionary<string, RunRecord> completed,
        IReadOnlyList<string> interrupted, int carriedCalls, long carriedTokens, bool resumed)
    {
        _directory = directory;
        Identity = identity;
        Completed = completed;
        InterruptedRunIds = interrupted;
        CarriedCalls = carriedCalls;
        CarriedTokens = carriedTokens;
        Resumed = resumed;
    }

    public ExperimentIdentity Identity { get; }

    /// <summary>The last stored record per run id.</summary>
    public IReadOnlyDictionary<string, RunRecord> Completed { get; }

    /// <summary>Runs that were started in an earlier session and never produced a record.</summary>
    public IReadOnlyList<string> InterruptedRunIds { get; }

    /// <summary>Provider calls already made by earlier sessions (sent, not refused by a budget).</summary>
    public int CarriedCalls { get; }

    /// <summary>Tokens already used by earlier sessions (reported where known, else estimated input).</summary>
    public long CarriedTokens { get; }

    public bool Resumed { get; }

    public string RunsPath => Path.Combine(_directory, "runs.jsonl");
    public string CallsPath => Path.Combine(_directory, "calls.jsonl");
    private string JournalPath => Path.Combine(_directory, "journal.jsonl");

    /// <summary>
    /// Creates a new session directory, or — with <paramref name="resume"/> — continues the one found there.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The directory already holds a session and <paramref name="resume"/> is false, or the stored
    /// session has a different identity.
    /// </exception>
    public static RunStore Open(string directory, ExperimentIdentity identity, bool resume)
    {
        Directory.CreateDirectory(directory);
        var identityPath = Path.Combine(directory, "experiment.json");
        var runsPath = Path.Combine(directory, "runs.jsonl");
        if (!File.Exists(identityPath))
        {
            if (File.Exists(runsPath))
            {
                throw new InvalidOperationException(
                    $"{directory} holds results without a session identity; refusing to append. Choose a new output directory.");
            }

            File.WriteAllText(identityPath, JsonSerializer.Serialize(identity, Canonical.JsonIndented));
            return new RunStore(directory, identity, new Dictionary<string, RunRecord>(), Array.Empty<string>(), 0, 0, false);
        }

        var stored = JsonSerializer.Deserialize<ExperimentIdentity>(File.ReadAllText(identityPath), Canonical.Json)
            ?? throw new InvalidOperationException($"{identityPath} is not a session identity.");
        if (!resume)
        {
            throw new InvalidOperationException(
                $"{directory} already holds session '{stored.ExperimentId}'. Pass --resume to continue it, or choose a new output directory; results are never overwritten.");
        }

        if (!identity.Resumes(stored))
        {
            throw new InvalidOperationException(
                "Resume refused: the stored session differs in " + string.Join(", ", Differences(stored, identity)) +
                ". A changed definition, case set, provider or model is a new experiment.");
        }

        var completed = new Dictionary<string, RunRecord>(StringComparer.Ordinal);
        foreach (var record in ReadRuns(runsPath))
        {
            completed[record.RunId] = record; // last record wins
        }

        var open = new HashSet<string>(StringComparer.Ordinal);
        var journal = Path.Combine(directory, "journal.jsonl");
        if (File.Exists(journal))
        {
            foreach (var line in File.ReadLines(journal).Where(l => l.Length > 0))
            {
                var entry = JsonSerializer.Deserialize<JournalEntry>(line, Canonical.Json);
                if (entry is null)
                {
                    continue;
                }

                if (entry.Event == "started")
                {
                    open.Add(entry.RunId);
                }
                else
                {
                    open.Remove(entry.RunId);
                }
            }
        }

        var interrupted = open.OrderBy(id => id, StringComparer.Ordinal).ToList();
        var store = new RunStore(directory, stored with { CodeCommit = identity.CodeCommit }, completed, interrupted,
            0, 0, true);
        foreach (var runId in interrupted)
        {
            // The interruption becomes part of the record: it is not rewritten into a clean history.
            store.Append(store.JournalPath, new JournalEntry("interrupted", runId, DateTimeOffset.UtcNow));
            completed.Remove(runId);
        }

        var calls = ReadCalls(Path.Combine(directory, "calls.jsonl")).Where(c => c.Call.Error != LlmErrors.BudgetExhausted).ToList();
        return new RunStore(directory, store.Identity, completed, interrupted, calls.Count,
            calls.Sum(c => (long)(c.Call.InputTokens ?? c.Call.EstimatedInputTokens) + (c.Call.OutputTokens ?? 0)), true);
    }

    private static IEnumerable<string> Differences(ExperimentIdentity stored, ExperimentIdentity now)
    {
        if (stored.ExperimentId != now.ExperimentId) yield return "experiment id";
        if (stored.DefinitionHash != now.DefinitionHash) yield return "experiment definition";
        if (stored.CasesHash != now.CasesHash) yield return "case set";
        if (stored.ProviderMode != now.ProviderMode) yield return "provider mode";
        if (stored.Model != now.Model) yield return "model";
    }

    public void Started(string runId) => Append(JournalPath, new JournalEntry("started", runId, DateTimeOffset.UtcNow));

    public void Finished(RunRecord record, IReadOnlyList<CallRecord> calls)
    {
        foreach (var call in calls)
        {
            Append(CallsPath, new RunCall(record.RunId, call));
        }

        Append(RunsPath, record);
        Append(JournalPath, new JournalEntry("finished", record.RunId, DateTimeOffset.UtcNow));
    }

    private void Append(string path, object value)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream);
        writer.WriteLine(JsonSerializer.Serialize(value, value.GetType(), Canonical.Json));
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    /// <summary>All stored run records in file order (history included).</summary>
    public static IReadOnlyList<RunRecord> ReadRuns(string path) => !File.Exists(path)
        ? Array.Empty<RunRecord>()
        : File.ReadLines(path).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<RunRecord>(l, Canonical.Json)!).ToList();

    /// <summary>The effective records of a session: the last one per run id, in stable order.</summary>
    public static IReadOnlyList<RunRecord> ReadEffectiveRuns(string path) => ReadRuns(path)
        .GroupBy(r => r.RunId, StringComparer.Ordinal).Select(g => g.Last())
        .OrderBy(r => r.CaseId, StringComparer.Ordinal).ThenBy(r => r.Method, StringComparer.Ordinal).ThenBy(r => r.Repetition).ToList();

    public static IReadOnlyList<RunCall> ReadCalls(string path) => !File.Exists(path)
        ? Array.Empty<RunCall>()
        : File.ReadLines(path).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<RunCall>(l, Canonical.Json)!).ToList();

    private sealed record JournalEntry(string Event, string RunId, DateTimeOffset At);
}

/// <summary>What one scenario × arm would send, computed without any provider call.</summary>
/// <param name="CaseId">Case id.</param>
/// <param name="Method">Arm.</param>
/// <param name="Candidates">Candidates the selector produces.</param>
/// <param name="ReadyTasks">Analysis tasks whose context fits the budget (one detection call each).</param>
/// <param name="ContextLimitTasks">Tasks that do not fit and would be reported as CONTEXT_LIMIT without a call.</param>
/// <param name="DetectionInputTokens">Estimated input tokens of all detection calls (first attempts).</param>
/// <param name="MaxCallInputTokens">Largest single estimated detection input.</param>
/// <param name="MandatoryGroups">Decision groups that exist before any analysis (one decision call each).</param>
/// <param name="MinCalls">Calls if every analysis answers "no conflict" and nothing is retried.</param>
/// <param name="MaxCalls">Upper bound: every ready task yields a semantic group, and every call uses all its retries.</param>
/// <param name="MaxTokens">Upper bound on tokens for <paramref name="MaxCalls"/>; see <see cref="ExperimentPlan.Basis"/>.</param>
public sealed record RunPlan(
    string CaseId, string Method, int Candidates, int ReadyTasks, int ContextLimitTasks, long DetectionInputTokens,
    int MaxCallInputTokens, int MandatoryGroups, int MinCalls, int MaxCalls, long MaxTokens);

/// <summary>The offline plan of an experiment: what it would cost at most, before anything is sent.</summary>
public sealed record ExperimentPlan(
    string ExperimentId,
    string DefinitionHash,
    int Cases,
    IReadOnlyList<string> Methods,
    int Repetitions,
    int PlannedRuns,
    int RunsWithCalls,
    long MinCalls,
    long MaxCalls,
    long DetectionInputTokens,
    long MaxTokens,
    LlmBudget PerRunBudget,
    LlmBudget? ExperimentBudget,
    bool? FitsExperimentBudget,
    IReadOnlyList<string> RunsExceedingPerRunBudget,
    string Basis,
    IReadOnlyList<RunPlan> Runs);

/// <summary>Builds an <see cref="ExperimentPlan"/> by running freeze, selection and context building only.</summary>
public static class ExperimentPlanner
{
    public const string Basis =
        "Detection inputs are the token estimates of the built contexts (characters / 4) including the fixed reserve for " +
        "instructions, lexicon and schema, so an actual request can be estimated lower. Decision calls are not built " +
        "in a dry run; each is bounded by the scoped context cap. Output is bounded by the response cap of each call. " +
        "Upper bounds assume one semantic group per ready task and full use of retries. Estimates are not provider counts. " +
        "Optimization arms: a pack is one call with the output cap once per task; every task may be asked again alone " +
        "(retries), the adaptive arm may add retrieval turns up to its turn limit, each bounded by the scoped cap; " +
        "the discovery stage adds up to its call limit with retries, and refinement up to its limit. " +
        "The discovery stage itself is not run in a plan, so tasks it would add are not in the figures.";

    public static ExperimentPlan Plan(ExperimentConfig config, IReadOnlyList<CaseDefinition> cases)
    {
        var options = config.Options;
        var attemptsDetect = 1 + options.Analyzer.MaxRetries;
        var attemptsDecide = 1 + options.Reconciler.MaxRetries;
        var runs = new List<RunPlan>();
        foreach (var definition in cases.OrderBy(c => c.Case.Id, StringComparer.Ordinal))
        {
            foreach (var method in config.Methods)
            {
                var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
                var context = options.Context with { Requirements = definition.Case.Requirements, Checks = definition.Case.Checks };
                var mandatory = GroupBuilder.Build(frozen, Array.Empty<Finding>()).Count(g => g.IsMandatory);
                if (SelectionMethods.IsV2(method))
                {
                    runs.Add(PlanOptimizationArm(definition, method, frozen, options, context, mandatory, attemptsDecide));
                    continue;
                }

                var selection = NativeSelector.Select(frozen, method, options.Selection);
                var tasks = new ContextBuilder(frozen, selection, context).BuildAll();
                var ready = tasks.Where(t => t.Status == ContextStatus.Ready).ToList();
                long detect = ready.Sum(t => (long)t.EstimatedInputTokens);
                var decisionsMax = mandatory + ready.Count;
                var maxCalls = ready.Count * attemptsDetect + decisionsMax * attemptsDecide;
                var maxTokens = (detect + (long)ready.Count * options.Analyzer.MaxOutputTokens) * attemptsDetect +
                                (long)decisionsMax * attemptsDecide * (options.Context.MaxScopedInputTokens + options.Reconciler.MaxOutputTokens);
                runs.Add(new RunPlan(definition.Case.Id, method, selection.Candidates.Count, ready.Count, tasks.Count - ready.Count, detect,
                    ready.Select(t => t.EstimatedInputTokens).DefaultIfEmpty(0).Max(), mandatory, ready.Count + mandatory, maxCalls, maxTokens));
            }
        }

        var repetitions = config.Repetitions;
        var planned = cases.Count * (config.Methods.Count + (config.IncludeDeterministicBaseline ? 1 : 0)) * repetitions;
        var maxCallsTotal = runs.Sum(r => (long)r.MaxCalls) * repetitions;
        var maxTokensTotal = runs.Sum(r => r.MaxTokens) * repetitions;
        return new ExperimentPlan(
            config.ExperimentId, config.DefinitionHash, cases.Count, config.Methods, repetitions, planned, runs.Count * repetitions,
            runs.Sum(r => (long)r.MinCalls) * repetitions, maxCallsTotal, runs.Sum(r => r.DetectionInputTokens) * repetitions, maxTokensTotal,
            options.Budget, config.ExperimentBudget,
            config.ExperimentBudget is null ? null : maxCallsTotal <= config.ExperimentBudget.MaxCalls && maxTokensTotal <= config.ExperimentBudget.MaxTotalTokens,
            runs.Where(r => r.MaxCalls > options.Budget.MaxCalls || r.MaxTokens > options.Budget.MaxTotalTokens)
                .Select(r => $"{r.CaseId}/{r.Method}").ToList(),
            Basis, runs);
    }
    /// <summary>
    /// The plan of one run of an optimization arm. Upper bounds, in calls: the packs; every ready
    /// task once more per retry; in the adaptive arm the further turns a task may take; the
    /// discovery and refinement calls; and the decisions.
    /// </summary>
    private static RunPlan PlanOptimizationArm(
        CaseDefinition definition, string method, Freezing.FrozenMerge frozen, Pipeline.PipelineOptions options, ContextPolicy context,
        int mandatory, int attemptsDecide)
    {
        var settings = options.Optimization;
        var selection = SelectionMethods.UsesHybridSelector(method)
            ? HybridSelector.Select(frozen, method, options.Selection, settings.Hybrid)
            : NativeSelector.Select(frozen, method, options.Selection);
        var adaptive = method == SelectionMethods.OperationGuidedAdaptive;
        var builder = new CompactContextBuilder(frozen, selection, context, settings.EventView, adaptive ? settings.Retrieval : null);
        var tasks = builder.BuildAll();
        var packs = builder.PackAll(tasks, settings.PackingFor(method), settings.MaxTasksPerPack);
        var ready = tasks.Where(t => t.Status == ContextStatus.Ready).ToList();
        var cap = options.Analyzer.MaxOutputTokens;
        var scoped = context.MaxScopedInputTokens;

        long detect = packs.Sum(p => (long)p.EstimatedInputTokens);
        long maxTokens = detect + (long)ready.Count * cap;
        var maxCalls = packs.Count;

        // Retries: each task alone, with its own payload.
        maxCalls += ready.Count * options.Analyzer.MaxRetries;
        maxTokens += options.Analyzer.MaxRetries * ready.Sum(t => (long)t.EstimatedInputTokens + cap);

        if (adaptive)
        {
            var turns = Math.Min(settings.Retrieval.MaxRounds, Math.Max(0, settings.Retrieval.MaxTurns - 1));
            maxCalls += ready.Count * turns;
            maxTokens += (long)ready.Count * Math.Min((long)turns * (builder.Limit + cap), settings.Retrieval.MaxCumulativeInputTokens + (long)turns * cap);
        }

        if (settings.UsesDiscovery(method))
        {
            var calls = settings.MaxDiscoveryCalls * (1 + options.Analyzer.MaxRetries);
            maxCalls += calls;
            maxTokens += (long)calls * (scoped + cap);
        }

        if (settings.Refinement.Enabled)
        {
            maxCalls += settings.Refinement.MaxRefinements;
            maxTokens += (long)settings.Refinement.MaxRefinements * (scoped + cap);
        }

        var decisionsMax = mandatory + ready.Count;
        maxCalls += decisionsMax * attemptsDecide;
        maxTokens += (long)decisionsMax * attemptsDecide * (scoped + options.Reconciler.MaxOutputTokens);
        return new RunPlan(definition.Case.Id, method, selection.Candidates.Count, ready.Count, tasks.Count - ready.Count, detect,
            packs.Select(p => p.EstimatedInputTokens).DefaultIfEmpty(0).Max(), mandatory,
            (ready.Count == 0 ? 0 : packs.Count) + mandatory, maxCalls, maxTokens);
    }
}

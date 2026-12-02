using System.Text.Json;
using System.Text.Json.Nodes;
using ModelSync.Research.Context;

namespace ModelSync.Research.Analysis;

/// <summary>The stage a provider call belongs to. A retry is the same phase with a higher attempt number.</summary>
public static class CallPhases
{
    public const string Discovery = "DISCOVERY";
    public const string Analysis = "ANALYSIS";
    public const string Refinement = "REFINEMENT";
    public const string Retrieval = "RETRIEVAL";
    public const string Resolution = "RESOLUTION";

    public static string Of(string purpose) => purpose switch
    {
        LlmPurposes.Analysis => Analysis,
        LlmPurposes.MandatoryDecision or LlmPurposes.SemanticDecision => Resolution,
        LlmPurposes.Discovery => Discovery,
        LlmPurposes.Refinement => Refinement,
        LlmPurposes.Retrieval => Retrieval,
        _ => purpose.ToUpperInvariant()
    };
}

/// <summary>
/// Where the estimated input of one request goes. These are estimates by the stated method, not
/// billed counts: the provider's own figures are recorded separately and are never derived from
/// these. The components add up to the request's estimated input exactly; what cannot be
/// attributed (JSON punctuation, envelope fields) is <see cref="Envelope"/>.
/// </summary>
/// <param name="Instructions">The prompt template.</param>
/// <param name="Schema">The response schema.</param>
/// <param name="Lexicon">The conflict lexicon.</param>
/// <param name="ModelFragments">Model elements and edges: the unchanged context around the changes.</param>
/// <param name="ChangeEvidence">Operations, state differences or change bundles of both branches.</param>
/// <param name="PlanContext">Findings and plans shown to the decider, native conflicts of a decision group.</param>
/// <param name="Requirements">Requirements shared with every arm.</param>
/// <param name="Retrieval">Context fetched on request in a later turn.</param>
/// <param name="Envelope">Everything else.</param>
public sealed record InputComponents(
    int Instructions, int Schema, int Lexicon, int ModelFragments, int ChangeEvidence, int PlanContext, int Requirements, int Retrieval, int Envelope)
{
    public const string Method = "characters/4 per part (TokenEstimator); not a provider count";

    public int Total => Instructions + Schema + Lexicon + ModelFragments + ChangeEvidence + PlanContext + Requirements + Retrieval + Envelope;

    public static InputComponents Sum(IEnumerable<InputComponents?> parts)
    {
        var list = parts.Where(p => p is not null).Select(p => p!).ToList();
        return new InputComponents(list.Sum(p => p.Instructions), list.Sum(p => p.Schema), list.Sum(p => p.Lexicon), list.Sum(p => p.ModelFragments),
            list.Sum(p => p.ChangeEvidence), list.Sum(p => p.PlanContext), list.Sum(p => p.Requirements), list.Sum(p => p.Retrieval), list.Sum(p => p.Envelope));
    }
}

/// <summary>Attributes the estimated input of a request to its parts by reading the request itself.</summary>
public static class CallAccounting
{
    private static readonly Dictionary<string, string> KeyToComponent = new(StringComparer.Ordinal)
    {
        ["elements"] = "model", ["edges"] = "model", ["facts"] = "model", ["paths"] = "model", ["externalReferences"] = "model",
        ["leftOperations"] = "evidence", ["rightOperations"] = "evidence", ["leftChanges"] = "evidence", ["rightChanges"] = "evidence",
        ["leftBundles"] = "evidence", ["rightBundles"] = "evidence", ["inventory"] = "evidence", ["tasks"] = "evidence",
        ["left"] = "evidence", ["right"] = "evidence", // protocol 2: the change tables of both branches
        ["plans"] = "plans", ["findings"] = "plans", ["nativeConflicts"] = "plans", ["nativeHints"] = "plans", ["planEffects"] = "plans",
        ["requirements"] = "requirements",
        ["retrieved"] = "retrieval"
    };

    public static InputComponents Components(LlmRequest request)
    {
        var instructions = TokenEstimator.Estimate(request.SystemPrompt);
        var schema = TokenEstimator.Estimate(request.SchemaJson);
        int lexicon = 0, model = 0, evidence = 0, plans = 0, requirements = 0, retrieval = 0;
        var data = 0;
        foreach (var message in request.DataMessages)
        {
            data += TokenEstimator.Estimate(message);
            JsonObject? node;
            try
            {
                node = JsonNode.Parse(message) as JsonObject;
            }
            catch (JsonException)
            {
                continue; // not JSON: stays in the envelope
            }

            if (node is null)
            {
                continue;
            }

            if (node.ContainsKey("lexiconId"))
            {
                lexicon += TokenEstimator.Estimate(message);
                continue;
            }

            foreach (var (key, value) in node)
            {
                if (value is null || !KeyToComponent.TryGetValue(key, out var component))
                {
                    continue;
                }

                var size = TokenEstimator.Estimate(Canonical.SerializeNode(value));
                switch (component)
                {
                    case "model": model += size; break;
                    case "evidence": evidence += size; break;
                    case "plans": plans += size; break;
                    case "requirements": requirements += size; break;
                    case "retrieval": retrieval += size; break;
                }
            }
        }

        var attributed = lexicon + model + evidence + plans + requirements + retrieval;
        return new InputComponents(instructions, schema, lexicon, model, evidence, plans, requirements, retrieval, Math.Max(0, data - attributed));
    }
}

/// <summary>Calls and tokens of one phase of a run.</summary>
/// <param name="ReportedInputTokens">Provider-reported; null when no call of the phase reported any (never zero for unknown).</param>
/// <param name="CachedInputTokens">Part of the reported input that was served from the provider's cache — included in it, not added to it.</param>
public sealed record PhaseAccounting(
    string Phase, int Calls, int Retries, int Failed, int NotSentForBudget, long EstimatedInputTokens,
    long? ReportedInputTokens, long? ReportedOutputTokens, long? ReasoningTokens, long? CachedInputTokens, long LatencyMs);

/// <summary>
/// What a run sent, by phase and by part of the request, and how much of it was repetition.
/// Estimates and provider figures are kept apart throughout.
/// </summary>
/// <param name="EvidenceServed">Evidence ids placed into tasks that were sent, counted once per task they appear in.</param>
/// <param name="UniqueEvidenceServed">The same, each id once.</param>
/// <param name="CandidatePairs">Cross-branch pairs the selector joined (its fan-out), before tasks were formed.</param>
/// <param name="TasksSelected">Analysis tasks the selector produced.</param>
/// <param name="TasksInBudget">Tasks whose context fit the budget.</param>
/// <param name="TasksServed">Tasks the analyst answered (with findings, without, or INSUFFICIENT_CONTEXT).</param>
/// <param name="TaskSizes">Estimated input of the tasks in budget: smallest, median, largest.</param>
public sealed record RunAccounting(
    string EstimateMethod,
    IReadOnlyList<PhaseAccounting> Phases,
    InputComponents EstimatedComponents,
    int EvidenceServed, int UniqueEvidenceServed, int CandidatePairs,
    int TasksSelected, int TasksInBudget, int TasksServed,
    IReadOnlyList<int> TaskSizes)
{
    public static RunAccounting Of(
        IReadOnlyList<CallRecord> calls, IReadOnlyList<ContextTask> tasks, IReadOnlyCollection<string> servedTaskIds, int candidatePairs)
    {
        static long? Reported(IEnumerable<CallRecord> group, Func<CallRecord, int?> pick)
        {
            var values = group.Select(pick).Where(v => v is not null).Select(v => (long)v!.Value).ToList();
            return values.Count == 0 ? null : values.Sum();
        }

        var phases = calls.GroupBy(c => c.Phase ?? CallPhases.Of(c.Purpose)).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new PhaseAccounting(g.Key, g.Count(), g.Count(c => c.Attempt > 1),
                g.Count(c => c.Error is not null && c.Error != LlmErrors.BudgetExhausted), g.Count(c => c.Error == LlmErrors.BudgetExhausted),
                g.Where(c => c.Error != LlmErrors.BudgetExhausted).Sum(c => (long)c.EstimatedInputTokens),
                Reported(g, c => c.InputTokens), Reported(g, c => c.OutputTokens), Reported(g, c => c.ReasoningTokens), Reported(g, c => c.CachedInputTokens),
                g.Sum(c => c.LatencyMs))).ToList();

        var sent = tasks.Where(t => t.Status == ContextStatus.Ready && servedTaskIds.Contains(t.CandidateId)).ToList();
        var evidence = sent.SelectMany(t => t.LeftEvidenceIds.Concat(t.RightEvidenceIds)).ToList();
        var sizes = tasks.Where(t => t.Status == ContextStatus.Ready).Select(t => t.EstimatedInputTokens).OrderBy(s => s).ToList();
        return new RunAccounting(InputComponents.Method, phases,
            InputComponents.Sum(calls.Where(c => c.Error != LlmErrors.BudgetExhausted).Select(c => c.EstimatedComponents)),
            evidence.Count, evidence.Distinct(StringComparer.Ordinal).Count(), candidatePairs,
            tasks.Count, tasks.Count(t => t.Status == ContextStatus.Ready), sent.Count,
            sizes.Count == 0 ? Array.Empty<int>() : new[] { sizes[0], sizes[sizes.Count / 2], sizes[^1] });
    }
}

/// <summary>
/// Writes every request exactly as it is sent to a local directory — one file per request hash.
/// Off unless a directory is given. A request holds prompts, the lexicon and model content, but
/// never a credential: providers add those themselves and nothing here sees them. The files are
/// for local inspection; they are not result artifacts and must not be published when the model
/// content is not free to share.
/// </summary>
public sealed class RequestCaptureProvider : ILlmProvider
{
    private readonly ILlmProvider _inner;
    private readonly string _directory;

    public RequestCaptureProvider(ILlmProvider inner, string directory)
    {
        _inner = inner;
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    public string Mode => _inner.Mode;
    public string? Model => _inner.Model;
    public string? Effort => _inner.Effort;

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_directory, $"{request.Purpose}-{request.RequestHash}.json");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                purpose = request.Purpose,
                requestHash = request.RequestHash,
                maxOutputTokens = request.MaxOutputTokens,
                schemaName = request.SchemaName,
                system = request.SystemPrompt,
                data = request.DataMessages,
                schema = request.SchemaJson
            }, Canonical.JsonIndented));
        }

        return _inner.CompleteAsync(request, cancellationToken);
    }
}

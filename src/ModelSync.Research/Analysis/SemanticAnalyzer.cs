using System.Text.Json;
using System.Text.Json.Nodes;
using ModelSync.Research.Context;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Analysis;

/// <summary>
/// Outcome class of analysing one candidate. The classes are deliberately
/// distinct: only <see cref="Analyzed"/> with zero findings means
/// "no conflict identified"; everything else is either an explicit
/// "could not tell" or a technical failure and is never read as safety.
/// </summary>
public enum AnalysisStatus
{
    /// <summary>The analyst answered. Zero findings = NO_CONFLICT for this candidate.</summary>
    Analyzed,
    /// <summary>The analyst declared the supplied evidence insufficient.</summary>
    InsufficientContext,
    /// <summary>The context did not fit the budget; no call was made.</summary>
    ContextLimit,
    /// <summary>The response was not valid JSON or violated the response schema.</summary>
    InvalidResponse,
    /// <summary>The response cited ids that were not supplied, an unknown category, or no cross-branch evidence.</summary>
    InvalidEvidence,
    /// <summary>The provider failed (network, server, missing recording).</summary>
    ProviderError,
    /// <summary>The provider did not answer in time.</summary>
    Timeout,
    /// <summary>The model declined to answer.</summary>
    Refusal,
    /// <summary>The scenario budget was exhausted before this candidate.</summary>
    BudgetExhausted
}

/// <summary>
/// A validated finding. Evidence is normalized to native operation aliases:
/// for state-based arms the cited state differences are mapped back (host
/// side) to the operations whose effect they show, so grouping, planning and
/// scoring work identically for every arm.
/// </summary>
/// <param name="Id">Stable id derived from the evidence.</param>
/// <param name="CandidateId">The candidate that produced the finding.</param>
/// <param name="Kind">SYNTACTIC, SEMANTIC or UNKNOWN (the analyst's label — the host alone decides what is mandatory).</param>
/// <param name="LexiconType">A lexicon entry id or UNKNOWN.</param>
/// <param name="LeftOperationIds">Normalized left operation aliases.</param>
/// <param name="RightOperationIds">Normalized right operation aliases.</param>
/// <param name="ElementIds">Cited element ids.</param>
/// <param name="Rationale">The analyst's rationale (untrusted text; logged, never executed).</param>
/// <param name="CitedLeftIds">Left evidence ids exactly as cited.</param>
/// <param name="CitedRightIds">Right evidence ids exactly as cited.</param>
public sealed record Finding(
    string Id,
    string CandidateId,
    string Kind,
    string LexiconType,
    IReadOnlyList<string> LeftOperationIds,
    IReadOnlyList<string> RightOperationIds,
    IReadOnlyList<string> ElementIds,
    string Rationale,
    IReadOnlyList<string> CitedLeftIds,
    IReadOnlyList<string> CitedRightIds)
{
    /// <summary>The analysis protocol that produced the finding; null for the first-study protocol.</summary>
    public string? Protocol { get; init; }

    /// <summary>Ids the analyst gave as explanation only (protocol 2). Never part of the conflicting evidence.</summary>
    public IReadOnlyList<string> SupportingIds { get; init; } = Array.Empty<string>();

    /// <summary>Ids the analyst could not place (protocol 2). Recorded, never silently added or dropped.</summary>
    public IReadOnlyList<string> UncertainIds { get; init; } = Array.Empty<string>();

    /// <summary>The operations behind <see cref="UncertainIds"/> that are not conflicting evidence.</summary>
    public IReadOnlyList<string> UncertainOperationIds { get; init; } = Array.Empty<string>();

    /// <summary>True when the analyst cited a whole bundle instead of single effects: the evidence is then inferred, not pinpointed.</summary>
    public bool WholeBundleCited { get; init; }

    /// <summary>The outcome of the optional refinement pass; null when the finding was not refined.</summary>
    public FindingRefinement? Refinement { get; init; }
}

/// <summary>The result of analysing one candidate.</summary>
public sealed record AnalysisOutcome(
    string CandidateId,
    AnalysisStatus Status,
    IReadOnlyList<Finding> Findings,
    string? Detail,
    int Attempts)
{
    /// <summary>The request the task was first sent in (protocol 2).</summary>
    public string? PackId { get; init; }

    /// <summary>The retrieval rounds of the adaptive arm, in order; null when the task never asked for context.</summary>
    public IReadOnlyList<Context.RetrievalRound>? Retrieval { get; init; }

    /// <summary>Analysis turns the task took, when it went through retrieval.</summary>
    public int? Turns { get; init; }

    /// <summary>True only for an accepted answer without findings.</summary>
    public bool IsNoConflict => Status == AnalysisStatus.Analyzed && Findings.Count == 0;
}

/// <summary>Analyzer settings shared by all arms of a comparison.</summary>
public sealed record AnalyzerOptions(int MaxOutputTokens = 1024, int MaxRetries = 1);

/// <summary>
/// Implements the contract's <c>analyze(payload)</c> (stage 1 — detection and
/// classification). For each context task it sends the versioned analysis
/// prompt, the lexicon and the immutable payload to the provider, then
/// validates the answer twice: structurally against the response schema and
/// semantically against the evidence that was actually supplied.
///
/// Host checks (all fail closed):
/// <list type="bullet">
/// <item>the candidate id must match;</item>
/// <item>every cited operation/change id must be in the payload and on the stated branch;</item>
/// <item>every cited element id must be defined in the payload;</item>
/// <item>the lexicon type must be a known entry or UNKNOWN;</item>
/// <item>a finding must cite evidence from both branches.</item>
/// </list>
/// A malformed or invalid answer may be retried a bounded number of times;
/// each attempt is recorded and counted against the budget.
/// </summary>
public sealed class SemanticAnalyzer
{
    private readonly CallLedger _ledger;
    private readonly Lexicon _lexicon;
    private readonly AnalyzerOptions _options;
    private readonly JsonNode _schema;

    public SemanticAnalyzer(CallLedger ledger, Lexicon? lexicon = null, AnalyzerOptions? options = null)
    {
        _ledger = ledger;
        _lexicon = lexicon ?? Lexicon.Default();
        _options = options ?? new AnalyzerOptions();
        _schema = JsonNode.Parse(ResearchContracts.Read(ResearchContracts.AnalysisSchema))!;
    }

    /// <summary>The lexicon in use.</summary>
    public Lexicon Lexicon => _lexicon;

    /// <summary>Analyses one context task.</summary>
    public async Task<AnalysisOutcome> AnalyzeAsync(ContextTask task, SelectionResult selection, CancellationToken cancellationToken = default)
    {
        if (task.Status == ContextStatus.ContextLimit)
        {
            return new AnalysisOutcome(task.CandidateId, AnalysisStatus.ContextLimit, Array.Empty<Finding>(),
                $"Estimated {task.EstimatedInputTokens} input tokens exceed the budget for method {task.Method}.", 0);
        }

        var request = new LlmRequest(
            LlmPurposes.Analysis,
            ResearchContracts.Read(ResearchContracts.AnalysisPrompt),
            new[] { _lexicon.Json, task.PayloadJson },
            ResearchContracts.AnalysisSchema,
            ResearchContracts.Read(ResearchContracts.AnalysisSchema),
            _options.MaxOutputTokens);

        AnalysisOutcome outcome = null!;
        for (var attempt = 1; attempt <= 1 + _options.MaxRetries; attempt++)
        {
            var response = await _ledger.CallAsync(request, task.CandidateId, attempt, cancellationToken).ConfigureAwait(false);
            outcome = Interpret(task, selection, response, attempt);

            // Only malformed or evidence-invalid answers are worth a retry;
            // budget, refusal and transport failures are returned as they are.
            if (outcome.Status is not (AnalysisStatus.InvalidResponse or AnalysisStatus.InvalidEvidence))
            {
                break;
            }
        }

        return outcome;
    }

    private AnalysisOutcome Interpret(ContextTask task, SelectionResult selection, LlmResponse response, int attempt)
    {
        AnalysisOutcome Fail(AnalysisStatus status, string? detail) =>
            new(task.CandidateId, status, Array.Empty<Finding>(), detail, attempt);

        if (!response.IsSuccess)
        {
            return response.Error switch
            {
                LlmErrors.Timeout => Fail(AnalysisStatus.Timeout, response.ErrorDetail),
                LlmErrors.Refusal => Fail(AnalysisStatus.Refusal, response.ErrorDetail),
                LlmErrors.BudgetExhausted => Fail(AnalysisStatus.BudgetExhausted, response.ErrorDetail),
                LlmErrors.Truncated => Fail(AnalysisStatus.InvalidResponse, response.ErrorDetail),
                _ => Fail(AnalysisStatus.ProviderError, $"{response.Error}: {response.ErrorDetail}")
            };
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(response.RawContent!);
        }
        catch (JsonException ex)
        {
            return Fail(AnalysisStatus.InvalidResponse, $"Malformed JSON: {ex.Message}");
        }

        var violations = JsonSchemaLite.Validate(node, _schema);
        if (violations.Count > 0)
        {
            return Fail(AnalysisStatus.InvalidResponse, string.Join("; ", violations));
        }

        var answer = node!.AsObject();
        if (answer["candidateId"]!.GetValue<string>() != task.CandidateId)
        {
            return Fail(AnalysisStatus.InvalidEvidence, "The response names a different candidate.");
        }

        var status = answer["status"]!.GetValue<string>();
        var reported = answer["findings"]!.AsArray();
        if (status == "INSUFFICIENT_CONTEXT")
        {
            return Fail(AnalysisStatus.InsufficientContext,
                reported.Count > 0 ? "Findings reported together with INSUFFICIENT_CONTEXT were ignored." : null);
        }

        var left = task.LeftEvidenceIds.ToHashSet(StringComparer.Ordinal);
        var right = task.RightEvidenceIds.ToHashSet(StringComparer.Ordinal);
        var elements = task.ElementIds.ToHashSet(StringComparer.Ordinal);
        var findings = new List<Finding>();

        foreach (var item in reported)
        {
            var finding = item!.AsObject();
            var citedLeft = Strings(finding["leftOperationIds"]);
            var citedRight = Strings(finding["rightOperationIds"]);
            var citedElements = Strings(finding["elementIds"]);
            var type = finding["lexiconType"]!.GetValue<string>();

            if (citedLeft.Count == 0 || citedRight.Count == 0)
            {
                return Fail(AnalysisStatus.InvalidEvidence, "A finding lacks cross-branch evidence.");
            }

            var unknown = citedLeft.Where(id => !left.Contains(id))
                .Concat(citedRight.Where(id => !right.Contains(id)))
                .Concat(citedElements.Where(id => !elements.Contains(id))).ToList();
            if (unknown.Count > 0)
            {
                return Fail(AnalysisStatus.InvalidEvidence, $"Cited ids were not supplied: {string.Join(", ", unknown)}");
            }

            if (!_lexicon.IsKnownType(type))
            {
                return Fail(AnalysisStatus.InvalidEvidence, $"Unknown lexicon type '{type}'.");
            }

            // Normalize cited evidence to native operation aliases.
            var leftOps = Normalize(citedLeft, selection);
            var rightOps = Normalize(citedRight, selection);
            findings.Add(new Finding(
                Id: "f-" + Canonical.ShortHash(new object[] { task.CandidateId, leftOps, rightOps, type }, 12),
                CandidateId: task.CandidateId,
                Kind: finding["kind"]!.GetValue<string>(),
                LexiconType: type,
                LeftOperationIds: leftOps,
                RightOperationIds: rightOps,
                ElementIds: citedElements.OrderBy(x => x, StringComparer.Ordinal).ToList(),
                Rationale: finding["rationale"]!.GetValue<string>(),
                CitedLeftIds: citedLeft,
                CitedRightIds: citedRight));
        }

        return new AnalysisOutcome(task.CandidateId, AnalysisStatus.Analyzed, findings, null, attempt);
    }

    private static List<string> Normalize(IEnumerable<string> unitIds, SelectionResult selection) =>
        unitIds.SelectMany(id => selection.Unit(id).SourceOperationIds)
            .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(x => x!.GetValue<string>()).ToList() : new List<string>();
}

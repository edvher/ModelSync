using System.Text.Json;
using System.Text.Json.Nodes;
using ModelSync.Research.Context;
using ModelSync.Research.Freezing;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Analysis;

/// <summary>What the optional evidence refinement did to a finding (spec v3 §B2).</summary>
/// <param name="Status">NARROWED, UNCHANGED or FAILED (the finding is then exactly as first reported).</param>
/// <param name="FirstPassLeftOperationIds">The left operations of the first pass.</param>
/// <param name="FirstPassRightOperationIds">The right operations of the first pass.</param>
/// <param name="Detail">Why a refinement failed.</param>
public sealed record FindingRefinement(
    string Status, IReadOnlyList<string> FirstPassLeftOperationIds, IReadOnlyList<string> FirstPassRightOperationIds, string? Detail);

/// <summary>Options of the optional refinement pass.</summary>
/// <param name="Enabled">Off by default: the pass costs calls and is an ablation.</param>
/// <param name="AboveEffectsPerSide">A finding is refined when a side cites more effects than this, a whole bundle, or uncertain evidence.</param>
/// <param name="MaxRefinements">Refinement calls per run.</param>
public sealed record RefinementOptions(bool Enabled = false, int AboveEffectsPerSide = 4, int MaxRefinements = 4);

/// <summary>
/// Stage 1 of the optimization arms (protocol <c>analysis/2</c>): sends packs of tasks and
/// validates every task of an answer on its own.
///
/// <para>Host checks, all fail closed:</para>
/// <list type="bullet">
/// <item>the answer must be valid JSON and satisfy the response schema;</item>
/// <item>a task that is not returned, or returned twice, has no answer — it is never read as "no conflict";</item>
/// <item><c>conflictingEvidence</c> must name at least one effect of each branch, every id must have been
/// supplied <em>in that task</em> and on the stated branch;</item>
/// <item><c>supportingContext</c> and <c>uncertainEvidence</c> may only name supplied ids; they are recorded
/// and never added to the conflicting evidence;</item>
/// <item>cited elements must be defined in the task, the category must be a lexicon entry or UNKNOWN.</item>
/// </list>
/// <para>Retry policy (bounded, explicit): a pack is sent once. A task without a valid answer is
/// then asked again on its own, at most <see cref="AnalyzerOptions.MaxRetries"/> times. Budget,
/// timeout, refusal and provider failures are returned as they are. Every call is in the ledger.</para>
///
/// <para>Adaptive arm only: a task answered with <c>NEED_CONTEXT</c> enters a bounded,
/// host-mediated loop (<see cref="RetrievalPolicy"/>). The host reads the pinned input, extends
/// the task's context and asks again. A repeated request, a request that yields nothing new, or
/// a spent bound ends the task as INSUFFICIENT_CONTEXT — never as "no conflict", and never by
/// falling back to the full model.</para>
/// </summary>
public sealed class EvidenceAnalyzer
{
    private readonly CallLedger _ledger;
    private readonly Lexicon _lexicon;
    private readonly AnalyzerOptions _options;
    private readonly CompactContextBuilder _builder;
    private readonly SelectionResult _selection;
    private readonly RetrievalPolicy? _retrieval;
    private readonly RefinementOptions _refinement;
    private readonly JsonNode _schema;
    private readonly Dictionary<string, Candidate> _candidates;

    public EvidenceAnalyzer(
        CallLedger ledger, Lexicon lexicon, AnalyzerOptions options, CompactContextBuilder builder, SelectionResult selection,
        RetrievalPolicy? retrieval = null, RefinementOptions? refinement = null)
    {
        _ledger = ledger;
        _lexicon = lexicon;
        _options = options;
        _builder = builder;
        _selection = selection;
        _retrieval = retrieval;
        _refinement = refinement ?? new RefinementOptions();
        _schema = JsonNode.Parse(ResearchContracts.Read(ResearchContracts.AnalysisSchemaV2))!;
        _candidates = selection.Candidates.ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    /// <summary>The tasks as finally analysed: a task extended by retrieval replaces its first version.</summary>
    public IReadOnlyList<ContextTask> FinalTasks { get; private set; } = Array.Empty<ContextTask>();

    /// <summary>Findings removed because an earlier task had already reported the same evidence.</summary>
    public int DuplicateFindings { get; private set; }

    /// <summary>Analyses all tasks; returns one outcome per task, in task order.</summary>
    public async Task<IReadOnlyList<AnalysisOutcome>> AnalyzeAsync(
        IReadOnlyList<ContextTask> tasks, IReadOnlyList<ContextPack> packs, CancellationToken cancellationToken = default)
    {
        var outcomes = new Dictionary<string, AnalysisOutcome>(StringComparer.Ordinal);
        var final = tasks.ToDictionary(t => t.CandidateId, StringComparer.Ordinal);
        foreach (var task in tasks.Where(t => t.Status == ContextStatus.ContextLimit))
        {
            outcomes[task.CandidateId] = new AnalysisOutcome(task.CandidateId, AnalysisStatus.ContextLimit, Array.Empty<Finding>(),
                $"Estimated {task.EstimatedInputTokens} input tokens exceed the budget for method {task.Method}.", 0);
        }

        foreach (var pack in packs)
        {
            var members = pack.TaskIds.Select(id => final[id]).ToList();
            var answers = await SendAsync(LlmPurposes.Analysis, pack.PayloadJson, pack.Id, 1, members, cancellationToken).ConfigureAwait(false);

            foreach (var task in members)
            {
                var answer = answers[task.CandidateId];
                var current = task;
                var attempt = 1;

                // A task without a valid answer is asked again on its own, a bounded number of times.
                while (answer.Outcome.Status is AnalysisStatus.InvalidResponse or AnalysisStatus.InvalidEvidence && attempt <= _options.MaxRetries)
                {
                    attempt++;
                    answer = (await SendAsync(LlmPurposes.Analysis, current.PayloadJson, current.CandidateId, attempt, new[] { current }, cancellationToken)
                        .ConfigureAwait(false))[current.CandidateId];
                }

                if (answer.Request is not null)
                {
                    (answer, current) = await RetrieveAsync(current, answer, attempt, cancellationToken).ConfigureAwait(false);
                }

                final[current.CandidateId] = current;
                outcomes[current.CandidateId] = answer.Outcome with { PackId = pack.Id };
            }
        }

        // Overlapping tasks may report the same evidence twice: the first report stands.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<AnalysisOutcome>();
        foreach (var task in tasks)
        {
            var outcome = outcomes[task.CandidateId];
            var kept = new List<Finding>();
            foreach (var finding in outcome.Findings)
            {
                var key = Canonical.ShortHash(new object[]
                    { finding.Kind, finding.LexiconType, finding.LeftOperationIds, finding.RightOperationIds, finding.ElementIds }, 24);
                if (seen.Add(key))
                {
                    kept.Add(finding);
                }
            }

            var removed = outcome.Findings.Count - kept.Count;
            DuplicateFindings += removed;
            ordered.Add(removed == 0 ? outcome : outcome with
            {
                Findings = kept,
                Detail = $"{removed} finding(s) repeated the evidence of an earlier task and were not kept."
            });
        }

        if (_refinement.Enabled)
        {
            ordered = await RefineAsync(ordered, final, cancellationToken).ConfigureAwait(false);
        }

        FinalTasks = tasks.Select(t => final[t.CandidateId]).ToList();
        return ordered;
    }

    private sealed record Answer(AnalysisOutcome Outcome, RetrievalRequest? Request);

    private async Task<Dictionary<string, Answer>> SendAsync(
        string purpose, string payload, string subject, int attempt, IReadOnlyList<ContextTask> tasks, CancellationToken cancellationToken)
    {
        var request = new LlmRequest(
            purpose,
            ResearchContracts.Read(ResearchContracts.AnalysisPromptV2),
            new[] { _lexicon.Json, payload },
            ResearchContracts.AnalysisSchemaV2,
            ResearchContracts.Read(ResearchContracts.AnalysisSchemaV2),
            _options.MaxOutputTokens * tasks.Count); // the cap is per task; a pack gets it once per task
        var response = await _ledger.CallAsync(request, subject, attempt, cancellationToken).ConfigureAwait(false);
        return Interpret(tasks, response, attempt);
    }

    private Dictionary<string, Answer> Interpret(IReadOnlyList<ContextTask> tasks, LlmResponse response, int attempt)
    {
        Dictionary<string, Answer> All(AnalysisStatus status, string? detail) => tasks.ToDictionary(
            t => t.CandidateId,
            t => new Answer(new AnalysisOutcome(t.CandidateId, status, Array.Empty<Finding>(), detail, attempt), null),
            StringComparer.Ordinal);

        if (!response.IsSuccess)
        {
            return response.Error switch
            {
                LlmErrors.Timeout => All(AnalysisStatus.Timeout, response.ErrorDetail),
                LlmErrors.Refusal => All(AnalysisStatus.Refusal, response.ErrorDetail),
                LlmErrors.BudgetExhausted => All(AnalysisStatus.BudgetExhausted, response.ErrorDetail),
                LlmErrors.Truncated => All(AnalysisStatus.InvalidResponse, response.ErrorDetail),
                _ => All(AnalysisStatus.ProviderError, $"{response.Error}: {response.ErrorDetail}")
            };
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(response.RawContent!);
        }
        catch (JsonException ex)
        {
            return All(AnalysisStatus.InvalidResponse, $"Malformed JSON: {ex.Message}");
        }

        var violations = JsonSchemaLite.Validate(node, _schema);
        if (violations.Count > 0)
        {
            return All(AnalysisStatus.InvalidResponse, string.Join("; ", violations));
        }

        var returned = node!["tasks"]!.AsArray().Select(t => t!.AsObject())
            .GroupBy(t => t["taskId"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var result = new Dictionary<string, Answer>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            Answer Fail(AnalysisStatus status, string? detail) =>
                new(new AnalysisOutcome(task.CandidateId, status, Array.Empty<Finding>(), detail, attempt), null);

            if (!returned.TryGetValue(task.CandidateId, out var entries))
            {
                result[task.CandidateId] = Fail(AnalysisStatus.InvalidResponse, "The response does not answer this task.");
            }
            else if (entries.Count > 1)
            {
                result[task.CandidateId] = Fail(AnalysisStatus.InvalidResponse, "The response answers this task more than once.");
            }
            else
            {
                result[task.CandidateId] = InterpretTask(task, entries[0], attempt);
            }
        }

        return result;
    }

    private Answer InterpretTask(ContextTask task, JsonObject answer, int attempt)
    {
        Answer Fail(AnalysisStatus status, string? detail) =>
            new(new AnalysisOutcome(task.CandidateId, status, Array.Empty<Finding>(), detail, attempt), null);

        var status = answer["status"]!.GetValue<string>();
        var reported = answer["findings"]!.AsArray();
        if (status == "INSUFFICIENT_CONTEXT")
        {
            return Fail(AnalysisStatus.InsufficientContext,
                reported.Count > 0 ? "Findings reported together with INSUFFICIENT_CONTEXT were ignored." : null);
        }

        if (status == "NEED_CONTEXT")
        {
            if (_retrieval is null)
            {
                return Fail(AnalysisStatus.InsufficientContext, "NEED_CONTEXT: context retrieval is not part of this arm.");
            }

            var wanted = answer["contextRequest"] as JsonObject;
            var request = new RetrievalRequest(
                Strings(wanted?["elements"]), Strings(wanted?["neighborsOf"]), Strings(wanted?["historyOf"]),
                wanted?["search"] is JsonValue search ? search.GetValue<string>() : null);
            return new Answer(new AnalysisOutcome(task.CandidateId, AnalysisStatus.InsufficientContext, Array.Empty<Finding>(),
                "NEED_CONTEXT", attempt), request);
        }

        var candidate = _candidates[task.CandidateId];
        var left = Allowed(candidate, task, Branch.Left);
        var right = Allowed(candidate, task, Branch.Right);
        var elements = task.ElementIds.ToHashSet(StringComparer.Ordinal);
        var findings = new List<Finding>();
        foreach (var item in reported)
        {
            var finding = item!.AsObject();
            var citedLeft = Strings(finding["conflictingEvidence"]!["left"]);
            var citedRight = Strings(finding["conflictingEvidence"]!["right"]);
            var supporting = Strings(finding["supportingContext"]);
            var uncertain = Strings(finding["uncertainEvidence"]);
            var citedElements = Strings(finding["elementIds"]);
            var type = finding["lexiconType"]!.GetValue<string>();

            if (citedLeft.Count == 0 || citedRight.Count == 0)
            {
                return Fail(AnalysisStatus.InvalidEvidence, "A finding lacks conflicting evidence from both branches.");
            }

            var wrongBranch = citedLeft.Where(id => !left.ContainsKey(id) && right.ContainsKey(id))
                .Concat(citedRight.Where(id => !right.ContainsKey(id) && left.ContainsKey(id))).ToList();
            if (wrongBranch.Count > 0)
            {
                return Fail(AnalysisStatus.InvalidEvidence, $"Evidence cited on the wrong branch: {string.Join(", ", wrongBranch)}");
            }

            var unknown = citedLeft.Where(id => !left.ContainsKey(id))
                .Concat(citedRight.Where(id => !right.ContainsKey(id)))
                .Concat(supporting.Concat(uncertain).Where(id => !left.ContainsKey(id) && !right.ContainsKey(id) && !elements.Contains(id)))
                .Concat(citedElements.Where(id => !elements.Contains(id))).Distinct(StringComparer.Ordinal).ToList();
            if (unknown.Count > 0)
            {
                return Fail(AnalysisStatus.InvalidEvidence, $"Cited ids were not supplied in this task: {string.Join(", ", unknown)}");
            }

            if (!_lexicon.IsKnownType(type))
            {
                return Fail(AnalysisStatus.InvalidEvidence, $"Unknown lexicon type '{type}'.");
            }

            // Only the conflicting evidence becomes operations of the finding. A cited bundle
            // stands for all of its effects and is marked as such; supporting and uncertain ids
            // are kept beside the finding and never widen it.
            var leftOps = Normalize(citedLeft.SelectMany(id => left[id]));
            var rightOps = Normalize(citedRight.SelectMany(id => right[id]));
            var uncertainOps = Normalize(uncertain.SelectMany(id => left.TryGetValue(id, out var l) ? l : right.TryGetValue(id, out var r) ? r : new List<string>()))
                .Except(leftOps.Concat(rightOps), StringComparer.Ordinal).ToList();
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
                CitedRightIds: citedRight)
            {
                Protocol = CompactContextBuilder.Protocol,
                SupportingIds = supporting,
                UncertainIds = uncertain,
                UncertainOperationIds = uncertainOps,
                WholeBundleCited = citedLeft.Concat(citedRight).Any(id => _selection.Bundles?.Bundle(id) is not null)
            });
        }

        return new Answer(new AnalysisOutcome(task.CandidateId, AnalysisStatus.Analyzed, findings, null, attempt), null);
    }

    /// <summary>The ids one side of a task may cite, each with the unit ids it stands for.</summary>
    private Dictionary<string, List<string>> Allowed(Candidate candidate, ContextTask task, Branch branch)
    {
        var units = branch == Branch.Left ? task.LeftEvidenceIds : task.RightEvidenceIds;
        var allowed = units.ToDictionary(id => id, id => new List<string> { id }, StringComparer.Ordinal);
        if (_selection.Bundles is { } view)
        {
            foreach (var bundleId in _selection.PresentedIds(candidate, branch))
            {
                allowed[bundleId] = view.Bundle(bundleId)!.Effects.Select(e => e.Id).ToList();
            }
        }

        return allowed;
    }

    private List<string> Normalize(IEnumerable<string> unitIds) => unitIds
        .SelectMany(id => _selection.Unit(id).SourceOperationIds).Distinct(StringComparer.Ordinal)
        .OrderBy(id => id, StringComparer.Ordinal).ToList();

    private async Task<(Answer Answer, ContextTask Task)> RetrieveAsync(
        ContextTask task, Answer answer, int turns, CancellationToken cancellationToken)
    {
        var policy = _retrieval!;
        var candidate = _candidates[task.CandidateId];
        var context = RetrievedContext.Empty;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cumulative = task.EstimatedInputTokens;
        var first = task;
        var current = task;

        Answer End(string detail) => new(new AnalysisOutcome(task.CandidateId, AnalysisStatus.InsufficientContext, Array.Empty<Finding>(), detail, turns)
        {
            Retrieval = context.Rounds, Turns = turns
        }, null);

        while (answer.Request is { } request)
        {
            if (context.Rounds.Count >= policy.MaxRounds)
            {
                return (End($"Retrieval stopped: {policy.MaxRounds} round(s) used and the analyst still asks for context."), current);
            }

            if (turns >= policy.MaxTurns)
            {
                return (End($"Retrieval stopped: {policy.MaxTurns} analysis turn(s) used."), current);
            }

            if (!seen.Add(request.Key))
            {
                return (End("Retrieval stopped: the analyst repeated a context request."), current);
            }

            var (next, round) = _builder.Retrieve(candidate, first.ElementIds, context, request, policy);
            context = next;
            if (!round.NewFacts)
            {
                var rejected = round.Rejected.Count > 0 ? $" Rejected ids: {string.Join(", ", round.Rejected)}." : "";
                return (End("Retrieval stopped: the request yields no fact the task does not already hold." + rejected), current);
            }

            current = _builder.Build(candidate, context, policy.MaxRounds - context.Rounds.Count);
            if (current.Status == ContextStatus.ContextLimit)
            {
                return (new Answer(new AnalysisOutcome(task.CandidateId, AnalysisStatus.ContextLimit, Array.Empty<Finding>(),
                    $"The extended context ({current.EstimatedInputTokens} estimated tokens) exceeds the request budget.", turns)
                {
                    Retrieval = context.Rounds, Turns = turns
                }, null), current);
            }

            cumulative += current.EstimatedInputTokens;
            if (cumulative > policy.MaxCumulativeInputTokens)
            {
                return (End($"Retrieval stopped: cumulative analysis input {cumulative} exceeds {policy.MaxCumulativeInputTokens} estimated tokens."), current);
            }

            turns++;
            answer = (await SendAsync(LlmPurposes.Retrieval, current.PayloadJson, current.CandidateId, turns, new[] { current }, cancellationToken)
                .ConfigureAwait(false))[current.CandidateId];
        }

        return (new Answer(answer.Outcome with { Retrieval = context.Rounds, Turns = turns }, null), current);
    }

    private async Task<List<AnalysisOutcome>> RefineAsync(
        List<AnalysisOutcome> outcomes, Dictionary<string, ContextTask> tasks, CancellationToken cancellationToken)
    {
        var schema = JsonNode.Parse(ResearchContracts.Read(ResearchContracts.RefinementSchema))!;
        var budget = _refinement.MaxRefinements;
        var result = new List<AnalysisOutcome>();
        foreach (var outcome in outcomes)
        {
            var findings = new List<Finding>();
            foreach (var finding in outcome.Findings)
            {
                var broad = finding.WholeBundleCited || finding.UncertainIds.Count > 0 ||
                            Effects(finding.CitedLeftIds).Count > _refinement.AboveEffectsPerSide ||
                            Effects(finding.CitedRightIds).Count > _refinement.AboveEffectsPerSide;
                if (!broad || budget == 0 || _selection.Bundles is null)
                {
                    findings.Add(finding);
                    continue;
                }

                budget--;
                findings.Add(await RefineAsync(finding, tasks[outcome.CandidateId], schema, cancellationToken).ConfigureAwait(false));
            }

            result.Add(outcome with { Findings = findings });
        }

        return result;
    }

    private List<string> Effects(IEnumerable<string> cited) => cited
        .SelectMany(id => _selection.Bundles?.Bundle(id) is { } bundle ? bundle.Effects.Select(e => e.Id) : new[] { id })
        .Distinct(StringComparer.Ordinal).ToList();

    private async Task<Finding> RefineAsync(Finding finding, ContextTask task, JsonNode schema, CancellationToken cancellationToken)
    {
        var view = _selection.Bundles!;
        var left = Effects(finding.CitedLeftIds.Concat(finding.UncertainIds.Where(id => task.LeftEvidenceIds.Contains(id) || view.Bundle(id)?.Branch == Branch.Left)));
        var right = Effects(finding.CitedRightIds.Concat(finding.UncertainIds.Where(id => task.RightEvidenceIds.Contains(id) || view.Bundle(id)?.Branch == Branch.Right)));
        JsonArray Describe(IEnumerable<string> ids)
        {
            var array = new JsonArray();
            foreach (var id in ids)
            {
                var atom = view.Atom(id)!;
                array.Add(new JsonObject
                {
                    ["id"] = atom.Id, ["effect"] = atom.Kind, ["element"] = atom.ElementId, ["property"] = atom.Property,
                    ["member"] = atom.Key, ["old"] = atom.Old, ["new"] = atom.New
                });
            }

            return array;
        }

        var payload = new JsonObject
        {
            ["protocol"] = "refinement/1",
            ["findingId"] = finding.Id,
            ["kind"] = finding.Kind,
            ["lexiconType"] = finding.LexiconType,
            ["rationale"] = finding.Rationale,
            ["left"] = Describe(left),
            ["right"] = Describe(right)
        };
        var request = new LlmRequest(LlmPurposes.Refinement, ResearchContracts.Read(ResearchContracts.RefinementPrompt),
            new[] { Canonical.SerializeNode(payload) }, ResearchContracts.RefinementSchema,
            ResearchContracts.Read(ResearchContracts.RefinementSchema), _options.MaxOutputTokens);
        var response = await _ledger.CallAsync(request, finding.Id, 1, cancellationToken).ConfigureAwait(false);

        Finding Failed(string detail) => finding with
        {
            Refinement = new FindingRefinement("FAILED", finding.LeftOperationIds, finding.RightOperationIds, detail)
        };

        if (!response.IsSuccess)
        {
            return Failed($"{response.Error}: {response.ErrorDetail}");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(response.RawContent!);
        }
        catch (JsonException ex)
        {
            return Failed($"Malformed JSON: {ex.Message}");
        }

        var violations = JsonSchemaLite.Validate(node, schema);
        if (violations.Count > 0)
        {
            return Failed(string.Join("; ", violations));
        }

        var newLeft = Strings(node!["conflictingEvidence"]!["left"]);
        var newRight = Strings(node["conflictingEvidence"]!["right"]);
        var supporting = Strings(node["supportingContext"]);
        var uncertain = Strings(node["uncertainEvidence"]);
        var all = left.Concat(right).ToHashSet(StringComparer.Ordinal);
        if (node["findingId"]!.GetValue<string>() != finding.Id || newLeft.Count == 0 || newRight.Count == 0 ||
            newLeft.Any(id => !left.Contains(id)) || newRight.Any(id => !right.Contains(id)) ||
            supporting.Concat(uncertain).Any(id => !all.Contains(id)))
        {
            return Failed("The refinement names evidence that was not cited, or leaves a branch without evidence.");
        }

        if (!node["narrowed"]!.GetValue<bool>())
        {
            return finding with { Refinement = new FindingRefinement("UNCHANGED", finding.LeftOperationIds, finding.RightOperationIds, null) };
        }

        var leftOps = Normalize(newLeft);
        var rightOps = Normalize(newRight);
        return finding with
        {
            LeftOperationIds = leftOps,
            RightOperationIds = rightOps,
            CitedLeftIds = newLeft,
            CitedRightIds = newRight,
            SupportingIds = finding.SupportingIds.Concat(supporting).Distinct(StringComparer.Ordinal).ToList(),
            UncertainIds = uncertain,
            UncertainOperationIds = Normalize(uncertain).Except(leftOps.Concat(rightOps), StringComparer.Ordinal).ToList(),
            WholeBundleCited = false,
            Refinement = new FindingRefinement("NARROWED", finding.LeftOperationIds, finding.RightOperationIds, null)
        };
    }

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(x => x!.GetValue<string>()).ToList() : new List<string>();
}

/// <summary>
/// The optional global discovery stage (spec v3 §C2): one compact, branch-tagged inventory of all
/// changes — without the model — is shown to the analyst, who proposes groups of ids worth a
/// closer look. Proposals are neither findings nor decisions; the host validates every id and
/// both branches and feeds accepted groups to the selector as weak interactions.
///
/// <para>An inventory over budget is cut into tiles deterministically; only a bounded number of
/// tile pairs is examined and the rest is reported. Interactions across unexamined tiles can be
/// missed — the stage never claims completeness, and a failed stage is reported as failed: the
/// run continues with the structural and lexical candidates, not with the full model.</para>
/// </summary>
public static class GlobalDiscovery
{
    /// <summary>Largest group a proposal may name per branch; a broader group is rejected as unspecific.</summary>
    public const int MaxGroupSide = 8;

    public static async Task<(IReadOnlyList<GlobalProposal> Proposals, DiscoveryTrace Trace)> RunAsync(
        CallLedger ledger, FrozenMerge frozen, BundleView view, ContextPolicy context, AnalyzerOptions options, int maxCalls,
        CancellationToken cancellationToken = default)
    {
        var events = new List<string>();
        var lines = view.Bundles.Select(b => (Bundle: b, Line: Line(frozen, b))).ToList();
        var capacity = Math.Max(256, context.MaxScopedInputTokens - context.ReservedTokens);

        List<List<JsonObject>> Tiles(Branch branch, int budget)
        {
            var tiles = new List<List<JsonObject>> { new() };
            var used = 0;
            foreach (var (bundle, line) in lines.Where(l => l.Bundle.Branch == branch))
            {
                var size = TokenEstimator.Estimate(Canonical.SerializeNode(line));
                if (used + size > budget && tiles[^1].Count > 0)
                {
                    tiles.Add(new List<JsonObject>());
                    used = 0;
                }

                tiles[^1].Add(line);
                used += size;
            }

            return tiles;
        }

        var total = lines.Sum(l => TokenEstimator.Estimate(Canonical.SerializeNode(l.Line)));
        var leftTiles = Tiles(Branch.Left, total <= capacity ? int.MaxValue : capacity / 2);
        var rightTiles = Tiles(Branch.Right, total <= capacity ? int.MaxValue : capacity / 2);
        var pairs = (from l in Enumerable.Range(0, leftTiles.Count) from r in Enumerable.Range(0, rightTiles.Count) select (l, r)).ToList();
        if (leftTiles.Any(t => t.Count == 0) || rightTiles.Any(t => t.Count == 0))
        {
            return (Array.Empty<GlobalProposal>(), new DiscoveryTrace("SKIPPED_ONE_SIDE_EMPTY", 0, 0, 0, 0, 0, 0, 0, events));
        }

        if (pairs.Count > 1)
        {
            events.Add($"DISCOVERY_TILED: inventory of ~{total} tokens cut into {leftTiles.Count} × {rightTiles.Count} tiles; interactions across unexamined tile pairs can be missed");
        }

        if (pairs.Count > maxCalls)
        {
            events.Add($"DISCOVERY_PARTIAL: {maxCalls} of {pairs.Count} tile pairs examined");
        }

        var schema = JsonNode.Parse(ResearchContracts.Read(ResearchContracts.DiscoverySchema))!;
        var left = view.Of(Branch.Left).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var right = view.Of(Branch.Right).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var proposals = new List<GlobalProposal>();
        int calls = 0, proposed = 0, rejected = 0, examined = 0;
        var status = "COMPLETE";
        foreach (var (l, r) in pairs.Take(maxCalls))
        {
            var payload = new JsonObject
            {
                ["protocol"] = "discovery/1",
                ["heads"] = new JsonObject { ["base"] = frozen.Heads.Base, ["left"] = frozen.Heads.Left, ["right"] = frozen.Heads.Right },
                ["part"] = new JsonObject { ["left"] = $"{l + 1}/{leftTiles.Count}", ["right"] = $"{r + 1}/{rightTiles.Count}" },
                ["requirements"] = new JsonArray(context.Requirements.Select(x => (JsonNode)x).ToArray()),
                ["inventory"] = new JsonObject
                {
                    ["left"] = new JsonArray(leftTiles[l].Select(x => (JsonNode)x.DeepClone()).ToArray()),
                    ["right"] = new JsonArray(rightTiles[r].Select(x => (JsonNode)x.DeepClone()).ToArray())
                }
            };
            var request = new LlmRequest(LlmPurposes.Discovery, ResearchContracts.Read(ResearchContracts.DiscoveryPrompt),
                new[] { Canonical.SerializeNode(payload) }, ResearchContracts.DiscoverySchema,
                ResearchContracts.Read(ResearchContracts.DiscoverySchema), options.MaxOutputTokens);

            JsonNode? node = null;
            string? failure = null;
            for (var attempt = 1; attempt <= 1 + options.MaxRetries; attempt++)
            {
                var response = await ledger.CallAsync(request, $"discovery-{l + 1}-{r + 1}", attempt, cancellationToken).ConfigureAwait(false);
                calls++;
                if (!response.IsSuccess)
                {
                    failure = $"{response.Error}: {response.ErrorDetail}";
                    if (response.Error != LlmErrors.Truncated)
                    {
                        break; // budget, timeout, refusal, provider: not retried
                    }

                    continue;
                }

                try
                {
                    node = JsonNode.Parse(response.RawContent!);
                }
                catch (JsonException ex)
                {
                    failure = $"Malformed JSON: {ex.Message}";
                    node = null;
                    continue;
                }

                var violations = JsonSchemaLite.Validate(node, schema);
                if (violations.Count == 0)
                {
                    failure = null;
                    break;
                }

                failure = string.Join("; ", violations);
                node = null;
            }

            if (node is null)
            {
                status = "FAILED";
                events.Add($"DISCOVERY_FAILED: tile pair {l + 1}/{r + 1}: {failure}");
                break;
            }

            examined++;
            foreach (var group in node["groups"]!.AsArray())
            {
                proposed++;
                var ls = group!["left"]!.AsArray().Select(x => x!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToList();
                var rs = group["right"]!.AsArray().Select(x => x!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToList();
                var bad = ls.Where(id => !left.Contains(id)).Concat(rs.Where(id => !right.Contains(id))).ToList();
                if (ls.Count == 0 || rs.Count == 0)
                {
                    rejected++;
                    events.Add("DISCOVERY_REJECTED: a group does not name both branches");
                }
                else if (bad.Count > 0)
                {
                    rejected++;
                    events.Add($"DISCOVERY_REJECTED: unknown or wrong-branch ids {string.Join(", ", bad)}");
                }
                else if (ls.Count > MaxGroupSide || rs.Count > MaxGroupSide)
                {
                    rejected++;
                    events.Add($"DISCOVERY_REJECTED: a group names more than {MaxGroupSide} changes of one branch");
                }
                else
                {
                    proposals.Add(new GlobalProposal(ls, rs, group["note"]!.GetValue<string>()));
                }
            }
        }

        if (status == "COMPLETE" && pairs.Count > maxCalls)
        {
            status = "PARTIAL";
        }

        return (proposals, new DiscoveryTrace(status, calls, leftTiles.Count + rightTiles.Count, pairs.Count, examined,
            proposed, proposals.Count, rejected, events));
    }

    /// <summary>One inventory line: id, kind, element, type, the element's short texts and the changed slots.</summary>
    private static JsonObject Line(FrozenMerge frozen, ChangeBundle bundle)
    {
        var head = bundle.Branch == Branch.Left ? frozen.Left : frozen.Right;
        var element = head.GetElementIncludingDeleted(bundle.ElementId) ?? frozen.Base.GetElementIncludingDeleted(bundle.ElementId);
        var line = new JsonObject { ["id"] = bundle.Id, ["kind"] = bundle.Kind, ["element"] = bundle.ElementId };
        if ((bundle.ElementTypeId ?? element?.TypeId) is { } type)
        {
            line["type"] = type;
        }

        var texts = new JsonObject();
        foreach (var property in (element?.Properties.Values ?? Enumerable.Empty<Core.PropertyState>()).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (texts.Count < 2 && property.SingleValue is { Kind: not Core.ValueKind.Reference } value && value.Content.Length <= 80)
            {
                texts[property.Name] = value.Content;
            }
        }

        if (texts.Count > 0)
        {
            line["texts"] = texts;
        }

        var changes = new JsonArray();
        foreach (var atom in bundle.Effects.Where(e => e.Property is not null).Take(4))
        {
            var where = atom.ElementId == bundle.ElementId ? atom.Property! : $"{atom.ElementId}.{atom.Property}";
            changes.Add($"{where}{(atom.Key is null ? "" : $"[{atom.Key}]")}: {atom.Old ?? "∅"} → {atom.New ?? "∅"}");
        }

        line["changes"] = changes;
        if (bundle.Effects.Count(e => e.Property is not null) > 4)
        {
            line["moreChanges"] = bundle.Effects.Count(e => e.Property is not null) - 4;
        }

        var flags = bundle.Effects.SelectMany(e => e.Flags).Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (flags.Count > 0)
        {
            line["flags"] = new JsonArray(flags.Select(f => (JsonNode)f).ToArray());
        }

        if (bundle.OwnersAfter.Count > 0 || bundle.OwnersBefore.Count > 0)
        {
            line["owners"] = new JsonArray(bundle.OwnersBefore.Concat(bundle.OwnersAfter).Distinct(StringComparer.Ordinal).Select(o => (JsonNode)o).ToArray());
        }

        return line;
    }
}

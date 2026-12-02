using System.Text.Json;
using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Freezing;

namespace ModelSync.Research.Resolution;

/// <summary>What happens when a semantic-only group has no usable decision because of a technical failure.</summary>
public enum SemanticFailurePolicy
{
    /// <summary>Default research policy: any missing or invalid decision blocks the merge.</summary>
    Block,

    /// <summary>
    /// Separately labelled operational arm: if no mandatory choice is open,
    /// merge anyway and record the affected semantic groups as NOT_ANALYZED
    /// (never as ABSTAIN, never as an agent success).
    /// </summary>
    SkipSemanticOnError
}

/// <summary>Resolver settings.</summary>
public sealed record ReconcilerOptions(
    int MaxOutputTokens = 1024,
    int MaxRetries = 1,
    SemanticFailurePolicy SemanticFailurePolicy = SemanticFailurePolicy.Block)
{
    /// <summary>Legitimate requirements shared with every arm (never an expected answer).</summary>
    public IReadOnlyList<string> Requirements { get; init; } = Array.Empty<string>();

    /// <summary>Profile handling: report-only without repair unless a run opts into more.</summary>
    public ProfileOptions Profile { get; init; } = new();

    /// <summary>The containment vocabulary the profile is evaluated with.</summary>
    public Selection.SelectionPolicy? Policy { get; init; }

    /// <summary>Null: the first-study decision contract. <see cref="DecisionProtocols.V2"/>: effect summaries and reason codes.</summary>
    public string? DecisionProtocol { get; init; }

    /// <summary>Executable requirements, evaluated on every plan preview under protocol 2.</summary>
    public IReadOnlyList<RequirementCheck> Checks { get; init; } = Array.Empty<RequirementCheck>();
}

/// <summary>The recorded outcome of deciding one group.</summary>
/// <param name="GroupId">The group.</param>
/// <param name="Kind">SYNTACTIC, MIXED or SEMANTIC.</param>
/// <param name="Status">A <see cref="DecisionStatuses"/> value or an <see cref="LlmErrors"/> code.</param>
/// <param name="Decision">LEFT, RIGHT or ABSTAIN when a well-formed decision was returned.</param>
/// <param name="PlanId">The chosen plan id, if any.</param>
/// <param name="Rationale">The analyst's rationale (untrusted text).</param>
/// <param name="Attempts">Number of provider calls made for this group.</param>
/// <param name="Detail">Explanation for non-accepted outcomes.</param>
public sealed record DecisionRecord(
    string GroupId,
    string Kind,
    string Status,
    string? Decision,
    string? PlanId,
    string? Rationale,
    int Attempts,
    string? Detail)
{
    public bool AllowsMerge => DecisionStatuses.AllowsMerge(Status);

    /// <summary>The reason code of protocol 2 (<see cref="ReasonCodes"/>); null under the first-study contract.</summary>
    public string? ReasonCode { get; init; }
}

/// <summary>Overall state of a composed transaction.</summary>
public static class TransactionStatuses
{
    /// <summary>All decisions admissible, composition previewed and validated; may be published.</summary>
    public const string Ready = "READY";
    /// <summary>At least one group lacks an admissible decision; nothing was composed.</summary>
    public const string Blocked = "BLOCKED";
    /// <summary>The decisions were admissible but their composition failed validation; nothing may be published.</summary>
    public const string Rejected = "REJECTED";
    /// <summary>
    /// Every decision was admissible and the composition is technically sound, but the previewed
    /// model violates the declared profile in a way the merge itself introduced, and the strict
    /// gate is on. Nothing is published. This is not a failed mandatory decision.
    /// </summary>
    public const string ProfileRejected = "PROFILE_REJECTED";
}

/// <summary>
/// A composed, previewed merge transaction pinned to its heads.
/// </summary>
/// <param name="Id">Deterministic id (heads + side choices) — retried publishes are idempotent.</param>
/// <param name="Status">One of <see cref="TransactionStatuses"/>.</param>
/// <param name="Heads">The pinned heads.</param>
/// <param name="GroupOutcomes">Gate outcome per decision group.</param>
/// <param name="Sides">Accepted LEFT/RIGHT choices per group.</param>
/// <param name="Operations">Resolution and compensation operations to append (empty for a pure abstention merge).</param>
/// <param name="PreviewLogicalHash">Logical hash of the previewed merged model.</param>
/// <param name="Issues">Why the transaction is blocked or rejected.</param>
/// <param name="UnresolvedFindingIds">Semantic findings that stay unresolved (abstained or not analysed) — a merge is no claim of semantic safety.</param>
/// <param name="OperationalFallbackUsed">True when the skip-semantic-on-error policy let the merge proceed.</param>
public sealed record MergeTransaction(
    Guid Id,
    string Status,
    MergeHeads Heads,
    IReadOnlyDictionary<string, string> GroupOutcomes,
    IReadOnlyDictionary<string, string> Sides,
    IReadOnlyList<Operation> Operations,
    string? PreviewLogicalHash,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> UnresolvedFindingIds,
    bool OperationalFallbackUsed)
{
    /// <summary>Profile-authorized compensations among <see cref="Operations"/> and why each was derived.</summary>
    public IReadOnlyList<RepairStep> Repairs { get; init; } = Array.Empty<RepairStep>();

    /// <summary>Consequences of the decisions that could not be repaired.</summary>
    public IReadOnlyList<UnrepairedViolation> Unrepaired { get; init; } = Array.Empty<UnrepairedViolation>();

    /// <summary>Profile violations of the preview by origin; null when the profile was not evaluated.</summary>
    public ProfileFindings? Profile { get; init; }
}

/// <summary>Result of trying to publish a transaction.</summary>
/// <param name="Status">APPLIED, ALREADY_APPLIED, STALE, UP_TO_DATE, BLOCKED or PREVIEW_MISMATCH.</param>
/// <param name="Update">The native update result when something was (or had been) published.</param>
/// <param name="Detail">Explanation for non-applied outcomes.</param>
public sealed record ApplyOutcome(string Status, UpdateResult? Update, string? Detail)
{
    public bool Published => Status is "APPLIED" or "ALREADY_APPLIED";
}

/// <summary>
/// Stage 2 of the pipeline — <c>decide</c> and <c>apply</c> of the contract.
///
/// <list type="number">
/// <item><see cref="DecideAsync"/> asks the analyst to pick one host-generated
/// plan per group (separate prompt and strict schema for mandatory and
/// semantic-only groups) and classifies every answer with the
/// <see cref="DecisionGate"/>.</item>
/// <item><see cref="Compose"/> turns admissible decisions into one native
/// transaction, previews it on a scratch replay and validates it. Missing or
/// invalid mandatory decisions block; nothing is composed partially.</item>
/// <item><see cref="Apply"/> publishes a READY transaction atomically through
/// <see cref="ModelService.ApplyMergeTransaction"/>, which re-checks the
/// pinned heads under the service lock.</item>
/// </list>
/// The analyst never mutates anything: its entire influence is the choice of
/// a plan id (or a valid abstention).
/// </summary>
public sealed class Reconciler
{
    private readonly CallLedger _ledger;
    private readonly ReconcilerOptions _options;

    public Reconciler(CallLedger ledger, ReconcilerOptions? options = null)
    {
        _ledger = ledger;
        _options = options ?? new ReconcilerOptions();
    }

    /// <summary>Obtains and gates one decision per group.</summary>
    public async Task<IReadOnlyList<DecisionRecord>> DecideAsync(
        FrozenMerge frozen,
        IReadOnlyList<DecisionGroup> groups,
        IReadOnlyDictionary<string, IReadOnlyList<ResolutionPlan>> plans,
        CancellationToken cancellationToken = default)
    {
        var records = new List<DecisionRecord>();
        foreach (var group in groups)
        {
            var groupPlans = plans[group.Id];

            // A mandatory group without any feasible plan blocks before the analyst is asked.
            if (group.IsMandatory && !groupPlans.Any(p => p.Feasible))
            {
                records.Add(new DecisionRecord(group.Id, group.KindLabel, DecisionStatuses.NoFeasiblePlan, null, null, null, 0,
                    "No feasible LEFT or RIGHT plan exists for this mandatory group."));
                continue;
            }

            var gateGroup = ToGateGroup(frozen, group, groupPlans);
            var request = BuildRequest(frozen, group, groupPlans);
            DecisionRecord record = null!;
            for (var attempt = 1; attempt <= 1 + _options.MaxRetries; attempt++)
            {
                var response = await _ledger.CallAsync(request, group.Id, attempt, cancellationToken).ConfigureAwait(false);
                record = Interpret(frozen, group, gateGroup, response, attempt);

                // Retry only answers the analyst could correct; transport, budget
                // and refusal outcomes are final for this group.
                if (record.AllowsMerge || LlmErrorCodes.Contains(record.Status))
                {
                    break;
                }
            }

            records.Add(record);
        }

        return records;
    }

    /// <summary>
    /// Gates a decision that did not come from a model call — typically a
    /// person choosing a plan in the frontend. It passes through exactly the
    /// same <see cref="DecisionGate"/> as an analyst's answer: a human cannot
    /// abstain on a mandatory group or pick an infeasible plan either.
    /// </summary>
    public static DecisionRecord GateExternalDecision(
        FrozenMerge frozen, DecisionGroup group, IReadOnlyList<ResolutionPlan> plans, string decision, string rationale)
    {
        var planId = decision == Sides.Abstain ? null : plans.FirstOrDefault(p => p.Side == decision)?.Id;
        var node = new JsonObject
        {
            ["groupId"] = group.Id,
            ["expectedHeads"] = new JsonObject { ["left"] = frozen.Heads.Left, ["right"] = frozen.Heads.Right },
            ["decision"] = decision,
            ["planId"] = planId,
            ["rationale"] = rationale
        };
        var status = DecisionGate.Validate(ToGateGroup(frozen, group, plans), node, frozen.Heads.Left, frozen.Heads.Right);
        return new DecisionRecord(group.Id, group.KindLabel, status, decision, planId, rationale, 0,
            DecisionStatuses.AllowsMerge(status) ? null : $"Decision rejected by the host gate: {status}.");
    }

    /// <summary>
    /// Composes the admissible decisions into one previewed transaction.
    /// </summary>
    public MergeTransaction Compose(
        FrozenMerge frozen,
        IReadOnlyList<DecisionGroup> groups,
        IReadOnlyList<DecisionRecord> decisions)
    {
        var byGroup = decisions.ToDictionary(d => d.GroupId, StringComparer.Ordinal);
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        var sides = new Dictionary<string, string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        var issues = new List<string>();
        var fallbackUsed = false;

        foreach (var group in groups)
        {
            var record = byGroup.GetValueOrDefault(group.Id);
            var status = record?.Status ?? DecisionStatuses.Missing;

            if (!DecisionStatuses.AllowsMerge(status) && !group.IsMandatory &&
                _options.SemanticFailurePolicy == SemanticFailurePolicy.SkipSemanticOnError)
            {
                // Operational arm: let the natively mergeable edits through, but
                // record the truth — this group was not decided by anyone.
                status = DecisionStatuses.NotAnalyzed;
                fallbackUsed = true;
                unresolved.AddRange(group.Findings.Select(f => f.Id));
            }
            else if (status == DecisionStatuses.Accepted)
            {
                sides[group.Id] = record!.Decision!;
            }
            else if (status == DecisionStatuses.SemanticAbstain)
            {
                unresolved.AddRange(group.Findings.Select(f => f.Id));
            }
            else
            {
                issues.Add($"{group.Id} ({group.KindLabel}): {status}");
            }

            outcomes[group.Id] = status;
        }

        var transactionId = Canonical.DeterministicGuid("tx:" + Canonical.Serialize(new
        {
            frozen.Heads.Left,
            frozen.Heads.Right,
            sides = sides.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}").ToList()
        }));

        if (issues.Count > 0)
        {
            return new MergeTransaction(transactionId, TransactionStatuses.Blocked, frozen.Heads, outcomes, sides,
                Array.Empty<Operation>(), null, issues, unresolved, fallbackUsed);
        }

        var composition = TransactionComposer.Compose(frozen, groups, sides, includeAutomatic: true, _options.Profile, _options.Policy);
        var operations = TransactionComposer.Stamp(composition.Operations, transactionId.ToString("N"));
        var problems = composition.Unsupported.Select(u => $"UNSUPPORTED: {u}").Concat(composition.Issues).ToList();

        // Independent replay of exactly what would be published must reproduce the preview.
        var replay = frozen.ReplayMerged();
        replay.ApplyAll(operations);
        var previewHash = StateHasher.LogicalHash(composition.FinalState);
        if (StateHasher.HistoryHash(replay) != StateHasher.HistoryHash(composition.FinalState))
        {
            problems.Add("PREVIEW_MISMATCH: replaying the composed operations does not reproduce the preview.");
        }

        if (problems.Count > 0)
        {
            return new MergeTransaction(transactionId, TransactionStatuses.Rejected, frozen.Heads, outcomes, sides,
                Array.Empty<Operation>(), null, problems, unresolved, fallbackUsed)
            {
                Repairs = composition.Repairs, Unrepaired = composition.Unrepaired, Profile = composition.Profile
            };
        }

        // The strict gate runs last, on the final composed transaction: what the merge itself introduced must be gone.
        if (_options.Profile.Gate == ProfileGate.Strict && composition.Profile is { MergeIntroduced.Count: > 0 } findings)
        {
            var violations = findings.MergeIntroduced.Select(v => $"PROFILE_VIOLATION: {v}")
                .Concat(composition.Unrepaired.Select(u => $"UNREPAIRED: {u.Trigger} — {u.Reason}")).ToList();
            return new MergeTransaction(transactionId, TransactionStatuses.ProfileRejected, frozen.Heads, outcomes, sides,
                Array.Empty<Operation>(), null, violations, unresolved, fallbackUsed)
            {
                Repairs = composition.Repairs, Unrepaired = composition.Unrepaired, Profile = composition.Profile
            };
        }

        return new MergeTransaction(transactionId, TransactionStatuses.Ready, frozen.Heads, outcomes, sides,
            operations, previewHash, Array.Empty<string>(), unresolved, fallbackUsed)
        {
            Repairs = composition.Repairs, Unrepaired = composition.Unrepaired, Profile = composition.Profile
        };
    }

    /// <summary>
    /// Publishes a READY transaction. The native service re-validates the
    /// pinned heads under its lock: a stale transaction changes nothing, a
    /// repeated publish appends nothing twice.
    /// </summary>
    public static ApplyOutcome Apply(ModelService service, FrozenMerge frozen, MergeTransaction transaction)
    {
        if (transaction.Status != TransactionStatuses.Ready)
        {
            return new ApplyOutcome("BLOCKED", null, string.Join("; ", transaction.Issues));
        }

        var result = service.ApplyMergeTransaction(
            frozen.WorkspaceId,
            transaction.Id,
            Guid.ParseExact(transaction.Heads.Left, "N"),
            Guid.ParseExact(transaction.Heads.Right, "N"),
            transaction.Operations);

        switch (result.Status)
        {
            case MergeTransactionStatus.Stale:
                return new ApplyOutcome("STALE", null, result.Reason);
            case MergeTransactionStatus.UpToDate:
                return new ApplyOutcome("UP_TO_DATE", result.Update, result.Reason);
            case MergeTransactionStatus.AlreadyApplied:
                return new ApplyOutcome("ALREADY_APPLIED", result.Update, result.Reason);
        }

        // The live model must now equal the preview that was validated.
        var actual = StateHasher.LogicalHash(service.GetModel(frozen.WorkspaceId));
        return actual == transaction.PreviewLogicalHash
            ? new ApplyOutcome("APPLIED", result.Update, null)
            : new ApplyOutcome("PREVIEW_MISMATCH", result.Update, "The published model differs from the validated preview.");
    }

    private static readonly HashSet<string> LlmErrorCodes = new(StringComparer.Ordinal)
    {
        LlmErrors.Timeout, LlmErrors.ProviderError, LlmErrors.RateLimited, LlmErrors.Refusal,
        LlmErrors.RecordingMissing, LlmErrors.BudgetExhausted
    };

    private static GateGroup ToGateGroup(FrozenMerge frozen, DecisionGroup group, IReadOnlyList<ResolutionPlan> plans) =>
        new(group.Id, group.KindLabel, frozen.Heads.Left, frozen.Heads.Right,
            plans.Select(p => new GatePlan(p.Id, p.Side, p.Feasible)).ToList());

    private DecisionRecord Interpret(FrozenMerge frozen, DecisionGroup group, GateGroup gateGroup, LlmResponse response, int attempt)
    {
        if (!response.IsSuccess)
        {
            var code = response.Error == LlmErrors.Truncated ? DecisionStatuses.InvalidSchema : response.Error ?? LlmErrors.ProviderError;
            return new DecisionRecord(group.Id, group.KindLabel, code, null, null, null, attempt, response.ErrorDetail);
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(response.RawContent!);
        }
        catch (JsonException ex)
        {
            return new DecisionRecord(group.Id, group.KindLabel, DecisionStatuses.InvalidSchema, null, null, null, attempt,
                $"Malformed JSON: {ex.Message}");
        }

        // Protocol 2 adds a reason code. It is validated against its schema and set aside; the
        // decision itself then passes through exactly the same gate as under the first contract.
        string? reason = null;
        if (_options.DecisionProtocol == DecisionProtocols.V2)
        {
            var schema = JsonNode.Parse(ResearchContracts.Read(group.IsMandatory
                ? ResearchContracts.MandatoryDecisionSchemaV2 : ResearchContracts.SemanticDecisionSchemaV2))!;
            var violations = JsonSchemaLite.Validate(node, schema);
            if (violations.Count > 0 || node is not JsonObject answer)
            {
                return new DecisionRecord(group.Id, group.KindLabel, DecisionStatuses.InvalidSchema, null, null, null, attempt, string.Join("; ", violations));
            }

            reason = answer["reasonCode"]!.GetValue<string>();
            node = answer.DeepClone();
            node.AsObject().Remove("reasonCode");
        }

        var status = DecisionGate.Validate(gateGroup, node, frozen.Heads.Left, frozen.Heads.Right);
        var obj = node as JsonObject;
        string? Text(string name) => obj?[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        return new DecisionRecord(group.Id, group.KindLabel, status, Text("decision"), Text("planId"), Text("rationale"), attempt,
            DecisionStatuses.AllowsMerge(status) ? null : $"Decision rejected by the host gate: {status}.") { ReasonCode = reason };
    }

    private LlmRequest BuildRequest(FrozenMerge frozen, DecisionGroup group, IReadOnlyList<ResolutionPlan> plans)
    {
        static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

        JsonArray Operations(IEnumerable<string> aliases) => new(aliases.Select(alias =>
        {
            var op = frozen.Find(alias)!;
            return (JsonNode?)new JsonObject { ["id"] = op.Id, ["sequence"] = op.Sequence, ["operation"] = op.Native.ToString() };
        }).ToArray());

        var payload = new JsonObject
        {
            ["groupId"] = group.Id,
            ["kind"] = group.KindLabel,
            ["expectedHeads"] = new JsonObject { ["left"] = frozen.Heads.Left, ["right"] = frozen.Heads.Right },
            ["allowedDecisions"] = Strings(group.IsMandatory
                ? new[] { Sides.Left, Sides.Right }
                : new[] { Sides.Left, Sides.Right, Sides.Abstain }),
            ["requirements"] = Strings(_options.Requirements),
            ["nativeConflicts"] = new JsonArray(group.MandatoryConflicts.Select(c => (JsonNode?)new JsonObject
            {
                ["id"] = c.Id,
                ["nativeType"] = c.NativeType,
                ["leftOperationId"] = c.LeftOperationId,
                ["rightOperationId"] = c.RightOperationId,
                ["key"] = c.Native.ConflictKey
            }).ToArray()),
            ["findings"] = new JsonArray(group.Findings.Select(f => (JsonNode?)new JsonObject
            {
                ["id"] = f.Id,
                ["lexiconType"] = f.LexiconType,
                ["leftOperationIds"] = Strings(f.LeftOperationIds),
                ["rightOperationIds"] = Strings(f.RightOperationIds),
                ["elementIds"] = Strings(f.ElementIds),
                ["rationale"] = f.Rationale
            }).ToArray()),
            ["leftOperations"] = Operations(group.LeftOperationIds),
            ["rightOperations"] = Operations(group.RightOperationIds),
            ["plans"] = new JsonArray(plans.Select(p => (JsonNode?)new JsonObject
            {
                ["id"] = p.Id,
                ["side"] = p.Side,
                ["feasible"] = p.Feasible,
                ["status"] = p.Status.ToString().ToUpperInvariant(),
                ["statusDetail"] = p.StatusDetail,
                ["chosenOperationIds"] = Strings(p.ChosenOperationIds),
                ["rejectedOperationIds"] = Strings(p.RejectedOperationIds),
                ["preservedOperationCount"] = p.PreservedOperationCount,
                ["resolutionOperations"] = Strings(p.Effects)
            }).ToArray())
        };

        var (purpose, prompt, schema) = group.IsMandatory
            ? (LlmPurposes.MandatoryDecision, ResearchContracts.MandatoryPrompt, ResearchContracts.MandatoryDecisionSchema)
            : (LlmPurposes.SemanticDecision, ResearchContracts.SemanticPrompt, ResearchContracts.SemanticDecisionSchema);

        if (_options.DecisionProtocol == DecisionProtocols.V2)
        {
            Summarize(frozen, group, plans, payload);
            (prompt, schema) = group.IsMandatory
                ? (ResearchContracts.MandatoryPromptV2, ResearchContracts.MandatoryDecisionSchemaV2)
                : (ResearchContracts.SemanticPromptV2, ResearchContracts.SemanticDecisionSchemaV2);
        }

        return new LlmRequest(purpose, ResearchContracts.Read(prompt), new[] { Canonical.SerializeNode(payload) },
            schema, ResearchContracts.Read(schema), _options.MaxOutputTokens);
    }

    /// <summary>
    /// Protocol 2: adds to every plan what the host can compute about it — what it gives up, what
    /// it adds, what it touches, which profile violations it would introduce and whether each
    /// executable requirement holds on its preview — and the same for keeping both branches,
    /// which is what an abstention on a semantic group amounts to. Feasibility stays the host's
    /// verdict; nothing here names an expected side.
    /// </summary>
    private void Summarize(FrozenMerge frozen, DecisionGroup group, IReadOnlyList<ResolutionPlan> plans, JsonObject payload)
    {
        static JsonArray Texts(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
        var policy = _options.Policy ?? new Selection.SelectionPolicy();

        JsonObject Outcome(ModelState state) => new()
        {
            ["introducedViolations"] = Texts(Validation.UmlProfileValidator.Compare(frozen.Base, state, policy).Introduced),
            ["requirements"] = new JsonArray(_options.Checks.Select(c => (JsonNode?)new JsonObject
            {
                ["id"] = c.Id, ["holds"] = c.Holds(state, policy)
            }).ToArray())
        };

        payload["protocol"] = DecisionProtocols.V2;
        payload["executableRequirements"] = new JsonArray(_options.Checks.Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["text"] = c.Text }).ToArray());
        payload["keepBoth"] = group.IsMandatory
            ? null
            : Outcome(TransactionComposer.Compose(frozen, new[] { group }, new Dictionary<string, string>(StringComparer.Ordinal), true, _options.Profile, policy).FinalState);

        var array = payload["plans"]!.AsArray();
        for (var i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            var given = plan.RejectedOperationIds.Select(alias => frozen.Find(alias)!).ToList();
            var summary = new JsonObject
            {
                ["givesUp"] = Texts(given.Take(12).Select(op => $"{op.Id}: {op.Native}")),
                ["givesUpCount"] = given.Count,
                ["keepsOperations"] = plan.ChosenOperationIds.Count + plan.PreservedOperationCount,
                ["compensations"] = Texts(plan.Effects),
                ["repairs"] = new JsonArray(plan.Repairs.Select(r => (JsonNode?)new JsonObject
                {
                    ["rule"] = r.Rule, ["element"] = r.ElementId, ["operation"] = r.Operation, ["reason"] = r.Reason
                }).ToArray()),
                ["affectedElements"] = Texts(given.Select(op => op.Native.ElementId)
                    .Concat(plan.ResolutionOperations.Select(op => op.ElementId)).Concat(plan.Repairs.Select(r => r.ElementId))
                    .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal))
            };

            if (plan.Feasible)
            {
                var preview = TransactionComposer.Compose(frozen, new[] { group },
                    new Dictionary<string, string>(StringComparer.Ordinal) { [group.Id] = plan.Side }, true, _options.Profile, policy);
                var outcome = Outcome(preview.FinalState);
                summary["introducedViolations"] = outcome["introducedViolations"]!.DeepClone();
                summary["requirements"] = outcome["requirements"]!.DeepClone();
            }

            array[i]!.AsObject()["summary"] = summary;
        }
    }
}

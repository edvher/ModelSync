using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelSync.Research.Resolution;

/// <summary>Outcome codes of the host-side decision gate.</summary>
public static class DecisionStatuses
{
    /// <summary>A valid LEFT/RIGHT choice of a feasible plan on current heads.</summary>
    public const string Accepted = "ACCEPTED";
    /// <summary>A valid abstention on a semantic-only group: zero resolution operations, both effects kept, finding recorded as unresolved.</summary>
    public const string SemanticAbstain = "SEMANTIC_ABSTAIN";
    public const string InvalidSchema = "INVALID_SCHEMA";
    public const string UnknownGroup = "UNKNOWN_GROUP";
    public const string Stale = "STALE";
    public const string InvalidGroup = "INVALID_GROUP";
    /// <summary>ABSTAIN on a syntactic or mixed group — never admissible.</summary>
    public const string MandatoryAbstainRejected = "MANDATORY_ABSTAIN_REJECTED";
    public const string InvalidPlan = "INVALID_PLAN";
    public const string InvalidDecision = "INVALID_DECISION";
    public const string Infeasible = "INFEASIBLE";
    public const string Missing = "MISSING";

    // Technical outcomes recorded by the reconciler (not produced by the pure gate).
    public const string NoFeasiblePlan = "NO_FEASIBLE_PLAN";
    public const string NotAnalyzed = "NOT_ANALYZED";

    /// <summary>The only outcomes that let a merge proceed.</summary>
    public static bool AllowsMerge(string status) => status is Accepted or SemanticAbstain;
}

/// <summary>Verdict of the merge gate over all groups.</summary>
public static class GateVerdicts
{
    /// <summary>Every group has an admissible decision. This is permission to build a native preview — not a committed merge.</summary>
    public const string Ready = "READY_FOR_NATIVE_PREVIEW";
    public const string Blocked = "BLOCKED";
}

/// <summary>What the gate needs to know about a plan.</summary>
public sealed record GatePlan(string Id, string Side, bool Feasible);

/// <summary>What the gate needs to know about a group: host-assigned kind, pinned heads and its plans.</summary>
public sealed record GateGroup(string Id, string Kind, string LeftHead, string RightHead, IReadOnlyList<GatePlan> Plans);

/// <summary>
/// The pure host-side decision gate — a port of the research kit's
/// <c>validate_decision</c> and <c>merge_gate</c>. It executes nothing; it
/// only classifies a proposed decision.
///
/// A decision is the raw JSON an analyst returned. The gate insists on the
/// exact decision shape (any extra field, such as a smuggled
/// <c>operations</c> array, is INVALID_SCHEMA), on the pinned heads, on a
/// known plan of the stated side, and on feasibility. ABSTAIN is admissible
/// only for semantic-only groups and only with a null plan id.
/// </summary>
public static class DecisionGate
{
    private static readonly HashSet<string> RequiredFields = new(StringComparer.Ordinal)
    {
        "groupId", "expectedHeads", "decision", "planId", "rationale"
    };

    /// <summary>Classifies one decision for one group against the current heads.</summary>
    public static string Validate(GateGroup group, JsonNode? decision, string currentLeftHead, string currentRightHead)
    {
        if (decision is not JsonObject obj || !obj.Select(p => p.Key).ToHashSet(StringComparer.Ordinal).SetEquals(RequiredFields))
        {
            return DecisionStatuses.InvalidSchema;
        }

        if (!IsString(obj["rationale"]))
        {
            return DecisionStatuses.InvalidSchema;
        }

        if (!IsString(obj["groupId"]) || obj["groupId"]!.GetValue<string>() != group.Id)
        {
            return DecisionStatuses.UnknownGroup;
        }

        // Pinned heads must match the group's heads, and those must still be current.
        var expected = Canonical.SerializeNode(obj["expectedHeads"]);
        var pinned = Canonical.Serialize(new { left = group.LeftHead, right = group.RightHead });
        if (expected != pinned || group.LeftHead != currentLeftHead || group.RightHead != currentRightHead)
        {
            return DecisionStatuses.Stale;
        }

        if (group.Kind is not ("SYNTACTIC" or "MIXED" or "SEMANTIC"))
        {
            return DecisionStatuses.InvalidGroup;
        }

        var side = IsString(obj["decision"]) ? obj["decision"]!.GetValue<string>() : null;
        if (side == Sides.Abstain)
        {
            if (group.Kind != "SEMANTIC")
            {
                return DecisionStatuses.MandatoryAbstainRejected;
            }

            return obj["planId"] is null ? DecisionStatuses.SemanticAbstain : DecisionStatuses.InvalidPlan;
        }

        if (side is not (Sides.Left or Sides.Right))
        {
            return DecisionStatuses.InvalidDecision;
        }

        if (!IsString(obj["planId"]) || obj["planId"]!.GetValue<string>().Length == 0)
        {
            return DecisionStatuses.InvalidPlan;
        }

        var planId = obj["planId"]!.GetValue<string>();
        var matching = group.Plans.Where(p => p.Id == planId).ToList();
        if (matching.Count != 1 || matching[0].Side != side)
        {
            return DecisionStatuses.InvalidPlan;
        }

        return matching[0].Feasible ? DecisionStatuses.Accepted : DecisionStatuses.Infeasible;
    }

    /// <summary>
    /// The default research policy over all groups: the merge may proceed to a
    /// native preview only when every group has an accepted decision or a
    /// valid semantic abstention. A missing decision blocks; a decision for an
    /// unknown group blocks everything.
    /// </summary>
    public static (string Verdict, IReadOnlyDictionary<string, string> Outcomes) MergeGate(
        IReadOnlyList<GateGroup> groups,
        IReadOnlyDictionary<string, JsonNode?> decisions,
        string currentLeftHead,
        string currentRightHead)
    {
        var expected = groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        if (expected.Count != groups.Count || decisions.Keys.Any(id => !expected.Contains(id)))
        {
            return (GateVerdicts.Blocked, new Dictionary<string, string>());
        }

        var outcomes = groups.ToDictionary(
            g => g.Id,
            g => decisions.TryGetValue(g.Id, out var decision)
                ? Validate(g, decision, currentLeftHead, currentRightHead)
                : DecisionStatuses.Missing,
            StringComparer.Ordinal);

        return (outcomes.Values.All(DecisionStatuses.AllowsMerge) ? GateVerdicts.Ready : GateVerdicts.Blocked, outcomes);
    }

    private static bool IsString(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;
}

using System.Text.Json.Nodes;
using ModelSync.Research.Analysis;

namespace ModelSync.Research.Resolution;

/// <summary>
/// Decision strategies without a model (spec v3 §E3, §G3). They answer the same decision
/// request a model would get — the host-enumerated plans with their effect summaries — so that
/// whatever a requirement-aware host rule already achieves is not credited to an LLM.
/// </summary>
public static class DecisionStrategies
{
    /// <summary>The feasible LEFT plan, else the feasible RIGHT plan.</summary>
    public const string AlwaysLeft = "always-left";
    /// <summary>The feasible RIGHT plan, else the feasible LEFT plan.</summary>
    public const string AlwaysRight = "always-right";
    /// <summary>A seeded random choice among the feasible plans.</summary>
    public const string RandomFeasible = "random-feasible";
    /// <summary>The documented rule of <see cref="StrategyProvider"/>: executable requirements and the declared profile decide; otherwise a stated fallback or an abstention.</summary>
    public const string RequirementAware = "requirement-aware";

    public static readonly IReadOnlyList<string> All = new[] { AlwaysLeft, AlwaysRight, RandomFeasible, RequirementAware };
}

/// <summary>
/// A provider that decides by a fixed strategy. It reads only the decision request; it has no
/// access to an oracle. Analysis requests are answered by a mock analyst (mechanics only).
///
/// <para>The requirement-aware rule, in full:</para>
/// <list type="number">
/// <item>A plan is <em>acceptable</em> when it is feasible, introduces no violation of the declared
/// profile and every executable requirement holds on its preview.</item>
/// <item>Exactly one acceptable plan: choose it — reason REQUIREMENT when a requirement separates the
/// plans, PROFILE when only the profile does, ONLY_FEASIBLE when the other plan is infeasible.</item>
/// <item>Semantic group, and keeping both branches is itself acceptable: ABSTAIN — BOTH_PLAUSIBLE when
/// there are requirements to judge by, INSUFFICIENT_DOMAIN_INFORMATION when there are none.</item>
/// <item>Several acceptable plans and a decision is needed (a mandatory group, or keeping both is not
/// acceptable): the fallback — the plan that gives up fewer operations, LEFT on a tie — with reason
/// NO_PREFERENCE. The fallback is a policy, not a judgement, and is recorded as such.</item>
/// <item>No acceptable plan: a mandatory group still takes the fallback among the feasible plans
/// (NO_PREFERENCE; a mandatory group can never abstain); a semantic group abstains with
/// REQUIREMENT_CONFLICT, or NEITHER_FEASIBLE when no plan is feasible.</item>
/// </list>
/// </summary>
public sealed class StrategyProvider : ILlmProvider
{
    private readonly string _strategy;
    private readonly Random _random;
    private readonly MockProvider _analyst;

    public StrategyProvider(string strategy, int seed = 42, MockAnalyst analyst = MockAnalyst.NoConflict)
    {
        if (!DecisionStrategies.All.Contains(strategy))
        {
            throw new ArgumentException($"Unknown decision strategy '{strategy}' ({string.Join(" | ", DecisionStrategies.All)}).");
        }

        _strategy = strategy;
        _random = new Random(seed);
        _analyst = new MockProvider(analyst);
    }

    public string Mode => ProviderModes.Mock;

    /// <summary>The strategy is named where a model would be, so results can never be mistaken for a model's.</summary>
    public string? Model => $"strategy:{_strategy}";

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Purpose is not (LlmPurposes.MandatoryDecision or LlmPurposes.SemanticDecision))
        {
            return _analyst.CompleteAsync(request, cancellationToken);
        }

        var payload = JsonNode.Parse(request.DataMessages[^1])!.AsObject();
        var mandatory = payload["kind"]!.GetValue<string>() != "SEMANTIC";
        var plans = payload["plans"]!.AsArray().Select(p => p!.AsObject()).ToList();
        var feasible = plans.Where(p => p["feasible"]!.GetValue<bool>()).ToList();
        JsonObject? Side(string side) => feasible.FirstOrDefault(p => p["side"]!.GetValue<string>() == side);

        JsonObject? chosen;
        string reason;
        switch (_strategy)
        {
            case DecisionStrategies.AlwaysLeft:
                (chosen, reason) = (Side("LEFT") ?? Side("RIGHT"), ReasonCodes.NoPreference);
                break;
            case DecisionStrategies.AlwaysRight:
                (chosen, reason) = (Side("RIGHT") ?? Side("LEFT"), ReasonCodes.NoPreference);
                break;
            case DecisionStrategies.RandomFeasible:
                (chosen, reason) = (feasible.Count == 0 ? null : feasible[_random.Next(feasible.Count)], ReasonCodes.NoPreference);
                break;
            default:
                (chosen, reason) = RequirementAware(payload, mandatory, feasible);
                break;
        }

        if (chosen is null && mandatory)
        {
            // Nothing feasible: answer with a plan the gate will reject — a mandatory group never abstains.
            chosen = plans.FirstOrDefault();
        }

        if (chosen is null && reason == ReasonCodes.NoPreference)
        {
            reason = ReasonCodes.NeitherFeasible;
        }

        var answer = new JsonObject
        {
            ["groupId"] = payload["groupId"]!.GetValue<string>(),
            ["expectedHeads"] = payload["expectedHeads"]!.DeepClone(),
            ["decision"] = chosen?["side"]!.GetValue<string>() ?? "ABSTAIN",
            ["planId"] = chosen?["id"]!.GetValue<string>(),
            ["rationale"] = $"Decision strategy {_strategy}; no model involved."
        };
        if (payload["protocol"]?.GetValue<string>() == DecisionProtocols.V2)
        {
            answer["reasonCode"] = reason;
        }

        return Task.FromResult(LlmResponse.Ok(Canonical.SerializeNode(answer)));
    }

    private static (JsonObject? Plan, string Reason) RequirementAware(JsonObject payload, bool mandatory, List<JsonObject> feasible)
    {
        static bool Acceptable(JsonNode? outcome) =>
            outcome is JsonObject o &&
            (o["introducedViolations"] as JsonArray ?? new JsonArray()).Count == 0 &&
            (o["requirements"] as JsonArray ?? new JsonArray()).All(r => r!["holds"]!.GetValue<bool>());

        static bool RequirementsHold(JsonNode? outcome) =>
            (outcome?["requirements"] as JsonArray ?? new JsonArray()).All(r => r!["holds"]!.GetValue<bool>());

        var hasRequirements = (payload["executableRequirements"] as JsonArray ?? new JsonArray()).Count > 0;
        var acceptable = feasible.Where(p => Acceptable(p["summary"])).ToList();
        var keepBothAcceptable = !mandatory && Acceptable(payload["keepBoth"]);

        JsonObject? Fallback(List<JsonObject> among) => among
            .OrderBy(p => p["summary"]?["givesUpCount"]?.GetValue<int>() ?? int.MaxValue)
            .ThenBy(p => p["side"]!.GetValue<string>(), StringComparer.Ordinal) // LEFT before RIGHT
            .FirstOrDefault();

        if (acceptable.Count == 1 && (mandatory || !keepBothAcceptable))
        {
            var other = feasible.FirstOrDefault(p => !ReferenceEquals(p, acceptable[0]));
            var reason = feasible.Count == 1 ? ReasonCodes.OnlyFeasible
                : other is not null && !RequirementsHold(other["summary"]) ? ReasonCodes.Requirement
                : ReasonCodes.Profile;
            return (acceptable[0], reason);
        }

        if (!mandatory && keepBothAcceptable)
        {
            return (null, hasRequirements ? ReasonCodes.BothPlausible : ReasonCodes.InsufficientDomainInformation);
        }

        if (acceptable.Count > 1)
        {
            return (Fallback(acceptable), ReasonCodes.NoPreference);
        }

        // No acceptable plan.
        return mandatory
            ? (Fallback(feasible), ReasonCodes.NoPreference)
            : (null, feasible.Count == 0 ? ReasonCodes.NeitherFeasible : ReasonCodes.RequirementConflict);
    }
}

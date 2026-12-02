using ModelSync.Core;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Resolution;

/// <summary>
/// An executable requirement: a rule that is part of the shared input of a merge — both
/// branches were given it, every arm and every decision strategy sees its text — and that the
/// host can evaluate on a model state. It is input, not an oracle: it says what the model must
/// satisfy, never which side is expected to win or which conflicts exist.
/// </summary>
/// <param name="Id">Stable id, shown with the outcome of the check.</param>
/// <param name="Text">The requirement as stated to people and models.</param>
/// <param name="Kind">An assertion kind of <see cref="AssertionEvaluator"/>.</param>
/// <param name="ElementId">The element the check is about.</param>
/// <param name="Argument">Kind-specific argument (a property name, an owner).</param>
/// <param name="Value">Kind-specific value.</param>
public sealed record RequirementCheck(string Id, string Text, string Kind, string ElementId, string? Argument = null, string? Value = null)
{
    /// <summary>Evaluates the requirement on a model state.</summary>
    public bool Holds(ModelState model, SelectionPolicy? policy = null) =>
        AssertionEvaluator.Holds(Kind, ElementId, Argument, Value, model, policy ?? new SelectionPolicy());
}

/// <summary>Reason codes of protocol <c>decision/2</c>: why a side was chosen, or why not.</summary>
public static class ReasonCodes
{
    public const string Requirement = "REQUIREMENT";
    public const string Profile = "PROFILE";
    public const string OnlyFeasible = "ONLY_FEASIBLE";
    public const string NoPreference = "NO_PREFERENCE";
    public const string InsufficientDomainInformation = "INSUFFICIENT_DOMAIN_INFORMATION";
    public const string BothPlausible = "BOTH_PLAUSIBLE";
    public const string NeitherFeasible = "NEITHER_FEASIBLE";
    public const string RequirementConflict = "REQUIREMENT_CONFLICT";
}

/// <summary>Protocol ids of the decision stage.</summary>
public static class DecisionProtocols
{
    /// <summary>Plans with a host-computed effect summary, executable-requirement outcomes and a reason code.</summary>
    public const string V2 = "decision/2";
}

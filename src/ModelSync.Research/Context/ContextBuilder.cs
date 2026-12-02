using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research.Freezing;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Context;

/// <summary>Budget and content rules for context extraction (spec §4.3–4.4).</summary>
public sealed record ContextPolicy
{
    /// <summary>Soft cap for one scoped analysis call, in estimated input tokens including the reserve.</summary>
    public int MaxScopedInputTokens { get; init; } = 8192;

    /// <summary>Hard provider limit used for the full-context baselines (they are never truncated to the scoped cap).</summary>
    public int MaxFullInputTokens { get; init; } = 200_000;

    /// <summary>Tokens reserved for instructions, lexicon and response in every call.</summary>
    public int ReservedTokens { get; init; } = 2048;

    /// <summary>
    /// Whether native conflicts are shown to the analyst as hints. Off for the
    /// matched raw-detection comparison; native conflicts still seed selection
    /// and always stay mandatory in reconciliation.
    /// </summary>
    public bool IncludeStaticHints { get; init; }

    /// <summary>
    /// Legitimate requirements/constraints that both branches were given
    /// (never labels, expected conflicts or preferred winners). Supplied
    /// identically to every arm.
    /// </summary>
    public IReadOnlyList<string> Requirements { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The executable ones among the requirements. Their texts are in <see cref="Requirements"/>;
    /// the host evaluates them on plan previews when the decision protocol asks for it.
    /// </summary>
    public IReadOnlyList<Resolution.RequirementCheck> Checks { get; init; } = Array.Empty<Resolution.RequirementCheck>();
}

/// <summary>Whether a context could be built within budget.</summary>
public enum ContextStatus
{
    /// <summary>The payload fits the applicable budget.</summary>
    Ready,

    /// <summary>
    /// The required evidence exceeds the budget. Nothing is dropped silently:
    /// the task is reported as CONTEXT_LIMIT and counts as not analysed.
    /// </summary>
    ContextLimit
}

/// <summary>
/// An immutable analysis task: the canonical JSON payload for one candidate
/// plus the host-side bookkeeping needed to validate a response against it.
/// </summary>
/// <param name="CandidateId">The candidate this task was built for.</param>
/// <param name="Method">Study arm.</param>
/// <param name="Status">Budget outcome.</param>
/// <param name="PayloadJson">Canonical (byte-stable) JSON sent to the analyst.</param>
/// <param name="PayloadHash">SHA-256 of <paramref name="PayloadJson"/>.</param>
/// <param name="EstimatedInputTokens">Estimated input tokens including the reserve (an estimate — actual usage comes from the provider).</param>
/// <param name="LeftEvidenceIds">Evidence unit ids of the left branch present in the payload.</param>
/// <param name="RightEvidenceIds">Evidence unit ids of the right branch present in the payload.</param>
/// <param name="ElementIds">Element ids defined in the payload.</param>
/// <param name="LeftSourceOperationIds">Native operation aliases the left evidence stands for (host-side).</param>
/// <param name="RightSourceOperationIds">Native operation aliases the right evidence stands for (host-side).</param>
/// <param name="ExternalReferences">Referenced ids that are not defined in the payload, marked OMITTED or UNKNOWN.</param>
/// <param name="OmittedElements">Number of model elements not included.</param>
public sealed record ContextTask(
    string CandidateId,
    string Method,
    ContextStatus Status,
    string PayloadJson,
    string PayloadHash,
    int EstimatedInputTokens,
    IReadOnlyList<string> LeftEvidenceIds,
    IReadOnlyList<string> RightEvidenceIds,
    IReadOnlyList<string> ElementIds,
    IReadOnlyList<string> LeftSourceOperationIds,
    IReadOnlyList<string> RightSourceOperationIds,
    IReadOnlyList<string> ExternalReferences,
    int OmittedElements);

/// <summary>A deliberately simple, provider-independent token estimator (≈ 4 characters per token).</summary>
public static class TokenEstimator
{
    /// <summary>Estimated tokens of a text. Used only for budgeting; reports keep estimates and provider-reported usage apart.</summary>
    public static int Estimate(string text) => (text.Length + 3) / 4;
}

/// <summary>
/// Implements the contract's <c>buildContext(frozen, candidate)</c>.
///
/// The payload contains, for one candidate: the pinned heads; the selection
/// reasons; the selected elements with their base state and both branch
/// states (explicit <c>UNCHANGED</c>, deleted and absent markers); the
/// structural edges among them with direction and source snapshot; the
/// ordered evidence of both branches (operations with their pre-state value,
/// or state differences for the state-based arms); optional native conflict
/// hints; legitimately shared requirements; and an explicit list of
/// references that point outside the payload.
///
/// What is never in a payload: oracle data, case ids or family labels, file
/// paths, expected answers, or a preferred side. The builder has no access to
/// any of them — its only inputs are the frozen merge, the selection result
/// and the policy.
///
/// Serialization is canonical (sorted keys, stable ordering), so the same
/// frozen merge always yields the same bytes and the same payload hash.
/// </summary>
public sealed class ContextBuilder
{
    private readonly FrozenMerge _frozen;
    private readonly SelectionResult _selection;
    private readonly ContextPolicy _policy;
    private readonly Dictionary<string, string?> _previous;

    public ContextBuilder(FrozenMerge frozen, SelectionResult selection, ContextPolicy? policy = null)
    {
        _frozen = frozen;
        _selection = selection;
        _policy = policy ?? new ContextPolicy();
        _previous = ComputePreviousValues(frozen);
    }

    /// <summary>Builds the tasks for every candidate of the selection, in candidate order.</summary>
    public IReadOnlyList<ContextTask> BuildAll() => _selection.Candidates.Select(Build).ToList();

    /// <summary>Builds the immutable analysis task for one candidate.</summary>
    public ContextTask Build(Candidate candidate)
    {
        var stateBased = SelectionMethods.IsStateBased(_selection.Method);
        var selected = new SortedSet<string>(candidate.Elements, StringComparer.Ordinal);
        var known = KnownElementIds();

        var payload = new JsonObject
        {
            ["candidateId"] = candidate.Id,
            ["heads"] = new JsonObject
            {
                ["base"] = _frozen.Heads.Base,
                ["left"] = _frozen.Heads.Left,
                ["right"] = _frozen.Heads.Right
            },
            ["representation"] = stateBased ? "state-differences" : "operations",
            ["selection"] = new JsonObject
            {
                ["method"] = _selection.Method,
                ["radius"] = _selection.Policy.Radius,
                ["reasons"] = ToArray(candidate.Reasons)
            },
            ["requirements"] = ToArray(_policy.Requirements)
        };

        var referenced = new SortedSet<string>(StringComparer.Ordinal);

        // Elements: base state and both branch states, with explicit markers.
        var elements = new JsonArray();
        foreach (var id in selected)
        {
            if (!known.Contains(id))
            {
                continue; // reported below as an UNKNOWN external reference
            }

            var baseNode = Project(_frozen.Base, id, referenced);
            var leftNode = Project(_frozen.Left, id, referenced);
            var rightNode = Project(_frozen.Right, id, referenced);
            elements.Add(new JsonObject
            {
                ["id"] = id,
                ["base"] = baseNode,
                ["left"] = SameAs(leftNode, baseNode) ? "UNCHANGED" : leftNode,
                ["right"] = SameAs(rightNode, baseNode) ? "UNCHANGED" : rightNode
            });
        }

        payload["elements"] = elements;

        // Edges among the selected elements; direction and snapshot are evidence.
        var edges = new JsonArray();
        foreach (var edge in _selection.Graph.Edges.Where(e => e.Kind != EdgeKind.Type))
        {
            if (selected.Contains(edge.Source) && selected.Contains(edge.Target))
            {
                edges.Add(new JsonObject
                {
                    ["source"] = edge.Source,
                    ["relation"] = edge.Relation,
                    ["target"] = edge.Target,
                    ["kind"] = edge.Kind.ToString(),
                    ["snapshots"] = ToArray(edge.Snapshots)
                });
            }
        }

        payload["edges"] = edges;

        // Evidence of both branches, in branch order.
        var leftUnits = candidate.Left.Select(_selection.Unit).ToList();
        var rightUnits = candidate.Right.Select(_selection.Unit).ToList();
        payload[stateBased ? "leftChanges" : "leftOperations"] = Evidence(leftUnits, referenced);
        payload[stateBased ? "rightChanges" : "rightOperations"] = Evidence(rightUnits, referenced);

        if (_policy.IncludeStaticHints && !stateBased)
        {
            var inCandidate = candidate.Left.Concat(candidate.Right).ToHashSet(StringComparer.Ordinal);
            var hints = new JsonArray();
            foreach (var conflict in _frozen.NativeConflicts.Where(c =>
                         inCandidate.Contains(c.LeftOperationId) && inCandidate.Contains(c.RightOperationId)))
            {
                hints.Add(new JsonObject
                {
                    ["id"] = conflict.Id,
                    ["source"] = "NATIVE_SYNTACTIC_DETECTOR",
                    ["nativeType"] = conflict.NativeType,
                    ["leftOperationId"] = conflict.LeftOperationId,
                    ["rightOperationId"] = conflict.RightOperationId,
                    ["key"] = conflict.Native.ConflictKey
                });
            }

            payload["nativeConflicts"] = hints;
        }

        // References leaving the payload are marked, never silently dropped.
        var external = new JsonArray();
        var externalIds = new List<string>();
        foreach (var id in referenced.Union(selected.Where(s => !known.Contains(s))).Distinct(StringComparer.Ordinal)
                     .OrderBy(x => x, StringComparer.Ordinal))
        {
            if (selected.Contains(id) && known.Contains(id))
            {
                continue;
            }

            externalIds.Add(id);
            external.Add(new JsonObject { ["id"] = id, ["status"] = known.Contains(id) ? "OMITTED" : "UNKNOWN" });
        }

        payload["externalReferences"] = external;

        var totalElements = known.Count;
        var definedElements = selected.Count(known.Contains);
        payload["omitted"] = new JsonObject
        {
            ["elements"] = totalElements - definedElements,
            ["leftEvidence"] = _selection.Units.Count(u => u.Branch == Branch.Left) - leftUnits.Count,
            ["rightEvidence"] = _selection.Units.Count(u => u.Branch == Branch.Right) - rightUnits.Count
        };

        var json = Canonical.SerializeNode(payload);
        var estimate = TokenEstimator.Estimate(json) + _policy.ReservedTokens;
        var scoped = _selection.Method is SelectionMethods.OperationGuided or SelectionMethods.StaticOnly or SelectionMethods.StateScoped;
        var limit = scoped ? _policy.MaxScopedInputTokens : _policy.MaxFullInputTokens;

        return new ContextTask(
            candidate.Id,
            _selection.Method,
            estimate <= limit ? ContextStatus.Ready : ContextStatus.ContextLimit,
            json,
            Canonical.Sha256(json),
            estimate,
            candidate.Left,
            candidate.Right,
            selected.Where(known.Contains).ToList(),
            _selection.SourceOperations(candidate, Branch.Left),
            _selection.SourceOperations(candidate, Branch.Right),
            externalIds,
            totalElements - definedElements);
    }

    private HashSet<string> KnownElementIds() => _frozen.Base.AllElements.Keys
        .Concat(_frozen.Left.AllElements.Keys).Concat(_frozen.Right.AllElements.Keys)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>Projects one element of one snapshot; null when the element does not exist there.</summary>
    private static JsonNode? Project(ModelState state, string id, SortedSet<string> referenced)
    {
        var element = state.GetElementIncludingDeleted(id);
        if (element is null)
        {
            return null;
        }

        var properties = new JsonObject();
        foreach (var property in element.Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var text = StateDiff.Render(property);
            if (text is null)
            {
                continue;
            }

            properties[property.Name] = text;
            referenced.UnionWith(StructuralReader.VisibleReferences(property));
        }

        return new JsonObject
        {
            ["type"] = element.TypeId,
            ["alive"] = element.IsAlive,
            ["properties"] = properties
        };
    }

    private static bool SameAs(JsonNode? a, JsonNode? b) => Canonical.SerializeNode(a) == Canonical.SerializeNode(b);

    private JsonArray Evidence(IEnumerable<EvidenceUnit> units, SortedSet<string> referenced)
    {
        var array = new JsonArray();
        foreach (var unit in units)
        {
            if (unit.Operation is { } op)
            {
                var native = op.Native;
                var node = new JsonObject
                {
                    ["id"] = op.Id,
                    ["sequence"] = op.Sequence,
                    ["kind"] = native.Type.ToString(),
                    ["elementId"] = native.ElementId,
                    ["provenance"] = op.Provenance
                };

                if (native.ElementTypeId is not null)
                {
                    node["typeId"] = native.ElementTypeId;
                }

                if (native.PropertyName is not null)
                {
                    node["property"] = native.PropertyName;
                    node["previous"] = _previous.GetValueOrDefault(op.Id);
                }

                if (native.Value is not null)
                {
                    node["value"] = native.Value.Kind == ValueKind.Reference ? $"ref:{native.Value.Content}" : native.Value.Content;
                    if (native.Value.Kind == ValueKind.Reference)
                    {
                        referenced.Add(native.Value.Content);
                    }
                }

                if (native.MapKey is not null)
                {
                    node["mapKey"] = native.MapKey;
                }

                if (native.ItemId is not null)
                {
                    node["itemId"] = native.ItemId;
                    if (native.Type == OperationType.InsertListItem)
                    {
                        node["afterItemId"] = native.AfterItemId;
                    }
                }

                array.Add(node);
            }
            else if (unit.Change is { } change)
            {
                array.Add(new JsonObject
                {
                    ["id"] = change.Id,
                    ["kind"] = change.Kind.ToString(),
                    ["elementId"] = change.ElementId,
                    ["property"] = change.Property,
                    ["before"] = change.Before,
                    ["after"] = change.After
                });
            }
        }

        return array;
    }

    /// <summary>
    /// The value each property operation found in its slot (pre-state),
    /// obtained by replaying every branch from the base. This is the
    /// "old value" the interchange contract asks to retain.
    /// </summary>
    private static Dictionary<string, string?> ComputePreviousValues(FrozenMerge frozen)
    {
        var previous = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var branch in new[] { Branch.Left, Branch.Right })
        {
            var state = new ModelState("previous");
            state.ApplyAll(frozen.Native.BaseHistory);
            foreach (var op in frozen.Ops(branch))
            {
                previous[op.Id] = SlotText(state, op.Native);
                state.Apply(op.Native);
            }
        }

        return previous;
    }

    /// <summary>Human-readable content of the slot an operation addresses.</summary>
    public static string? SlotText(ModelState state, Operation op)
    {
        if (op.PropertyName is null)
        {
            return null;
        }

        var property = state.GetElementIncludingDeleted(op.ElementId)?.GetProperty(op.PropertyName);
        if (property is null)
        {
            return null;
        }

        static string V(PropertyValue v) => v.Kind == ValueKind.Reference ? $"ref:{v.Content}" : v.Content;
        switch (op.Type)
        {
            case OperationType.SetProperty or OperationType.UnsetProperty:
                return property.SingleValue is null ? null : V(property.SingleValue);
            case OperationType.AddSetItem or OperationType.RemoveSetItem:
                return op.Value is not null && property.ContainsSetValue(op.Value) ? "present" : "absent";
            case OperationType.PutMapEntry or OperationType.RemoveMapEntry:
                return op.MapKey is not null && property.MapValues.TryGetValue(op.MapKey, out var value) ? V(value) : null;
            case OperationType.InsertListItem or OperationType.RemoveListItem:
            {
                var node = op.ItemId is null ? null : property.FindNode(op.ItemId);
                return node is null ? null : node.IsDeleted ? "removed" : V(node.Value);
            }
            default:
                return null;
        }
    }

    private static JsonArray ToArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(value);
        }

        return array;
    }
}

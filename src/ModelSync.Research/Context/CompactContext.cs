using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research.Freezing;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Context;

/// <summary>How analysis tasks are put into requests (spec v3 §D2).</summary>
public static class PackingModes
{
    /// <summary>One request per task.</summary>
    public const string None = "none";
    /// <summary>Tasks are packed into requests by first-fit decreasing on their estimated size.</summary>
    public const string FirstFitDecreasing = "first-fit-decreasing";

    public static readonly IReadOnlyList<string> All = new[] { None, FirstFitDecreasing };
}

/// <summary>Bounds of the host-mediated, read-only context retrieval (spec v3 §D3).</summary>
/// <param name="MaxRounds">Retrieval rounds per task.</param>
/// <param name="MaxTurns">Analysis turns per task, retries included.</param>
/// <param name="MaxItems">Ids one request may name, and elements one answer may add.</param>
/// <param name="MaxCumulativeInputTokens">Estimated input of all turns of one task.</param>
public sealed record RetrievalPolicy(int MaxRounds = 2, int MaxTurns = 4, int MaxItems = 24, int MaxCumulativeInputTokens = 32768);

/// <summary>What the analyst asked the host to read. Every id is validated against the pinned input.</summary>
public sealed record RetrievalRequest(
    IReadOnlyList<string> Elements, IReadOnlyList<string> NeighborsOf, IReadOnlyList<string> HistoryOf, string? Search)
{
    /// <summary>Canonical key, to recognise a repeated request.</summary>
    public string Key => Canonical.ShortHash(new
    {
        e = Elements.OrderBy(x => x, StringComparer.Ordinal), n = NeighborsOf.OrderBy(x => x, StringComparer.Ordinal),
        h = HistoryOf.OrderBy(x => x, StringComparer.Ordinal), Search
    }, 16);
}

/// <summary>What one retrieval round added to a task, and what it refused.</summary>
/// <param name="Elements">Elements now defined in addition.</param>
/// <param name="History">Bundles now shown with every event.</param>
/// <param name="Related">Changed bundles found by the search (read-only context, not citable).</param>
/// <param name="Rejected">Requested ids that are unknown or out of scope.</param>
/// <param name="Omitted">Items left out by the item cap.</param>
/// <param name="NewFacts">False when the round added nothing the task did not already hold.</param>
public sealed record RetrievalRound(
    IReadOnlyList<string> Elements, IReadOnlyList<string> History, IReadOnlyList<string> Related,
    IReadOnlyList<string> Rejected, int Omitted, bool NewFacts);

/// <summary>The accumulated extra context of one task across retrieval rounds.</summary>
public sealed record RetrievedContext(
    IReadOnlyList<string> Elements, IReadOnlyList<string> History, IReadOnlyList<string> Related, IReadOnlyList<RetrievalRound> Rounds)
{
    public static readonly RetrievedContext Empty = new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<RetrievalRound>());
}

/// <summary>One request of the compact protocol: one or several tasks over shared fact tables.</summary>
/// <param name="Id">Stable id (hash of the task ids).</param>
/// <param name="TaskIds">The tasks in the request, in order.</param>
/// <param name="PayloadJson">Canonical payload.</param>
/// <param name="PayloadHash">SHA-256 of the payload.</param>
/// <param name="EstimatedInputTokens">Estimated payload tokens including the reserve (characters / 4; an estimate).</param>
public sealed record ContextPack(string Id, IReadOnlyList<string> TaskIds, string PayloadJson, string PayloadHash, int EstimatedInputTokens);

/// <summary>
/// The compact context of the optimization arms (protocol <c>analysis/2</c>, spec v3 §D1).
///
/// <para>A payload holds one or several tasks and three shared tables, each fact once:
/// the changes of both branches (bundles with their effects, or state differences), and the
/// elements they concern. An element is given with its base content and, per branch, only what
/// that branch changed (<c>UNCHANGED</c>, <c>ABSENT</c>, or the changed properties). A collection
/// with more than <see cref="InlineMembers"/> members is given by its size and by the members
/// that are part of the payload; the number left out is stated. References leaving the payload
/// are listed. Structural relations are the reference-valued properties of the elements shown —
/// there is no separate edge table.</para>
///
/// <para>Nothing is removed to meet a cap: pre-state values, history flags and the evidence of
/// the other branch are always there, and a payload over budget is <c>CONTEXT_LIMIT</c>.</para>
///
/// <para>Like <see cref="ContextBuilder"/>, this builder sees the frozen merge, the selection and
/// the policy only — no oracle, case id, path or expected answer can reach a payload.</para>
/// </summary>
public sealed class CompactContextBuilder
{
    /// <summary>Protocol id written into every payload.</summary>
    public const string Protocol = "analysis/2";

    /// <summary>Collections up to this size are rendered in full.</summary>
    public const int InlineMembers = 12;

    private readonly FrozenMerge _frozen;
    private readonly SelectionResult _selection;
    private readonly ContextPolicy _policy;
    private readonly bool _eventView;
    private readonly RetrievalPolicy? _retrieval;
    private readonly HashSet<string> _known;
    private readonly bool _stateBased;
    private readonly Dictionary<string, Candidate> _candidates;
    private Dictionary<string, List<string>>? _neighbours;

    /// <param name="frozen">The pinned merge.</param>
    /// <param name="selection">The selection of an optimization arm.</param>
    /// <param name="policy">Budgets and shared requirements.</param>
    /// <param name="eventView">Serialize every event of every effect instead of the net effect with flagged history.</param>
    /// <param name="retrieval">Set for the adaptive arm: the payload then tells the analyst that it may ask for context.</param>
    public CompactContextBuilder(
        FrozenMerge frozen, SelectionResult selection, ContextPolicy? policy = null, bool eventView = false, RetrievalPolicy? retrieval = null)
    {
        _frozen = frozen;
        _selection = selection;
        _policy = policy ?? new ContextPolicy();
        _eventView = eventView;
        _retrieval = retrieval;
        _stateBased = selection.Bundles is null;
        _known = frozen.Base.AllElements.Keys.Concat(frozen.Left.AllElements.Keys).Concat(frozen.Right.AllElements.Keys)
            .ToHashSet(StringComparer.Ordinal);
        _candidates = selection.Candidates.ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    /// <summary>The token limit that applies to one request of this arm.</summary>
    public int Limit => SelectionMethods.IsSingleTask(_selection.Method) ? _policy.MaxFullInputTokens : _policy.MaxScopedInputTokens;

    /// <summary>One task per candidate, in candidate order. Each carries its payload as a request of its own.</summary>
    public IReadOnlyList<ContextTask> BuildAll() => _selection.Candidates.Select(c => Build(c)).ToList();

    /// <summary>Builds the task of one candidate, optionally extended by retrieved context.</summary>
    public ContextTask Build(Candidate candidate, RetrievedContext? retrieved = null, int roundsLeft = 0)
    {
        var (json, defined, external) = Payload(new[] { candidate }, retrieved, roundsLeft);
        var estimate = TokenEstimator.Estimate(json) + _policy.ReservedTokens;
        return new ContextTask(
            candidate.Id, _selection.Method,
            estimate <= Limit ? ContextStatus.Ready : ContextStatus.ContextLimit,
            json, Canonical.Sha256(json), estimate,
            candidate.Left, candidate.Right, defined,
            _selection.SourceOperations(candidate, Branch.Left), _selection.SourceOperations(candidate, Branch.Right),
            external, _known.Count - defined.Count);
    }

    /// <summary>Builds one request for several tasks over shared tables.</summary>
    public ContextPack Pack(IReadOnlyList<ContextTask> tasks)
    {
        var (json, _, _) = Payload(tasks.Select(t => _candidates[t.CandidateId]).ToList(), null, 0);
        return new ContextPack(
            "p-" + Canonical.ShortHash(tasks.Select(t => t.CandidateId).ToList(), 12),
            tasks.Select(t => t.CandidateId).ToList(), json, Canonical.Sha256(json),
            TokenEstimator.Estimate(json) + _policy.ReservedTokens);
    }

    /// <summary>
    /// Deterministic first-fit decreasing: tasks sorted by estimated size (largest first, ties by
    /// id) go into the first request that still has room. A task that does not fit a request on
    /// its own is not packed — it already carries <c>CONTEXT_LIMIT</c>. The capacity check uses the
    /// sum of the single-task sizes, which over-estimates a pack (shared facts are stored once),
    /// so a planned pack never exceeds the limit.
    /// </summary>
    public IReadOnlyList<ContextPack> PackAll(IReadOnlyList<ContextTask> tasks, string mode, int maxTasksPerPack)
    {
        var ready = tasks.Where(t => t.Status == ContextStatus.Ready).ToList();
        if (mode == PackingModes.None || SelectionMethods.IsSingleTask(_selection.Method))
        {
            return ready.Select(t => new ContextPack("p-" + Canonical.ShortHash(new[] { t.CandidateId }, 12),
                new[] { t.CandidateId }, t.PayloadJson, t.PayloadHash, t.EstimatedInputTokens)).ToList();
        }

        var bins = new List<(List<ContextTask> Tasks, int Used)>();
        var capacity = Limit - _policy.ReservedTokens;
        foreach (var task in ready.OrderByDescending(t => t.EstimatedInputTokens).ThenBy(t => t.CandidateId, StringComparer.Ordinal))
        {
            var size = task.EstimatedInputTokens - _policy.ReservedTokens;
            var index = bins.FindIndex(b => b.Used + size <= capacity && b.Tasks.Count < maxTasksPerPack);
            if (index < 0)
            {
                bins.Add((new List<ContextTask> { task }, size));
            }
            else
            {
                bins[index].Tasks.Add(task);
                bins[index] = (bins[index].Tasks, bins[index].Used + size);
            }
        }

        return bins.Select(b => Pack(b.Tasks.OrderBy(t => t.CandidateId, StringComparer.Ordinal).ToList())).ToList();
    }

    /// <summary>
    /// Serves one context request from the pinned input (spec v3 §D3): elements by id, the
    /// neighbours of elements (one edge, type edges excluded), the event history of bundles, and
    /// a token search over the changed bundles. Unknown ids are rejected, the item cap is
    /// enforced, and the answer says what was left out. Nothing outside the frozen merge is read.
    /// </summary>
    public (RetrievedContext Context, RetrievalRound Round) Retrieve(
        Candidate candidate, IReadOnlyCollection<string> defined, RetrievedContext previous, RetrievalRequest request, RetrievalPolicy policy)
    {
        var rejected = new List<string>();
        var omitted = 0;
        var have = defined.Concat(previous.Elements).ToHashSet(StringComparer.Ordinal);
        var elements = new List<string>();
        void Add(string id)
        {
            if (have.Contains(id) || elements.Contains(id))
            {
                return;
            }

            if (elements.Count >= policy.MaxItems)
            {
                omitted++;
                return;
            }

            elements.Add(id);
        }

        foreach (var id in request.Elements.Take(policy.MaxItems))
        {
            if (!_known.Contains(id))
            {
                rejected.Add(id);
            }
            else
            {
                Add(id);
            }
        }

        omitted += Math.Max(0, request.Elements.Count - policy.MaxItems);
        foreach (var id in request.NeighborsOf.Take(policy.MaxItems))
        {
            if (!_known.Contains(id))
            {
                rejected.Add(id);
                continue;
            }

            foreach (var neighbour in Neighbours(id))
            {
                Add(neighbour);
            }
        }

        var history = new List<string>();
        foreach (var id in request.HistoryOf.Take(policy.MaxItems))
        {
            if (_selection.Bundles?.Bundle(id) is null)
            {
                rejected.Add(id); // unknown, or an arm without recorded history
            }
            else if (!previous.History.Contains(id) && !history.Contains(id))
            {
                history.Add(id);
            }
        }

        var related = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Search) && _selection.Bundles is { } view)
        {
            var query = Lexical.Tokens(request.Search!).ToHashSet(StringComparer.Ordinal);
            var shown = _selection.PresentedIds(candidate, Branch.Left).Concat(_selection.PresentedIds(candidate, Branch.Right))
                .Concat(previous.Related).ToHashSet(StringComparer.Ordinal);
            related.AddRange(view.Bundles
                .Select(b => (Bundle: b, Hits: BundleTokens(b).Count(query.Contains)))
                .Where(x => x.Hits > 0 && !shown.Contains(x.Bundle.Id))
                .OrderByDescending(x => x.Hits).ThenBy(x => x.Bundle.Id, StringComparer.Ordinal)
                .Take(5).Select(x => x.Bundle.Id));
        }

        var round = new RetrievalRound(elements, history, related, rejected, omitted, elements.Count + history.Count + related.Count > 0);
        var context = new RetrievedContext(
            previous.Elements.Concat(elements).ToList(), previous.History.Concat(history).ToList(),
            previous.Related.Concat(related).ToList(), previous.Rounds.Append(round).ToList());
        return (context, round);
    }

    private IEnumerable<string> BundleTokens(ChangeBundle bundle)
    {
        var head = bundle.Branch == Branch.Left ? _frozen.Left : _frozen.Right;
        var texts = bundle.Effects.SelectMany(e => new[] { e.Property, e.Old, e.New, e.Key }).Append(bundle.ElementTypeId)
            .Concat(head.GetElementIncludingDeleted(bundle.ElementId)?.Properties.Values
                .Where(p => p.SingleValue is { Kind: not ValueKind.Reference }).Select(p => (string?)p.SingleValue!.Content) ?? Enumerable.Empty<string?>());
        return texts.Where(t => !string.IsNullOrWhiteSpace(t)).SelectMany(t => Lexical.Tokens(t!)).Distinct(StringComparer.Ordinal);
    }

    private IReadOnlyList<string> Neighbours(string id)
    {
        if (_neighbours is null)
        {
            _neighbours = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var edge in _selection.Graph.Edges.Where(e => e.Kind != EdgeKind.Type))
            {
                void Link(string a, string b)
                {
                    if (!_neighbours.TryGetValue(a, out var list))
                    {
                        _neighbours[a] = list = new List<string>();
                    }

                    if (!list.Contains(b))
                    {
                        list.Add(b);
                    }
                }

                Link(edge.Source, edge.Target);
                Link(edge.Target, edge.Source);
            }
        }

        return _neighbours.TryGetValue(id, out var found) ? found : new List<string>();
    }

    private (string Json, IReadOnlyList<string> Defined, IReadOnlyList<string> External) Payload(
        IReadOnlyList<Candidate> candidates, RetrievedContext? retrieved, int roundsLeft)
    {
        var selected = new SortedSet<string>(candidates.SelectMany(c => c.Elements), StringComparer.Ordinal);
        if (retrieved is not null)
        {
            selected.UnionWith(retrieved.Elements);
        }

        var payload = new JsonObject
        {
            ["protocol"] = Protocol,
            ["heads"] = new JsonObject { ["base"] = _frozen.Heads.Base, ["left"] = _frozen.Heads.Left, ["right"] = _frozen.Heads.Right },
            ["representation"] = _stateBased ? "state-differences" : _eventView ? "bundles-with-events" : "bundles",
            ["method"] = _selection.Method,
            ["requirements"] = Array(_policy.Requirements)
        };

        var referenced = new SortedSet<string>(StringComparer.Ordinal);
        var tasks = new JsonArray();
        var leftIds = new List<string>();
        var rightIds = new List<string>();
        foreach (var candidate in candidates)
        {
            var left = _selection.PresentedIds(candidate, Branch.Left);
            var right = _selection.PresentedIds(candidate, Branch.Right);
            leftIds.AddRange(left);
            rightIds.AddRange(right);
            var task = new JsonObject
            {
                ["taskId"] = candidate.Id,
                ["reasons"] = Array(candidate.Reasons),
                ["left"] = Array(left),
                ["right"] = Array(right),
                ["elements"] = Array(candidate.Elements.Where(_known.Contains))
            };

            if (_policy.IncludeStaticHints && !_stateBased)
            {
                var hints = new JsonArray();
                foreach (var (l, r) in candidate.MandatoryPairs)
                {
                    hints.Add(new JsonObject { ["source"] = "NATIVE_SYNTACTIC_DETECTOR", ["left"] = l, ["right"] = r });
                }

                task["nativeConflicts"] = hints;
            }

            tasks.Add(task);
        }

        payload["tasks"] = tasks;
        payload["left"] = Changes(leftIds.Distinct(StringComparer.Ordinal), retrieved, referenced);
        payload["right"] = Changes(rightIds.Distinct(StringComparer.Ordinal), retrieved, referenced);

        var elements = new JsonArray();
        foreach (var id in selected.Where(_known.Contains))
        {
            elements.Add(new JsonObject
            {
                ["id"] = id,
                ["base"] = Whole(_frozen.Base, id, selected, referenced),
                ["left"] = Branched(_frozen.Left, id, selected, referenced),
                ["right"] = Branched(_frozen.Right, id, selected, referenced)
            });
        }

        payload["elements"] = elements;

        var omittedReferences = new JsonArray();
        var unknown = new JsonArray();
        var external = new List<string>();
        foreach (var id in referenced.Union(selected.Where(s => !_known.Contains(s))).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (selected.Contains(id) && _known.Contains(id))
            {
                continue;
            }

            external.Add(id);
            (_known.Contains(id) ? omittedReferences : unknown).Add(id);
        }

        payload["externalReferences"] = new JsonObject { ["omitted"] = omittedReferences, ["unknown"] = unknown };
        var shownLeft = candidates.SelectMany(c => c.Left).Distinct(StringComparer.Ordinal).Count();
        var shownRight = candidates.SelectMany(c => c.Right).Distinct(StringComparer.Ordinal).Count();
        payload["omitted"] = new JsonObject
        {
            ["elements"] = _known.Count - selected.Count(_known.Contains),
            ["leftEvidence"] = _selection.Units.Count(u => u.Branch == Branch.Left) - shownLeft,
            ["rightEvidence"] = _selection.Units.Count(u => u.Branch == Branch.Right) - shownRight
        };

        if (_retrieval is not null)
        {
            payload["retrieval"] = new JsonObject
            {
                ["roundsLeft"] = roundsLeft,
                ["maxItems"] = _retrieval.MaxItems,
                ["reads"] = Array(new[] { "elements", "neighborsOf", "historyOf", "search" })
            };
        }

        if (retrieved is { Rounds.Count: > 0 })
        {
            var related = new JsonArray();
            foreach (var id in retrieved.Related)
            {
                var bundle = _selection.Bundles!.Bundle(id)!;
                var node = BundleSerializer.Net(bundle);
                node["branch"] = bundle.Branch == Branch.Left ? "left" : "right";
                node["citable"] = false;
                related.Add(node);
            }

            payload["retrieved"] = new JsonObject
            {
                ["rounds"] = retrieved.Rounds.Count,
                ["elements"] = Array(retrieved.Elements),
                ["history"] = Array(retrieved.History),
                ["related"] = related,
                ["rejected"] = Array(retrieved.Rounds.SelectMany(r => r.Rejected).Distinct(StringComparer.Ordinal)),
                ["omitted"] = retrieved.Rounds.Sum(r => r.Omitted)
            };
        }

        return (Canonical.SerializeNode(payload), selected.Where(_known.Contains).ToList(), external);
    }

    private JsonArray Changes(IEnumerable<string> ids, RetrievedContext? retrieved, SortedSet<string> referenced)
    {
        var array = new JsonArray();
        foreach (var id in ids)
        {
            if (_selection.Bundles?.Bundle(id) is { } bundle)
            {
                array.Add(_eventView || retrieved?.History.Contains(id) == true ? BundleSerializer.Events(bundle) : BundleSerializer.Net(bundle));
                referenced.Add(bundle.ElementId);
                referenced.UnionWith(bundle.OwnersBefore);
                referenced.UnionWith(bundle.OwnersAfter);
                foreach (var atom in bundle.Effects)
                {
                    referenced.Add(atom.ElementId);
                    referenced.UnionWith(atom.ReferenceEndpoints);
                    referenced.UnionWith(atom.TransientEndpoints);
                }
            }
            else
            {
                var change = _selection.Unit(id).Change!;
                array.Add(new JsonObject
                {
                    ["id"] = change.Id,
                    ["kind"] = change.Kind.ToString(),
                    ["element"] = change.ElementId,
                    ["property"] = change.Property,
                    ["before"] = change.Before,
                    ["after"] = change.After
                });
                referenced.Add(change.ElementId);
            }
        }

        return array;
    }

    /// <summary>An element of one snapshot in full (collections compacted); null when it does not exist there.</summary>
    private static JsonNode? Whole(ModelState state, string id, ISet<string> selected, SortedSet<string> referenced)
    {
        var element = state.GetElementIncludingDeleted(id);
        if (element is null)
        {
            return null;
        }

        var properties = new JsonObject();
        foreach (var property in element.Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (Render(property, selected, referenced) is { } node)
            {
                properties[property.Name] = node;
            }
        }

        var result = new JsonObject { ["type"] = element.TypeId };
        if (!element.IsAlive)
        {
            result["alive"] = false;
        }

        result["properties"] = properties;
        return result;
    }

    /// <summary>What a branch made of an element: UNCHANGED, ABSENT, the whole element if the branch created it, or its changed properties.</summary>
    private JsonNode Branched(ModelState head, string id, ISet<string> selected, SortedSet<string> referenced)
    {
        var before = _frozen.Base.GetElementIncludingDeleted(id);
        var after = head.GetElementIncludingDeleted(id);
        if (after is null)
        {
            return "ABSENT";
        }

        if (before is null)
        {
            return Whole(head, id, selected, referenced)!;
        }

        var changed = new JsonObject();
        foreach (var name in before.Properties.Keys.Concat(after.Properties.Keys).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            var a = before.GetProperty(name);
            var b = after.GetProperty(name);
            if (StateDiff.Render(a) == StateDiff.Render(b))
            {
                continue;
            }

            changed[name] = Difference(a, b, selected, referenced);
        }

        if (changed.Count == 0 && before.IsAlive == after.IsAlive)
        {
            return "UNCHANGED";
        }

        var result = new JsonObject();
        if (before.IsAlive != after.IsAlive)
        {
            result["alive"] = after.IsAlive;
        }

        result["changed"] = changed;
        return result;
    }

    private static JsonNode? Render(PropertyState property, ISet<string> selected, SortedSet<string> referenced)
    {
        var text = StateDiff.Render(property);
        if (text is null)
        {
            return null;
        }

        var members = Members(property);
        if (members.Count <= InlineMembers)
        {
            referenced.UnionWith(StructuralReader.VisibleReferences(property));
            return text;
        }

        var shown = members.Where(m => Reference(m) is { } target && selected.Contains(target)).ToList();
        referenced.UnionWith(shown.Select(m => Reference(m)!));
        if (property.SingleValue is { Kind: ValueKind.Reference } single)
        {
            referenced.Add(single.Content);
        }

        return new JsonObject { ["size"] = members.Count, ["shown"] = Array(shown), ["omitted"] = members.Count - shown.Count };
    }

    private static JsonNode? Difference(PropertyState? before, PropertyState? after, ISet<string> selected, SortedSet<string> referenced)
    {
        var a = before is null ? new List<string>() : Members(before);
        var b = after is null ? new List<string>() : Members(after);
        if (a.Count <= InlineMembers && b.Count <= InlineMembers)
        {
            if (after is not null)
            {
                referenced.UnionWith(StructuralReader.VisibleReferences(after));
            }

            return StateDiff.Render(after);
        }

        // A large collection: its member changes, not its content. Identity and order of list
        // items are in the effects of the change itself.
        var added = b.Except(a, StringComparer.Ordinal).ToList();
        var removed = a.Except(b, StringComparer.Ordinal).ToList();
        foreach (var member in added.Concat(removed).Take(2 * InlineMembers))
        {
            if (Reference(member) is { } target)
            {
                referenced.Add(target);
            }
        }

        var node = new JsonObject
        {
            ["size"] = b.Count,
            ["added"] = Array(added.Take(InlineMembers)),
            ["removed"] = Array(removed.Take(InlineMembers))
        };
        var cut = Math.Max(0, added.Count - InlineMembers) + Math.Max(0, removed.Count - InlineMembers);
        if (cut > 0)
        {
            node["omitted"] = cut;
        }

        return node;
    }

    private static List<string> Members(PropertyState property)
    {
        static string V(PropertyValue v) => v.Kind == ValueKind.Reference ? $"ref:{v.Content}" : v.Content;
        var members = new List<string>();
        members.AddRange(property.SetValues.Select(V).OrderBy(v => v, StringComparer.Ordinal));
        members.AddRange(property.MapValues.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {V(p.Value)}"));
        members.AddRange(property.ListItems.Select(n => V(n.Value)));
        return members;
    }

    private static string? Reference(string member)
    {
        var index = member.IndexOf("ref:", StringComparison.Ordinal);
        return index < 0 ? null : member[(index + 4)..];
    }

    private static JsonArray Array(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(value);
        }

        return array;
    }
}

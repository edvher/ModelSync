namespace ModelSync.Research.Selection;

/// <summary>The selection/representation arms of the study (contract §"Candidate selection algorithm", spec §8).</summary>
public static class SelectionMethods
{
    /// <summary>Proposed method: native conflict seeds plus footprint/neighbourhood joins over operations.</summary>
    public const string OperationGuided = "operation-guided";
    /// <summary>Ablation: only native syntactic conflict pairs seed candidates.</summary>
    public const string StaticOnly = "static-only";
    /// <summary>All changed evidence in one task; context limited to directly changed elements.</summary>
    public const string ChangedOnly = "changed-only";
    /// <summary>All operations and the complete structural context in one task.</summary>
    public const string OperationsFull = "operations-full";
    /// <summary>Same joins as operation-guided, but over state-derived differences (no recorded history).</summary>
    public const string StateScoped = "state-scoped";
    /// <summary>All state-derived differences and the complete structural context in one task.</summary>
    public const string StateFull = "state-full";

    // ---- Arms of the optimization study (spec v3 §G3). None of them is run by default.

    /// <summary>As operations-full, with the compact bundle representation (compaction without selection).</summary>
    public const string OperationsCompactFull = "operations-compact-full";
    /// <summary>As changed-only, with the compact bundle representation.</summary>
    public const string ChangedCompact = "changed-compact";
    /// <summary>The V1 selector unchanged, with compact evidence and compact context.</summary>
    public const string OperationGuidedCompact = "operation-guided-compact";
    /// <summary>As state-scoped, with the compact context; it never sees operation history.</summary>
    public const string StateCompact = "state-compact";
    /// <summary>Weighted typed interaction graph and local tasks; no lexical or global discovery.</summary>
    public const string OperationGuidedTyped = "operation-guided-typed";
    /// <summary>Typed graph plus offline lexical retrieval.</summary>
    public const string OperationGuidedHybrid = "operation-guided-hybrid";
    /// <summary>Hybrid plus one global discovery call over the change inventory.</summary>
    public const string OperationGuidedGlobal = "operation-guided-global";
    /// <summary>Hybrid plus bounded, host-mediated context retrieval.</summary>
    public const string OperationGuidedAdaptive = "operation-guided-adaptive";
    /// <summary>The typed selector over state differences only: the matched state arm of the V2 selection.</summary>
    public const string StateScopedV2 = "state-scoped-v2";

    /// <summary>The six arms of the first study, in report order. This is the default set and it does not grow.</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        StateFull, OperationsFull, StateScoped, StaticOnly, ChangedOnly, OperationGuided
    };

    /// <summary>The arms added by the optimization study, in report order. Selectable, never a default.</summary>
    public static readonly IReadOnlyList<string> V2 = new[]
    {
        OperationsCompactFull, ChangedCompact, OperationGuidedCompact, StateCompact,
        OperationGuidedTyped, OperationGuidedHybrid, OperationGuidedGlobal, OperationGuidedAdaptive, StateScopedV2
    };

    /// <summary>Every selectable arm: the six legacy arms followed by the optimization arms.</summary>
    public static readonly IReadOnlyList<string> Known = All.Concat(V2).ToList();

    /// <summary>True for an arm of the optimization study (compact protocol <c>analysis/2</c>).</summary>
    public static bool IsV2(string method) => V2.Contains(method);

    /// <summary>True for the arms that use the hybrid selector instead of the V1 joins.</summary>
    public static bool UsesHybridSelector(string method) =>
        method is OperationGuidedTyped or OperationGuidedHybrid or OperationGuidedGlobal or OperationGuidedAdaptive or StateScopedV2;

    /// <summary>True for the arms whose evidence units are state differences rather than operations.</summary>
    public static bool IsStateBased(string method) => method is StateScoped or StateFull or StateCompact or StateScopedV2;

    /// <summary>True for the arms that put everything into one task under the full-context limit.</summary>
    public static bool IsSingleTask(string method) =>
        method is StateFull or OperationsFull or ChangedOnly or OperationsCompactFull or ChangedCompact;

    /// <summary>The pure-selector method a study arm maps onto (state arms reuse the operation algorithms).</summary>
    public static string CoreMethod(string method) => method switch
    {
        StateScoped or StateCompact => OperationGuided,
        StateFull => OperationsFull,
        OperationsCompactFull => OperationsFull,
        ChangedCompact => ChangedOnly,
        OperationGuidedCompact => OperationGuided,
        _ => method
    };
}

/// <summary>Why two cross-branch evidence units were joined into a candidate.</summary>
public static class SelectionReasons
{
    /// <summary>The native syntactic detector links the pair (always seeded, regardless of radius or hubs).</summary>
    public const string Static = "STATIC";
    /// <summary>Both direct footprints contain the same element (target, owner or reference endpoint).</summary>
    public const string DirectOverlap = "DIRECT_OVERLAP";
    /// <summary>The footprints only meet after expanding through structural edges.</summary>
    public const string NeighborhoodOverlap = "NEIGHBORHOOD_OVERLAP";
}

/// <summary>A selector input unit: an operation (or state difference) with its direct footprint.</summary>
public sealed record SelectorOperation(string Id, IReadOnlyCollection<string> Footprint);

/// <summary>An undirected traversable relation between two model elements.</summary>
public sealed record SelectorEdge(string Source, string Target);

/// <summary>One joined cross-branch pair inside a candidate, with the evidence for the join.</summary>
/// <param name="Left">Left unit id.</param>
/// <param name="Right">Right unit id.</param>
/// <param name="Reasons">Sorted <see cref="SelectionReasons"/> values.</param>
/// <param name="Via">Sorted elements at which the (expanded) footprints intersect; empty for purely static pairs.</param>
public sealed record CandidatePair(string Left, string Right, IReadOnlyList<string> Reasons, IReadOnlyList<string> Via);

/// <summary>
/// A candidate analysis task: a deterministic bipartite connected component of
/// potentially interacting changes. A candidate is NOT a confirmed conflict
/// and NOT a decision group.
/// </summary>
/// <param name="Id">Stable id: hash of the ordered left and right unit ids.</param>
/// <param name="Left">Left unit ids in branch order.</param>
/// <param name="Right">Right unit ids in branch order.</param>
/// <param name="Elements">Sorted selected element ids (direct footprints plus, for scoped methods, the expanded neighbourhood).</param>
/// <param name="Reasons">Sorted union of join reasons.</param>
/// <param name="MandatoryPairs">Native conflict pairs fully contained in this candidate.</param>
/// <param name="Pairs">The joined pairs with their evidence.</param>
public sealed record Candidate(
    string Id,
    IReadOnlyList<string> Left,
    IReadOnlyList<string> Right,
    IReadOnlyList<string> Elements,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<(string Left, string Right)> MandatoryPairs,
    IReadOnlyList<CandidatePair> Pairs);

/// <summary>
/// The deterministic batch candidate selector — a line-by-line port of the
/// research kit's executable reference (<c>reference/contracts.py: select</c>),
/// verified against the kit's fixtures and smoke results.
///
/// Algorithm (operation-guided):
/// <list type="number">
/// <item>Build an undirected adjacency over the supplied edges, dropping every edge that touches a hub.</item>
/// <item>Expand each unit's direct footprint through at most <c>radius</c> edges (hubs are removed from the seed, so nothing is ever joined <em>through</em> a hub).</item>
/// <item>Invert: element → left units, element → right units; every element present in both indexes joins the corresponding pairs
/// (<see cref="SelectionReasons.DirectOverlap"/> if the element is in both direct footprints, otherwise <see cref="SelectionReasons.NeighborhoodOverlap"/>).</item>
/// <item>Union the native conflict pairs (<see cref="SelectionReasons.Static"/>) — these are seeded unconditionally.</item>
/// <item>Candidates are the connected components of the resulting bipartite pair graph.</item>
/// </list>
/// Note on distance: two footprints expanded by radius k can meet across a
/// path of up to 2k edges. Radius is an expansion bound per unit, not a
/// pair distance.
///
/// The selector never sees an oracle, a case label or an expected answer.
/// </summary>
public static class CandidateSelector
{
    /// <summary>Selects candidates. See the class remarks for the algorithm.</summary>
    /// <param name="left">Left units in branch order.</param>
    /// <param name="right">Right units in branch order.</param>
    /// <param name="edges">Traversable structural edges (union of base and both branch states, plus intermediate edit dependencies).</param>
    /// <param name="staticPairs">Native conflict pairs (left id, right id).</param>
    /// <param name="radius">Expansion bound per unit, ≥ 0.</param>
    /// <param name="hubs">Elements never used for joining (package/root hubs).</param>
    /// <param name="method">One of operation-guided, static-only, changed-only, operations-full.</param>
    public static IReadOnlyList<Candidate> Select(
        IReadOnlyList<SelectorOperation> left,
        IReadOnlyList<SelectorOperation> right,
        IEnumerable<SelectorEdge> edges,
        IEnumerable<(string Left, string Right)>? staticPairs = null,
        int radius = 1,
        IEnumerable<string>? hubs = null,
        string method = SelectionMethods.OperationGuided)
    {
        if (radius < 0)
        {
            throw new ArgumentException("invalid radius", nameof(radius));
        }

        if (method is not (SelectionMethods.OperationGuided or SelectionMethods.StaticOnly or
            SelectionMethods.ChangedOnly or SelectionMethods.OperationsFull))
        {
            throw new ArgumentException("unknown method", nameof(method));
        }

        var ops = left.Concat(right).ToList();
        var ids = ops.Select(o => o.Id).ToList();
        if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count())
        {
            throw new ArgumentException("duplicate operation ID");
        }

        var leftIds = left.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var rightIds = right.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var statics = (staticPairs ?? Array.Empty<(string, string)>()).ToList();
        foreach (var (a, b) in statics)
        {
            if (!leftIds.Contains(a) || !rightIds.Contains(b))
            {
                throw new ArgumentException("invalid static pair");
            }
        }

        var hubSet = (hubs ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
        var edgeList = edges.ToList();
        var graph = BuildAdjacency(edgeList, hubSet);

        var direct = ops.ToDictionary(o => o.Id, o => o.Footprint.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var expanded = ids.ToDictionary(id => id, id => Expand(direct[id], graph, hubSet, radius), StringComparer.Ordinal);

        // (left, right) -> reasons and the elements the join went through.
        var reasons = new Dictionary<(string, string), (SortedSet<string> Reasons, SortedSet<string> Via)>();
        (SortedSet<string> Reasons, SortedSet<string> Via) Entry(string a, string b)
        {
            if (!reasons.TryGetValue((a, b), out var entry))
            {
                entry = (new SortedSet<string>(StringComparer.Ordinal), new SortedSet<string>(StringComparer.Ordinal));
                reasons[(a, b)] = entry;
            }

            return entry;
        }

        if (method == SelectionMethods.OperationGuided)
        {
            var leftIndex = Invert(leftIds, expanded);
            var rightIndex = Invert(rightIds, expanded);
            foreach (var (node, leftUnits) in leftIndex)
            {
                if (!rightIndex.TryGetValue(node, out var rightUnits))
                {
                    continue;
                }

                foreach (var a in leftUnits)
                {
                    foreach (var b in rightUnits)
                    {
                        var entry = Entry(a, b);
                        entry.Reasons.Add(direct[a].Contains(node) && direct[b].Contains(node)
                            ? SelectionReasons.DirectOverlap
                            : SelectionReasons.NeighborhoodOverlap);
                        entry.Via.Add(node);
                    }
                }
            }
        }

        foreach (var (a, b) in statics)
        {
            Entry(a, b).Reasons.Add(SelectionReasons.Static);
        }

        return Assemble(left, right, direct, expanded, reasons, statics, edgeList, method);
    }

    /// <summary>
    /// Turns joined pairs into candidates (connected components, element sets,
    /// stable ids). Shared by the batch selector and the incremental index so
    /// both produce byte-identical candidates from the same joins.
    /// </summary>
    internal static IReadOnlyList<Candidate> Assemble(
        IReadOnlyList<SelectorOperation> left,
        IReadOnlyList<SelectorOperation> right,
        IReadOnlyDictionary<string, HashSet<string>> direct,
        IReadOnlyDictionary<string, HashSet<string>> expanded,
        IReadOnlyDictionary<(string, string), (SortedSet<string> Reasons, SortedSet<string> Via)> reasons,
        IReadOnlyList<(string Left, string Right)> statics,
        IReadOnlyList<SelectorEdge> edgeList,
        string method)
    {
        var groups = new List<HashSet<string>>();
        if (method is SelectionMethods.ChangedOnly or SelectionMethods.OperationsFull)
        {
            // One task with every change — but only when both sides changed something.
            if (left.Count > 0 && right.Count > 0)
            {
                groups.Add(left.Concat(right).Select(o => o.Id).ToHashSet(StringComparer.Ordinal));
            }
        }
        else
        {
            groups.AddRange(ConnectedComponents(reasons.Keys));
        }

        var result = new List<Candidate>();
        foreach (var group in groups)
        {
            var l = left.Where(o => group.Contains(o.Id)).Select(o => o.Id).ToList();
            var r = right.Where(o => group.Contains(o.Id)).Select(o => o.Id).ToList();

            // Direct hub evidence is retained in the context, but hubs never join.
            var elements = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var id in group)
            {
                elements.UnionWith(direct[id]);
                if (method != SelectionMethods.ChangedOnly)
                {
                    elements.UnionWith(expanded[id]);
                }
            }

            if (method == SelectionMethods.OperationsFull)
            {
                foreach (var edge in edgeList)
                {
                    elements.Add(edge.Source);
                    elements.Add(edge.Target);
                }
            }

            var pairs = reasons
                .Where(p => group.Contains(p.Key.Item1) && group.Contains(p.Key.Item2))
                .OrderBy(p => p.Key.Item1, StringComparer.Ordinal).ThenBy(p => p.Key.Item2, StringComparer.Ordinal)
                .Select(p => new CandidatePair(p.Key.Item1, p.Key.Item2, p.Value.Reasons.ToList(), p.Value.Via.ToList()))
                .ToList();

            result.Add(new Candidate(
                Id: Canonical.ShortHash(new[] { l, r }),
                Left: l,
                Right: r,
                Elements: elements.ToList(),
                Reasons: pairs.SelectMany(p => p.Reasons).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                MandatoryPairs: statics.Where(p => group.Contains(p.Left) && group.Contains(p.Right))
                    .Distinct().OrderBy(p => p.Left, StringComparer.Ordinal).ThenBy(p => p.Right, StringComparer.Ordinal).ToList(),
                Pairs: pairs));
        }

        return result.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Undirected adjacency; edges touching a hub are dropped entirely.</summary>
    internal static Dictionary<string, HashSet<string>> BuildAdjacency(IEnumerable<SelectorEdge> edges, IReadOnlySet<string> hubs)
    {
        var graph = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            if (hubs.Contains(edge.Source) || hubs.Contains(edge.Target))
            {
                continue;
            }

            Neighbors(graph, edge.Source).Add(edge.Target);
            Neighbors(graph, edge.Target).Add(edge.Source);
        }

        return graph;
    }

    /// <summary>Breadth-first expansion of a footprint through at most <paramref name="radius"/> edges.</summary>
    internal static HashSet<string> Expand(
        IEnumerable<string> seed,
        IReadOnlyDictionary<string, HashSet<string>> graph,
        IReadOnlySet<string> hubs,
        int radius)
    {
        var visited = seed.Where(n => !hubs.Contains(n)).ToHashSet(StringComparer.Ordinal);
        var frontier = new HashSet<string>(visited, StringComparer.Ordinal);
        for (var step = 0; step < radius && frontier.Count > 0; step++)
        {
            var next = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in frontier)
            {
                if (!graph.TryGetValue(node, out var neighbors))
                {
                    continue;
                }

                foreach (var neighbor in neighbors)
                {
                    if (!visited.Contains(neighbor))
                    {
                        next.Add(neighbor);
                    }
                }
            }

            visited.UnionWith(next);
            frontier = next;
        }

        return visited;
    }

    /// <summary>Deterministic connected components over a set of (left, right) pairs.</summary>
    internal static List<HashSet<string>> ConnectedComponents(IEnumerable<(string, string)> pairs)
    {
        var adjacency = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var (a, b) in pairs)
        {
            Link(adjacency, a, b);
            Link(adjacency, b, a);
        }

        var groups = new List<HashSet<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in adjacency.Keys)
        {
            if (!seen.Add(start))
            {
                continue;
            }

            var group = new HashSet<string>(StringComparer.Ordinal) { start };
            var queue = new Queue<string>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                foreach (var next in adjacency[queue.Dequeue()])
                {
                    if (seen.Add(next))
                    {
                        group.Add(next);
                        queue.Enqueue(next);
                    }
                }
            }

            groups.Add(group);
        }

        return groups;
    }

    private static Dictionary<string, HashSet<string>> Invert(
        IEnumerable<string> ids, IReadOnlyDictionary<string, HashSet<string>> expanded)
    {
        var index = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            foreach (var node in expanded[id])
            {
                Neighbors(index, node).Add(id);
            }
        }

        return index;
    }

    private static HashSet<string> Neighbors(Dictionary<string, HashSet<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            map[key] = set;
        }

        return set;
    }

    private static void Link(SortedDictionary<string, SortedSet<string>> adjacency, string from, string to)
    {
        if (!adjacency.TryGetValue(from, out var set))
        {
            set = new SortedSet<string>(StringComparer.Ordinal);
            adjacency[from] = set;
        }

        set.Add(to);
    }
}

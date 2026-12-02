namespace ModelSync.Research.Selection;

/// <summary>
/// An incrementally maintained version of the operation-guided selector.
///
/// The batch selector recomputes every footprint expansion on each call. This
/// index keeps the adjacency, the expanded neighbourhood of every unit and
/// the inverted element → unit indexes alive across operation arrivals, and
/// only recomputes what an arriving change can affect:
/// <list type="bullet">
/// <item>A new unit is expanded once and indexed.</item>
/// <item>A withdrawn unit is removed from the inverted indexes.</item>
/// <item>A new or removed edge (a, b) invalidates exactly the units whose
/// current neighbourhood contains a or b — any other unit cannot reach the
/// edge within the radius, so its expansion is unchanged.</item>
/// </list>
/// <see cref="Candidates"/> then joins the maintained indexes and assembles
/// candidates with the same code as the batch selector, so results are
/// byte-identical to a batch recomputation (verified at every prefix by the
/// test-suite).
///
/// Scope of the incrementality claim: the footprint/neighbourhood indexes and
/// joins are incremental. Changing the hub set is a documented batch
/// fallback (<see cref="SetHubs"/> rebuilds everything), and the native
/// adapter re-derives footprints by branch replay.
/// </summary>
public sealed class IncrementalCandidateIndex
{
    private readonly int _radius;
    private HashSet<string> _hubs;

    private readonly List<SelectorOperation> _left = new();
    private readonly List<SelectorOperation> _right = new();
    private readonly Dictionary<string, HashSet<string>> _direct = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _expanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _leftIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _rightIndex = new(StringComparer.Ordinal);
    private readonly HashSet<string> _leftIds = new(StringComparer.Ordinal);

    /// <summary>Edge multiset (an edge may be asserted by several snapshots).</summary>
    private readonly Dictionary<(string, string), int> _edges = new();
    private Dictionary<string, HashSet<string>> _graph = new(StringComparer.Ordinal);
    private readonly List<(string Left, string Right)> _statics = new();

    /// <summary>Creates an empty index for a fixed radius and hub set.</summary>
    public IncrementalCandidateIndex(int radius, IEnumerable<string>? hubs = null)
    {
        if (radius < 0)
        {
            throw new ArgumentException("invalid radius", nameof(radius));
        }

        _radius = radius;
        _hubs = (hubs ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Number of footprint expansions computed so far (the work the index saves is visible here).</summary>
    public long ExpansionsComputed { get; private set; }

    /// <summary>Number of full rebuilds triggered by batch fallbacks.</summary>
    public int FullRebuilds { get; private set; }

    /// <summary>Makes a unit visible on the left (true) or right (false) branch, appended in branch order.</summary>
    public void AddOperation(bool isLeft, SelectorOperation operation)
    {
        if (_direct.ContainsKey(operation.Id))
        {
            throw new ArgumentException("duplicate operation ID");
        }

        (isLeft ? _left : _right).Add(operation);
        if (isLeft)
        {
            _leftIds.Add(operation.Id);
        }

        _direct[operation.Id] = operation.Footprint.ToHashSet(StringComparer.Ordinal);
        Reindex(operation.Id);
    }

    /// <summary>Replaces the direct footprint of an already visible unit (e.g. its target gained an owner).</summary>
    public void UpdateFootprint(string id, IReadOnlyCollection<string> footprint)
    {
        var current = _direct[id];
        if (current.SetEquals(footprint))
        {
            return;
        }

        var list = _leftIds.Contains(id) ? _left : _right;
        var position = list.FindIndex(o => o.Id == id);
        list[position] = new SelectorOperation(id, footprint);
        _direct[id] = footprint.ToHashSet(StringComparer.Ordinal);
        Reindex(id);
    }

    /// <summary>Withdraws a unit (operation undone or superseded) and every static pair that mentions it.</summary>
    public void Withdraw(string id)
    {
        if (!_direct.Remove(id))
        {
            return;
        }

        Unindex(id);
        _expanded.Remove(id);
        _left.RemoveAll(o => o.Id == id);
        _right.RemoveAll(o => o.Id == id);
        _leftIds.Remove(id);
        _statics.RemoveAll(p => p.Left == id || p.Right == id);
    }

    /// <summary>Adds a traversable edge and re-expands only the units that can reach it.</summary>
    public void AddEdge(string source, string target)
    {
        var key = Key(source, target);
        var count = _edges.GetValueOrDefault(key);
        _edges[key] = count + 1;
        if (count > 0 || _hubs.Contains(source) || _hubs.Contains(target))
        {
            return; // adjacency unchanged
        }

        Neighbors(source).Add(target);
        Neighbors(target).Add(source);
        Invalidate(source, target);
    }

    /// <summary>Removes one assertion of an edge; the adjacency changes when the last assertion disappears.</summary>
    public void RemoveEdge(string source, string target)
    {
        var key = Key(source, target);
        if (!_edges.TryGetValue(key, out var count))
        {
            return;
        }

        if (count > 1)
        {
            _edges[key] = count - 1;
            return;
        }

        _edges.Remove(key);
        if (_hubs.Contains(source) || _hubs.Contains(target))
        {
            return;
        }

        _graph.GetValueOrDefault(source)?.Remove(target);
        _graph.GetValueOrDefault(target)?.Remove(source);
        Invalidate(source, target);
    }

    /// <summary>Registers a native conflict pair as an unconditional seed.</summary>
    public void AddStaticPair(string left, string right)
    {
        if (!_statics.Contains((left, right)))
        {
            _statics.Add((left, right));
        }
    }

    /// <summary>Withdraws a native conflict pair (the conflict disappeared as histories changed).</summary>
    public void RemoveStaticPair(string left, string right) => _statics.Remove((left, right));

    /// <summary>
    /// Replaces the hub set. Hub changes can affect any neighbourhood, so this
    /// is a batch fallback: the adjacency and all expansions are rebuilt.
    /// </summary>
    public void SetHubs(IEnumerable<string> hubs)
    {
        var next = hubs.ToHashSet(StringComparer.Ordinal);
        if (next.SetEquals(_hubs))
        {
            return;
        }

        _hubs = next;
        FullRebuilds++;
        _graph = CandidateSelector.BuildAdjacency(_edges.Keys.Select(k => new SelectorEdge(k.Item1, k.Item2)), _hubs);
        _leftIndex.Clear();
        _rightIndex.Clear();
        _expanded.Clear();
        foreach (var id in _direct.Keys.ToList())
        {
            Reindex(id);
        }
    }

    /// <summary>The current candidates — identical to a batch selection over the same visible input.</summary>
    public IReadOnlyList<Candidate> Candidates()
    {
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

        foreach (var (node, leftUnits) in _leftIndex)
        {
            if (!_rightIndex.TryGetValue(node, out var rightUnits))
            {
                continue;
            }

            foreach (var a in leftUnits)
            {
                foreach (var b in rightUnits)
                {
                    var entry = Entry(a, b);
                    entry.Reasons.Add(_direct[a].Contains(node) && _direct[b].Contains(node)
                        ? SelectionReasons.DirectOverlap
                        : SelectionReasons.NeighborhoodOverlap);
                    entry.Via.Add(node);
                }
            }
        }

        foreach (var (a, b) in _statics)
        {
            Entry(a, b).Reasons.Add(SelectionReasons.Static);
        }

        return CandidateSelector.Assemble(_left, _right, _direct, _expanded, reasons, _statics,
            Array.Empty<SelectorEdge>(), SelectionMethods.OperationGuided);
    }

    /// <summary>Re-expands every unit whose neighbourhood contains one of the given elements.</summary>
    private void Invalidate(string a, string b)
    {
        var affected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in new[] { _leftIndex, _rightIndex })
        {
            foreach (var node in new[] { a, b })
            {
                if (index.TryGetValue(node, out var units))
                {
                    affected.UnionWith(units);
                }
            }
        }

        foreach (var id in affected)
        {
            Reindex(id);
        }
    }

    private void Reindex(string id)
    {
        Unindex(id);
        var expanded = CandidateSelector.Expand(_direct[id], _graph, _hubs, _radius);
        ExpansionsComputed++;
        _expanded[id] = expanded;
        var index = _leftIds.Contains(id) ? _leftIndex : _rightIndex;
        foreach (var node in expanded)
        {
            if (!index.TryGetValue(node, out var units))
            {
                units = new HashSet<string>(StringComparer.Ordinal);
                index[node] = units;
            }

            units.Add(id);
        }
    }

    private void Unindex(string id)
    {
        if (!_expanded.TryGetValue(id, out var expanded))
        {
            return;
        }

        var index = _leftIds.Contains(id) ? _leftIndex : _rightIndex;
        foreach (var node in expanded)
        {
            if (index.TryGetValue(node, out var units) && units.Remove(id) && units.Count == 0)
            {
                index.Remove(node);
            }
        }
    }

    private HashSet<string> Neighbors(string node)
    {
        if (!_graph.TryGetValue(node, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _graph[node] = set;
        }

        return set;
    }

    private static (string, string) Key(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
}

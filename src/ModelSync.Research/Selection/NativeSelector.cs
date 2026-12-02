using ModelSync.Research.Freezing;

namespace ModelSync.Research.Selection;

/// <summary>
/// The complete, logged outcome of candidate selection on a frozen merge.
/// </summary>
/// <param name="Method">The study arm.</param>
/// <param name="Policy">The policy that was applied (radius, hub rules, containment vocabulary).</param>
/// <param name="Candidates">Candidate analysis tasks, sorted by id.</param>
/// <param name="Units">Every evidence unit of both branches (operations or state differences).</param>
/// <param name="Graph">The union dependency graph that was traversed.</param>
/// <param name="Hubs">Elements excluded from joins by the hub rules (logged, never silent).</param>
/// <param name="StaticPairs">The seeded static pairs in unit ids.</param>
/// <param name="Events">Human-readable selection log (no-candidate outcomes, hub exclusions, …).</param>
public sealed record SelectionResult(
    string Method,
    SelectionPolicy Policy,
    IReadOnlyList<Candidate> Candidates,
    IReadOnlyList<EvidenceUnit> Units,
    DependencyGraph Graph,
    IReadOnlyList<string> Hubs,
    IReadOnlyList<(string Left, string Right)> StaticPairs,
    IReadOnlyList<string> Events)
{
    private Dictionary<string, EvidenceUnit>? _index;

    /// <summary>The bundle view the units were taken from; null for the legacy arms and the state arms.</summary>
    public BundleView? Bundles { get; init; }

    /// <summary>The ranking, pruning and task-building trace of the hybrid selector; null for the V1 selector.</summary>
    public SelectionTrace? Trace { get; init; }

    /// <summary>
    /// The ids the analyst may cite for one side of a candidate, grouped as they are presented:
    /// bundle ids for the bundle arms, the unit ids otherwise. In candidate order.
    /// </summary>
    public IReadOnlyList<string> PresentedIds(Candidate candidate, Branch branch)
    {
        var ids = branch == Branch.Left ? candidate.Left : candidate.Right;
        return Bundles is null
            ? ids
            : ids.Select(id => Unit(id).Atom!.BundleId).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Looks a unit up by id.</summary>
    public EvidenceUnit Unit(string id) =>
        (_index ??= Units.ToDictionary(u => u.Id, StringComparer.Ordinal))[id];

    /// <summary>
    /// The native operation aliases a candidate actually carries as evidence
    /// for one side. For operation arms these are the unit ids; for state arms
    /// they are the operations whose net effect the included differences show.
    /// </summary>
    public IReadOnlyList<string> SourceOperations(Candidate candidate, Branch branch) =>
        (branch == Branch.Left ? candidate.Left : candidate.Right)
        .SelectMany(id => Unit(id).SourceOperationIds).Distinct(StringComparer.Ordinal)
        .OrderBy(id => id, StringComparer.Ordinal).ToList();
}

/// <summary>
/// Adapter between the native ModelSync merge and the pure
/// <see cref="CandidateSelector"/>: derives evidence units, footprints, the
/// dependency graph, hubs and static seeds from a <see cref="FrozenMerge"/>
/// and runs the requested study arm.
///
/// Arms:
/// <list type="table">
/// <item><term>operation-guided</term><description>operations + native conflict seeds + footprint/neighbourhood joins (proposed).</description></item>
/// <item><term>static-only</term><description>operations, native conflict seeds only (ablation).</description></item>
/// <item><term>changed-only</term><description>all operations in one task; context = directly changed elements.</description></item>
/// <item><term>operations-full</term><description>all operations in one task; context = complete graph.</description></item>
/// <item><term>state-scoped</term><description>same joins over state differences and state-derived seeds; no history.</description></item>
/// <item><term>state-full</term><description>all state differences in one task; context = complete graph.</description></item>
/// </list>
/// No oracle is reachable from here: the only inputs are the frozen merge and the policy.
/// </summary>
public static class NativeSelector
{
    /// <summary>Runs one selection arm on a frozen merge.</summary>
    public static SelectionResult Select(FrozenMerge frozen, string method, SelectionPolicy? policy = null)
    {
        policy ??= new SelectionPolicy();
        if (!SelectionMethods.Known.Contains(method))
        {
            throw new ArgumentException($"Unknown selection method '{method}'.", nameof(method));
        }

        if (SelectionMethods.UsesHybridSelector(method))
        {
            return HybridSelector.Select(frozen, method, policy);
        }

        var stateBased = SelectionMethods.IsStateBased(method);
        var graph = DependencyGraph.Build(frozen, policy, includeOperationHistory: !stateBased);
        var hubs = graph.ComputeHubs(policy);
        var events = new List<string>();

        List<EvidenceUnit> left, right;
        List<(string, string)> staticPairs;
        if (stateBased)
        {
            left = StateDiff.Compute(frozen, Branch.Left, policy).ToList();
            right = StateDiff.Compute(frozen, Branch.Right, policy).ToList();
            staticPairs = StateDiff.StaticPairs(left, right).ToList();
        }
        else
        {
            var footprints = FootprintCalculator.Compute(frozen, policy);
            left = frozen.LeftOps.Select(op => ToUnit(op, footprints)).ToList();
            right = frozen.RightOps.Select(op => ToUnit(op, footprints)).ToList();

            // Every native conflict seeds a candidate — pseudo conflicts included.
            staticPairs = frozen.NativeConflicts
                .Select(c => (c.LeftOperationId, c.RightOperationId)).Distinct().ToList();
        }

        var candidates = CandidateSelector.Select(
            left.Select(u => new SelectorOperation(u.Id, u.Footprint)).ToList(),
            right.Select(u => new SelectorOperation(u.Id, u.Footprint)).ToList(),
            graph.Traversable(policy).Select(e => new SelectorEdge(e.Source, e.Target)),
            staticPairs,
            policy.Radius,
            hubs,
            SelectionMethods.CoreMethod(method));

        if (hubs.Count > 0)
        {
            events.Add($"HUBS_EXCLUDED: {string.Join(", ", hubs)}");
        }

        if (candidates.Count == 0)
        {
            // Never proof of semantic safety — only "nothing selected under this policy".
            events.Add(left.Count == 0 || right.Count == 0 ? "NO_CANDIDATE: one side has no changes" : "NO_CANDIDATE: no cross-branch interaction selected");
        }

        var result = new SelectionResult(method, policy, candidates, left.Concat(right).ToList(), graph, hubs, staticPairs, events);
        return SelectionMethods.IsV2(method) && !stateBased ? Bundled(frozen, result) : result;
    }

    /// <summary>
    /// Re-expresses a V1 selection over operations in the compact bundle view: the same
    /// candidates, each closed over the bundles its operations belong to. The selector itself is
    /// untouched — only the evidence units change — so these arms measure the representation.
    /// </summary>
    private static SelectionResult Bundled(FrozenMerge frozen, SelectionResult selection)
    {
        var view = BundleView.Build(frozen, selection.Policy);
        var units = view.Bundles.SelectMany(b => b.Effects).Select(atom => AtomUnit(atom, selection)).ToList();
        var candidates = new List<Candidate>();
        foreach (var candidate in selection.Candidates)
        {
            List<string> Atoms(IEnumerable<string> operations) => operations
                .Select(alias => view.Bundle(view.Of(alias).BundleId)!).Distinct()
                .OrderBy(b => b.FirstSequence).SelectMany(b => b.Effects.Select(e => e.Id)).ToList();

            var left = Atoms(candidate.Left);
            var right = Atoms(candidate.Right);
            string AtomOf(string alias) => view.Of(alias).Id;
            candidates.Add(new Candidate(
                Canonical.ShortHash(new[] { left, right }), left, right, candidate.Elements, candidate.Reasons,
                candidate.MandatoryPairs.Select(p => (AtomOf(p.Left), AtomOf(p.Right))).Distinct().ToList(),
                candidate.Pairs.Select(p => new CandidatePair(view.Of(p.Left).BundleId, view.Of(p.Right).BundleId, p.Reasons, p.Via))
                    .GroupBy(p => (p.Left, p.Right))
                    .Select(g => new CandidatePair(g.Key.Left, g.Key.Right,
                        g.SelectMany(p => p.Reasons).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                        g.SelectMany(p => p.Via).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList()))
                    .ToList()));
        }

        return new SelectionResult(
            selection.Method, selection.Policy, candidates.OrderBy(c => c.Id, StringComparer.Ordinal).ToList(), units,
            selection.Graph, selection.Hubs,
            selection.StaticPairs.Select(p => (view.Of(p.Left).Id, view.Of(p.Right).Id)).Distinct().ToList(),
            selection.Events) { Bundles = view };
    }

    /// <summary>An effect as an evidence unit: its footprint is the union of its operations' footprints.</summary>
    internal static EvidenceUnit AtomUnit(EffectAtom atom, SelectionResult operations) => new(
        atom.Id, atom.Branch,
        atom.SourceOperationIds.SelectMany(alias => operations.Unit(alias).Footprint).Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal).ToList(),
        atom.SourceOperationIds, null, null) { Atom = atom };

    private static EvidenceUnit ToUnit(OpRecord op, IReadOnlyDictionary<string, IReadOnlyList<string>> footprints) =>
        new(op.Id, op.Branch, footprints[op.Id], new[] { op.Id }, op, null);
}

/// <summary>
/// Keeps the operation-guided candidates of a growing merge up to date as
/// operations become visible to the coordinator.
///
/// Each call to <see cref="Update"/> receives the current frozen merge and
/// applies only the <em>difference</em> to the maintained
/// <see cref="IncrementalCandidateIndex"/>: newly visible operations are
/// added, changed footprints replaced, withdrawn operations removed, edges
/// and native conflict seeds added or withdrawn. The join indexes and
/// neighbourhood expansions of everything unaffected are reused.
///
/// What is and is not incremental (stated precisely, as the contract asks):
/// the candidate join (expansions, inverted indexes) is incremental;
/// deriving footprints, the union graph and the native conflicts from a
/// frozen merge is done by replay, i.e. in batch. This class therefore
/// supports a correctness claim (identical to batch at every prefix —
/// verified by the test-suite) and reports the saved expansions, but it is
/// not an end-to-end incremental performance claim.
/// </summary>
public sealed class IncrementalNativeSelector
{
    private readonly SelectionPolicy _policy;
    private readonly IncrementalCandidateIndex _index;
    private readonly Dictionary<string, (bool IsLeft, IReadOnlyList<string> Footprint)> _operations = new(StringComparer.Ordinal);
    private HashSet<(string, string)> _edges = new();
    private HashSet<(string, string)> _statics = new();

    public IncrementalNativeSelector(SelectionPolicy? policy = null)
    {
        _policy = policy ?? new SelectionPolicy();
        _index = new IncrementalCandidateIndex(_policy.Radius);
    }

    /// <summary>The underlying index (exposes the expansion and rebuild counters).</summary>
    public IncrementalCandidateIndex Index => _index;

    /// <summary>Brings the index in line with the given frozen merge and returns the current candidates.</summary>
    public IReadOnlyList<Candidate> Update(FrozenMerge frozen)
    {
        var graph = DependencyGraph.Build(frozen, _policy, includeOperationHistory: true);
        var footprints = FootprintCalculator.Compute(frozen, _policy);

        // Hubs first: a hub change is the one documented batch fallback.
        _index.SetHubs(graph.ComputeHubs(_policy));

        // Edges: add new ones, remove vanished ones.
        var edges = graph.Traversable(_policy)
            .Select(e => string.CompareOrdinal(e.Source, e.Target) <= 0 ? (e.Source, e.Target) : (e.Target, e.Source)).ToHashSet();
        foreach (var edge in edges.Except(_edges))
        {
            _index.AddEdge(edge.Item1, edge.Item2);
        }

        foreach (var edge in _edges.Except(edges))
        {
            _index.RemoveEdge(edge.Item1, edge.Item2);
        }

        _edges = edges;

        // Operations: withdraw the ones no longer visible, add new ones in branch order, refresh changed footprints.
        var visible = frozen.AllOps.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _operations.Keys.Where(id => !visible.Contains(id)).ToList())
        {
            _index.Withdraw(id);
            _operations.Remove(id);
        }

        foreach (var op in frozen.AllOps)
        {
            var footprint = footprints[op.Id];
            if (!_operations.TryGetValue(op.Id, out var known))
            {
                _index.AddOperation(op.Branch == Branch.Left, new SelectorOperation(op.Id, footprint));
            }
            else if (!known.Footprint.SequenceEqual(footprint))
            {
                _index.UpdateFootprint(op.Id, footprint);
            }

            _operations[op.Id] = (op.Branch == Branch.Left, footprint);
        }

        // Native conflict seeds.
        var statics = frozen.NativeConflicts.Select(c => (c.LeftOperationId, c.RightOperationId)).ToHashSet();
        foreach (var pair in _statics.Except(statics))
        {
            _index.RemoveStaticPair(pair.Item1, pair.Item2);
        }

        foreach (var pair in statics.Except(_statics))
        {
            _index.AddStaticPair(pair.Item1, pair.Item2);
        }

        _statics = statics;
        return _index.Candidates();
    }
}

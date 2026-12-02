using System.Globalization;
using System.Text;
using ModelSync.Core;
using ModelSync.Research.Freezing;

namespace ModelSync.Research.Selection;

/// <summary>
/// The frozen policy of the hybrid selector (spec v3 §C). Every number is a heuristic ranking
/// weight, not a probability. A change needs a new <see cref="Version"/>; the hash is logged
/// with every run that uses the selector.
/// </summary>
public sealed record HybridPolicy
{
    /// <summary>Version of the algorithm and its default weights.</summary>
    public const string Version = "hybrid-selection/1";

    /// <summary>Both units edit the element one of them is about.</summary>
    public double DirectTarget { get; init; } = 1.0;
    /// <summary>A unit edits a slot of an element that is not its subject (an owner's containment slot), or changed a reference to it.</summary>
    public double ChangedEndpoint { get; init; } = 0.9;
    /// <summary>One containment edge (owner ↔ child).</summary>
    public double Containment { get; init; } = 0.9;
    /// <summary>One reference edge whose relation the profile declares as typed (inheritance, typing).</summary>
    public double TypedRelation { get; init; } = 0.8;
    /// <summary>Any other reference edge.</summary>
    public double GenericReference { get; init; } = 0.5;

    /// <summary>Edges a unit's neighbourhood may be expanded through.</summary>
    public int MaxDepth { get; init; } = 2;
    /// <summary>A path whose score falls below this is not followed further (logged).</summary>
    public double MinReach { get; init; } = 0.45;
    /// <summary>A cross-branch pair below this score is pruned (logged).</summary>
    public double MinPairScore { get; init; } = 0.40;

    /// <summary>Node specificity = clamp(pivot / degree, floor, 1): high-degree common nodes rank lower.</summary>
    public int SpecificityPivot { get; init; } = 12;
    /// <summary>Lower bound of the specificity factor.</summary>
    public double SpecificityFloor { get; init; } = 0.5;

    /// <summary>Weak pairs kept per unit (a pair survives if it is in the top K of either unit).</summary>
    public int TopKPerUnit { get; init; } = 8;
    /// <summary>Units of each side examined at one meeting node before the rest is counted as unexamined.</summary>
    public int MaxUnitsPerNode { get; init; } = 24;

    /// <summary>
    /// Relations treated as typed. This is the role mapping of the modelling profile (here the
    /// class-diagram vocabulary of the cases); a relation that is not listed is a generic reference.
    /// </summary>
    public IReadOnlySet<string> TypedRelations { get; init; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "superClass", "general", "generalization", "type", "realizes"
    };

    /// <summary>Offline lexical retrieval over the changed units.</summary>
    public bool Lexical { get; init; }
    /// <summary>Minimum IDF-weighted token similarity of a lexical pair.</summary>
    public double LexicalThreshold { get; init; } = 0.34;
    /// <summary>Lexical pairs kept per unit.</summary>
    public int LexicalTopK { get; init; } = 3;
    /// <summary>Also index character trigrams of content tokens (off by default).</summary>
    public bool CharacterTrigrams { get; init; }

    /// <summary>Stable hash of the policy, logged with every run.</summary>
    public string Hash => Canonical.ShortHash(new
    {
        Version, DirectTarget, ChangedEndpoint, Containment, TypedRelation, GenericReference, MaxDepth, MinReach, MinPairScore,
        SpecificityPivot, SpecificityFloor, TopKPerUnit, MaxUnitsPerNode,
        typed = TypedRelations.OrderBy(r => r, StringComparer.Ordinal), Lexical, LexicalThreshold, LexicalTopK, CharacterTrigrams
    }, 16);
}

/// <summary>Why the hybrid selector related two units of different branches.</summary>
public static class InteractionKinds
{
    /// <summary>A native conflict (or, for the state arm, a state-derived static pair) links them. Always kept.</summary>
    public const string Native = "NATIVE";
    /// <summary>Both write the same slot identity.</summary>
    public const string SameSlot = "SAME_SLOT";
    /// <summary>One edits the element the other is about.</summary>
    public const string SameTarget = "SAME_TARGET";
    /// <summary>One changed a reference to the element the other is about.</summary>
    public const string ChangedEndpoint = "CHANGED_ENDPOINT";
    /// <summary>Both edit slots of, or are owned by, the same third element (siblings; both attach a child to one owner).</summary>
    public const string SharedOwner = "SHARED_OWNER";
    /// <summary>Both changed a reference to the same third element.</summary>
    public const string CommonEndpoint = "COMMON_ENDPOINT";
    /// <summary>Connected through containment edges only.</summary>
    public const string ContainmentPath = "CONTAINMENT_PATH";
    /// <summary>Connected through a path whose weakest edge is a typed relation.</summary>
    public const string TypedPath = "TYPED_PATH";
    /// <summary>Connected through a path with a generic reference.</summary>
    public const string ReferencePath = "REFERENCE_PATH";
    /// <summary>Related by token similarity only. A name can suggest a relation, never confirm it.</summary>
    public const string Lexical = "LEXICAL";
    /// <summary>Proposed by the global discovery call and validated by the host.</summary>
    public const string Global = "GLOBAL";

    /// <summary>Strong interactions may form one task by transitivity; weak ones never merge two regions.</summary>
    public static bool IsStrong(string kind) => kind is Native or SameSlot or SameTarget or ChangedEndpoint;
}

/// <summary>How a unit relates to an element it starts from.</summary>
internal static class SeedRoles
{
    public const string Target = "TARGET";
    public const string Owner = "OWNER";
    public const string Endpoint = "ENDPOINT";
}

/// <summary>One ranked cross-branch pair of the hybrid selector, with the evidence for it.</summary>
/// <param name="Left">Left unit (bundle id, or state unit id).</param>
/// <param name="Right">Right unit.</param>
/// <param name="Kinds">Sorted <see cref="InteractionKinds"/> that relate the pair.</param>
/// <param name="Score">Heuristic ranking score in [0, 1] (the best over all meeting nodes; lexical pairs carry their similarity).</param>
/// <param name="Via">The meeting node of the best structural path, if any.</param>
/// <param name="Path">The path through the union graph: left unit → meeting node ← right unit.</param>
/// <param name="Transient">True when the path uses an edge or endpoint that exists only inside a branch history, not in a final snapshot.</param>
/// <param name="Kept">Whether the pair entered task building.</param>
/// <param name="Pruned">Why it did not, when it did not.</param>
public sealed record RankedPair(
    string Left, string Right, IReadOnlyList<string> Kinds, double Score, string? Via, IReadOnlyList<string> Path,
    bool Transient, bool Kept, string? Pruned);

/// <summary>A host-validated proposal of the global discovery call: units of both branches that may interact.</summary>
public sealed record GlobalProposal(IReadOnlyList<string> Left, IReadOnlyList<string> Right, string Note);

/// <summary>What the global discovery stage did (spec v3 §C2); null fields mean the stage was not part of the arm.</summary>
public sealed record DiscoveryTrace(
    string Status, int Calls, int Tiles, int TilePairs, int TilePairsExamined, int Proposed, int Accepted, int Rejected,
    IReadOnlyList<string> Events);

/// <summary>
/// The audit trail of one hybrid selection: what was generated, ranked, pruned and why. Nothing
/// here is a quality measure — candidate coverage is not a detection result.
/// </summary>
public sealed record SelectionTrace(
    string PolicyVersion,
    string PolicyHash,
    string BundleVersion,
    int LeftUnits,
    int RightUnits,
    IReadOnlyDictionary<string, int> PairsGenerated,
    IReadOnlyDictionary<string, int> PairsKept,
    IReadOnlyDictionary<string, int> PairsPruned,
    long UnexaminedPairs,
    int Seeds,
    int SeedsInTasks,
    IReadOnlyDictionary<string, int> TasksByKind,
    int SubsumedTasks,
    int BridgeTasks,
    int EvidenceInTasks,
    int UniqueEvidenceInTasks,
    int UnitsWithoutTask,
    IReadOnlyList<RankedPair> Ranking,
    int RankingTotal,
    IReadOnlyList<string> PruningLog,
    int PruningDecisions)
{
    /// <summary>The global discovery stage, when the arm has one.</summary>
    public DiscoveryTrace? Discovery { get; init; }
}

/// <summary>
/// The hybrid candidate selector (V2, spec v3 §C). It is a separate selector: the V1
/// <see cref="CandidateSelector"/> and its arms are untouched.
///
/// <para>Units are change bundles (or, for the matched state arm, state differences). The
/// algorithm:</para>
/// <list type="number">
/// <item><b>Seeds.</b> Every native conflict pair, mapped to its bundles, is a pair with score 1 —
/// at any depth, across hubs, never pruned.</item>
/// <item><b>Typed reach.</b> From each unit a bounded best-first search (Dijkstra on the product of
/// edge weights) walks the union graph: containment 0.9, typed relations 0.8, other references
/// 0.5; passing through a node multiplies by its specificity (inverse degree, clipped); hubs are
/// never passed through; a path below <see cref="HybridPolicy.MinReach"/> stops.</item>
/// <item><b>Pairs.</b> An inverted index node → units joins units of different branches that reach
/// the same node; the pair score is the product of both reach scores (times the node's
/// specificity unless one unit is about that node). A meeting at a hub that neither unit is about
/// is namespace-only and scores 0.</item>
/// <item><b>Lexical pairs</b> (optional) from IDF-weighted token similarity, cross-branch only.</item>
/// <item><b>Pruning.</b> Below the pair threshold, or outside the top K weak pairs of both units:
/// pruned and logged. Unexamined pairs at over-full nodes are counted.</item>
/// <item><b>Local tasks.</b> Strong interactions form tasks by connected components. A weak
/// interaction never merges two components: weak pairs are grouped around their meeting node
/// (so one-to-many interactions stay together), lexical and global pairs get tasks of their own.
/// Tasks may overlap; a task contained in another is dropped.</item>
/// </list>
/// Worst case: at one node the join is |L|·|R| pairs (bounded by
/// <see cref="HybridPolicy.MaxUnitsPerNode"/>² per node); dense cross-branch interaction is
/// quadratic in the output. No oracle is reachable from here.
/// </summary>
public static class HybridSelector
{
    private const int RankingLimit = 200;
    private const int LogLimit = 200;

    private sealed record Unit(
        string Id, Branch Branch, string Target, IReadOnlySet<string> Slots, IReadOnlyDictionary<string, (double Score, bool Transient, string Role)> Seeds,
        IReadOnlyList<string> Members, IReadOnlyList<string> Dependencies, IReadOnlyList<string> Context, int Order,
        IReadOnlyList<string> ContentTokens, IReadOnlyList<string> StructureTokens);

    private sealed record Reach(double Score, int Hops, double MinWeight, bool Transient, IReadOnlyList<string> Path);

    /// <summary>Runs a hybrid arm.</summary>
    /// <param name="frozen">The pinned merge.</param>
    /// <param name="method">One of the hybrid arms.</param>
    /// <param name="policy">Containment vocabulary and hub rules (shared with V1).</param>
    /// <param name="hybrid">Weights and bounds; lexical retrieval is switched on by the arm when null.</param>
    /// <param name="proposals">Validated proposals of the global discovery stage.</param>
    /// <param name="discovery">What that stage did, for the trace.</param>
    public static SelectionResult Select(
        FrozenMerge frozen, string method, SelectionPolicy? policy = null, HybridPolicy? hybrid = null,
        IReadOnlyList<GlobalProposal>? proposals = null, DiscoveryTrace? discovery = null)
    {
        policy ??= new SelectionPolicy();
        if (!SelectionMethods.UsesHybridSelector(method))
        {
            throw new ArgumentException($"'{method}' is not a hybrid arm.", nameof(method));
        }

        hybrid ??= new HybridPolicy();
        if (method is SelectionMethods.OperationGuidedHybrid or SelectionMethods.OperationGuidedGlobal or SelectionMethods.OperationGuidedAdaptive)
        {
            hybrid = hybrid with { Lexical = true };
        }
        else
        {
            hybrid = hybrid with { Lexical = false };
        }

        var stateBased = SelectionMethods.IsStateBased(method);
        var graph = DependencyGraph.Build(frozen, policy, includeOperationHistory: !stateBased);
        var hubs = graph.ComputeHubs(policy);
        var hubSet = hubs.ToHashSet(StringComparer.Ordinal);
        var events = new List<string>();
        var log = new List<string>();
        var decisions = 0;
        void Log(string line)
        {
            decisions++;
            if (log.Count < LogLimit)
            {
                log.Add(line);
            }
        }

        // ---- units, evidence and seeds
        BundleView? view = null;
        List<EvidenceUnit> evidence;
        List<Unit> units;
        var seeds = new List<(string Left, string Right)>();
        var mandatoryAtoms = new List<(string Left, string Right)>();
        if (stateBased)
        {
            var left = StateDiff.Compute(frozen, Branch.Left, policy).ToList();
            var right = StateDiff.Compute(frozen, Branch.Right, policy).ToList();
            evidence = left.Concat(right).ToList();
            var owned = StructuralReader.Owners(frozen.Base, policy);
            foreach (var (child, owners) in StructuralReader.Owners(frozen.Left, policy).Concat(StructuralReader.Owners(frozen.Right, policy)))
            {
                if (!owned.TryGetValue(child, out var known))
                {
                    owned[child] = known = new SortedSet<string>(StringComparer.Ordinal);
                }

                known.UnionWith(owners);
            }

            units = evidence.Select((u, i) => StateUnit(u, i, frozen, owned)).ToList();
            seeds.AddRange(StateDiff.StaticPairs(left, right));
            mandatoryAtoms.AddRange(seeds);
        }
        else
        {
            view = BundleView.Build(frozen, policy);
            var footprints = FootprintCalculator.Compute(frozen, policy);
            evidence = view.Bundles.SelectMany(b => b.Effects).Select(atom => new EvidenceUnit(
                atom.Id, atom.Branch,
                atom.SourceOperationIds.SelectMany(a => footprints[a]).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                atom.SourceOperationIds, null, null) { Atom = atom }).ToList();
            units = view.Bundles.Select((b, i) => BundleUnit(b, i, frozen)).ToList();
            foreach (var conflict in frozen.NativeConflicts)
            {
                var l = view.Of(conflict.LeftOperationId);
                var r = view.Of(conflict.RightOperationId);
                seeds.Add((l.BundleId, r.BundleId));
                mandatoryAtoms.Add((l.Id, r.Id));
            }
        }

        seeds = seeds.Distinct().ToList();
        var byId = units.ToDictionary(u => u.Id, StringComparer.Ordinal);

        // ---- typed, bounded reach of every unit
        var edges = graph.Traversable(policy).ToList();
        var adjacency = new Dictionary<string, List<(string Other, double Weight, bool Transient, string Label)>>(StringComparer.Ordinal);
        void Link(string a, string b, double weight, bool transient, string label)
        {
            if (!adjacency.TryGetValue(a, out var list))
            {
                list = new List<(string, double, bool, string)>();
                adjacency[a] = list;
            }

            list.Add((b, weight, transient, label));
        }

        foreach (var edge in edges)
        {
            var weight = edge.Kind == EdgeKind.Containment ? hybrid.Containment
                : hybrid.TypedRelations.Contains(edge.Relation) ? hybrid.TypedRelation : hybrid.GenericReference;
            var transient = edge.Snapshots.All(s => s is "left-ops" or "right-ops");
            Link(edge.Source, edge.Target, weight, transient, $"{edge.Source} -{edge.Relation}-> {edge.Target}");
            Link(edge.Target, edge.Source, weight, transient, $"{edge.Source} -{edge.Relation}-> {edge.Target}");
        }

        double Specificity(string node)
        {
            var degree = adjacency.TryGetValue(node, out var list) ? list.Count : 0;
            return degree <= hybrid.SpecificityPivot ? 1.0 : Math.Max(hybrid.SpecificityFloor, (double)hybrid.SpecificityPivot / degree);
        }

        var maxWeight = Math.Max(hybrid.Containment, Math.Max(hybrid.TypedRelation, hybrid.GenericReference));
        var reaches = new Dictionary<string, Dictionary<string, Reach>>(StringComparer.Ordinal);
        var expansionsPruned = 0;
        foreach (var unit in units)
        {
            var best = new Dictionary<string, Reach>(StringComparer.Ordinal);
            var queue = new PriorityQueue<(string Node, Reach Reach), (double, string)>();
            foreach (var (node, seed) in unit.Seeds.OrderBy(s => s.Key, StringComparer.Ordinal))
            {
                var reach = new Reach(seed.Score, 0, 1.0, seed.Transient, Array.Empty<string>());
                best[node] = reach;
                queue.Enqueue((node, reach), (-reach.Score, node));
            }

            while (queue.Count > 0)
            {
                var (node, reach) = queue.Dequeue();
                if (!ReferenceEquals(best[node], reach) || reach.Hops >= hybrid.MaxDepth)
                {
                    continue;
                }

                // Nothing is ever joined through a hub; the unit's own subject is exempt from the specificity factor.
                if (hubSet.Contains(node) || !adjacency.TryGetValue(node, out var neighbours))
                {
                    continue;
                }

                var through = reach.Hops == 0 ? 1.0 : Specificity(node);
                if (reach.Score * through * maxWeight < hybrid.MinReach)
                {
                    expansionsPruned++;
                    continue;
                }

                foreach (var (other, weight, transient, label) in neighbours)
                {
                    var score = reach.Score * through * weight;
                    if (score < hybrid.MinReach)
                    {
                        continue;
                    }

                    if (best.TryGetValue(other, out var known) &&
                        (known.Score > score || (known.Score == score && known.Hops <= reach.Hops + 1)))
                    {
                        continue;
                    }

                    var next = new Reach(score, reach.Hops + 1, Math.Min(reach.MinWeight, weight), reach.Transient || transient,
                        reach.Path.Append(label).ToList());
                    best[other] = next;
                    queue.Enqueue((other, next), (-score, other));
                }
            }

            reaches[unit.Id] = best;
        }

        if (expansionsPruned > 0)
        {
            Log($"EXPANSION_PRUNED: {expansionsPruned} expansion(s) stopped below reach {F(hybrid.MinReach)}");
        }

        // ---- cross-branch pairs through an inverted index (no Cartesian product over all units)
        var index = new Dictionary<string, (List<Unit> Left, List<Unit> Right)>(StringComparer.Ordinal);
        foreach (var unit in units)
        {
            foreach (var node in reaches[unit.Id].Keys)
            {
                if (!index.TryGetValue(node, out var entry))
                {
                    entry = (new List<Unit>(), new List<Unit>());
                    index[node] = entry;
                }

                (unit.Branch == Branch.Left ? entry.Left : entry.Right).Add(unit);
            }
        }

        var pairs = new Dictionary<(string, string), (double Score, SortedSet<string> Kinds, string? Via, IReadOnlyList<string> Path, bool Transient)>();
        var pairHops = new Dictionary<(string, string), int>();
        var generated = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var pruned = new SortedDictionary<string, int>(StringComparer.Ordinal);
        long unexamined = 0;
        void Count(IDictionary<string, int> map, string key, int by = 1) => map[key] = (map.TryGetValue(key, out var n) ? n : 0) + by;

        foreach (var (node, entry) in index.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.Left.Count == 0 || entry.Right.Count == 0)
            {
                continue;
            }

            List<Unit> Top(List<Unit> side) => side
                .OrderByDescending(u => reaches[u.Id][node].Score).ThenBy(u => u.Order).Take(hybrid.MaxUnitsPerNode).ToList();
            var lefts = Top(entry.Left);
            var rights = Top(entry.Right);
            var skipped = (long)entry.Left.Count * entry.Right.Count - (long)lefts.Count * rights.Count;
            if (skipped > 0)
            {
                unexamined += skipped;
                Log($"PAIR_CAP: {node}: {entry.Left.Count} × {entry.Right.Count} units meet, {lefts.Count} × {rights.Count} examined, {skipped} pair(s) unexamined");
            }

            foreach (var l in lefts)
            {
                foreach (var r in rights)
                {
                    var a = reaches[l.Id][node];
                    var b = reaches[r.Id][node];
                    var about = l.Target == node || r.Target == node;
                    string kind;
                    double score;
                    if (a.Hops == 0 && b.Hops == 0 && l.Slots.Overlaps(r.Slots))
                    {
                        (kind, score) = (InteractionKinds.SameSlot, hybrid.DirectTarget);
                    }
                    else if (a.Hops == 0 && b.Hops == 0)
                    {
                        var leftRole = l.Seeds[node].Role;
                        var rightRole = r.Seeds[node].Role;
                        var hub = hubSet.Contains(node);
                        if (leftRole == SeedRoles.Target && rightRole == SeedRoles.Target)
                        {
                            // Both units are about this element (different slots of it).
                            (kind, score) = (InteractionKinds.SameTarget, hybrid.DirectTarget);
                        }
                        else if (about && (leftRole == SeedRoles.Endpoint || rightRole == SeedRoles.Endpoint))
                        {
                            // One unit is about the element, the other changed a reference to it.
                            (kind, score) = (InteractionKinds.ChangedEndpoint, hybrid.ChangedEndpoint);
                        }
                        else if (hub)
                        {
                            // Being in the same namespace — even one that is itself edited — relates nothing by itself.
                            Count(pruned, "NAMESPACE_ONLY");
                            Log($"NAMESPACE_ONLY: {l.Id} × {r.Id} meet only at hub {node}");
                            continue;
                        }
                        else if (about)
                        {
                            // One unit is about the element that owns the other's subject.
                            (kind, score) = (InteractionKinds.ContainmentPath, hybrid.Containment);
                        }
                        else
                        {
                            var owners = leftRole == SeedRoles.Owner && rightRole == SeedRoles.Owner;
                            kind = owners ? InteractionKinds.SharedOwner : InteractionKinds.CommonEndpoint;
                            score = (owners ? hybrid.ChangedEndpoint : a.Score * b.Score) * Specificity(node);
                        }
                    }
                    else if (hubSet.Contains(node) && !about)
                    {
                        Count(pruned, "NAMESPACE_ONLY");
                        Log($"NAMESPACE_ONLY: {l.Id} × {r.Id} meet only at hub {node}");
                        continue;
                    }
                    else
                    {
                        score = a.Score * b.Score * (about ? 1.0 : Specificity(node));
                        var weakest = Math.Min(a.MinWeight, b.MinWeight);
                        kind = weakest >= hybrid.Containment ? InteractionKinds.ContainmentPath
                            : weakest >= hybrid.TypedRelation ? InteractionKinds.TypedPath
                            : InteractionKinds.ReferencePath;
                    }

                    var key = (l.Id, r.Id);
                    var path = a.Path.Concat(new[] { $"[{node}]" }).Concat(b.Path.Reverse()).ToList();
                    // Best meeting node: highest score, then the shortest path (so that pairs which
                    // share an owner are all recorded at that owner), then the node id.
                    var hops = a.Hops + b.Hops;
                    if (!pairs.TryGetValue(key, out var current))
                    {
                        pairs[key] = (score, new SortedSet<string>(StringComparer.Ordinal) { kind }, node, path, a.Transient || b.Transient);
                        pairHops[key] = hops;
                    }
                    else
                    {
                        current.Kinds.Add(kind);
                        if (score > current.Score || (score == current.Score && hops < pairHops[key]))
                        {
                            pairs[key] = (score, current.Kinds, node, path, a.Transient || b.Transient);
                            pairHops[key] = hops;
                        }
                    }
                }
            }
        }

        foreach (var (l, r) in seeds)
        {
            if (pairs.TryGetValue((l, r), out var current))
            {
                current.Kinds.Add(InteractionKinds.Native);
                pairs[(l, r)] = (1.0, current.Kinds, current.Via, current.Path, current.Transient);
            }
            else
            {
                pairs[(l, r)] = (1.0, new SortedSet<string>(StringComparer.Ordinal) { InteractionKinds.Native }, null, Array.Empty<string>(), false);
            }
        }

        // ---- lexical pairs
        if (hybrid.Lexical)
        {
            foreach (var (l, r, similarity) in LexicalPairs(units, hybrid))
            {
                Count(generated, InteractionKinds.Lexical);
                if (pairs.TryGetValue((l, r), out var current))
                {
                    current.Kinds.Add(InteractionKinds.Lexical);
                }
                else
                {
                    pairs[(l, r)] = (similarity, new SortedSet<string>(StringComparer.Ordinal) { InteractionKinds.Lexical }, null,
                        new[] { $"token similarity {F(similarity)}" }, false);
                }
            }
        }

        // ---- validated global proposals
        foreach (var proposal in proposals ?? Array.Empty<GlobalProposal>())
        {
            foreach (var l in proposal.Left.Where(byId.ContainsKey))
            {
                foreach (var r in proposal.Right.Where(byId.ContainsKey))
                {
                    Count(generated, InteractionKinds.Global);
                    if (pairs.TryGetValue((l, r), out var current))
                    {
                        current.Kinds.Add(InteractionKinds.Global);
                    }
                    else
                    {
                        pairs[(l, r)] = (hybrid.MinPairScore, new SortedSet<string>(StringComparer.Ordinal) { InteractionKinds.Global }, null,
                            new[] { "global discovery proposal" }, false);
                    }
                }
            }
        }

        // ---- ranking and pruning
        string Primary(SortedSet<string> kinds) => new[]
        {
            InteractionKinds.Native, InteractionKinds.SameSlot, InteractionKinds.SameTarget, InteractionKinds.ChangedEndpoint,
            InteractionKinds.SharedOwner, InteractionKinds.CommonEndpoint, InteractionKinds.ContainmentPath, InteractionKinds.TypedPath, InteractionKinds.ReferencePath,
            InteractionKinds.Global, InteractionKinds.Lexical
        }.First(kinds.Contains);

        var ordered = pairs.OrderByDescending(p => p.Value.Score).ThenBy(p => byId[p.Key.Item1].Order).ThenBy(p => byId[p.Key.Item2].Order).ToList();
        foreach (var pair in ordered)
        {
            foreach (var kind in pair.Value.Kinds.Where(k => k is not (InteractionKinds.Lexical or InteractionKinds.Global)))
            {
                Count(generated, kind);
            }
        }

        var kept = new List<KeyValuePair<(string, string), (double Score, SortedSet<string> Kinds, string? Via, IReadOnlyList<string> Path, bool Transient)>>();
        var weakRank = new Dictionary<string, int>(StringComparer.Ordinal);
        var reasons = new Dictionary<(string, string), string>();
        var weak = new List<KeyValuePair<(string, string), (double Score, SortedSet<string> Kinds, string? Via, IReadOnlyList<string> Path, bool Transient)>>();
        foreach (var pair in ordered)
        {
            if (pair.Value.Kinds.Any(InteractionKinds.IsStrong))
            {
                kept.Add(pair);
            }
            else if (pair.Value.Score < hybrid.MinPairScore && !pair.Value.Kinds.Contains(InteractionKinds.Lexical))
            {
                reasons[pair.Key] = "BELOW_THRESHOLD";
                Count(pruned, "BELOW_THRESHOLD");
                Log($"BELOW_THRESHOLD: {pair.Key.Item1} × {pair.Key.Item2} {Primary(pair.Value.Kinds)} score {F(pair.Value.Score)}");
            }
            else
            {
                weak.Add(pair);
            }
        }

        // A weak pair survives when it is among the top K weak pairs of either of its units.
        var inTop = new HashSet<(string, string)>();
        foreach (var pair in weak)
        {
            var l = weakRank.GetValueOrDefault(pair.Key.Item1);
            var r = weakRank.GetValueOrDefault(pair.Key.Item2);
            if (l < hybrid.TopKPerUnit || r < hybrid.TopKPerUnit)
            {
                inTop.Add(pair.Key);
                kept.Add(pair);
            }
            else
            {
                reasons[pair.Key] = "TOP_K";
                Count(pruned, "TOP_K");
                Log($"TOP_K: {pair.Key.Item1} × {pair.Key.Item2} {Primary(pair.Value.Kinds)} score {F(pair.Value.Score)} outside the top {hybrid.TopKPerUnit} of both units");
            }

            weakRank[pair.Key.Item1] = l + 1;
            weakRank[pair.Key.Item2] = r + 1;
        }

        var keptCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var pair in kept)
        {
            Count(keptCounts, Primary(pair.Value.Kinds));
        }

        // ---- local tasks
        var parent = units.ToDictionary(u => u.Id, u => u.Id, StringComparer.Ordinal);
        string Find(string x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        var strong = kept.Where(p => p.Value.Kinds.Any(InteractionKinds.IsStrong)).ToList();
        foreach (var pair in strong)
        {
            var a = Find(pair.Key.Item1);
            var b = Find(pair.Key.Item2);
            if (a != b)
            {
                parent[string.CompareOrdinal(a, b) < 0 ? b : a] = string.CompareOrdinal(a, b) < 0 ? a : b;
            }
        }

        var drafts = new List<(string Kind, HashSet<string> Units, List<(string, string)> Pairs)>();
        foreach (var component in strong.GroupBy(p => Find(p.Key.Item1)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var members = component.SelectMany(p => new[] { p.Key.Item1, p.Key.Item2 }).ToHashSet(StringComparer.Ordinal);
            drafts.Add(("STRONG", members, component.Select(p => p.Key).ToList()));
        }

        var weakKept = kept.Where(p => !p.Value.Kinds.Any(InteractionKinds.IsStrong)).ToList();
        foreach (var group in weakKept.Where(p => p.Value.Via is not null).GroupBy(p => p.Value.Via!).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            drafts.Add(("NEIGHBOURHOOD", group.SelectMany(p => new[] { p.Key.Item1, p.Key.Item2 }).ToHashSet(StringComparer.Ordinal),
                group.Select(p => p.Key).ToList()));
        }

        foreach (var pair in weakKept.Where(p => p.Value.Via is null))
        {
            drafts.Add((pair.Value.Kinds.Contains(InteractionKinds.Global) ? "GLOBAL" : "LEXICAL",
                new HashSet<string>(StringComparer.Ordinal) { pair.Key.Item1, pair.Key.Item2 }, new List<(string, string)> { pair.Key }));
        }

        // Dependencies travel with their unit; they never pull in the dependency's own interactions.
        foreach (var draft in drafts)
        {
            foreach (var id in draft.Units.ToList())
            {
                draft.Units.UnionWith(byId[id].Dependencies.Where(byId.ContainsKey));
            }
        }

        // A task whose units are contained in another task adds nothing: drop it, keep its pairs there.
        var subsumed = 0;
        var tasks = new List<(string Kind, HashSet<string> Units, List<(string, string)> Pairs)>();
        foreach (var draft in drafts.OrderByDescending(d => d.Units.Count).ThenBy(d => d.Kind, StringComparer.Ordinal)
                     .ThenBy(d => string.Join(",", d.Units.OrderBy(x => x, StringComparer.Ordinal)), StringComparer.Ordinal))
        {
            var container = tasks.FirstOrDefault(t => draft.Units.IsSubsetOf(t.Units));
            if (container.Units is not null)
            {
                container.Pairs.AddRange(draft.Pairs.Where(p => !container.Pairs.Contains(p)));
                subsumed++;
                Log($"SUBSUMED: {draft.Kind} task of {draft.Units.Count} unit(s) is contained in a {container.Kind} task");
                continue;
            }

            tasks.Add(draft);
        }

        var candidates = new List<Candidate>();
        var taskKinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var bridges = 0;
        foreach (var task in tasks)
        {
            var members = task.Units.Select(id => byId[id]).OrderBy(u => u.Order).ToList();
            var left = members.Where(u => u.Branch == Branch.Left).SelectMany(u => u.Members).ToList();
            var right = members.Where(u => u.Branch == Branch.Right).SelectMany(u => u.Members).ToList();
            if (left.Count == 0 || right.Count == 0)
            {
                continue;
            }

            var elements = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var member in members)
            {
                elements.UnionWith(member.Context);
            }

            var taskPairs = task.Pairs.Distinct()
                .OrderBy(p => byId[p.Item1].Order).ThenBy(p => byId[p.Item2].Order)
                .Select(p => (Key: p, Value: pairs[p])).ToList();
            foreach (var pair in taskPairs.Where(p => p.Value.Via is not null))
            {
                elements.Add(pair.Value.Via!);
            }

            var kind = task.Kind;
            if (kind != "STRONG" && members.Select(m => Find(m.Id)).Distinct(StringComparer.Ordinal)
                    .Count(root => strong.Any(p => Find(p.Key.Item1) == root)) >= 2)
            {
                bridges++;
                kind = "BRIDGE";
            }

            Count(taskKinds, kind);
            var memberAtoms = left.Concat(right).ToHashSet(StringComparer.Ordinal);
            candidates.Add(new Candidate(
                Canonical.ShortHash(new[] { left, right }), left, right, elements.Where(e => !string.IsNullOrEmpty(e)).ToList(),
                taskPairs.SelectMany(p => p.Value.Kinds).Append($"TASK_{kind}").Distinct(StringComparer.Ordinal)
                    .OrderBy(x => x, StringComparer.Ordinal).ToList(),
                mandatoryAtoms.Where(p => memberAtoms.Contains(p.Left) && memberAtoms.Contains(p.Right)).Distinct()
                    .OrderBy(p => p.Left, StringComparer.Ordinal).ThenBy(p => p.Right, StringComparer.Ordinal).ToList(),
                taskPairs.Select(p => new CandidatePair(p.Key.Item1, p.Key.Item2, p.Value.Kinds.ToList(),
                    p.Value.Via is null ? Array.Empty<string>() : new[] { p.Value.Via })).ToList()));
        }

        candidates = candidates.GroupBy(c => c.Id, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();

        if (hubs.Count > 0)
        {
            events.Add($"HUBS_EXCLUDED: {string.Join(", ", hubs)}");
        }

        if (candidates.Count == 0)
        {
            events.Add(units.All(u => u.Branch == Branch.Left) || units.All(u => u.Branch == Branch.Right)
                ? "NO_CANDIDATE: one side has no changes"
                : "NO_CANDIDATE: no cross-branch interaction selected");
        }

        if (unexamined > 0)
        {
            events.Add($"PAIRS_UNEXAMINED: {unexamined}");
        }

        foreach (var (reason, count) in pruned)
        {
            events.Add($"PAIRS_PRUNED: {reason} {count}");
        }

        var inTasks = candidates.SelectMany(c => c.Left.Concat(c.Right)).ToList();
        var unitsInTasks = tasks.SelectMany(t => t.Units).ToHashSet(StringComparer.Ordinal);
        var seedsInTasks = seeds.Count(s => tasks.Any(t => t.Units.Contains(s.Left) && t.Units.Contains(s.Right)));
        if (seedsInTasks < seeds.Count)
        {
            events.Add($"SEED_NOT_IN_TASK: {seeds.Count - seedsInTasks}"); // never expected; reported, not hidden
        }

        var ranking = ordered.Select(p => new RankedPair(
            p.Key.Item1, p.Key.Item2, p.Value.Kinds.ToList(), Math.Round(p.Value.Score, 4), p.Value.Via, p.Value.Path, p.Value.Transient,
            !reasons.ContainsKey(p.Key), reasons.GetValueOrDefault(p.Key))).ToList();

        var trace = new SelectionTrace(
            HybridPolicy.Version, hybrid.Hash, stateBased ? "state-differences" : BundleView.Version,
            units.Count(u => u.Branch == Branch.Left), units.Count(u => u.Branch == Branch.Right),
            generated, keptCounts, pruned, unexamined, seeds.Count, seedsInTasks, taskKinds, subsumed, bridges,
            inTasks.Count, inTasks.Distinct(StringComparer.Ordinal).Count(), units.Count(u => !unitsInTasks.Contains(u.Id)),
            ranking.Take(RankingLimit).ToList(), ranking.Count, log, decisions) { Discovery = discovery };

        return new SelectionResult(method, policy, candidates, evidence, graph, hubs, mandatoryAtoms.Distinct().ToList(), events)
        {
            Bundles = view,
            Trace = trace
        };
    }

    /// <summary>The compact inventory of all changed units, for the global discovery stage and for audits.</summary>
    public static IReadOnlyList<(string Id, Branch Branch, IReadOnlyList<string> Tokens)> Inventory(FrozenMerge frozen, SelectionPolicy? policy = null)
    {
        var view = BundleView.Build(frozen, policy ?? new SelectionPolicy());
        return view.Bundles.Select((b, i) => BundleUnit(b, i, frozen))
            .Select(u => (u.Id, u.Branch, (IReadOnlyList<string>)u.ContentTokens)).ToList();
    }

    private static Unit BundleUnit(ChangeBundle bundle, int order, FrozenMerge frozen)
    {
        var seeds = new Dictionary<string, (double Score, bool Transient, string Role)>(StringComparer.Ordinal)
        {
            [bundle.ElementId] = (1.0, false, SeedRoles.Target)
        };
        void Seed(string node, double score, bool transient, string role)
        {
            if (string.IsNullOrEmpty(node))
            {
                return;
            }

            if (!seeds.TryGetValue(node, out var known) || known.Score < score || (known.Score == score && known.Transient && !transient))
            {
                seeds[node] = (score, transient, role);
            }
        }

        // The bundle is about its element (1.0). An effect on another element is a containment
        // slot of an owner: owners and changed reference endpoints are explicit endpoints (0.9);
        // endpoints seen only in between are transient.
        foreach (var atom in bundle.Effects)
        {
            Seed(atom.ElementId, 0.9, false, SeedRoles.Owner);
            foreach (var endpoint in atom.ReferenceEndpoints)
            {
                Seed(endpoint, 0.9, false, SeedRoles.Endpoint);
            }

            foreach (var endpoint in atom.TransientEndpoints)
            {
                Seed(endpoint, 0.9, true, SeedRoles.Endpoint);
            }
        }

        foreach (var owner in bundle.OwnersBefore.Concat(bundle.OwnersAfter))
        {
            Seed(owner, 0.9, false, SeedRoles.Owner);
        }

        var head = bundle.Branch == Branch.Left ? frozen.Left : frozen.Right;
        var content = new List<string>();
        var structure = new List<string>();
        if (bundle.ElementTypeId is not null)
        {
            structure.AddRange(Lexical.Tokens(bundle.ElementTypeId));
        }

        foreach (var atom in bundle.Effects)
        {
            if (atom.Property is not null)
            {
                structure.AddRange(Lexical.Tokens(atom.Property));
            }

            foreach (var text in atom.Events.SelectMany(e => new[] { e.Before, e.After }).Concat(new[] { atom.Key }))
            {
                if (Lexical.IsContent(text))
                {
                    content.AddRange(Lexical.Tokens(text!));
                }
            }
        }

        content.AddRange(ElementText(frozen.Base, bundle.ElementId));
        content.AddRange(ElementText(head, bundle.ElementId));

        var context = new SortedSet<string>(seeds.Keys, StringComparer.Ordinal);
        return new Unit(bundle.Id, bundle.Branch, bundle.ElementId,
            bundle.Effects.Select(e => e.SlotKey).ToHashSet(StringComparer.Ordinal), seeds,
            bundle.Effects.Select(e => e.Id).ToList(), bundle.DependsOn, context.ToList(), order,
            content.Distinct(StringComparer.Ordinal).ToList(), structure.Distinct(StringComparer.Ordinal).ToList());
    }

    private static Unit StateUnit(EvidenceUnit unit, int order, FrozenMerge frozen, Dictionary<string, SortedSet<string>> owned)
    {
        var change = unit.Change!;
        var seeds = new Dictionary<string, (double Score, bool Transient, string Role)>(StringComparer.Ordinal)
        {
            [change.ElementId] = (1.0, false, SeedRoles.Target)
        };
        var owners = (owned.TryGetValue(change.ElementId, out var set) ? set : new SortedSet<string>()).ToHashSet(StringComparer.Ordinal);
        foreach (var endpoint in unit.Footprint.Where(f => f != change.ElementId))
        {
            seeds[endpoint] = (0.9, false, owners.Contains(endpoint) ? SeedRoles.Owner : SeedRoles.Endpoint);
        }

        var head = unit.Branch == Branch.Left ? frozen.Left : frozen.Right;
        var content = new List<string>();
        foreach (var text in new[] { change.Before, change.After })
        {
            if (Lexical.IsContent(text))
            {
                content.AddRange(Lexical.Tokens(text!));
            }
        }

        content.AddRange(ElementText(frozen.Base, change.ElementId));
        content.AddRange(ElementText(head, change.ElementId));
        var slot = change.Property is null ? $"{change.ElementId}|<lifecycle>" : $"{change.ElementId}|{change.Property}|";
        return new Unit(unit.Id, unit.Branch, change.ElementId, new HashSet<string>(StringComparer.Ordinal) { slot }, seeds,
            new[] { unit.Id }, Array.Empty<string>(), seeds.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), order,
            content.Distinct(StringComparer.Ordinal).ToList(),
            change.Property is null ? Array.Empty<string>() : Lexical.Tokens(change.Property).ToList());
    }

    /// <summary>The short single-valued texts of an element (names, documentation), as tokens.</summary>
    private static IEnumerable<string> ElementText(ModelState state, string id)
    {
        var element = state.GetElementIncludingDeleted(id);
        if (element is null)
        {
            yield break;
        }

        foreach (var property in element.Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (property.SingleValue is { Kind: not ValueKind.Reference } value && Lexical.IsContent(value.Content))
            {
                foreach (var token in Lexical.Tokens(value.Content))
                {
                    yield return token;
                }
            }
        }
    }

    private static IEnumerable<(string Left, string Right, double Similarity)> LexicalPairs(IReadOnlyList<Unit> units, HybridPolicy policy)
    {
        IReadOnlyList<string> Content(Unit unit) => policy.CharacterTrigrams
            ? unit.ContentTokens.Concat(unit.ContentTokens.SelectMany(Lexical.Trigrams)).Distinct(StringComparer.Ordinal).ToList()
            : unit.ContentTokens;

        var documents = units.ToDictionary(u => u.Id, u => (Content: Content(u), u.StructureTokens), StringComparer.Ordinal);
        var frequency = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var document in documents.Values)
        {
            foreach (var token in document.Content.Concat(document.StructureTokens.Select(t => "§" + t)).Distinct(StringComparer.Ordinal))
            {
                frequency[token] = frequency.GetValueOrDefault(token) + 1;
            }
        }

        double Idf(string token) => Math.Log(1 + (units.Count - frequency[token] + 0.5) / (frequency[token] + 0.5));
        const double structureWeight = 0.25;

        var scored = new List<(Unit Left, Unit Right, double Similarity)>();
        var rights = units.Where(u => u.Branch == Branch.Right).ToList();
        var postings = new Dictionary<string, List<Unit>>(StringComparer.Ordinal);
        foreach (var right in rights)
        {
            foreach (var token in documents[right.Id].Content)
            {
                if (!postings.TryGetValue(token, out var list))
                {
                    list = new List<Unit>();
                    postings[token] = list;
                }

                list.Add(right);
            }
        }

        foreach (var left in units.Where(u => u.Branch == Branch.Left))
        {
            var a = documents[left.Id];
            // Only units that share at least one content token are compared (posting lists).
            foreach (var right in a.Content.Where(postings.ContainsKey).SelectMany(t => postings[t]).Distinct().OrderBy(u => u.Order))
            {
                var b = documents[right.Id];
                var shared = a.Content.Intersect(b.Content, StringComparer.Ordinal).Sum(Idf) +
                             structureWeight * a.StructureTokens.Intersect(b.StructureTokens, StringComparer.Ordinal).Sum(t => Idf("§" + t));
                var all = a.Content.Union(b.Content, StringComparer.Ordinal).Sum(Idf) +
                          structureWeight * a.StructureTokens.Union(b.StructureTokens, StringComparer.Ordinal).Sum(t => Idf("§" + t));
                var similarity = all <= 0 ? 0 : shared / all;
                if (similarity >= policy.LexicalThreshold)
                {
                    scored.Add((left, right, similarity));
                }
            }
        }

        var perLeft = new Dictionary<string, int>(StringComparer.Ordinal);
        var perRight = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (left, right, similarity) in scored.OrderByDescending(s => s.Similarity).ThenBy(s => s.Left.Order).ThenBy(s => s.Right.Order))
        {
            var l = perLeft.GetValueOrDefault(left.Id);
            var r = perRight.GetValueOrDefault(right.Id);
            if (l < policy.LexicalTopK || r < policy.LexicalTopK)
            {
                yield return (left.Id, right.Id, Math.Round(similarity, 4));
            }

            perLeft[left.Id] = l + 1;
            perRight[right.Id] = r + 1;
        }
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>
/// Transparent tokenization for the lexical retrieval: Unicode normalization, diacritics removed,
/// camelCase / snake_case / digit boundaries split, lower case. There is no synonym list — two
/// different words for the same concept are not related by this, and that limit is reported.
/// </summary>
public static class Lexical
{
    /// <summary>True for a text worth indexing as content: a short literal, not a reference or a slot marker.</summary>
    public static bool IsContent(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text!.Length <= 200 && !text.StartsWith("ref:", StringComparison.Ordinal) &&
        text is not ("present" or "absent" or "removed" or "alive" or "deleted");

    /// <summary>The tokens of a text, in order of appearance, without single characters.</summary>
    public static IEnumerable<string> Tokens(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormKD);
        var current = new StringBuilder();
        var tokens = new List<string>();
        void Flush()
        {
            if (current.Length > 1)
            {
                tokens.Add(current.ToString());
            }

            current.Clear();
        }

        var previous = '\0';
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (!char.IsLetterOrDigit(c))
            {
                Flush();
            }
            else
            {
                var boundary = current.Length > 0 &&
                               ((char.IsUpper(c) && char.IsLower(previous)) || (char.IsDigit(c) != char.IsDigit(previous)));
                if (boundary)
                {
                    Flush();
                }

                current.Append(char.ToLowerInvariant(c));
            }

            previous = c;
        }

        Flush();
        return tokens;
    }

    /// <summary>Character trigrams of a token (prefixed so they never collide with a word).</summary>
    public static IEnumerable<string> Trigrams(string token)
    {
        for (var i = 0; i + 3 <= token.Length; i++)
        {
            yield return "#" + token.Substring(i, 3);
        }
    }
}

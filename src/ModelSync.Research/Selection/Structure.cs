using ModelSync.Core;
using ModelSync.Research.Freezing;

namespace ModelSync.Research.Selection;

/// <summary>
/// Configuration of candidate selection. Everything here is a general rule —
/// no case id, family label or expected answer can be expressed — and the
/// whole policy is logged with every run.
/// </summary>
public sealed record SelectionPolicy
{
    /// <summary>Footprint expansion bound (edges per unit). Two units can meet across up to 2·radius edges.</summary>
    public int Radius { get; init; } = 1;

    /// <summary>
    /// Container-side containment properties: reference values of these
    /// properties are children owned by the element carrying the property.
    /// ModelSync's native model has no built-in containment flag, so ownership
    /// is declared here by property name.
    /// </summary>
    public IReadOnlySet<string> ContainerProperties { get; init; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "ownedElements", "ownedAttributes", "ownedOperations", "ownedLiterals", "ownedEnds", "ownedGeneralizations"
    };

    /// <summary>Child-side containment properties: the reference value is the owner of the element carrying the property.</summary>
    public IReadOnlySet<string> OwnerProperties { get; init; } = new HashSet<string>(StringComparer.Ordinal) { "owner" };

    /// <summary>Elements that must never join candidates, in addition to the general hub rules.</summary>
    public IReadOnlySet<string> ExplicitHubs { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// General namespace-hub rule: a containment root that owns at least one
    /// element which is itself a container (a "container of containers", e.g.
    /// a package owning classes) is excluded from joins. An ordinary semantic
    /// owner such as a class owning attributes is never a hub by this rule.
    /// </summary>
    public bool ExcludeNamespaceRoots { get; init; } = true;

    /// <summary>Optional degree rule: any element with at least this many traversable edges is a hub. Null disables it.</summary>
    public int? HubDegreeThreshold { get; init; }

    /// <summary>
    /// Whether instance-of edges (element → its type element) are traversed.
    /// Off by default: a common metatype would otherwise connect every
    /// operation. Type information is still part of the extracted context.
    /// </summary>
    public bool TraverseTypeEdges { get; init; }
}

/// <summary>The structural role of a graph edge.</summary>
public enum EdgeKind
{
    /// <summary>Ownership, always directed container → child.</summary>
    Containment,
    /// <summary>Any other element reference, directed holder → referenced element.</summary>
    Reference,
    /// <summary>Instance-of, directed element → type element.</summary>
    Type
}

/// <summary>
/// A directed, annotated structural edge of the union graph.
/// </summary>
/// <param name="Source">Edge source (container, reference holder, or instance).</param>
/// <param name="Target">Edge target (child, referenced element, or type).</param>
/// <param name="Relation">The property name that carries the relation (or <c>instanceOf</c>).</param>
/// <param name="Kind">Structural role.</param>
/// <param name="Snapshots">Sorted list of where the edge was observed: <c>base</c>, <c>left</c>, <c>right</c>, <c>left-ops</c>, <c>right-ops</c>.</param>
public sealed record GraphEdge(string Source, string Target, string Relation, EdgeKind Kind, IReadOnlyList<string> Snapshots);

/// <summary>
/// The versioned dependency graph G: the union of the structural edges of the
/// base and both branch snapshots (including tombstoned elements), plus —
/// for operation-based methods — intermediate dependencies that only ever
/// existed inside a branch history (e.g. a reference that was set and later
/// replaced). Direction is preserved as evidence; candidate discovery
/// traverses edges in both directions.
/// </summary>
public sealed class DependencyGraph
{
    private readonly Dictionary<(string, string, string, EdgeKind), SortedSet<string>> _edges = new();

    /// <summary>All edges in deterministic order.</summary>
    public IReadOnlyList<GraphEdge> Edges => _edges
        .Select(p => new GraphEdge(p.Key.Item1, p.Key.Item2, p.Key.Item3, p.Key.Item4, p.Value.ToList()))
        .OrderBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Target, StringComparer.Ordinal)
        .ThenBy(e => e.Relation, StringComparer.Ordinal).ThenBy(e => e.Kind).ToList();

    /// <summary>Edges usable for joining under a policy (containment and references; type edges only on request).</summary>
    public IEnumerable<GraphEdge> Traversable(SelectionPolicy policy) =>
        Edges.Where(e => e.Kind != EdgeKind.Type || policy.TraverseTypeEdges);

    internal void Add(string source, string target, string relation, EdgeKind kind, string snapshot)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target) || source == target)
        {
            return;
        }

        var key = (source, target, relation, kind);
        if (!_edges.TryGetValue(key, out var snapshots))
        {
            snapshots = new SortedSet<string>(StringComparer.Ordinal);
            _edges[key] = snapshots;
        }

        snapshots.Add(snapshot);
    }

    /// <summary>
    /// Builds the union graph of a frozen merge.
    /// </summary>
    /// <param name="frozen">The pinned merge.</param>
    /// <param name="policy">Supplies the containment vocabulary.</param>
    /// <param name="includeOperationHistory">
    /// When true, reference values that occur in branch operations are added
    /// as <c>left-ops</c>/<c>right-ops</c> edges. State-based arms pass false:
    /// they must not benefit from recorded history.
    /// </param>
    public static DependencyGraph Build(FrozenMerge frozen, SelectionPolicy policy, bool includeOperationHistory)
    {
        var graph = new DependencyGraph();
        graph.AddState(frozen.Base, "base", policy);
        graph.AddState(frozen.Left, "left", policy);
        graph.AddState(frozen.Right, "right", policy);

        if (includeOperationHistory)
        {
            foreach (var op in frozen.AllOps)
            {
                var native = op.Native;
                var snapshot = op.Branch == Branch.Left ? "left-ops" : "right-ops";
                if (native.Type == OperationType.CreateElement && native.ElementTypeId is not null)
                {
                    graph.Add(native.ElementId, native.ElementTypeId, "instanceOf", EdgeKind.Type, snapshot);
                }

                if (native.PropertyName is not null && native.Value is { Kind: ValueKind.Reference } value)
                {
                    graph.AddReference(native.ElementId, native.PropertyName, value.Content, snapshot, policy);
                }
            }
        }

        return graph;
    }

    private void AddState(ModelState state, string snapshot, SelectionPolicy policy)
    {
        // Tombstoned elements are included on purpose: a deleted element's
        // former relations are exactly the pre-state evidence a reviewer needs.
        foreach (var element in state.AllElements.Values)
        {
            if (element.TypeId is not null)
            {
                Add(element.Id, element.TypeId, "instanceOf", EdgeKind.Type, snapshot);
            }

            foreach (var property in element.Properties.Values)
            {
                foreach (var target in StructuralReader.References(property))
                {
                    AddReference(element.Id, property.Name, target, snapshot, policy);
                }
            }
        }
    }

    private void AddReference(string holder, string property, string target, string snapshot, SelectionPolicy policy)
    {
        if (policy.ContainerProperties.Contains(property))
        {
            Add(holder, target, property, EdgeKind.Containment, snapshot);
        }
        else if (policy.OwnerProperties.Contains(property))
        {
            // Child-side ownership is normalized to the same container → child direction.
            Add(target, holder, property, EdgeKind.Containment, snapshot);
        }
        else
        {
            Add(holder, target, property, EdgeKind.Reference, snapshot);
        }
    }

    /// <summary>
    /// Applies the general hub rules of a policy to this graph and returns the
    /// sorted hub set (explicit hubs, namespace roots, degree rule).
    /// </summary>
    public IReadOnlyList<string> ComputeHubs(SelectionPolicy policy)
    {
        var hubs = new SortedSet<string>(policy.ExplicitHubs, StringComparer.Ordinal);
        var edges = Edges;

        if (policy.ExcludeNamespaceRoots)
        {
            var containment = edges.Where(e => e.Kind == EdgeKind.Containment).ToList();
            var owned = containment.Select(e => e.Target).ToHashSet(StringComparer.Ordinal);
            var containers = containment.Select(e => e.Source).ToHashSet(StringComparer.Ordinal);
            foreach (var edge in containment)
            {
                // Root (owned by nobody) that owns another container.
                if (!owned.Contains(edge.Source) && containers.Contains(edge.Target))
                {
                    hubs.Add(edge.Source);
                }
            }
        }

        if (policy.HubDegreeThreshold is { } threshold)
        {
            var degree = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var edge in Traversable(policy))
            {
                Bucket(degree, edge.Source).Add(edge.Target);
                Bucket(degree, edge.Target).Add(edge.Source);
            }

            foreach (var (node, neighbors) in degree)
            {
                if (neighbors.Count >= threshold)
                {
                    hubs.Add(node);
                }
            }
        }

        return hubs.ToList();
    }

    private static HashSet<string> Bucket(Dictionary<string, HashSet<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            map[key] = set;
        }

        return set;
    }
}

/// <summary>Read-only helpers that interpret native property values structurally.</summary>
public static class StructuralReader
{
    /// <summary>
    /// All element ids referenced by a property, across every cardinality.
    /// Tombstoned list items are included (they are pre-state evidence).
    /// </summary>
    public static IEnumerable<string> References(PropertyState property)
    {
        if (property.SingleValue is { Kind: ValueKind.Reference } single)
        {
            yield return single.Content;
        }

        foreach (var value in property.SetValues)
        {
            if (value.Kind == ValueKind.Reference)
            {
                yield return value.Content;
            }
        }

        foreach (var value in property.MapValues.Values)
        {
            if (value.Kind == ValueKind.Reference)
            {
                yield return value.Content;
            }
        }

        foreach (var node in property.ListNodes)
        {
            if (node.Value.Kind == ValueKind.Reference)
            {
                yield return node.Value.Content;
            }
        }
    }

    /// <summary>
    /// The reference currently stored in the slot an operation addresses (the
    /// single value, the set member, the map entry or the list item), or null.
    /// Evaluated before and after an operation it yields the pre/post
    /// reference endpoints of that operation.
    /// </summary>
    public static string? SlotReference(ModelState state, Operation op)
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

        PropertyValue? value = op.Type switch
        {
            OperationType.SetProperty or OperationType.UnsetProperty => property.SingleValue,
            OperationType.AddSetItem or OperationType.RemoveSetItem =>
                op.Value is not null && property.ContainsSetValue(op.Value) ? op.Value : null,
            OperationType.PutMapEntry or OperationType.RemoveMapEntry =>
                op.MapKey is not null ? property.MapValues.GetValueOrDefault(op.MapKey) : null,
            OperationType.InsertListItem or OperationType.RemoveListItem =>
                op.ItemId is not null && property.FindNode(op.ItemId) is { IsDeleted: false } node ? node.Value : null,
            _ => null
        };

        return value is { Kind: ValueKind.Reference } ? value.Content : null;
    }

    /// <summary>The owners of every element in a state (child → owners), under a containment vocabulary.</summary>
    public static Dictionary<string, SortedSet<string>> Owners(ModelState state, SelectionPolicy policy)
    {
        var owners = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        void Add(string child, string owner)
        {
            if (!owners.TryGetValue(child, out var set))
            {
                set = new SortedSet<string>(StringComparer.Ordinal);
                owners[child] = set;
            }

            set.Add(owner);
        }

        foreach (var element in state.AllElements.Values)
        {
            foreach (var property in element.Properties.Values)
            {
                var containerSide = policy.ContainerProperties.Contains(property.Name);
                var ownerSide = policy.OwnerProperties.Contains(property.Name);
                if (!containerSide && !ownerSide)
                {
                    continue;
                }

                foreach (var node in VisibleReferences(property))
                {
                    if (containerSide)
                    {
                        Add(node, element.Id);
                    }
                    else
                    {
                        Add(element.Id, node);
                    }
                }
            }
        }

        return owners;
    }

    /// <summary>References that are currently visible (alive list items only).</summary>
    public static IEnumerable<string> VisibleReferences(PropertyState property)
    {
        if (property.SingleValue is { Kind: ValueKind.Reference } single)
        {
            yield return single.Content;
        }

        foreach (var value in property.SetValues.Where(v => v.Kind == ValueKind.Reference))
        {
            yield return value.Content;
        }

        foreach (var value in property.MapValues.Values.Where(v => v.Kind == ValueKind.Reference))
        {
            yield return value.Content;
        }

        foreach (var node in property.ListItems.Where(n => n.Value.Kind == ValueKind.Reference))
        {
            yield return node.Value.Content;
        }
    }
}

/// <summary>
/// An evidence unit handed to the selector and (later) serialized into a
/// context: either a recorded operation or a state-derived difference.
/// </summary>
/// <param name="Id">Stable unit id (operation alias, or <c>LS-…</c>/<c>RS-…</c> for state differences).</param>
/// <param name="Branch">Side of the unit.</param>
/// <param name="Footprint">Sorted direct footprint F(u).</param>
/// <param name="SourceOperationIds">
/// The native operation aliases this unit stands for. For an operation that is
/// the operation itself; for a state difference it is every branch operation
/// that wrote the same slot. Host-side provenance only — never serialized
/// into a state-based prompt.
/// </param>
/// <param name="Operation">The operation, for operation units.</param>
/// <param name="Change">The state difference, for state units.</param>
public sealed record EvidenceUnit(
    string Id,
    Branch Branch,
    IReadOnlyList<string> Footprint,
    IReadOnlyList<string> SourceOperationIds,
    OpRecord? Operation,
    StateChange? Change)
{
    /// <summary>The effect this unit is, for the arms that use the compact bundle view.</summary>
    public EffectAtom? Atom { get; init; }
}

/// <summary>Kind of a state-derived difference between the base and a branch head.</summary>
public enum StateChangeKind
{
    ElementAdded,
    ElementRemoved,
    PropertyChanged
}

/// <summary>
/// One visible difference between the base snapshot and a branch head — what a
/// state-based (three-way diff) tool would report. It carries no ordering and
/// no intermediate steps: a create followed by a delete simply does not appear.
/// </summary>
/// <param name="IsCollection">True when the property is a set, map or list on either side (merged member-wise by a state-based tool).</param>
public sealed record StateChange(
    string Id,
    Branch Branch,
    StateChangeKind Kind,
    string ElementId,
    string? Property,
    string? Before,
    string? After,
    bool IsCollection = false);

/// <summary>
/// Computes direct operation footprints F(o) by replaying each branch from the
/// base and observing the model immediately before and after every operation.
///
/// F(o) contains: the target element; its owners in the base, right before
/// the operation, right after it and at the branch head; the element the
/// operation references (its value); the reference it replaced or removed
/// (pre-state endpoint); and, for list inserts, the element referenced by the
/// anchor item. Created and deleted ids are the target itself.
/// </summary>
public static class FootprintCalculator
{
    /// <summary>Footprints for every operation of both branches, keyed by alias.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Compute(FrozenMerge frozen, SelectionPolicy policy)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var baseOwners = StructuralReader.Owners(frozen.Base, policy);
        ComputeBranch(frozen, frozen.LeftOps, frozen.Left, baseOwners, policy, result);
        ComputeBranch(frozen, frozen.RightOps, frozen.Right, baseOwners, policy, result);
        return result;
    }

    private static void ComputeBranch(
        FrozenMerge frozen,
        IReadOnlyList<OpRecord> ops,
        ModelState head,
        Dictionary<string, SortedSet<string>> baseOwners,
        SelectionPolicy policy,
        Dictionary<string, IReadOnlyList<string>> result)
    {
        var headOwners = StructuralReader.Owners(head, policy);
        var state = new ModelState("footprint");
        state.ApplyAll(frozen.Native.BaseHistory);

        // Running ownership (child -> owner -> number of asserting slots),
        // updated incrementally so each operation costs O(1) instead of a model scan.
        var owners = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var (child, set) in baseOwners)
        {
            owners[child] = set.ToDictionary(o => o, _ => 1, StringComparer.Ordinal);
        }

        foreach (var op in ops)
        {
            var native = op.Native;
            var footprint = new SortedSet<string>(StringComparer.Ordinal) { native.ElementId };
            AddOwners(footprint, native.ElementId, baseOwners);
            AddRunning(footprint, native.ElementId, owners);

            var before = StructuralReader.SlotReference(state, native);
            if (native.Type == OperationType.InsertListItem && native.AfterItemId is not null &&
                state.GetElementIncludingDeleted(native.ElementId)?.GetProperty(native.PropertyName!)?.FindNode(native.AfterItemId)
                    is { Value.Kind: ValueKind.Reference } anchor)
            {
                footprint.Add(anchor.Value.Content);
            }

            state.Apply(native);
            var after = StructuralReader.SlotReference(state, native);

            if (before is not null)
            {
                footprint.Add(before);
            }

            if (after is not null)
            {
                footprint.Add(after);
            }

            if (native.Value is { Kind: ValueKind.Reference } value)
            {
                footprint.Add(value.Content);
            }

            UpdateOwners(owners, native, before, after, policy);
            AddRunning(footprint, native.ElementId, owners);
            AddOwners(footprint, native.ElementId, headOwners);

            result[op.Id] = footprint.Where(id => !string.IsNullOrEmpty(id)).ToList();
        }
    }

    private static void UpdateOwners(
        Dictionary<string, Dictionary<string, int>> owners, Operation op, string? before, string? after, SelectionPolicy policy)
    {
        if (op.PropertyName is null || before == after)
        {
            return;
        }

        var containerSide = policy.ContainerProperties.Contains(op.PropertyName);
        var ownerSide = policy.OwnerProperties.Contains(op.PropertyName);
        if (!containerSide && !ownerSide)
        {
            return;
        }

        void Change(string? reference, int delta)
        {
            if (reference is null)
            {
                return;
            }

            var (child, owner) = containerSide ? (reference, op.ElementId) : (op.ElementId, reference);
            if (!owners.TryGetValue(child, out var map))
            {
                map = new Dictionary<string, int>(StringComparer.Ordinal);
                owners[child] = map;
            }

            var count = map.GetValueOrDefault(owner) + delta;
            if (count <= 0)
            {
                map.Remove(owner);
            }
            else
            {
                map[owner] = count;
            }
        }

        Change(before, -1);
        Change(after, +1);
    }

    private static void AddOwners(SortedSet<string> footprint, string element, Dictionary<string, SortedSet<string>> owners)
    {
        if (owners.TryGetValue(element, out var set))
        {
            footprint.UnionWith(set);
        }
    }

    private static void AddRunning(SortedSet<string> footprint, string element, Dictionary<string, Dictionary<string, int>> owners)
    {
        if (owners.TryGetValue(element, out var map))
        {
            footprint.UnionWith(map.Keys);
        }
    }
}

/// <summary>
/// The state-based counterpart of the operation history: visible differences
/// between the base and each branch head, their footprints, and state-derived
/// "static" pairs. Used by the <c>state-scoped</c> and <c>state-full</c>
/// baselines so that any benefit of the proposed method can be attributed to
/// recorded operations rather than to structural slicing alone.
/// </summary>
public static class StateDiff
{
    /// <summary>State-derived evidence units of one branch, in deterministic (element, property) order.</summary>
    public static IReadOnlyList<EvidenceUnit> Compute(FrozenMerge frozen, Branch branch, SelectionPolicy policy)
    {
        var head = branch == Branch.Left ? frozen.Left : frozen.Right;
        var ops = frozen.Ops(branch);
        var baseOwners = StructuralReader.Owners(frozen.Base, policy);
        var headOwners = StructuralReader.Owners(head, policy);
        var prefix = branch == Branch.Left ? "LS" : "RS";

        var raw = new List<(StateChangeKind Kind, string Element, string? Property, string? Before, string? After, SortedSet<string> Footprint, bool Collection)>();
        var ids = frozen.Base.AllElements.Keys.Concat(head.AllElements.Keys)
            .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal);

        foreach (var id in ids)
        {
            var before = frozen.Base.GetElement(id);
            var after = head.GetElement(id);
            if (before is null && after is null)
            {
                continue; // invisible on both sides: no state difference
            }

            SortedSet<string> Footprint()
            {
                var footprint = new SortedSet<string>(StringComparer.Ordinal) { id };
                if (baseOwners.TryGetValue(id, out var b))
                {
                    footprint.UnionWith(b);
                }

                if (headOwners.TryGetValue(id, out var h))
                {
                    footprint.UnionWith(h);
                }

                return footprint;
            }

            if (before is null)
            {
                raw.Add((StateChangeKind.ElementAdded, id, null, null, after!.TypeId ?? "", Footprint(), false));
            }
            else if (after is null)
            {
                raw.Add((StateChangeKind.ElementRemoved, id, null, before.TypeId ?? "", null, Footprint(), false));
                continue; // properties of an invisible element are not visible differences
            }

            var names = (before?.Properties.Keys ?? Enumerable.Empty<string>())
                .Concat(after!.Properties.Keys).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal);
            foreach (var name in names)
            {
                var beforeProperty = before?.GetProperty(name);
                var afterProperty = after.GetProperty(name);
                var beforeText = Render(beforeProperty);
                var afterText = Render(afterProperty);
                if (beforeText == afterText)
                {
                    continue;
                }

                // Reference endpoints of the difference: the members that were added
                // or removed, not every member of an otherwise unchanged collection.
                // (A state-based comparison still reports collections member-wise.)
                var footprint = Footprint();
                var beforeRefs = (beforeProperty is null ? Enumerable.Empty<string>() : StructuralReader.VisibleReferences(beforeProperty)).ToHashSet(StringComparer.Ordinal);
                var afterRefs = (afterProperty is null ? Enumerable.Empty<string>() : StructuralReader.VisibleReferences(afterProperty)).ToHashSet(StringComparer.Ordinal);
                beforeRefs.SymmetricExceptWith(afterRefs);
                footprint.UnionWith(beforeRefs);

                var collection = (beforeProperty?.Cardinality ?? PropertyCardinality.Single) != PropertyCardinality.Single ||
                                 (afterProperty?.Cardinality ?? PropertyCardinality.Single) != PropertyCardinality.Single;
                raw.Add((StateChangeKind.PropertyChanged, id, name, beforeText, afterText, footprint, collection));
            }
        }

        var units = new List<EvidenceUnit>();
        for (var i = 0; i < raw.Count; i++)
        {
            var change = raw[i];
            var unitId = $"{prefix}-{i + 1:D4}";
            var sources = ops.Where(op => op.Native.ElementId == change.Element && (change.Property is null
                    ? op.Native.IsElementOperation
                    : op.Native.PropertyName == change.Property))
                .Select(op => op.Id).ToList();
            units.Add(new EvidenceUnit(unitId, branch, change.Footprint.ToList(), sources, null,
                new StateChange(unitId, branch, change.Kind, change.Element, change.Property, change.Before, change.After, change.Collection)));
        }

        return units;
    }

    /// <summary>
    /// State-derived static pairs: both sides changed the same single-valued
    /// slot (or an element's existence) to different outcomes, or one side
    /// removed an element the other changed. Collections are merged
    /// member-wise by a three-way diff and therefore do not conflict merely
    /// because both sides changed them. This is the classic three-way-diff
    /// rule and deliberately does not consult the operation-based native detector.
    /// </summary>
    public static IReadOnlyList<(string Left, string Right)> StaticPairs(
        IReadOnlyList<EvidenceUnit> left, IReadOnlyList<EvidenceUnit> right)
    {
        var pairs = new List<(string, string)>();
        foreach (var l in left)
        {
            foreach (var r in right)
            {
                var a = l.Change!;
                var b = r.Change!;
                if (a.ElementId != b.ElementId)
                {
                    continue;
                }

                var sameSlot = a.Property == b.Property && a.Kind == b.Kind && !a.IsCollection && !b.IsCollection;
                var removedVsChanged = (a.Kind == StateChangeKind.ElementRemoved) != (b.Kind == StateChangeKind.ElementRemoved);
                if ((sameSlot && a.After != b.After) || removedVsChanged)
                {
                    pairs.Add((l.Id, r.Id));
                }
            }
        }

        return pairs;
    }

    /// <summary>Canonical visible rendering of a property; null when the property holds nothing.</summary>
    public static string? Render(PropertyState? property)
    {
        if (property is null)
        {
            return null;
        }

        static string V(PropertyValue v) => v.Kind == ValueKind.Reference ? $"ref:{v.Content}" : v.Content;
        var parts = new List<string>();
        if (property.SingleValue is not null)
        {
            parts.Add(V(property.SingleValue));
        }

        if (property.SetValues.Count > 0)
        {
            parts.Add("{" + string.Join(", ", property.SetValues.Select(V).OrderBy(v => v, StringComparer.Ordinal)) + "}");
        }

        if (property.MapValues.Count > 0)
        {
            parts.Add("{" + string.Join(", ", property.MapValues.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {V(p.Value)}")) + "}");
        }

        var items = property.ListItems;
        if (items.Count > 0)
        {
            parts.Add("[" + string.Join(", ", items.Select(n => V(n.Value))) + "]");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}

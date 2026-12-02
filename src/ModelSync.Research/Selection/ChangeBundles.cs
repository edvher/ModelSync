using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research.Context;
using ModelSync.Research.Freezing;

namespace ModelSync.Research.Selection;

/// <summary>Kinds of a <see cref="ChangeBundle"/> (view version <see cref="BundleView.Version"/>).</summary>
public static class BundleKinds
{
    /// <summary>An element created in the branch: its create, its initial properties and its attachment to an owner.</summary>
    public const string CreateElement = "CREATE_ELEMENT";
    /// <summary>Delete and/or restore of an element that existed before the branch, with its detachment.</summary>
    public const string Lifecycle = "LIFECYCLE";
    /// <summary>An existing element changed its owner (detach and attach).</summary>
    public const string Move = "MOVE";
    /// <summary>An existing element was attached or detached without a complete owner change.</summary>
    public const string OwnershipChange = "OWNERSHIP_CHANGE";
    /// <summary>The ordered writes of one single-valued slot of an existing element.</summary>
    public const string PropertyUpdate = "PROPERTY_UPDATE";
    /// <summary>Set, map or list operations on one collection of an existing element, one effect per member identity.</summary>
    public const string CollectionEdit = "COLLECTION_EDIT";
}

/// <summary>Kinds of an <see cref="EffectAtom"/>.</summary>
public static class EffectKinds
{
    public const string Lifecycle = "LIFECYCLE";
    public const string Value = "VALUE";
    public const string SetMember = "SET_MEMBER";
    public const string MapEntry = "MAP_ENTRY";
    public const string ListItem = "LIST_ITEM";
}

/// <summary>History flags of an effect: what the net effect alone would hide.</summary>
public static class EffectFlags
{
    /// <summary>The slot ends as it started. Explicit, and by itself not a conflicting edit.</summary>
    public const string NetZero = "NET_ZERO";
    /// <summary>The slot held values between the first and the last one that the net effect does not show.</summary>
    public const string IntermediateValues = "INTERMEDIATE_VALUES";
    /// <summary>The slot referenced an element in between that is neither the old nor the new endpoint.</summary>
    public const string TransientReference = "TRANSIENT_REFERENCE";
    /// <summary>An element that existed before was deleted and restored inside the branch.</summary>
    public const string DeleteRestore = "DELETE_RESTORE";
    /// <summary>An element was created and deleted inside the branch.</summary>
    public const string CreatedAndDeleted = "CREATED_AND_DELETED";
    /// <summary>A list item was removed: its node stays as a tombstone (delete wins, never resurrected).</summary>
    public const string Tombstone = "TOMBSTONE";
}

/// <summary>One recorded operation as an event of an effect, with the slot content it found and left.</summary>
/// <param name="OperationId">Native operation alias.</param>
/// <param name="Sequence">Position in the branch.</param>
/// <param name="Operation">Native operation type.</param>
/// <param name="Before">Slot content immediately before the operation.</param>
/// <param name="After">Slot content immediately after it.</param>
public sealed record EffectEvent(string OperationId, int Sequence, string Operation, string? Before, string? After);

/// <summary>
/// The effect of one branch on one slot identity: the existence of an element, a single value,
/// one set member, one map key or one list item. It stands for every operation of the branch
/// that wrote this identity within one lifetime of the element, in branch order.
/// </summary>
/// <param name="Id">Citable id, <c>&lt;bundle&gt;.&lt;n&gt;</c>.</param>
/// <param name="BundleId">The bundle this effect belongs to (exactly one).</param>
/// <param name="Branch">Side.</param>
/// <param name="Kind">One of <see cref="EffectKinds"/>.</param>
/// <param name="ElementId">The element whose slot is written.</param>
/// <param name="Property">The property, null for a lifecycle effect.</param>
/// <param name="Key">Member identity inside a collection: the set value, the map key or the list item id.</param>
/// <param name="Old">Slot content before the first operation (first observed old value).</param>
/// <param name="New">Slot content after the last operation (last observed new value).</param>
/// <param name="Flags">Sorted <see cref="EffectFlags"/>.</param>
/// <param name="SourceOperationIds">The operations this effect stands for, in branch order.</param>
/// <param name="Events">The event view: every operation with its pre- and post-state.</param>
/// <param name="ReferenceEndpoints">Elements referenced by the old or the new content.</param>
/// <param name="TransientEndpoints">Elements referenced only in between.</param>
/// <param name="AnchorItemId">For a list item: the item it was inserted after (null = head or not inserted here).</param>
/// <param name="FirstSequence">Sequence of the first operation.</param>
public sealed record EffectAtom(
    string Id,
    string BundleId,
    Branch Branch,
    string Kind,
    string ElementId,
    string? Property,
    string? Key,
    string? Old,
    string? New,
    IReadOnlyList<string> Flags,
    IReadOnlyList<string> SourceOperationIds,
    IReadOnlyList<EffectEvent> Events,
    IReadOnlyList<string> ReferenceEndpoints,
    IReadOnlyList<string> TransientEndpoints,
    string? AnchorItemId,
    int FirstSequence)
{
    /// <summary>Stable identity of the written slot (element, property, member).</summary>
    public string SlotKey => Property is null ? $"{ElementId}|<lifecycle>" : $"{ElementId}|{Property}|{Key}";

    /// <summary>True when the effect carries history the net effect would hide.</summary>
    public bool HasHistory => Flags.Any(f => f is not EffectFlags.NetZero) || Events.Count > 1;
}

/// <summary>
/// A minimal group of effects of one branch that belong together causally by native identity
/// (see <see cref="BundleView"/> for the rules). A bundle is presentation: replay, conflict
/// detection and merge transactions keep using the original operations.
/// </summary>
/// <param name="Id">Stable id, <c>LB&lt;n&gt;</c> / <c>RB&lt;n&gt;</c>, numbered by first operation.</param>
/// <param name="Branch">Side.</param>
/// <param name="Kind">One of <see cref="BundleKinds"/>.</param>
/// <param name="ElementId">The element the bundle is about.</param>
/// <param name="ElementTypeId">Type of a created element, when recorded.</param>
/// <param name="Effects">The effects in order of their first operation.</param>
/// <param name="SourceOperationIds">Primary members: every operation belongs to exactly one bundle. Branch order.</param>
/// <param name="DependencyOperationIds">Operations of the same branch, outside the bundle, that it needs (creates of elements it targets or references, anchors of its list inserts). May overlap between bundles.</param>
/// <param name="DependsOn">The bundles those operations belong to.</param>
/// <param name="OwnersBefore">Owners of the element in the base.</param>
/// <param name="OwnersAfter">Owners of the element at the branch head.</param>
/// <param name="Footprint">Union of the direct footprints of the member operations.</param>
/// <param name="FirstSequence">Sequence of the first member operation.</param>
public sealed record ChangeBundle(
    string Id,
    Branch Branch,
    string Kind,
    string ElementId,
    string? ElementTypeId,
    IReadOnlyList<EffectAtom> Effects,
    IReadOnlyList<string> SourceOperationIds,
    IReadOnlyList<string> DependencyOperationIds,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> OwnersBefore,
    IReadOnlyList<string> OwnersAfter,
    IReadOnlyList<string> Footprint,
    int FirstSequence)
{
    /// <summary>True when every effect of the bundle is net zero.</summary>
    public bool IsNetZero => Effects.All(e => e.Flags.Contains(EffectFlags.NetZero));
}

/// <summary>
/// The compact, reversible analysis view of both branch histories (spec v3 §B1).
///
/// <para>Derivation — only from the frozen histories and the states they replay to; no name,
/// no case label and no inferred intent is used:</para>
/// <list type="number">
/// <item>Each branch is replayed from the base; for every operation the content of the slot it
/// addresses is recorded before and after.</item>
/// <item>Operations are partitioned into <see cref="EffectAtom"/>s by slot identity: the element's
/// existence, a single-valued property, one set member, one map key, one list item. A delete of
/// the element starts a new lifetime: writes before and after it are never folded together.</item>
/// <item>Effects are partitioned into bundles by causal relation that the native identities
/// justify: the existence of an element, its attachment (containment slots that name it, or its
/// owner property) and — only if the branch created it — its own initial properties form one
/// bundle; every other single-valued slot is a bundle of its own; the member effects of one
/// collection of an existing element form one bundle. Edits of one class are <em>not</em> grouped
/// merely because they share the class.</item>
/// <item>Dependencies (creates of referenced elements, list anchors) are links between bundles,
/// never membership.</item>
/// </list>
/// <para>Invariant (checked on construction): the primary source aliases of all bundles of a
/// branch are exactly its operations, each once.</para>
/// </summary>
public sealed class BundleView
{
    /// <summary>Version of the derivation rules. A change of the rules needs a new version.</summary>
    public const string Version = "change-bundles/1";

    private readonly Dictionary<string, ChangeBundle> _bundles;
    private readonly Dictionary<string, EffectAtom> _atoms;
    private readonly Dictionary<string, EffectAtom> _byOperation;

    private BundleView(IReadOnlyList<ChangeBundle> bundles)
    {
        Bundles = bundles;
        _bundles = bundles.ToDictionary(b => b.Id, StringComparer.Ordinal);
        _atoms = bundles.SelectMany(b => b.Effects).ToDictionary(a => a.Id, StringComparer.Ordinal);
        _byOperation = new Dictionary<string, EffectAtom>(StringComparer.Ordinal);
        foreach (var atom in _atoms.Values)
        {
            foreach (var alias in atom.SourceOperationIds)
            {
                _byOperation.Add(alias, atom); // throws on a second membership
            }
        }
    }

    /// <summary>All bundles: left branch first, each branch in order of first operation.</summary>
    public IReadOnlyList<ChangeBundle> Bundles { get; }

    /// <summary>The bundles of one branch.</summary>
    public IEnumerable<ChangeBundle> Of(Branch branch) => Bundles.Where(b => b.Branch == branch);

    /// <summary>Looks a bundle up by id; null when unknown.</summary>
    public ChangeBundle? Bundle(string id) => _bundles.GetValueOrDefault(id);

    /// <summary>Looks an effect up by id; null when unknown.</summary>
    public EffectAtom? Atom(string id) => _atoms.GetValueOrDefault(id);

    /// <summary>The alias crosswalk: the effect (and through it the bundle) an operation belongs to.</summary>
    public EffectAtom Of(string operationAlias) => _byOperation[operationAlias];

    /// <summary>Builds the view of a frozen merge.</summary>
    public static BundleView Build(FrozenMerge frozen, SelectionPolicy? policy = null)
    {
        policy ??= new SelectionPolicy();
        var footprints = FootprintCalculator.Compute(frozen, policy);
        var baseOwners = StructuralReader.Owners(frozen.Base, policy);
        var bundles = new List<ChangeBundle>();
        foreach (var branch in new[] { Branch.Left, Branch.Right })
        {
            bundles.AddRange(BuildBranch(frozen, branch, policy, footprints, baseOwners));
        }

        var view = new BundleView(bundles);
        foreach (var branch in new[] { Branch.Left, Branch.Right })
        {
            var expected = frozen.Ops(branch).Select(op => op.Id).ToList();
            var actual = view.Of(branch).SelectMany(b => b.SourceOperationIds).OrderBy(id => id, StringComparer.Ordinal).ToList();
            if (!expected.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Bundle view of the {branch} branch does not partition its operations.");
            }
        }

        return view;
    }

    private sealed class Draft
    {
        public required string Kind { get; init; }
        public required string ElementId { get; init; }
        public string? Property { get; init; }
        public string? Key { get; init; }
        public string? Subject { get; set; }
        public bool Containment { get; set; }
        public int Epoch { get; init; }
        public string? Old { get; set; }
        public string? New { get; set; }
        public string? Anchor { get; set; }
        public List<EffectEvent> Events { get; } = new();
        public List<string?> References { get; } = new();
        public HashSet<string> Dependencies { get; } = new(StringComparer.Ordinal);
        public bool AliveBefore { get; set; }
        public bool AliveAfter { get; set; }
        public bool ExistedBefore { get; set; }
    }

    private static IEnumerable<ChangeBundle> BuildBranch(
        FrozenMerge frozen, Branch branch, SelectionPolicy policy,
        IReadOnlyDictionary<string, IReadOnlyList<string>> footprints,
        Dictionary<string, SortedSet<string>> baseOwners)
    {
        var ops = frozen.Ops(branch);
        var head = branch == Branch.Left ? frozen.Left : frozen.Right;
        var headOwners = StructuralReader.Owners(head, policy);
        var state = new ModelState("bundles");
        state.ApplyAll(frozen.Native.BaseHistory);

        var drafts = new Dictionary<string, Draft>(StringComparer.Ordinal);
        var order = new List<Draft>();
        var epochs = new Dictionary<string, int>(StringComparer.Ordinal);
        var createdBy = new Dictionary<string, string>(StringComparer.Ordinal); // element -> alias of its create in this branch
        var insertedBy = new Dictionary<string, string>(StringComparer.Ordinal); // element|property|item -> alias of the insert
        var types = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var op in ops)
        {
            var native = op.Native;
            var epoch = epochs.GetValueOrDefault(native.ElementId);
            var (kind, key) = native.Type switch
            {
                OperationType.CreateElement or OperationType.DeleteElement => (EffectKinds.Lifecycle, (string?)null),
                OperationType.SetProperty or OperationType.UnsetProperty => (EffectKinds.Value, null),
                OperationType.AddSetItem or OperationType.RemoveSetItem => (EffectKinds.SetMember, Text(native.Value)),
                OperationType.PutMapEntry or OperationType.RemoveMapEntry => (EffectKinds.MapEntry, native.MapKey),
                _ => (EffectKinds.ListItem, native.ItemId)
            };

            // The existence of an element is one effect over the whole branch; every other
            // slot is split at each delete of its element (a lifetime boundary).
            var slot = kind == EffectKinds.Lifecycle
                ? $"{native.ElementId}|<lifecycle>"
                : $"{native.ElementId}|{native.PropertyName}|{kind}|{key}|{epoch}";

            var existing = state.GetElementIncludingDeleted(native.ElementId);
            if (!drafts.TryGetValue(slot, out var draft))
            {
                draft = new Draft
                {
                    Kind = kind,
                    ElementId = native.ElementId,
                    Property = kind == EffectKinds.Lifecycle ? null : native.PropertyName,
                    Key = key,
                    Epoch = epoch,
                    Old = kind == EffectKinds.Lifecycle ? Life(existing) : Slot(state, native, kind),
                    AliveBefore = existing?.IsAlive ?? false,
                    ExistedBefore = existing is not null
                };
                draft.References.Add(StructuralReader.SlotReference(state, native));
                drafts[slot] = draft;
                order.Add(draft);
            }

            var before = kind == EffectKinds.Lifecycle ? Life(existing) : Slot(state, native, kind);
            if (kind != EffectKinds.Lifecycle && createdBy.TryGetValue(native.ElementId, out var creator))
            {
                draft.Dependencies.Add(creator);
            }

            if (native.Value is { Kind: ValueKind.Reference } reference && createdBy.TryGetValue(reference.Content, out var referenced))
            {
                draft.Dependencies.Add(referenced);
            }

            if (native.Type == OperationType.InsertListItem)
            {
                draft.Anchor = native.AfterItemId;
                if (native.AfterItemId is not null &&
                    insertedBy.TryGetValue($"{native.ElementId}|{native.PropertyName}|{native.AfterItemId}", out var anchor))
                {
                    draft.Dependencies.Add(anchor);
                }

                insertedBy[$"{native.ElementId}|{native.PropertyName}|{native.ItemId}"] = op.Id;
            }

            // Whom a containment slot is about: the child it names, taken from the operation
            // or — for a removal by item id — from the state it removes from.
            if (kind != EffectKinds.Lifecycle)
            {
                var child = native.Value is { Kind: ValueKind.Reference } named ? named.Content : StructuralReader.SlotReference(state, native);
                if (policy.ContainerProperties.Contains(native.PropertyName!))
                {
                    Subject(draft, child, containment: true);
                }
                else if (policy.OwnerProperties.Contains(native.PropertyName!))
                {
                    Subject(draft, native.ElementId, containment: true);
                }
            }

            state.Apply(native);

            var current = state.GetElementIncludingDeleted(native.ElementId);
            var after = kind == EffectKinds.Lifecycle ? Life(current) : Slot(state, native, kind);
            draft.Events.Add(new EffectEvent(op.Id, op.Sequence, native.Type.ToString(), before, after));
            draft.References.Add(StructuralReader.SlotReference(state, native));
            draft.New = after;
            draft.AliveAfter = current?.IsAlive ?? false;

            if (native.Type == OperationType.CreateElement)
            {
                createdBy.TryAdd(native.ElementId, op.Id);
                if (native.ElementTypeId is not null)
                {
                    types[native.ElementId] = native.ElementTypeId;
                }
            }
            else if (native.Type == OperationType.DeleteElement)
            {
                epochs[native.ElementId] = epoch + 1;
            }
        }

        // Partition the effects into bundles.
        var created = order.Where(d => d.Kind == EffectKinds.Lifecycle && !d.ExistedBefore)
            .Select(d => d.ElementId).ToHashSet(StringComparer.Ordinal);
        var groups = new Dictionary<string, List<Draft>>(StringComparer.Ordinal);
        var groupOrder = new List<string>();
        foreach (var draft in order)
        {
            string group;
            if (draft.Kind == EffectKinds.Lifecycle)
            {
                group = $"S|{draft.ElementId}";
            }
            else if (draft.Containment && draft.Subject is not null)
            {
                group = $"S|{draft.Subject}";
            }
            else if (created.Contains(draft.ElementId) && draft.Epoch == 0)
            {
                group = $"S|{draft.ElementId}"; // initial properties of an element the branch created
            }
            else if (draft.Kind == EffectKinds.Value)
            {
                group = $"V|{draft.ElementId}|{draft.Property}|{draft.Epoch}";
            }
            else
            {
                group = $"C|{draft.ElementId}|{draft.Property}|{draft.Epoch}";
            }

            if (!groups.TryGetValue(group, out var members))
            {
                members = new List<Draft>();
                groups[group] = members;
                groupOrder.Add(group);
            }

            members.Add(draft);
        }

        var prefix = branch == Branch.Left ? "LB" : "RB";
        var built = new List<(string Id, string Group, List<Draft> Members)>();
        foreach (var (group, index) in groupOrder
                     .OrderBy(g => groups[g].Min(d => d.Events[0].Sequence)).Select((g, i) => (g, i)))
        {
            built.Add(($"{prefix}{index + 1}", group, groups[group]));
        }

        var bundleOfAlias = built.SelectMany(b => b.Members.SelectMany(d => d.Events.Select(e => (e.OperationId, b.Id))))
            .ToDictionary(x => x.OperationId, x => x.Id, StringComparer.Ordinal);

        foreach (var (id, group, members) in built)
        {
            var subject = group[0] == 'S' ? group[2..] : members[0].ElementId;
            var own = members.SelectMany(d => d.Events.Select(e => e.OperationId)).ToHashSet(StringComparer.Ordinal);
            var atoms = members.OrderBy(d => d.Events[0].Sequence)
                .Select((d, i) => ToAtom(d, $"{id}.{i + 1}", id, branch)).ToList();
            var dependencies = members.SelectMany(d => d.Dependencies).Where(a => !own.Contains(a))
                .Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var before = baseOwners.TryGetValue(subject, out var b) ? b.ToList() : new List<string>();
            var after = headOwners.TryGetValue(subject, out var h) ? h.ToList() : new List<string>();

            string kind;
            if (group[0] == 'V')
            {
                kind = BundleKinds.PropertyUpdate;
            }
            else if (group[0] == 'C')
            {
                kind = BundleKinds.CollectionEdit;
            }
            else if (created.Contains(subject))
            {
                kind = BundleKinds.CreateElement;
            }
            else if (members.Any(d => d.Kind == EffectKinds.Lifecycle))
            {
                kind = BundleKinds.Lifecycle;
            }
            else
            {
                kind = before.Count > 0 && after.Count > 0 && !before.SequenceEqual(after, StringComparer.Ordinal)
                    ? BundleKinds.Move
                    : BundleKinds.OwnershipChange;
            }

            yield return new ChangeBundle(
                id, branch, kind, subject, types.GetValueOrDefault(subject), atoms,
                own.OrderBy(a => a, StringComparer.Ordinal).ToList(),
                dependencies,
                dependencies.Select(a => bundleOfAlias[a]).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                before, after,
                own.SelectMany(a => footprints[a]).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                atoms[0].FirstSequence);
        }
    }

    /// <summary>
    /// Records whom a containment slot is about. A slot that named two different children during
    /// the branch is ambiguous and stays with its holder (a singleton), as the rules demand.
    /// </summary>
    private static void Subject(Draft draft, string? child, bool containment)
    {
        if (child is null)
        {
            return;
        }

        if (draft.Subject is null && !draft.Containment)
        {
            draft.Subject = child;
            draft.Containment = containment;
        }
        else if (draft.Subject != child)
        {
            draft.Subject = null; // ambiguous: keep with the holder
        }
    }

    private static EffectAtom ToAtom(Draft draft, string id, string bundleId, Branch branch)
    {
        var flags = new SortedSet<string>(StringComparer.Ordinal);
        var netZero = draft.Kind == EffectKinds.Lifecycle ? draft.AliveBefore == draft.AliveAfter : draft.Old == draft.New;
        if (netZero)
        {
            flags.Add(EffectFlags.NetZero);
        }

        if (draft.Kind == EffectKinds.Lifecycle)
        {
            if (draft.Events.Count > 1 && netZero)
            {
                flags.Add(draft.AliveBefore ? EffectFlags.DeleteRestore : EffectFlags.CreatedAndDeleted);
            }
        }
        else
        {
            if (draft.Events.Take(draft.Events.Count - 1).Any(e => e.After != draft.Old && e.After != draft.New))
            {
                flags.Add(EffectFlags.IntermediateValues);
            }

            if (draft.Kind == EffectKinds.ListItem && draft.New == "removed")
            {
                flags.Add(EffectFlags.Tombstone);
            }
        }

        var endpoints = new[] { draft.References[0], draft.References[^1] }.Where(r => r is not null).Select(r => r!)
            .Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList();
        var transient = draft.References.Where(r => r is not null && !endpoints.Contains(r)).Select(r => r!)
            .Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList();
        if (transient.Count > 0)
        {
            flags.Add(EffectFlags.TransientReference);
        }

        return new EffectAtom(
            id, bundleId, branch, draft.Kind, draft.ElementId, draft.Property, draft.Key, draft.Old, draft.New,
            flags.ToList(), draft.Events.Select(e => e.OperationId).ToList(), draft.Events.ToList(),
            endpoints, transient, draft.Anchor, draft.Events[0].Sequence);
    }

    /// <summary>Content of the addressed slot; a set member of a property that does not exist yet is absent, not unknown.</summary>
    private static string? Slot(ModelState state, Operation native, string kind) =>
        ContextBuilder.SlotText(state, native) ?? (kind == EffectKinds.SetMember ? "absent" : null);

    private static string Life(ElementState? element) => element is null ? "absent" : element.IsAlive ? "alive" : "deleted";

    private static string? Text(PropertyValue? value) =>
        value is null ? null : value.Kind == ValueKind.Reference ? $"ref:{value.Content}" : value.Content;
}

/// <summary>
/// The two serializations of a bundle (spec v3 §B1): the compact net effect, and the event
/// summary. Canonical and deterministic; operation aliases appear only in the event view.
/// </summary>
public static class BundleSerializer
{
    /// <summary>
    /// Net effect of a bundle. Effects whose history the net effect would hide (intermediate
    /// values, transient references, delete/restore, tombstones) carry their flags and their
    /// events, so compaction never removes such history; list items always keep identity and anchor.
    /// </summary>
    public static JsonObject Net(ChangeBundle bundle) => Serialize(bundle, allEvents: false);

    /// <summary>Event summary: as <see cref="Net"/>, with every operation of every effect.</summary>
    public static JsonObject Events(ChangeBundle bundle) => Serialize(bundle, allEvents: true);

    private static JsonObject Serialize(ChangeBundle bundle, bool allEvents)
    {
        var node = new JsonObject
        {
            ["id"] = bundle.Id,
            ["kind"] = bundle.Kind,
            ["element"] = bundle.ElementId
        };
        if (bundle.ElementTypeId is not null)
        {
            node["type"] = bundle.ElementTypeId;
        }

        // Owners are stated for the structural kinds, except where the attach effect of a created
        // element already names its single owner.
        var structural = bundle.Kind is BundleKinds.CreateElement or BundleKinds.Lifecycle or BundleKinds.Move or BundleKinds.OwnershipChange;
        var shownByAttach = bundle.Kind == BundleKinds.CreateElement && bundle.OwnersAfter.Count == 1;
        if (structural && !shownByAttach)
        {
            node["owners"] = new JsonObject { ["before"] = Array(bundle.OwnersBefore), ["after"] = Array(bundle.OwnersAfter) };
        }

        if (bundle.DependsOn.Count > 0)
        {
            node["dependsOn"] = Array(bundle.DependsOn);
        }

        if (allEvents)
        {
            node["operations"] = bundle.SourceOperationIds.Count;
        }
        var effects = new JsonArray();
        foreach (var atom in bundle.Effects)
        {
            // A plain value effect is the default kind and is not labelled; a missing "old" means the slot was empty.
            var effect = new JsonObject { ["id"] = atom.Id };
            if (atom.Kind != EffectKinds.Value)
            {
                effect["effect"] = atom.Kind;
            }

            if (atom.ElementId != bundle.ElementId)
            {
                effect["element"] = atom.ElementId;
            }

            if (atom.Property is not null)
            {
                effect["property"] = atom.Property;
            }

            if (atom.Kind == EffectKinds.SetMember)
            {
                effect["member"] = atom.Key;
            }
            else if (atom.Kind == EffectKinds.MapEntry)
            {
                effect["key"] = atom.Key;
            }
            else if (atom.Kind == EffectKinds.ListItem)
            {
                effect["item"] = atom.Key;
                effect["after"] = atom.AnchorItemId;
            }

            if (atom.Old is not null)
            {
                effect["old"] = atom.Old;
            }

            effect["new"] = atom.New;
            if (atom.Flags.Count > 0)
            {
                effect["flags"] = Array(atom.Flags);
            }

            if (allEvents || atom.Flags.Any(f => f != EffectFlags.NetZero))
            {
                var events = new JsonArray();
                foreach (var e in atom.Events)
                {
                    var item = new JsonObject { ["seq"] = e.Sequence, ["op"] = e.Operation, ["after"] = e.After };
                    if (allEvents)
                    {
                        item["id"] = e.OperationId;
                        item["before"] = e.Before;
                    }

                    events.Add(item);
                }

                effect["events"] = events;
            }

            effects.Add(effect);
        }

        node["effects"] = effects;
        return node;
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

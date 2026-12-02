namespace ModelSync.Research.Original;

/// <summary>What a graph edit does.</summary>
public enum EditKind
{
    /// <summary>Adds <see cref="GraphEdit.Node"/>.</summary>
    Add,
    /// <summary>Sets (or, with a null new value, clears) a property; the property <c>name</c> is the node's name.</summary>
    Set,
    /// <summary>Removes the node.</summary>
    Remove
}

/// <summary>
/// One interpreted change: the unit both the graph-level reconstruction and
/// the native encoding are derived from, so the two can be compared.
/// </summary>
/// <param name="Kind">Add, Set or Remove.</param>
/// <param name="NodeId">The affected node.</param>
/// <param name="Node">The node to add (Add only).</param>
/// <param name="Property">The property set (Set only); <c>name</c> stands for the node name.</param>
/// <param name="Old">The value the report claims was there before (Set only; may be null).</param>
/// <param name="New">The new value, null to clear (Set only).</param>
/// <param name="Source">The change-report record this edit was read from, as text.</param>
/// <param name="Implied">True when the report does not list the edit itself but it follows from a listed one (children of a removed classifier).</param>
/// <param name="Phase">Emission phase; see <see cref="DiffInterpreter"/>.</param>
/// <param name="Ordinal">Position of the source record in the report.</param>
public sealed record GraphEdit(
    EditKind Kind,
    string NodeId,
    UmlNode? Node,
    string? Property,
    string? Old,
    string? New,
    string Source,
    bool Implied,
    int Phase,
    int Ordinal);

/// <summary>How completely a change report could be turned into edits.</summary>
public static class ConversionStatus
{
    /// <summary>Every record was interpreted or excluded by a stated rule; nothing in the projection was lost.</summary>
    public const string Converted = "CONVERTED";
    /// <summary>Interpreted, but the report carries model information the projection does not represent (listed).</summary>
    public const string ConvertedWithLoss = "CONVERTED_WITH_LOSS";
    /// <summary>At least one record could not be resolved or contradicts the base model (listed).</summary>
    public const string Partial = "PARTIAL";
    /// <summary>The file could not be read at all.</summary>
    public const string Failed = "FAILED";
}

/// <summary>The interpretation of one change report against its base model.</summary>
public sealed record InterpretedDiff(
    IReadOnlyList<GraphEdit> Edits,
    ImportLog Log,
    IReadOnlyList<string> OutOfProfile,
    IReadOnlyList<string> Mismatches)
{
    public string Status =>
        Log.Unresolved.Count > 0 || Mismatches.Count > 0 ? ConversionStatus.Partial
        : OutOfProfile.Count > 0 ? ConversionStatus.ConvertedWithLoss
        : ConversionStatus.Converted;
}

/// <summary>
/// Turns the records of a change report into graph edits against the base
/// model. This is the one place where the meaning of the original benchmark's
/// change reports is decided, so every rule is explicit:
///
/// <list type="bullet">
/// <item>Elements are matched by GUID only. A record whose id is not a GUID is excluded and counted.</item>
/// <item>Classifier, attribute, operation, literal, generalization and association records become
///   Add / Set / Remove edits.</item>
/// <item><c>ConnectorEnd</c> records have synthetic ids. A new end supplies the multiplicity of the
///   uniquely matching new association; a removed or re-targeted end is subsumed by the relation
///   record it belongs to; a modified end changes the bounds of the one association it can be
///   attributed to. Anything that cannot be attributed uniquely is reported as unresolved — never guessed.</item>
/// <item><c>LiteralString</c> records repeat a bound value; <c>SubElementModified</c> records are
///   wrappers. Both are excluded by rule.</item>
/// <item>Removing a classifier removes what it owns; children the report does not list are
///   emitted as implied removals and logged.</item>
/// <item>Model information outside the projection (alias, stereotype) is reported as out-of-profile. This
///   includes the tool's <c>ProxyConnector</c> stereotype: the classes carrying it stand for connectors,
///   and which connector one stands for is not stated by GUID in the report — so an association class
///   is linked to the association that names it, but not to the association it was drawn onto.</item>
/// <item>Every "old value" a record states is checked against the base model; contradictions are reported.</item>
/// </list>
///
/// Edits are emitted in phases — add classifiers (0), add features (1), add
/// relations (2), property changes (3), remove features and relations (4),
/// remove classifiers (5) — so that nothing is referenced before it exists.
/// The phase order is a property of this adapter, not of the source: a
/// change report states net effects and carries no operation order.
/// </summary>
public static class DiffInterpreter
{
    /// <summary>Changed properties that are tool presentation or derived data and never interpreted.</summary>
    private static bool IsToolProperty(string name) =>
        (name.StartsWith("EA Specifics 1.0::", StringComparison.Ordinal) && name != TypeString) ||
        name is "RelatedElements" or "UmlType";

    private const string TypeString = "EA Specifics 1.0::TypeString";
    private const string AssociationClass = "EA Specifics 1.0::Class";

    public static InterpretedDiff Interpret(UmlGraph baseGraph, DiffReport report)
    {
        var run = new Run(baseGraph, report);
        run.Execute();
        return run.Result();
    }

    /// <summary>Applies edits to a copy of the base graph: the graph-level reconstruction of a branch end.</summary>
    public static UmlGraph Apply(UmlGraph baseGraph, IEnumerable<GraphEdit> edits)
    {
        var graph = baseGraph.Clone();
        foreach (var edit in edits)
        {
            switch (edit.Kind)
            {
                case EditKind.Add:
                    graph.Put(edit.Node!);
                    break;
                case EditKind.Remove:
                    graph.Remove(edit.NodeId);
                    break;
                case EditKind.Set:
                {
                    var node = graph.Find(edit.NodeId);
                    if (node is null)
                    {
                        break;
                    }

                    if (edit.Property == "name")
                    {
                        graph.Put(node with { Name = edit.New ?? "" });
                        break;
                    }

                    var props = new SortedDictionary<string, string>(node.Properties.ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal);
                    if (edit.New is null)
                    {
                        props.Remove(edit.Property!);
                    }
                    else
                    {
                        props[edit.Property!] = edit.New;
                    }

                    graph.Put(node with { Properties = props });
                    break;
                }
            }
        }

        return graph;
    }

    private sealed class Run
    {
        private readonly UmlGraph _base;
        private readonly DiffReport _report;
        private readonly ImportLog _log = new();
        private readonly List<string> _outOfProfile = new();
        private readonly List<string> _mismatches = new();
        private readonly List<GraphEdit> _edits = new();
        private readonly Dictionary<string, (DiffRecord Record, string Kind, string Name, string? Owner, SortedDictionary<string, string> Props, int Phase)> _adds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
        private readonly List<DiffRecord> _relations;

        public Run(UmlGraph baseGraph, DiffReport report)
        {
            _base = baseGraph;
            _report = report;
            foreach (var (rule, count) in report.Log.Excluded)
            {
                for (var i = 0; i < count; i++)
                {
                    _log.Exclude(rule);
                }
            }

            _log.Unresolved.AddRange(report.Log.Unresolved);
            _relations = report.Records.Where(r => r.Guid is not null && r.UmlType is "Association" or "Generalization").ToList();
        }

        public InterpretedDiff Result() => new(
            _edits.OrderBy(e => e.Phase).ThenBy(e => e.Ordinal).ThenBy(e => e.NodeId, StringComparer.Ordinal).ThenBy(e => e.Property, StringComparer.Ordinal).ToList(),
            _log, _outOfProfile, _mismatches);

        public void Execute()
        {
            var ends = new List<DiffRecord>();
            var seen = new Dictionary<(string, string), DiffRecord>();
            foreach (var record in _report.Records)
            {
                if (record.UmlType.StartsWith("ea_", StringComparison.Ordinal))
                {
                    _log.Exclude("diagram record (ea_*)");
                    continue;
                }

                if (record.UmlType == "LiteralString")
                {
                    _log.Exclude("LiteralString record (multiplicity literal; the bound is read from Lower/Upper)");
                    continue;
                }

                if (record.Guid is null)
                {
                    _log.Exclude($"{record.UmlType} record without a GUID (profile entry)");
                    continue;
                }

                if (seen.TryGetValue((record.Guid, record.State), out var earlier))
                {
                    if (earlier.Properties.SequenceEqual(record.Properties))
                    {
                        _log.Exclude("duplicate record (identical to an earlier one)");
                    }
                    else
                    {
                        _log.Unresolved.Add($"{record}: listed twice with different content");
                    }

                    continue;
                }

                seen[(record.Guid, record.State)] = record;

                if (record.UmlType == "ConnectorEnd")
                {
                    ends.Add(record); // attributed after all relation records are known
                    continue;
                }

                if (record.State == "SubElementModified")
                {
                    _log.Exclude("SubElementModified wrapper (the change is in a contained record)");
                    continue;
                }

                switch (record.State)
                {
                    case "New":
                        InterpretNew(record);
                        break;
                    case "Removed":
                        InterpretRemoved(record);
                        break;
                    case "Modified":
                        InterpretModified(record);
                        break;
                    default:
                        _log.Unresolved.Add($"{record}: unknown diff state");
                        break;
                }
            }

            foreach (var end in ends)
            {
                InterpretEnd(end);
            }

            foreach (var (id, add) in _adds.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                _edits.Add(new GraphEdit(EditKind.Add, id, new UmlNode(id, add.Kind, add.Name, add.Owner, add.Props), null, null, null,
                    add.Record.ToString(), false, add.Phase, add.Record.Ordinal));
            }
        }

        // ---- New -----------------------------------------------------------------

        private void InterpretNew(DiffRecord record)
        {
            var id = record.Guid!;
            if (_base.Find(id) is not null)
            {
                _mismatches.Add($"{record}: reported as new but present in the base model");
                return;
            }

            var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var name = record.NewValue("Name") ?? record.Name;
            NoteOutOfProfile(record);

            switch (record.UmlType)
            {
                case "Property":
                {
                    var owner = LemonTreeDiffReader.ReferenceGuid(record.NewValue("OwningClassifier"))
                        ?? LemonTreeDiffReader.ReferenceGuid(record.NewValue("Class")) ?? record.ClassifierGuid;
                    if (owner is null)
                    {
                        _log.Unresolved.Add($"{record}: no owning classifier");
                        return;
                    }

                    if (ResolveType(record, out var type) && type is not null)
                    {
                        props["type"] = type;
                    }

                    CopyBound(record, "Lower", props, "lower");
                    CopyBound(record, "Upper", props, "upper");
                    if (record.NewValue("AggregationKind") is { } aggregation && !aggregation.Equals("None", StringComparison.OrdinalIgnoreCase))
                    {
                        props["aggregation"] = aggregation.ToLowerInvariant();
                    }

                    _adds[id] = (record, UmlKinds.Attribute, name, owner, props, 1);
                    break;
                }

                case "Operation":
                {
                    var owner = LemonTreeDiffReader.ReferenceGuid(record.NewValue("Class")) ?? record.ClassifierGuid;
                    if (owner is null)
                    {
                        _log.Unresolved.Add($"{record}: no owning classifier");
                        return;
                    }

                    if (ResolveType(record, out var type) && type is not null)
                    {
                        props["returnType"] = type;
                    }

                    _adds[id] = (record, UmlKinds.Operation, name, owner, props, 1);
                    break;
                }

                case "EnumerationLiteral":
                    if (record.ClassifierGuid is null)
                    {
                        _log.Unresolved.Add($"{record}: no enclosing enumeration");
                        return;
                    }

                    _adds[id] = (record, UmlKinds.EnumerationLiteral, name, record.ClassifierGuid, props, 1);
                    break;

                case "Generalization":
                {
                    var specific = LemonTreeDiffReader.ReferenceGuid(record.NewValue("Specific")) ?? LemonTreeDiffReader.ReferenceGuid(record.NewValue("Source"));
                    var general = LemonTreeDiffReader.ReferenceGuid(record.NewValue("General")) ?? LemonTreeDiffReader.ReferenceGuid(record.NewValue("Target"));
                    if (specific is null || general is null)
                    {
                        _log.Unresolved.Add($"{record}: specific or general class not stated");
                        return;
                    }

                    props["general"] = UmlNode.RefPrefix + general;
                    _adds[id] = (record, UmlKinds.Generalization, "", specific, props, 2);
                    break;
                }

                case "Association":
                    if (record.Connected.Count != 2)
                    {
                        _log.Unresolved.Add($"{record}: {record.Connected.Count} connected elements (only binary associations are in the projection)");
                        return;
                    }

                    // The report does not name a source and a target for an association;
                    // the order of its connectedElements is used (it matches the base model's
                    // source/target for every association the reports touch — checked on removal).
                    props["source"] = UmlNode.RefPrefix + record.Connected[0];
                    props["target"] = UmlNode.RefPrefix + record.Connected[1];
                    // The tool states an association's association class by GUID.
                    if (UmlGraph.NormalizeGuid(record.NewValue(AssociationClass)) is { } associationClass)
                    {
                        props["associationClass"] = UmlNode.RefPrefix + associationClass;
                    }

                    _adds[id] = (record, UmlKinds.Association, name, record.PackageGuid, props, 2);
                    break;

                case "Stereotype":
                    _log.Exclude("Stereotype record (profile entry)");
                    break;

                default:
                    // Class, Enumeration, Signal, … : a classifier owned by the enclosing package.
                    if (record.NewValue("IsAbstract") == "true")
                    {
                        props["isAbstract"] = "true";
                    }

                    _adds[id] = (record, record.UmlType, name, record.PackageGuid, props, 0);
                    break;
            }
        }

        private void NoteOutOfProfile(DiffRecord record)
        {
            foreach (var property in record.Properties)
            {
                // "Stereotypes" repeats "Stereotype"; one note per fact.
                if (property.Name is "Stereotype" or "Alias" && (property.New.Length > 0 || property.Old.Length > 0))
                {
                    _outOfProfile.Add($"{record}: {property.Name} '{property.Old}' -> '{property.New}' is not represented");
                }
            }
        }

        /// <summary>Resolves the type a record states: an element reference, a primitive type name, or none.</summary>
        private bool ResolveType(DiffRecord record, out string? type)
        {
            type = null;
            if (record.NewValue("Type") is { } reference)
            {
                var guid = LemonTreeDiffReader.ReferenceGuid(reference);
                if (guid is null)
                {
                    _log.Unresolved.Add($"{record}: type '{reference}' is not an element reference");
                    return false;
                }

                type = UmlNode.RefPrefix + guid;
                return true;
            }

            type = record.NewValue(TypeString);
            return true;
        }

        private static void CopyBound(DiffRecord record, string property, SortedDictionary<string, string> props, string key)
        {
            if (record.NewValue(property) is { } value)
            {
                props[key] = value;
            }
        }

        // ---- Removed -------------------------------------------------------------

        private void InterpretRemoved(DiffRecord record)
        {
            var id = record.Guid!;
            var node = _base.Find(id);
            if (node is null)
            {
                _mismatches.Add($"{record}: reported as removed but absent from the base model");
                return;
            }

            if (record.UmlType == "Association" && record.Connected.Count == 2)
            {
                var source = node.Properties.GetValueOrDefault("source");
                var target = node.Properties.GetValueOrDefault("target");
                if (source != UmlNode.RefPrefix + record.Connected[0] || target != UmlNode.RefPrefix + record.Connected[1])
                {
                    _mismatches.Add($"{record}: connectedElements order does not match the base model's source/target");
                }
            }

            Remove(id, record, implied: false);
            if (UmlKinds.IsClassifier(node.Kind) || node.Kind == UmlKinds.Package)
            {
                foreach (var child in _base.Subtree(id).Where(n => n.Id != id))
                {
                    // Listed children are handled by their own record; the rest follow from the removal.
                    var listed = _report.Records.Any(r => r.Guid == child.Id && r.State == "Removed");
                    if (!listed && _removed.Add(child.Id))
                    {
                        _edits.Add(new GraphEdit(EditKind.Remove, child.Id, null, null, null, null, record.ToString(), true, 4, record.Ordinal));
                        _log.Notes.Add($"{record}: removal implies {child.Kind} {child.Id} '{child.Name}', which the report does not list");
                    }
                }
            }
        }

        private void Remove(string id, DiffRecord record, bool implied)
        {
            if (!_removed.Add(id))
            {
                // Already emitted as an implied removal of its owner: make it explicit.
                _edits.RemoveAll(e => e.Kind == EditKind.Remove && e.NodeId == id);
            }

            var node = _base.Find(id)!;
            var phase = UmlKinds.IsClassifier(node.Kind) || node.Kind == UmlKinds.Package ? 5 : 4;
            _edits.Add(new GraphEdit(EditKind.Remove, id, null, null, null, null, record.ToString(), implied, phase, record.Ordinal));
        }

        // ---- Modified ------------------------------------------------------------

        private void InterpretModified(DiffRecord record)
        {
            var id = record.Guid!;
            var node = _base.Find(id);
            if (node is null)
            {
                _mismatches.Add($"{record}: reported as modified but absent from the base model");
                return;
            }

            NoteOutOfProfile(record);
            var typeHandled = false;
            foreach (var property in record.Properties)
            {
                switch (property.Name)
                {
                    case "Name":
                        Check(record, "name", node.Name, property.Old);
                        Set(record, id, "name", node.Name, property.New);
                        break;

                    case "Type" or TypeString when node.Kind is UmlKinds.Attribute or UmlKinds.Operation:
                    {
                        if (typeHandled)
                        {
                            break;
                        }

                        typeHandled = true;
                        var key = node.Kind == UmlKinds.Operation ? "returnType" : "type";
                        var before = node.Properties.GetValueOrDefault(key);
                        var statedOld = record.Property("Type") is { Old.Length: > 0 } t
                            ? LemonTreeDiffReader.ReferenceGuid(t.Old) is { } g ? UmlNode.RefPrefix + g : t.Old
                            : record.Property(TypeString) is { Old.Length: > 0 } s ? s.Old : null;
                        Check(record, key, before, statedOld);
                        if (ResolveType(record, out var after))
                        {
                            Set(record, id, key, before, after);
                        }

                        break;
                    }

                    case "General" when node.Kind == UmlKinds.Generalization:
                    {
                        var before = node.Properties.GetValueOrDefault("general");
                        var oldGuid = LemonTreeDiffReader.ReferenceGuid(property.Old);
                        var newGuid = LemonTreeDiffReader.ReferenceGuid(property.New);
                        Check(record, "general", before, oldGuid is null ? null : UmlNode.RefPrefix + oldGuid);
                        if (newGuid is null)
                        {
                            _log.Unresolved.Add($"{record}: new general class is not an element reference");
                        }
                        else
                        {
                            Set(record, id, "general", before, UmlNode.RefPrefix + newGuid);
                        }

                        break;
                    }

                    case "Target" when node.Kind == UmlKinds.Generalization:
                        // The same change as General, stated a second time; it must agree.
                        if (record.Property("General") is not { } general ||
                            LemonTreeDiffReader.ReferenceGuid(general.New) != LemonTreeDiffReader.ReferenceGuid(property.New))
                        {
                            _log.Unresolved.Add($"{record}: Target changes without a matching General change");
                        }

                        break;

                    case "IsAbstract" when UmlKinds.IsClassifier(node.Kind):
                        Set(record, id, "isAbstract", node.Properties.GetValueOrDefault("isAbstract"), property.New == "true" ? "true" : null);
                        break;

                    case "Lower" or "Upper" when node.Kind == UmlKinds.Attribute:
                    {
                        var key = property.Name.ToLowerInvariant();
                        Check(record, key, node.Properties.GetValueOrDefault(key), property.Old);
                        Set(record, id, key, node.Properties.GetValueOrDefault(key), property.New.Length > 0 ? property.New : null);
                        break;
                    }

                    case "Stereotype" or "Stereotypes" or "Alias":
                        break; // reported by NoteOutOfProfile

                    default:
                        if (IsToolProperty(property.Name))
                        {
                            _log.Exclude("tool presentation property of a modified record");
                        }
                        else
                        {
                            _log.Unresolved.Add($"{record}: change of '{property.Name}' is not supported by the projection");
                        }

                        break;
                }
            }
        }

        private void Set(DiffRecord record, string id, string property, string? before, string? after)
        {
            if (before == after)
            {
                return;
            }

            _edits.Add(new GraphEdit(EditKind.Set, id, null, property, before, after, record.ToString(), false, 3, record.Ordinal));
        }

        private void Check(DiffRecord record, string property, string? inBase, string? stated)
        {
            if ((inBase ?? "") != (stated ?? ""))
            {
                _mismatches.Add($"{record}: states old {property} '{stated}', the base model has '{inBase}'");
            }
        }

        // ---- Connector ends --------------------------------------------------------

        private void InterpretEnd(DiffRecord end)
        {
            switch (end.State)
            {
                case "New":
                    NewEnd(end);
                    break;
                case "Removed":
                    if (end.ClassifierGuid is { } owner &&
                        (_relations.Any(r => r.State == "Removed" && r.Connected.Contains(owner)) || _removed.Contains(owner)))
                    {
                        _log.Exclude("ConnectorEnd of a removed relation (subsumed by the relation record)");
                    }
                    else
                    {
                        _log.Unresolved.Add($"{end}: removed end cannot be attributed to a removed relation");
                    }

                    break;
                case "Modified":
                    ModifiedEnd(end);
                    break;
                case "SubElementModified":
                    _log.Exclude("SubElementModified wrapper (the change is in a contained record)");
                    break;
                default:
                    _log.Unresolved.Add($"{end}: unknown diff state");
                    break;
            }
        }

        private void NewEnd(DiffRecord end)
        {
            // An end is typed by the class it sits at and owned by the class at the other side.
            var type = LemonTreeDiffReader.ReferenceGuid(end.NewValue("Type"));
            var other = LemonTreeDiffReader.ReferenceGuid(end.NewValue("OwningClassifier")) ?? LemonTreeDiffReader.ReferenceGuid(end.NewValue("Class"));
            if (type is null || other is null)
            {
                _log.Unresolved.Add($"{end}: new end without type and owning classifier");
                return;
            }

            var candidates = _relations
                .Where(r => r.State == "New" && r.Connected.Count == 2 && r.Connected.Contains(type) && r.Connected.Contains(other) &&
                            (type == other ? r.Connected[0] == r.Connected[1] : true))
                .ToList();
            var associations = candidates.Where(r => r.UmlType == "Association").ToList();
            var generalizations = candidates.Where(r => r.UmlType == "Generalization").ToList();
            if (associations.Count == 0 && generalizations.Count > 0)
            {
                _log.Exclude("ConnectorEnd of a new generalization (subsumed by the Generalization record)");
                return;
            }

            if (associations.Count != 1 || generalizations.Count > 0 || !_adds.TryGetValue(associations[0].Guid!, out var add))
            {
                _log.Unresolved.Add($"{end}: new end matches {associations.Count} new association(s) and {generalizations.Count} new generalization(s) between the same classes");
                return;
            }

            var isSource = add.Props["source"] == UmlNode.RefPrefix + type;
            var isTarget = add.Props["target"] == UmlNode.RefPrefix + type;
            if (isSource && isTarget)
            {
                _log.Unresolved.Add($"{end}: end of a self-association cannot be told apart");
                return;
            }

            var role = isSource ? "source" : "target";
            CopyBound(end, "Lower", add.Props, role + "Lower");
            CopyBound(end, "Upper", add.Props, role + "Upper");
        }

        private void ModifiedEnd(DiffRecord end)
        {
            var bounds = end.Properties.Where(p => p.Name is "Lower" or "Upper").ToList();
            var retarget = end.Properties.Where(p => p.Name is "Class" or "OwningClassifier" or "ConnectedElement" or "Type").ToList();
            var others = end.Properties.Where(p => !bounds.Contains(p) && !retarget.Contains(p) && !IsToolProperty(p.Name)).ToList();
            foreach (var property in others)
            {
                _log.Unresolved.Add($"{end}: change of '{property.Name}' on an association end is not supported by the projection");
            }

            if (retarget.Count > 0)
            {
                // A re-targeted end repeats what a modified relation record states (old class -> new class).
                var explained = retarget.All(p =>
                {
                    var from = LemonTreeDiffReader.ReferenceGuid(p.Old);
                    var to = LemonTreeDiffReader.ReferenceGuid(p.New);
                    return _relations.Any(r => r.State == "Modified" && end.ClassifierGuid is { } c && r.Connected.Contains(c) &&
                        r.Properties.Any(q => q.Name is "General" or "Target" or "Source" or "Specific" &&
                            LemonTreeDiffReader.ReferenceGuid(q.Old) == from && LemonTreeDiffReader.ReferenceGuid(q.New) == to));
                });
                if (explained)
                {
                    _log.Exclude("re-targeted ConnectorEnd (subsumed by the modified relation record)");
                }
                else
                {
                    _log.Unresolved.Add($"{end}: re-targeted end without a matching modified relation record");
                }
            }

            if (bounds.Count == 0)
            {
                return;
            }

            // The end has a synthetic id. It is attributed to the single association the report
            // marks as touched at the enclosing classifier; the end within that association is
            // then chosen by the type name in the record's label — a name used only to tell
            // apart two classes that are already identified by GUID.
            var candidates = _relations
                .Where(r => r.UmlType == "Association" && r.State is "SubElementModified" or "Modified" &&
                            end.ClassifierGuid is { } c && r.Connected.Contains(c) && _base.Find(r.Guid!) is not null)
                .ToList();
            if (candidates.Count != 1)
            {
                _log.Unresolved.Add($"{end}: multiplicity change matches {candidates.Count} touched association(s)");
                return;
            }

            var association = _base.Find(candidates[0].Guid!)!;
            var roles = new[] { "source", "target" }
                .Where(role => association.Properties.GetValueOrDefault(role) is { } reference &&
                               _base.Find(reference[UmlNode.RefPrefix.Length..]) is { } cls && ":" + cls.Name == end.Label)
                .ToList();
            if (roles.Count != 1)
            {
                _log.Unresolved.Add($"{end}: label does not identify exactly one end of association {association.Id}");
                return;
            }

            foreach (var bound in bounds)
            {
                var key = roles[0] + bound.Name; // sourceLower, targetUpper, …
                var before = association.Properties.GetValueOrDefault(key);
                Check(end, $"{key} of {association.Id}", before, bound.Old);
                Set(end, association.Id, key, before, bound.New.Length > 0 ? bound.New : null);
            }

            _log.Notes.Add($"{end}: attributed to the {roles[0]} end of association {association.Id}");
        }
    }
}

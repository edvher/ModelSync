using ModelSync.Core;
using ModelSync.Research.Evaluation;

namespace ModelSync.Research.Original;

/// <summary>
/// The fixed, documented encoding of the UML projection as native ModelSync
/// operations, and its inverse.
///
/// <list type="bullet">
/// <item>A node is an element whose id is the source GUID and whose type id is the node kind.</item>
/// <item><c>name</c> and every other property are single-valued; a <c>ref:</c> value is a native reference.</item>
/// <item>Ownership is stored on the container as an unordered set
///   (<c>ownedElements</c>, <c>ownedAttributes</c>, <c>ownedOperations</c>, <c>ownedLiterals</c>,
///   <c>ownedGeneralizations</c>) — the same convention the built-in cases use.</item>
/// <item>Adding a node is: create, set properties, attach to the owner. Removing one is: detach
///   from the owner, delete. A property change is one set or unset.</item>
/// </list>
///
/// No native semantics is changed or bypassed: the result is an ordinary
/// operation history that goes through checkout / apply / commit / update.
/// The source states net effects, not an edit history, so the operations are
/// labelled as reconstructed — their order within a branch is this encoder's.
/// </summary>
public static class UmlNativeEncoder
{
    /// <summary>Container-side containment properties used by the encoding.</summary>
    public static readonly IReadOnlyList<string> ContainerProperties = new[]
    {
        "ownedAttributes", "ownedElements", "ownedGeneralizations", "ownedLiterals", "ownedOperations"
    };

    /// <summary>Writes the whole base model, owners before what they own.</summary>
    public static void EncodeBase(UmlGraph graph, ModelWriter writer)
    {
        foreach (var node in TopDown(graph))
        {
            Add(node, writer);
        }
    }

    /// <summary>
    /// Writes one branch from interpreted edits. Returns, per edit (by
    /// position in <paramref name="edits"/>), the aliases of the operations
    /// written for it — the link from a change-report record to native evidence.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> EncodeBranch(UmlGraph baseGraph, IReadOnlyList<GraphEdit> edits, ModelWriter writer)
    {
        var current = baseGraph.Clone();
        var aliases = new List<IReadOnlyList<string>>();
        foreach (var edit in edits)
        {
            switch (edit.Kind)
            {
                case EditKind.Add:
                    aliases.Add(Add(edit.Node!, writer));
                    current.Put(edit.Node!);
                    break;

                case EditKind.Set:
                    aliases.Add(new[]
                    {
                        edit.New is null
                            ? writer.Unset(edit.NodeId, edit.Property!)
                            : SetValue(writer, edit.NodeId, edit.Property!, edit.New)
                    });
                    break;

                case EditKind.Remove:
                {
                    var written = new List<string>();
                    if (current.Find(edit.NodeId) is { OwnerId: { } owner } node)
                    {
                        written.Add(writer.RemoveRef(owner, UmlKinds.ContainerProperty(node.Kind), edit.NodeId));
                    }

                    written.Add(writer.Delete(edit.NodeId));
                    current.Remove(edit.NodeId);
                    aliases.Add(written);
                    break;
                }
            }
        }

        return aliases;
    }

    private static IReadOnlyList<string> Add(UmlNode node, ModelWriter writer)
    {
        var written = new List<string> { writer.Create(node.Id, node.Kind) };
        if (node.Name.Length > 0)
        {
            written.Add(writer.Set(node.Id, "name", node.Name));
        }

        foreach (var (property, value) in node.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            written.Add(SetValue(writer, node.Id, property, value));
        }

        if (node.OwnerId is not null)
        {
            written.Add(writer.AddRef(node.OwnerId, UmlKinds.ContainerProperty(node.Kind), node.Id));
        }

        return written;
    }

    private static string SetValue(ModelWriter writer, string id, string property, string value) =>
        value.StartsWith(UmlNode.RefPrefix, StringComparison.Ordinal)
            ? writer.SetRef(id, property, value[UmlNode.RefPrefix.Length..])
            : writer.Set(id, property, value);

    private static IEnumerable<UmlNode> TopDown(UmlGraph graph)
    {
        // Owners first; relations last so that both ends exist when they are referenced.
        static int Rank(UmlNode n) => n.Kind == UmlKinds.Package ? 0 : UmlKinds.IsClassifier(n.Kind) ? 1
            : n.Kind is UmlKinds.Generalization or UmlKinds.Association ? 3 : 2;

        int Depth(UmlNode n)
        {
            var depth = 0;
            for (var owner = n.OwnerId; owner is not null && depth < 64; owner = graph.Find(owner)?.OwnerId)
            {
                depth++;
            }

            return depth;
        }

        return graph.Nodes.Values.OrderBy(Rank).ThenBy(Depth).ThenBy(n => n.Id, StringComparer.Ordinal);
    }

    /// <summary>
    /// Reads the UML projection back from a native model: alive elements only,
    /// the owner taken from the alive container that lists the element. This
    /// is the independent direction of the reconstruction check.
    /// </summary>
    public static UmlGraph Project(ModelState model)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var element in model.Elements.OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            foreach (var container in ContainerProperties)
            {
                if (element.GetProperty(container) is not { } property)
                {
                    continue;
                }

                foreach (var value in property.SetValues.Where(v => v.Kind == ValueKind.Reference))
                {
                    owners.TryAdd(value.Content, element.Id);
                }
            }
        }

        var graph = new UmlGraph();
        foreach (var element in model.Elements)
        {
            var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var name = "";
            foreach (var property in element.Properties.Values)
            {
                if (property.Cardinality != PropertyCardinality.Single || property.SingleValue is not { } value)
                {
                    continue;
                }

                var text = value.Kind == ValueKind.Reference ? UmlNode.RefPrefix + value.Content : value.Content;
                if (property.Name == "name")
                {
                    name = text;
                }
                else
                {
                    props[property.Name] = text;
                }
            }

            graph.Put(new UmlNode(element.Id, element.TypeId ?? "", name, owners.GetValueOrDefault(element.Id), props));
        }

        return graph;
    }
}

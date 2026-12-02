using System.Text;

namespace ModelSync.Research.Original;

/// <summary>Node kinds of the canonical UML projection (also used as native element type ids).</summary>
public static class UmlKinds
{
    public const string Package = "Package";
    public const string Class = "Class";
    public const string Enumeration = "Enumeration";
    public const string Signal = "Signal";
    public const string Attribute = "Attribute";
    public const string Operation = "Operation";
    public const string EnumerationLiteral = "EnumerationLiteral";
    public const string Generalization = "Generalization";
    public const string Association = "Association";

    /// <summary>Kinds that own features and can be the end of a relation.</summary>
    public static bool IsClassifier(string kind) => kind is Class or Enumeration or Signal ||
        (kind != Package && kind != Attribute && kind != Operation && kind != EnumerationLiteral &&
         kind != Generalization && kind != Association);

    /// <summary>The container-side containment property a node of this kind is attached with.</summary>
    public static string ContainerProperty(string kind) => kind switch
    {
        Attribute => "ownedAttributes",
        Operation => "ownedOperations",
        EnumerationLiteral => "ownedLiterals",
        Generalization => "ownedGeneralizations",
        _ => "ownedElements"
    };
}

/// <summary>
/// One element of the canonical UML projection: identity, kind, name, owner
/// and a flat set of string properties. A property value that references
/// another node is written <c>ref:&lt;id&gt;</c>.
/// </summary>
/// <param name="Id">Normalized source GUID (upper case, no braces).</param>
/// <param name="Kind">One of <see cref="UmlKinds"/>, or the source's own type name for classifier kinds this adapter does not interpret further.</param>
/// <param name="Name">The element name; empty when the source has none.</param>
/// <param name="OwnerId">The containing node, or null for a root package.</param>
/// <param name="Properties">Remaining in-profile properties (type, bounds, relation ends, flags).</param>
public sealed record UmlNode(string Id, string Kind, string Name, string? OwnerId, IReadOnlyDictionary<string, string> Properties)
{
    /// <summary>Prefix of a property value that references another node.</summary>
    public const string RefPrefix = "ref:";

    /// <summary>One-line canonical rendering, used for comparison and reports.</summary>
    public string Render() =>
        $"{Id} {Kind} '{Name}' owner={OwnerId ?? "-"} " +
        string.Join(" ", Properties.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
}

/// <summary>
/// The canonical, loss-aware projection of a UML class model that the
/// original-case adapter works on: packages, classifiers, attributes,
/// operations, enumeration literals, generalizations and binary
/// associations. It deliberately ignores everything the six published
/// scenario families do not need (diagrams, layout, tool metadata, profiles).
///
/// The same projection is produced three ways — from the exported base model,
/// from "base + interpreted change report", and from a replayed native
/// ModelSync model — which is what makes the reconstruction checkable.
/// </summary>
public sealed class UmlGraph
{
    private readonly SortedDictionary<string, UmlNode> _nodes = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, UmlNode> Nodes => _nodes;

    public UmlNode? Find(string id) => _nodes.GetValueOrDefault(id);

    public void Put(UmlNode node) => _nodes[node.Id] = node;

    public bool Remove(string id) => _nodes.Remove(id);

    /// <summary>Direct children of a node, sorted by id.</summary>
    public IEnumerable<UmlNode> ChildrenOf(string id) => _nodes.Values.Where(n => n.OwnerId == id);

    /// <summary>A node and everything it (transitively) owns, children before parents.</summary>
    public IReadOnlyList<UmlNode> Subtree(string id)
    {
        var result = new List<UmlNode>();
        void Visit(string current)
        {
            foreach (var child in ChildrenOf(current).ToList())
            {
                Visit(child.Id);
            }

            if (_nodes.TryGetValue(current, out var node))
            {
                result.Add(node);
            }
        }

        Visit(id);
        return result;
    }

    public UmlGraph Clone()
    {
        var copy = new UmlGraph();
        foreach (var node in _nodes.Values)
        {
            copy.Put(node with { Properties = new SortedDictionary<string, string>(node.Properties.ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal) });
        }

        return copy;
    }

    /// <summary>Canonical multi-line rendering (sorted by id).</summary>
    public string Render()
    {
        var builder = new StringBuilder();
        foreach (var node in _nodes.Values)
        {
            builder.Append(node.Render()).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>SHA-256 of the canonical rendering.</summary>
    public string Hash() => Canonical.Sha256(Render());

    /// <summary>
    /// Differences between two projections, as human-readable lines:
    /// nodes only on one side, and nodes whose rendering differs.
    /// </summary>
    public static IReadOnlyList<string> Compare(UmlGraph expected, UmlGraph actual)
    {
        var differences = new List<string>();
        foreach (var id in expected.Nodes.Keys.Union(actual.Nodes.Keys).OrderBy(x => x, StringComparer.Ordinal))
        {
            var e = expected.Find(id);
            var a = actual.Find(id);
            if (e is null)
            {
                differences.Add($"unexpected node: {a!.Render()}");
            }
            else if (a is null)
            {
                differences.Add($"missing node: {e.Render()}");
            }
            else if (e.Render() != a.Render())
            {
                differences.Add($"node differs: expected [{e.Render()}] actual [{a.Render()}]");
            }
        }

        return differences;
    }

    /// <summary>
    /// Normalizes a source identifier to the canonical GUID form. Accepts the
    /// change report's <c>{2A33763C-DE84-4b49-A5F2-7C3449CF8C27}</c> and the
    /// model export's <c>EAID_2A33763C_DE84_4b49_A5F2_7C3449CF8C27</c> /
    /// <c>EAPK_…</c>. Returns null for anything that is not a GUID in one of
    /// these verified spellings — identifiers are never guessed.
    /// </summary>
    public static string? NormalizeGuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (text.StartsWith("EAID_", StringComparison.Ordinal) || text.StartsWith("EAPK_", StringComparison.Ordinal))
        {
            text = text[5..].Replace('_', '-');
        }

        text = text.Trim('{', '}');
        return Guid.TryParseExact(text, "D", out var guid) ? guid.ToString("D").ToUpperInvariant() : null;
    }
}

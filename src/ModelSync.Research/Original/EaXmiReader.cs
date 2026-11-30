using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ModelSync.Research.Original;

/// <summary>What a reader took in, left out, or could not resolve — reported, never hidden.</summary>
public sealed class ImportLog
{
    /// <summary>Things that were deliberately not imported, by rule (rule → count).</summary>
    public SortedDictionary<string, int> Excluded { get; } = new(StringComparer.Ordinal);

    /// <summary>Things that should have been imported but could not be resolved.</summary>
    public List<string> Unresolved { get; } = new();

    /// <summary>Observations that do not affect the result but are worth knowing.</summary>
    public List<string> Notes { get; } = new();

    public void Exclude(string rule) => Excluded[rule] = Excluded.GetValueOrDefault(rule) + 1;
}

/// <summary>Safe XML loading shared by the source adapters.</summary>
public static class SafeXml
{
    static SafeXml()
    {
        // The model exports declare windows-1252; .NET needs the code-pages provider for that.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>
    /// Loads a document with DTD processing prohibited and no resolver: no
    /// external entity, schema or stylesheet is ever fetched or expanded.
    /// </summary>
    /// <param name="path">File to load.</param>
    /// <param name="preserveWhitespace">Keep whitespace-only text nodes (needed where "had any content" matters).</param>
    public static XDocument Load(string path, bool preserveWhitespace = false)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersInDocument = 50_000_000
        };
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, preserveWhitespace ? LoadOptions.PreserveWhitespace : LoadOptions.None);
    }
}

/// <summary>
/// Reads the base model of an original case: an Enterprise Architect export
/// in XMI 2.1 / UML 2.1. Only the <c>uml:Model</c> subtree is interpreted;
/// the tool-specific <c>xmi:Extension</c> (diagrams, connector styling,
/// primitive-type tables) is excluded by rule and counted.
///
/// Identity: every imported node keeps the source GUID
/// (<c>EAID_…</c>/<c>EAPK_…</c> → canonical GUID). Association ends have
/// synthetic ids in the export (<c>EAID_src…</c>/<c>EAID_dst…</c>, derived
/// from the association's id) and are therefore represented as properties of
/// their association, not as nodes.
/// </summary>
public static class EaXmiReader
{
    private static readonly XNamespace Xmi = "http://schema.omg.org/spec/XMI/2.1";
    private static readonly XNamespace Uml = "http://schema.omg.org/spec/UML/2.1";

    public static (UmlGraph Graph, ImportLog Log) Read(string path)
    {
        var document = SafeXml.Load(path);
        var log = new ImportLog();
        var graph = new UmlGraph();

        var model = document.Root?.Element(Uml + "Model")
            ?? throw new InvalidDataException("No uml:Model element found in the base model.");
        foreach (var _ in document.Root!.Elements(Xmi + "Extension").Elements())
        {
            log.Exclude("xmi:Extension section (tool metadata, diagrams)");
        }

        // Index every identified element once: association ends are looked up by their synthetic ids.
        var byId = model.Descendants().Where(e => e.Attribute(Xmi + "id") is not null)
            .GroupBy(e => e.Attribute(Xmi + "id")!.Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var element in model.Elements("packagedElement"))
        {
            ReadPackaged(element, null, graph, byId, log);
        }

        return (graph, log);
    }

    private static void ReadPackaged(XElement element, string? owner, UmlGraph graph, Dictionary<string, XElement> byId, ImportLog log)
    {
        var type = LocalType(element);
        var id = UmlGraph.NormalizeGuid(element.Attribute(Xmi + "id")?.Value);
        if (id is null)
        {
            log.Unresolved.Add($"packagedElement of type {type} without a GUID id");
            return;
        }

        var name = element.Attribute("name")?.Value ?? "";
        switch (type)
        {
            case "Package":
                graph.Put(new UmlNode(id, UmlKinds.Package, name, owner, Props()));
                foreach (var child in element.Elements("packagedElement"))
                {
                    ReadPackaged(child, id, graph, byId, log);
                }

                break;

            case "Association":
                graph.Put(new UmlNode(id, UmlKinds.Association, name, owner, AssociationEnds(element, byId, log)));
                break;

            default:
            {
                // Class, Enumeration, Signal and any other classifier kind keep their source type name.
                var props = Props();
                if (element.Attribute("isAbstract")?.Value == "true")
                {
                    props["isAbstract"] = "true";
                }

                graph.Put(new UmlNode(id, type, name, owner, props));
                ReadFeatures(element, id, graph, log);
                foreach (var nested in element.Elements("nestedClassifier").Concat(element.Elements("packagedElement")))
                {
                    ReadPackaged(nested, id, graph, byId, log);
                }

                break;
            }
        }
    }

    private static void ReadFeatures(XElement classifier, string classifierId, UmlGraph graph, ImportLog log)
    {
        foreach (var attribute in classifier.Elements("ownedAttribute"))
        {
            if (attribute.Attribute("association") is not null)
            {
                // A navigable association end owned by the class: part of its association, not an attribute.
                continue;
            }

            var id = UmlGraph.NormalizeGuid(attribute.Attribute(Xmi + "id")?.Value);
            if (id is null)
            {
                log.Unresolved.Add($"attribute of {classifierId} without a GUID id");
                continue;
            }

            var props = Props();
            SetType(props, attribute);
            SetBounds(props, attribute, "lower", "upper");
            var aggregation = attribute.Attribute("aggregation")?.Value;
            if (!string.IsNullOrEmpty(aggregation) && aggregation != "none")
            {
                props["aggregation"] = aggregation.ToLowerInvariant();
            }

            graph.Put(new UmlNode(id, UmlKinds.Attribute, attribute.Attribute("name")?.Value ?? "", classifierId, props));
        }

        foreach (var operation in classifier.Elements("ownedOperation"))
        {
            var id = UmlGraph.NormalizeGuid(operation.Attribute(Xmi + "id")?.Value);
            if (id is not null)
            {
                graph.Put(new UmlNode(id, UmlKinds.Operation, operation.Attribute("name")?.Value ?? "", classifierId, Props()));
            }
        }

        foreach (var literal in classifier.Elements("ownedLiteral"))
        {
            var id = UmlGraph.NormalizeGuid(literal.Attribute(Xmi + "id")?.Value);
            if (id is not null)
            {
                graph.Put(new UmlNode(id, UmlKinds.EnumerationLiteral, literal.Attribute("name")?.Value ?? "", classifierId, Props()));
            }
        }

        foreach (var generalization in classifier.Elements("generalization"))
        {
            var id = UmlGraph.NormalizeGuid(generalization.Attribute(Xmi + "id")?.Value);
            var general = UmlGraph.NormalizeGuid(generalization.Attribute("general")?.Value);
            if (id is null || general is null)
            {
                log.Unresolved.Add($"generalization of {classifierId} with an unresolvable id or general");
                continue;
            }

            var props = Props();
            props["general"] = UmlNode.RefPrefix + general;
            graph.Put(new UmlNode(id, UmlKinds.Generalization, "", classifierId, props));
        }
    }

    /// <summary>
    /// The two ends of an association. The export names them
    /// <c>EAID_src…</c> and <c>EAID_dst…</c>; an end lives either inside the
    /// association (<c>ownedEnd</c>) or inside the class at the other side
    /// (<c>ownedAttribute association="…"</c>). The end's type is the class at
    /// that end.
    /// </summary>
    private static SortedDictionary<string, string> AssociationEnds(XElement association, Dictionary<string, XElement> byId, ImportLog log)
    {
        var props = Props();
        var rawId = association.Attribute(Xmi + "id")!.Value; // EAID_XXrest
        foreach (var (prefix, role) in new[] { ("src", "source"), ("dst", "target") })
        {
            var endId = "EAID_" + prefix + rawId[7..];
            if (!byId.TryGetValue(endId, out var end))
            {
                log.Unresolved.Add($"association {rawId}: {role} end {endId} not found");
                continue;
            }

            var type = UmlGraph.NormalizeGuid(end.Element("type")?.Attribute(Xmi + "idref")?.Value);
            if (type is null)
            {
                log.Unresolved.Add($"association {rawId}: {role} end has no resolvable type");
                continue;
            }

            props[role] = UmlNode.RefPrefix + type;
            SetBounds(props, end, role + "Lower", role + "Upper");
        }

        return props;
    }

    private static void SetType(SortedDictionary<string, string> props, XElement feature)
    {
        var idref = feature.Element("type")?.Attribute(Xmi + "idref")?.Value;
        if (idref is null)
        {
            return;
        }

        var guid = UmlGraph.NormalizeGuid(idref);
        // Primitive types are exported as EAJava_int, EAJava_char, …: keep the type name.
        props["type"] = guid is not null ? UmlNode.RefPrefix + guid : idref[(idref.IndexOf('_') + 1)..];
    }

    private static void SetBounds(SortedDictionary<string, string> props, XElement feature, string lowerKey, string upperKey)
    {
        static string? Bound(XElement? value) => value?.Attribute("value")?.Value is { } v ? (v == "-1" ? "*" : v) : null;
        if (Bound(feature.Element("lowerValue")) is { } lower)
        {
            props[lowerKey] = lower;
        }

        if (Bound(feature.Element("upperValue")) is { } upper)
        {
            props[upperKey] = upper;
        }
    }

    private static string LocalType(XElement element)
    {
        var type = element.Attribute(Xmi + "type")?.Value ?? "";
        return type.StartsWith("uml:", StringComparison.Ordinal) ? type[4..] : type;
    }

    private static SortedDictionary<string, string> Props() => new(StringComparer.Ordinal);
}

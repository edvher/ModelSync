using System.Globalization;
using System.Xml;
using ModelSync.Core;

namespace ModelSync.Research.Corpus.Mapping;

/// <summary>One XML element as the independent scan sees it: names and raw strings, no Ecore interpretation.</summary>
public sealed class ScanNode
{
    public required string LocalName { get; init; }
    public required string NamespaceUri { get; init; }
    public int Line { get; init; }

    /// <summary>Local part of <c>xsi:type</c> / <c>xmi:type</c>, if any.</summary>
    public string? TypeLocalName { get; set; }

    public string? XmiId { get; set; }
    public string? Href { get; set; }

    /// <summary>Attributes without a namespace, raw.</summary>
    public Dictionary<string, string> Attributes { get; } = new(StringComparer.Ordinal);

    public List<ScanNode> Children { get; } = new();
    public string Text { get; set; } = string.Empty;
}

/// <summary>Result of comparing the imported native model with the independent scan of the source.</summary>
public sealed class FidelityReport
{
    public int ObjectsCompared { get; set; }
    public int AttributesCompared { get; set; }
    public int ReferencesCompared { get; set; }

    /// <summary>Resolved reference targets whose name was confirmed from the source token.</summary>
    public int ReferenceTargetsConfirmed { get; set; }

    /// <summary>Resolved targets the checker cannot name independently (positional or annotation fragments, cross-document ids).</summary>
    public int ReferenceTargetsNotCheckable { get; set; }

    public int MismatchCount { get; set; }

    /// <summary>The first mismatches, for the error log.</summary>
    public List<string> Mismatches { get; } = new();

    public bool Passed => MismatchCount == 0;

    internal void Mismatch(string message)
    {
        MismatchCount++;
        if (Mismatches.Count < 5)
        {
            Mismatches.Add(message);
        }
    }
}

/// <summary>
/// The independent fidelity check of the metamodel-as-model import.
///
/// It reads the source a second time with a plain streaming scan that knows
/// nothing of <c>EcoreXmiReader</c>, <c>EcoreMetamodel</c> or the importer, and
/// compares that scan with what is actually stored in the native
/// <see cref="ModelState"/> after replay: object types, the attributes listed
/// in its own table (with its own copy of the Ecore defaults), the order and
/// number of contained children, and for every reference either the
/// unresolved literal or the name of the resolved target.
///
/// Limits (also in docs/modelset-applicability.md): it uses the same XML
/// library and the same bytes; its tables of feature names and defaults were
/// written by the same author as the reader, so a shared misreading of Ecore
/// would not be caught; a resolved target is confirmed by <i>name</i> only, and
/// targets addressed positionally, through annotation fragments or by an id in
/// another document are counted as not checkable rather than as confirmed; it
/// checks stored data, not the runtime semantics of the described language.
/// </summary>
public static class FidelityChecker
{
    private const string EcoreNs = "http://www.eclipse.org/emf/2002/Ecore";
    private const string XsiNs = "http://www.w3.org/2001/XMLSchema-instance";

    private static readonly Dictionary<string, string> DefaultTypeOfElement = new(StringComparer.Ordinal)
    {
        ["eSubpackages"] = "EPackage", ["eLiterals"] = "EEnumLiteral", ["eOperations"] = "EOperation",
        ["eParameters"] = "EParameter", ["eAnnotations"] = "EAnnotation", ["details"] = "EStringToStringMapEntry",
        ["eTypeParameters"] = "ETypeParameter", ["eGenericType"] = "EGenericType", ["eGenericSuperTypes"] = "EGenericType",
        ["eTypeArguments"] = "EGenericType", ["eBounds"] = "EGenericType", ["eUpperBound"] = "EGenericType",
        ["eLowerBound"] = "EGenericType", ["eGenericExceptions"] = "EGenericType"
    };

    private static readonly string[] ContainmentNames =
    {
        "eAnnotations", "details", "contents", "eClassifiers", "eSubpackages", "eTypeParameters", "eOperations",
        "eStructuralFeatures", "eGenericSuperTypes", "eLiterals", "eGenericType", "eParameters", "eGenericExceptions",
        "eBounds", "eUpperBound", "eLowerBound", "eTypeArguments"
    };

    private static readonly string[] ReferenceNames =
    {
        "eType", "eSuperTypes", "eOpposite", "eKeys", "eExceptions", "eClassifier", "eTypeParameter", "references"
    };

    private static readonly (string Name, string? Default)[] TypedElement =
    {
        ("ordered", "true"), ("unique", "true"), ("lowerBound", "0"), ("upperBound", "1")
    };

    private static readonly (string Name, string? Default)[] StructuralFeature =
    {
        ("changeable", "true"), ("volatile", "false"), ("transient", "false"), ("unsettable", "false"),
        ("derived", "false"), ("defaultValueLiteral", null)
    };

    /// <summary>The scalar attributes compared per metaclass, with the Ecore default (null = no default).</summary>
    private static (string Name, string? Default)[] ScalarsOf(string metaClass) => metaClass switch
    {
        "EPackage" => new (string, string?)[] { ("name", null), ("nsURI", null), ("nsPrefix", null) },
        "EClass" => new (string, string?)[] { ("name", null), ("abstract", "false"), ("interface", "false"), ("instanceClassName", null), ("instanceTypeName", null) },
        "EDataType" or "EEnum" => new (string, string?)[] { ("name", null), ("instanceClassName", null), ("instanceTypeName", null), ("serializable", "true") },
        "EEnumLiteral" => new (string, string?)[] { ("name", null), ("value", "0"), ("literal", null) },
        "EAttribute" => new (string, string?)[] { ("name", null), ("iD", "false") }.Concat(TypedElement).Concat(StructuralFeature).ToArray(),
        "EReference" => new (string, string?)[] { ("name", null), ("containment", "false"), ("resolveProxies", "true") }.Concat(TypedElement).Concat(StructuralFeature).ToArray(),
        "EOperation" or "EParameter" => new (string, string?)[] { ("name", null) }.Concat(TypedElement).ToArray(),
        "ETypeParameter" => new (string, string?)[] { ("name", null) },
        "EAnnotation" => new (string, string?)[] { ("source", null) },
        "EStringToStringMapEntry" => new (string, string?)[] { ("key", null), ("value", null) },
        _ => Array.Empty<(string, string?)>()
    };

    /// <summary>Streams the document into a plain tree. Uses the same hardened parser settings as every other read.</summary>
    public static ScanNode Scan(byte[] bytes, CancellationToken cancellation = default)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        };
        using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), settings);
        var lines = reader as IXmlLineInfo;
        var stack = new Stack<ScanNode>();
        ScanNode? root = null;
        while (reader.Read())
        {
            cancellation.ThrowIfCancellationRequested();
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                {
                    var node = new ScanNode { LocalName = reader.LocalName, NamespaceUri = reader.NamespaceURI, Line = lines?.LineNumber ?? 0 };
                    var isEmpty = reader.IsEmptyElement;
                    for (var i = 0; i < reader.AttributeCount; i++)
                    {
                        reader.MoveToAttribute(i);
                        if (reader.Prefix == "xmlns" || reader.Name == "xmlns")
                        {
                            continue;
                        }

                        if (reader.LocalName == "type" && reader.NamespaceURI.Length != 0)
                        {
                            // xsi:type wins over xmi:type when both are present.
                            if (node.TypeLocalName is null || reader.NamespaceURI == XsiNs)
                            {
                                node.TypeLocalName = reader.Value[(reader.Value.IndexOf(':') + 1)..];
                            }
                        }
                        else if (reader.LocalName == "id" && reader.NamespaceURI.Contains("XMI", StringComparison.Ordinal))
                        {
                            node.XmiId = reader.Value;
                        }
                        else if (reader.NamespaceURI.Length == 0 || reader.NamespaceURI == EcoreNs)
                        {
                            if (reader.LocalName == "href")
                            {
                                node.Href = reader.Value;
                            }
                            else
                            {
                                node.Attributes[reader.LocalName] = reader.Value;
                            }
                        }
                    }

                    reader.MoveToElement();
                    if (stack.Count > 0)
                    {
                        stack.Peek().Children.Add(node);
                    }
                    else
                    {
                        root = node;
                    }

                    if (!isEmpty)
                    {
                        stack.Push(node);
                    }

                    break;
                }

                case XmlNodeType.EndElement:
                    stack.Pop();
                    break;

                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                    if (stack.Count > 0)
                    {
                        stack.Peek().Text += reader.Value;
                    }

                    break;
            }
        }

        return root ?? throw new XmlException("The document has no root element.");
    }

    /// <summary>Compares the native model produced by <see cref="MetamodelImporter"/> with the scan of its source.</summary>
    public static FidelityReport Compare(ModelState native, ScanNode scanRoot, CancellationToken cancellation = default)
    {
        var report = new FidelityReport();
        var ids = new Dictionary<string, ScanNode>(StringComparer.Ordinal);
        IndexIds(scanRoot, ids);

        var scanRoots = scanRoot.LocalName == "XMI" && scanRoot.NamespaceUri.Contains("XMI", StringComparison.Ordinal)
            ? scanRoot.Children.Where(c => c.NamespaceUri == EcoreNs).ToList()
            : new List<ScanNode> { scanRoot };

        var resourceElement = native.GetElement(MetamodelImporter.ResourceElementId);
        var nativeRoots = resourceElement?.GetProperty("contents")?.ListItems.Select(i => i.Value.Content).ToList() ?? new List<string>();
        if (nativeRoots.Count != scanRoots.Count)
        {
            report.Mismatch($"root count: source {scanRoots.Count}, native {nativeRoots.Count}");
            return report;
        }

        for (var i = 0; i < scanRoots.Count; i++)
        {
            CompareObject(native, scanRoots[i], nativeRoots[i], scanRoots[i].LocalName, ids, report, cancellation);
        }

        return report;
    }

    private static void IndexIds(ScanNode node, Dictionary<string, ScanNode> ids)
    {
        var stack = new Stack<ScanNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.XmiId is not null)
            {
                ids.TryAdd(current.XmiId, current);
            }

            foreach (var child in current.Children)
            {
                stack.Push(child);
            }
        }
    }

    private static void CompareObject(
        ModelState native, ScanNode scan, string elementId, string? rootType,
        Dictionary<string, ScanNode> ids, FidelityReport report, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        report.ObjectsCompared++;
        var where = $"{elementId} (line {scan.Line})";
        var element = native.GetElement(elementId);
        if (element is null)
        {
            report.Mismatch($"{where}: no native element");
            return;
        }

        var expectedType = scan.TypeLocalName ?? rootType ?? DefaultTypeOfElement.GetValueOrDefault(scan.LocalName);
        var nativeType = element.TypeId is { } typeId && typeId.StartsWith(MetamodelImporter.TypePrefix, StringComparison.Ordinal)
            ? typeId[MetamodelImporter.TypePrefix.Length..]
            : element.TypeId;
        if (expectedType != nativeType)
        {
            report.Mismatch($"{where}: metaclass source '{expectedType}', native '{nativeType}'");
            return;
        }

        // Children that carry an attribute as an element (<name>x</name>) are scalars, not objects.
        var scalars = ScalarsOf(nativeType ?? string.Empty);
        foreach (var (name, fallback) in scalars)
        {
            report.AttributesCompared++;
            var source = scan.Attributes.TryGetValue(name, out var raw)
                ? raw
                : scan.Children.LastOrDefault(c => c.LocalName == name && c.Href is null && c.Children.Count == 0)?.Text ?? fallback;
            var stored = element.GetProperty(name)?.SingleValue?.Content ?? fallback;
            if (!ScalarEquals(source, stored))
            {
                report.Mismatch($"{where}: {name} source '{source}', native '{stored}'");
            }
        }

        foreach (var name in ContainmentNames)
        {
            var scanChildren = scan.Children.Where(c => c.LocalName == name && c.Href is null).ToList();
            var property = element.GetProperty(name);
            var nativeChildren = property is null
                ? new List<string>()
                : property.Cardinality == PropertyCardinality.List
                    ? property.ListItems.Select(i => i.Value.Content).ToList()
                    : property.SingleValue is { } single ? new List<string> { single.Content } : new List<string>();
            if (scanChildren.Count != nativeChildren.Count)
            {
                report.Mismatch($"{where}: {name} source has {scanChildren.Count} children, native {nativeChildren.Count}");
                continue;
            }

            for (var i = 0; i < scanChildren.Count; i++)
            {
                CompareObject(native, scanChildren[i], nativeChildren[i], null, ids, report, cancellation);
            }
        }

        foreach (var name in ReferenceNames)
        {
            CompareReferences(native, scan, element, name, where, ids, report);
        }
    }

    private static bool ScalarEquals(string? source, string? stored)
    {
        if (source == stored)
        {
            return true;
        }

        if (source is null || stored is null)
        {
            return false;
        }

        if (string.Equals(source, stored, StringComparison.OrdinalIgnoreCase) && stored is "true" or "false")
        {
            return true;
        }

        return int.TryParse(source, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var a) &&
               int.TryParse(stored, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var b) && a == b;
    }

    private static void CompareReferences(
        ModelState native, ScanNode scan, ElementState element, string name, string where,
        Dictionary<string, ScanNode> ids, FidelityReport report)
    {
        var tokens = new List<string>();
        if (scan.Attributes.TryGetValue(name, out var attribute))
        {
            foreach (var token in attribute.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Contains('#') || !token.Contains(':'))
                {
                    tokens.Add(token);
                }
            }
        }

        var isContainment = Array.IndexOf(ContainmentNames, name) >= 0;
        tokens.AddRange(scan.Children.Where(c => c.LocalName == name && c.Href is not null).Select(c => c.Href!));

        var property = element.GetProperty(name);
        var resolved = property is null || isContainment
            ? new List<string>()
            : property.Cardinality == PropertyCardinality.List
                ? property.ListItems.Select(i => i.Value.Content).ToList()
                : property.SingleValue is { Kind: ValueKind.Reference } single ? new List<string> { single.Content } : new List<string>();
        var unresolved = element.GetProperty(name + MetamodelImporter.UnresolvedSuffix)?.ListItems
            .Select(i => i.Value.Content[(i.Value.Content.IndexOf(' ') + 1)..]).ToList() ?? new List<string>();

        if (tokens.Count == 0 && resolved.Count == 0 && unresolved.Count == 0)
        {
            return;
        }

        report.ReferencesCompared += tokens.Count;
        var remaining = new List<string>(tokens);
        foreach (var literal in unresolved)
        {
            if (!remaining.Remove(literal))
            {
                report.Mismatch($"{where}: {name} native unresolved literal '{literal}' is not in the source");
            }
        }

        // A single-valued reference written with several tokens keeps the last one (EMF semantics).
        if (resolved.Count == 1 && remaining.Count > 1 && property!.Cardinality == PropertyCardinality.Single)
        {
            remaining = new List<string> { remaining[^1] };
        }

        if (remaining.Count != resolved.Count)
        {
            report.Mismatch($"{where}: {name} source has {remaining.Count} resolvable references, native {resolved.Count}");
            return;
        }

        for (var i = 0; i < remaining.Count; i++)
        {
            var expected = ExpectedTargetNames(remaining[i], ids);
            if (expected is null)
            {
                report.ReferenceTargetsNotCheckable++;
                continue;
            }

            var actual = native.GetElement(resolved[i])?.GetProperty("name")?.SingleValue?.Content;
            if (actual is not null && expected.Contains(actual))
            {
                report.ReferenceTargetsConfirmed++;
            }
            else
            {
                report.Mismatch($"{where}: {name} '{remaining[i]}' resolved to an element named '{actual}'");
            }
        }
    }

    /// <summary>
    /// The names a token can legitimately point at, derived from the token alone
    /// (last path segment, with and without a trailing <c>.N</c> index) or from
    /// the scan's own id index. Null when the token does not name its target.
    /// </summary>
    private static HashSet<string>? ExpectedTargetNames(string token, Dictionary<string, ScanNode> ids)
    {
        var hash = token.IndexOf('#');
        var fragment = hash < 0 ? token : token[(hash + 1)..];
        if (fragment.Length == 0)
        {
            return null;
        }

        if (fragment[0] != '/')
        {
            if (hash > 0)
            {
                return null; // an id in another document
            }

            return ids.TryGetValue(fragment, out var node) && node.Attributes.TryGetValue("name", out var name)
                ? new HashSet<string>(StringComparer.Ordinal) { name }
                : null;
        }

        var segments = fragment.Split('/');
        if (segments.Length < 3)
        {
            return null; // "/" or "/N": a root, addressed by position
        }

        var segment = segments[^1];
        if (segment.Length == 0 || segment[0] is '@' or '%')
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.Ordinal) { Uri.UnescapeDataString(segment) };
        var dot = segment.LastIndexOf('.');
        if (dot > 0 && int.TryParse(segment[(dot + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
        {
            names.Add(Uri.UnescapeDataString(segment[..dot]));
        }

        return names;
    }
}

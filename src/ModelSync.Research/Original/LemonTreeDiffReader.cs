using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ModelSync.Research.Original;

/// <summary>One changed property of a change-report record.</summary>
/// <param name="Name">Property name as written in the report (for example <c>Name</c>, <c>Type</c>, <c>Lower</c>).</param>
/// <param name="Old">Value before the change; empty when the report has none.</param>
/// <param name="New">Value after the change; empty when the report has none.</param>
/// <param name="State">The property's own diff state (New, Modified, Removed, SubElementModified).</param>
public sealed record DiffProperty(string Name, string Old, string New, string State);

/// <summary>
/// One <c>element</c> record of a change report, with the context it was
/// found in. Nothing is interpreted here: this is the report as written.
/// </summary>
/// <param name="Ordinal">Document position among the records that were read (stable ordering key).</param>
/// <param name="UmlType">The record's <c>umlType</c>.</param>
/// <param name="State">The record's <c>diffState</c>.</param>
/// <param name="RawGuid">The <c>guid</c> attribute exactly as written.</param>
/// <param name="Guid">The normalized GUID, or null when the attribute is not a GUID (the report uses pseudo ids for profile entries).</param>
/// <param name="Name">The <c>name</c> attribute.</param>
/// <param name="Label">The report's display label (<c>ltName</c>); used for logs and, where stated, to tell apart two GUID-identified candidates.</param>
/// <param name="ClassifierGuid">GUID of the enclosing <c>classifier</c> block, if any.</param>
/// <param name="PackageGuid">GUID of the enclosing <c>package</c> block, if any.</param>
/// <param name="PackageQualifiedName">Qualified name of the enclosing package (logs only).</param>
/// <param name="Properties">Changed properties, in document order.</param>
/// <param name="Connected">GUIDs of the record's <c>connectedElement</c>s, in document order.</param>
public sealed record DiffRecord(
    int Ordinal,
    string UmlType,
    string State,
    string RawGuid,
    string? Guid,
    string Name,
    string Label,
    string? ClassifierGuid,
    string? PackageGuid,
    string PackageQualifiedName,
    IReadOnlyList<DiffProperty> Properties,
    IReadOnlyList<string> Connected)
{
    /// <summary>The changed property with this name, or null.</summary>
    public DiffProperty? Property(string name) => Properties.FirstOrDefault(p => p.Name == name);

    /// <summary>The new value of a property, or null when absent or empty.</summary>
    public string? NewValue(string name) => Property(name) is { New.Length: > 0 } p ? p.New : null;

    public override string ToString() => $"{UmlType} [{State}] {RawGuid} '{Label}'";
}

/// <summary>A parsed change report.</summary>
public sealed record DiffReport(IReadOnlyList<DiffRecord> Records, ImportLog Log);

/// <summary>
/// Reads a LemonTree change report (<c>diff1.xml</c> / <c>diff2.xml</c> of an
/// original case). The reader only extracts records; deciding what a record
/// means is <see cref="DiffInterpreter"/>'s job.
///
/// Excluded by rule, and counted: the <c>diagram</c> subtrees (layout only).
/// </summary>
public static partial class LemonTreeDiffReader
{
    private static readonly XNamespace Ns = "http://www.lieberlieber.com";

    public static DiffReport Read(string path)
    {
        var document = SafeXml.Load(path);
        var changes = document.Root?.Element(Ns + "changes")
            ?? throw new InvalidDataException("No <changes> element found in the change report.");
        var log = new ImportLog();
        var records = new List<DiffRecord>();
        Walk(changes, null, "", null, records, log);
        return new DiffReport(records, log);
    }

    private static void Walk(XElement node, string? package, string packageName, string? classifier, List<DiffRecord> records, ImportLog log)
    {
        foreach (var child in node.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "package":
                    Walk(child, UmlGraph.NormalizeGuid(child.Attribute("guid")?.Value), child.Attribute("qualifiedName")?.Value ?? "", null, records, log);
                    break;

                case "classifier":
                    Walk(child, package, packageName, UmlGraph.NormalizeGuid(child.Attribute("guid")?.Value), records, log);
                    break;

                case "diagram":
                    log.Exclude("diagram subtree (layout only)");
                    break;

                case "element":
                    records.Add(ReadRecord(child, records.Count, package, packageName, classifier));
                    // Records do not nest in the published reports; walk anyway so nothing is skipped unseen.
                    Walk(child, package, packageName, classifier, records, log);
                    break;

                case "changedProperties":
                case "connectedElements":
                    break;

                default:
                    log.Unresolved.Add($"unknown change-report tag <{child.Name.LocalName}>");
                    break;
            }
        }
    }

    private static DiffRecord ReadRecord(XElement element, int ordinal, string? package, string packageName, string? classifier)
    {
        var properties = element.Elements(Ns + "changedProperties").Elements(Ns + "property")
            .Select(p => new DiffProperty(
                p.Attribute("name")?.Value ?? "",
                p.Attribute("oldValue")?.Value ?? "",
                p.Attribute("newValue")?.Value ?? "",
                p.Attribute("diffState")?.Value ?? ""))
            .ToList();
        var connected = element.Elements(Ns + "connectedElements").Elements(Ns + "connectedElement")
            .Select(c => UmlGraph.NormalizeGuid(c.Attribute("guid")?.Value))
            .Where(g => g is not null).Select(g => g!)
            .ToList();
        var raw = element.Attribute("guid")?.Value ?? "";
        return new DiffRecord(
            ordinal,
            element.Attribute("umlType")?.Value ?? "",
            element.Attribute("diffState")?.Value ?? "",
            raw,
            UmlGraph.NormalizeGuid(raw),
            element.Attribute("name")?.Value ?? "",
            element.Attribute("ltName")?.Value ?? "",
            classifier,
            package,
            packageName,
            properties,
            connected);
    }

    /// <summary>
    /// Parses an element reference as the report writes it,
    /// <c>Name{GUID}:Kind</c>, and returns the normalized GUID — or null when
    /// the value is not such a reference (for example a primitive type name).
    /// </summary>
    public static string? ReferenceGuid(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var match = ReferencePattern().Match(value);
        return match.Success ? UmlGraph.NormalizeGuid(match.Groups[1].Value) : null;
    }

    [GeneratedRegex(@"(\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}):\w+\s*$")]
    private static partial Regex ReferencePattern();
}

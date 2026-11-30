using System.Text;
using ModelSync.Research.Original;
using Xunit;

namespace ModelSync.Tests.Original;

/// <summary>
/// Self-authored inputs in the two source formats (a small library model),
/// so that the adapter is tested without redistributing a single line of the
/// original benchmark. GUIDs and names are invented for these tests.
/// </summary>
internal static class OriginalFixtures
{
    public const string Package = "11111111-0000-4000-8000-000000000001";
    public const string Book = "11111111-0000-4000-8000-000000000002";
    public const string Member = "11111111-0000-4000-8000-000000000003";
    public const string Loan = "11111111-0000-4000-8000-000000000004";
    public const string EBook = "11111111-0000-4000-8000-000000000005";
    public const string Title = "11111111-0000-4000-8000-000000000006";
    public const string Isbn = "11111111-0000-4000-8000-000000000007";
    public const string EBookIsBook = "11111111-0000-4000-8000-000000000008";
    public const string MemberLoan = "AB111111-0000-4000-8000-000000000009";
    public const string Shelf = "11111111-0000-4000-8000-00000000000A";
    public const string BookShelf = "CD111111-0000-4000-8000-00000000000B";

    private static string Xmi(string guid) => "EAID_" + guid.Replace('-', '_');

    private static string End(string association, string prefix) => "EAID_" + prefix + association.Replace('-', '_')[2..];

    /// <summary>The base model as an XMI 2.1 export.</summary>
    public static string BaseXml(string extraInExtension = "") => $"""
        <?xml version="1.0" encoding="windows-1252"?>
        <xmi:XMI xmi:version="2.1" xmlns:uml="http://schema.omg.org/spec/UML/2.1" xmlns:xmi="http://schema.omg.org/spec/XMI/2.1">
          <uml:Model xmi:type="uml:Model" name="EA_Model" visibility="public">
            <packagedElement xmi:type="uml:Package" xmi:id="EAPK_{Package.Replace('-', '_')}" name="Library" visibility="public">
              <packagedElement xmi:type="uml:Class" xmi:id="{Xmi(Book)}" name="Book" visibility="public">
                <ownedAttribute xmi:type="uml:Property" xmi:id="{Xmi(Title)}" name="title" visibility="private" isStatic="false">
                  <lowerValue xmi:type="uml:LiteralInteger" xmi:id="EAID_LI000001_0000_4000_8000_000000000006" value="1"/>
                  <upperValue xmi:type="uml:LiteralInteger" xmi:id="EAID_LI000002_0000_4000_8000_000000000006" value="1"/>
                  <type xmi:idref="EAJava_char"/>
                </ownedAttribute>
                <ownedAttribute xmi:type="uml:Property" xmi:id="{Xmi(Isbn)}" name="isbn" visibility="private">
                  <type xmi:idref="EAJava_int"/>
                </ownedAttribute>
                <ownedAttribute xmi:type="uml:Property" xmi:id="{End(BookShelf, "dst")}" visibility="public" association="{Xmi(BookShelf)}" aggregation="none">
                  <type xmi:idref="{Xmi(Shelf)}"/>
                  <lowerValue xmi:type="uml:LiteralInteger" xmi:id="EAID_LI000003_0000_4000_8000_00000000000B" value="0"/>
                  <upperValue xmi:type="uml:LiteralUnlimitedNatural" xmi:id="EAID_LI000004_0000_4000_8000_00000000000B" value="1"/>
                </ownedAttribute>
              </packagedElement>
              <packagedElement xmi:type="uml:Class" xmi:id="{Xmi(EBook)}" name="EBook" visibility="public">
                <generalization xmi:type="uml:Generalization" xmi:id="{Xmi(EBookIsBook)}" general="{Xmi(Book)}"/>
              </packagedElement>
              <packagedElement xmi:type="uml:Class" xmi:id="{Xmi(Member)}" name="Member" visibility="public" isAbstract="true"/>
              <packagedElement xmi:type="uml:Class" xmi:id="{Xmi(Loan)}" name="Loan" visibility="public"/>
              <packagedElement xmi:type="uml:Class" xmi:id="{Xmi(Shelf)}" name="Shelf" visibility="public"/>
              <packagedElement xmi:type="uml:Association" xmi:id="{Xmi(MemberLoan)}" name="borrows" visibility="public">
                <memberEnd xmi:idref="{End(MemberLoan, "dst")}"/>
                <memberEnd xmi:idref="{End(MemberLoan, "src")}"/>
                <ownedEnd xmi:type="uml:Property" xmi:id="{End(MemberLoan, "dst")}" visibility="public" association="{Xmi(MemberLoan)}">
                  <type xmi:idref="{Xmi(Loan)}"/>
                  <lowerValue xmi:type="uml:LiteralInteger" xmi:id="EAID_LI000005_0000_4000_8000_000000000009" value="0"/>
                  <upperValue xmi:type="uml:LiteralUnlimitedNatural" xmi:id="EAID_LI000006_0000_4000_8000_000000000009" value="-1"/>
                </ownedEnd>
                <ownedEnd xmi:type="uml:Property" xmi:id="{End(MemberLoan, "src")}" visibility="public" association="{Xmi(MemberLoan)}">
                  <type xmi:idref="{Xmi(Member)}"/>
                  <lowerValue xmi:type="uml:LiteralInteger" xmi:id="EAID_LI000007_0000_4000_8000_000000000009" value="1"/>
                  <upperValue xmi:type="uml:LiteralUnlimitedNatural" xmi:id="EAID_LI000008_0000_4000_8000_000000000009" value="1"/>
                </ownedEnd>
              </packagedElement>
              <packagedElement xmi:type="uml:Association" xmi:id="{Xmi(BookShelf)}" visibility="public">
                <memberEnd xmi:idref="{End(BookShelf, "dst")}"/>
                <memberEnd xmi:idref="{End(BookShelf, "src")}"/>
                <ownedEnd xmi:type="uml:Property" xmi:id="{End(BookShelf, "src")}" visibility="public" association="{Xmi(BookShelf)}">
                  <type xmi:idref="{Xmi(Book)}"/>
                </ownedEnd>
              </packagedElement>
            </packagedElement>
          </uml:Model>
          <xmi:Extension extender="Enterprise Architect" extenderID="6.5">
            <elements><element xmi:idref="{Xmi(Book)}" name="Book"><type aggregation="none" containment="Unspecified"/></element></elements>
            {extraInExtension}
          </xmi:Extension>
        </xmi:XMI>
        """;

    /// <summary>A change-report record. Properties are (name, old, new, state).</summary>
    public sealed record Rec(string UmlType, string State, string Guid, string Name = "", string Label = "",
        (string Name, string Old, string New, string State)[]? Props = null, string[]? Connected = null);

    public static string Ref(string name, string guid, string kind = "Class") => $"{name}{{{guid}}}:{kind}";

    /// <summary>A change report: records directly under the package, and records grouped under classifiers.</summary>
    public static string DiffXml(IEnumerable<Rec> packageLevel, params (string ClassifierGuid, Rec[] Records)[] classifiers)
    {
        var b = new StringBuilder();
        b.Append("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<report xmlns=\"http://www.lieberlieber.com\" version=\"1.4\">\n");
        b.Append("  <fileDetailsA title=\"a.qea\" />\n  <fileDetailsB title=\"b.qea\" />\n  <changes>\n");
        b.Append($"    <package name=\"Library\" qualifiedName=\"Model.Library\" guid=\"{{{Package}}}\">\n");
        foreach (var record in packageLevel)
        {
            Write(b, record, "      ");
        }

        foreach (var (classifier, records) in classifiers)
        {
            b.Append($"      <classifier umlType=\"Class\" name=\"c\" qualifiedName=\"Model.Library.c\" guid=\"{{{classifier}}}\">\n");
            foreach (var record in records)
            {
                Write(b, record, "        ");
            }

            b.Append("      </classifier>\n");
        }

        b.Append("      <diagram name=\"Library\" guid=\"{22222222-0000-4000-8000-000000000001}\"><element name=\"x\" guid=\"{22222222-0000-4000-8000-000000000002}\" umlType=\"ea_DiagramObject\" diffState=\"Modified\" /></diagram>\n");
        b.Append("    </package>\n  </changes>\n</report>\n");
        return b.ToString();
    }

    private static void Write(StringBuilder b, Rec r, string indent)
    {
        b.Append($"{indent}<element name=\"{r.Name}\" pathToClassifier=\"\" qualifiedName=\"Model.Library.{r.Name}\" ltName=\"{r.Label}\" guid=\"{{{r.Guid}}}\" umlType=\"{r.UmlType}\" eaUmlType=\"{r.UmlType}\" diffState=\"{r.State}\"");
        if (r.Props is null && r.Connected is null)
        {
            b.Append(" />\n");
            return;
        }

        b.Append(">\n");
        if (r.Props is not null)
        {
            b.Append($"{indent}  <changedProperties>\n");
            foreach (var p in r.Props)
            {
                b.Append($"{indent}    <property name=\"{p.Name}\" namespace=\"\" oldValue=\"{p.Old}\" newValue=\"{p.New}\" diffState=\"{p.State}\" />\n");
            }

            b.Append($"{indent}  </changedProperties>\n");
        }

        if (r.Connected is not null)
        {
            b.Append($"{indent}  <connectedElements>\n");
            foreach (var c in r.Connected)
            {
                b.Append($"{indent}    <connectedElement umlType=\"Class\" qualifiedName=\"q\" guid=\"{{{c}}}\" />\n");
            }

            b.Append($"{indent}  </connectedElements>\n");
        }

        b.Append($"{indent}</element>\n");
    }

    /// <summary>Writes a case directory in the published layout under a fresh root and returns the root.</summary>
    public static string WriteSource(string baseXml, string diff1, string diff2, string group = "conflict_in_model", string @case = "T1")
    {
        var root = Path.Combine(Path.GetTempPath(), "modelsync-original-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "evaluation_examples", group, @case);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "base.xml"), baseXml, Encoding.Latin1);
        File.WriteAllText(Path.Combine(folder, "diff1.xml"), diff1, new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(folder, "diff2.xml"), diff2, new UTF8Encoding(true));
        return root;
    }

    public static string WriteFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "modelsync-original-" + Guid.NewGuid().ToString("N") + ".xml");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    public static UmlGraph BaseGraph() => EaXmiReader.Read(WriteFile(BaseXml())).Graph;

    public static InterpretedDiff Interpret(string diffXml) =>
        DiffInterpreter.Interpret(BaseGraph(), LemonTreeDiffReader.Read(WriteFile(diffXml)));
}

/// <summary>
/// A fact that needs a local checkout of the original benchmark
/// (<c>MODELSYNC_ORIGINAL_CASES</c>). Without one it is reported as skipped —
/// never as passed — because the original files are not redistributed here.
/// </summary>
public sealed class OriginalSourceFactAttribute : FactAttribute
{
    public OriginalSourceFactAttribute()
    {
        if (OriginalSource.Locate() is null)
        {
            Skip = $"needs a checkout of the original benchmark: set {OriginalSource.EnvironmentVariable}";
        }
    }
}

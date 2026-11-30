using System.Text;
using System.Text.Json.Nodes;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Original;
using ModelSync.Research.Sources;
using Xunit;
using static ModelSync.Tests.Original.OriginalFixtures;

namespace ModelSync.Tests.Original;

/// <summary>The port of the published method's input preparation, on self-authored inputs.</summary>
public class ReferenceOriginalTests
{
    [Fact]
    public void ModelCleaning_KeepsTheModelSubtree_DropsListedAttributes_AndMinifies()
    {
        var path = WriteFile("""
            <?xml version="1.0" encoding="windows-1252"?>
            <xmi:XMI xmi:version="2.1" xmlns:uml="http://schema.omg.org/spec/UML/2.1" xmlns:xmi="http://schema.omg.org/spec/XMI/2.1">
              <uml:Model xmi:type="uml:Model" name="M" visibility="public">
                <packagedElement xmi:type="uml:Package" xmi:id="P1" name="Lib" visibility="public">
                  <packagedElement xmi:type="uml:Class" xmi:id="C1" name="A &amp; B" visibility="public" isStatic="false">
                    <ownedAttribute xmi:type="uml:Property" xmi:id="A1" name="x" isUnique="true"><type xmi:idref="T1"/></ownedAttribute>
                  </packagedElement>
                </packagedElement>
              </uml:Model>
              <xmi:Extension extender="tool"><junk/></xmi:Extension>
            </xmi:XMI>
            """);

        var cleaned = ReferenceOriginal.CleanModel(path, new[] { "visibility", "isStatic", "isUnique" });

        // Namespaced attributes come out with the upstream library's generated prefix; empty elements with " />".
        Assert.Equal(
            "<umlModel><packagedElement ns0:type=\"uml:Package\" ns0:id=\"P1\" name=\"Lib\">" +
            "<packagedElement ns0:type=\"uml:Class\" ns0:id=\"C1\" name=\"A &amp; B\">" +
            "<ownedAttribute ns0:type=\"uml:Property\" ns0:id=\"A1\" name=\"x\"><type ns0:idref=\"T1\" /></ownedAttribute>" +
            "</packagedElement></packagedElement></umlModel>", cleaned);
    }

    [Fact]
    public void ModelCleaning_RefusesInputItCannotReproduce()
    {
        var path = WriteFile("<x><uml:Model a=\"1\"><packagedElement name=\"C:\\temp\"/></uml:Model></x>");
        Assert.Throws<NotSupportedException>(() => ReferenceOriginal.CleanModel(path, Array.Empty<string>()));
        Assert.Throws<InvalidDataException>(() => ReferenceOriginal.CleanModel(WriteFile("<x/>"), Array.Empty<string>()));
    }

    [Fact]
    public void DiffCleaning_AppliesThePublishedFilters_InTheirPublishedOrder()
    {
        var path = WriteFile("""
            <?xml version="1.0" encoding="utf-8"?>
            <report xmlns="http://www.lieberlieber.com">
              <changes>
                <package name="Lib" qualifiedName="Model.Lib" guid="{P}">
                  <classifier umlType="Class" name="A" qualifiedName="Model.Lib.A" guid="{A}">
                    <element name="A" pathToClassifier="" qualifiedName="Model.Lib.A" ltName="A" guid="{A}" umlType="Class" eaUmlType="Class" diffState="SubElementModified" />
                    <element name="x" qualifiedName="Model.Lib.A.x" guid="{X}" umlType="Property" diffState="Modified">
                      <changedProperties>
                        <property name="Name" namespace="MyUml" oldValue="y" newValue="x" diffState="Modified" />
                        <property name="Visibility" namespace="" oldValue="a" newValue="b" diffState="Modified" />
                      </changedProperties>
                    </element>
                    <element name="n" qualifiedName="Model.Lib.A.n" guid="{N}" umlType="Property" diffState="New">
                      <changedProperties>
                        <property name="Name" namespace="MyUml" oldValue="" newValue="n" diffState="New" />
                      </changedProperties>
                    </element>
                    <element name="dup1" qualifiedName="Model.Lib.A.d" guid="{D}" umlType="LiteralString" diffState="New" />
                    <element name="dup2" qualifiedName="Model.Lib.A.d" guid="{D}" umlType="LiteralString" diffState="New" />
                  </classifier>
                  <diagram name="d" guid="{G}"><element name="z" guid="{Z}" umlType="ea_Diagram" diffState="Modified" /></diagram>
                </package>
                <package name="ReferenceData" qualifiedName="ReferenceData" guid="{R}"><classifier umlType="Stereotype" name="s" /></package>
              </changes>
            </report>
            """);

        var cleaned = ReferenceOriginal.CleanDiff(path, new[] { "name", "pathToClassifier", "ltName", "eaUmlType", "namespace" });

        Assert.Equal(
            "<changes><package qualifiedName=\"Model.Lib\" guid=\"{P}\"><classifier umlType=\"Class\" qualifiedName=\"Model.Lib.A\" guid=\"{A}\">" +
            "<element qualifiedName=\"Model.Lib.A\" guid=\"{A}\" umlType=\"Class\" diffState=\"SubElementModified\"/>" +
            // only Name / Type / TypeString survive; a property keeps all of its own attributes
            "<element qualifiedName=\"Model.Lib.A.x\" guid=\"{X}\" umlType=\"Property\" diffState=\"Modified\"><changedProperties>" +
            "<property name=\"Name\" namespace=\"MyUml\" oldValue=\"y\" newValue=\"x\" diffState=\"Modified\"/></changedProperties></element>" +
            // a new element loses its property list (and is then written as an open/close pair)
            "<element qualifiedName=\"Model.Lib.A.n\" guid=\"{N}\" umlType=\"Property\" diffState=\"New\"></element>" +
            // identical siblings once; diagrams and the ReferenceData package gone
            "<element qualifiedName=\"Model.Lib.A.d\" guid=\"{D}\" umlType=\"LiteralString\" diffState=\"New\"/>" +
            "</classifier></package></changes>", cleaned);
    }

    [Fact]
    public void Configuration_IsReadFromTheNotebook_NotFromThisRepository()
    {
        var root = Path.Combine(Path.GetTempPath(), "modelsync-reference-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "lexicon"));
        Directory.CreateDirectory(Path.Combine(root, "evaluation_examples"));
        File.WriteAllText(Path.Combine(root, "lexicon", "lexicon.json"), "{\"types\":[{\"name\":\"Über\",\"n\":3}],\"ok\":true}");
        File.WriteAllText(Path.Combine(root, "response_schema.json"), "{\"type\":\"json_schema\"}");
        var cells = new JsonArray
        {
            new JsonObject { ["cell_type"] = "markdown", ["source"] = new JsonArray("base_instr = \"not code\"\n") },
            new JsonObject
            {
                ["cell_type"] = "code",
                ["source"] = new JsonArray(
                    "attributes_to_remove = [\"visibility\", \"isStatic\"]\n",
                    "diff_report_attr_to_remove = [\"name\"]\n",
                    "openai_model_ver = 'some-model-2020'\n",
                    "base_instr = \"Find conflicts.\"\n",
                    "lexicon_instr = f\"Lexicon: '''{lexicon_json}''' \"\n",
                    "specifying_instr = \"Be specific.\"\n",
                    "final_instr = f\"Answer in JSON.\"\n",
                    "a = create(temperature=.0,\n  top_p=.2)\n",
                    "def run_test_cases(label):\n        usr_prompt = f\"\"\"base_model: '{c}'\n        diff_a: '{diff1}'\n        diff_b: '{diff2}'\"\"\"\n")
            }
        };
        File.WriteAllText(Path.Combine(root, "llm_conflict_detection.ipynb"), new JsonObject { ["cells"] = cells }.ToJsonString());

        var config = ReferenceOriginal.LoadConfig(new OriginalSource(root, null));

        Assert.Equal(new[] { "visibility", "isStatic" }, config.ModelAttributesToRemove);
        Assert.Equal(new[] { "name" }, config.DiffAttributesToRemove);
        Assert.Equal(("some-model-2020", ".0", ".2"), (config.Model, config.Temperature, config.TopP));
        Assert.Equal("Find conflicts.\nBe specific.\nAnswer in JSON.", config.PlainInstructions);
        // The lexicon is embedded the way the upstream code renders it: ", " / ": " separators, non-ASCII escaped.
        Assert.Equal("Find conflicts.\nLexicon: '''{\"types\": [{\"name\": \"\\u00dcber\", \"n\": 3}], \"ok\": true}''' \nBe specific.\nAnswer in JSON.",
            config.PrimedInstructions);
        Assert.Equal("base_model: '{c}'\n        diff_a: '{diff1}'\n        diff_b: '{diff2}'", config.UserPromptTemplate);
    }

    [Theory]
    [InlineData("Keep changes from diff_a", "KA")]
    [InlineData("Retain the changes of diff_b and discard the other", "KB")]
    [InlineData("Keep changes from both diffs", "KA,B")]
    [InlineData("Keep diff_a and diff_b", "KA,B")]
    [InlineData("Consult with contributors", "C")]
    [InlineData("Rename the attribute", "OTHER")]
    public void PublishedOptions_AreMappedLexically_AndUnknownOnesStayUnknown(string action, string expected) =>
        Assert.Equal(expected, ReferenceOriginal.ClassifyOption(action));

    [Fact]
    public void PublishedResponses_AreScoredAtElementLevel_OneToOne()
    {
        var builder = new CaseBuilder("c", "F", "t", "d", CaseProvenance.SourceReconstructed);
        builder.Expect("truth-a", "SEMANTIC", "X", new[] { "L-0001" }, new[] { "R-0001" }, new[] { Book });
        builder.Expect("truth-b", "SEMANTIC", "X", new[] { "L-0002" }, new[] { "R-0002" }, new[] { Member });
        var oracle = builder.Build().Oracle;

        PublishedConflict Conflict(params string[] ids) => new(null, null, null, ids,
            ids.Select(UmlGraph.NormalizeGuid).Where(g => g is not null).Select(g => g!).ToList(), Array.Empty<SuggestedOption>());
        var response = new PublishedResponse("p", "primed", "h", new[]
        {
            Conflict("EAID_" + Book.Replace('-', '_'), "not-an-id"),
            Conflict("{" + Book + "}"), // a second report of the same conflict is not credited again
            Conflict("{" + Loan + "}")
        });

        var score = ReferenceOriginal.ScoreElements(oracle, response);
        Assert.Equal((2, 3, 1), (score.Expected, score.Reported, score.Matched));
        Assert.Equal(new[] { "truth-b" }, score.MissedIds);
    }
}

/// <summary>Source-lock verification recomputes hashes; fields in a file prove nothing.</summary>
public class SourceLockTests
{
    private static (string Root, LockedSource Source) Checkout(string revision = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")
    {
        var root = Path.Combine(Path.GetTempPath(), "modelsync-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllText(Path.Combine(root, "data", "a.xml"), "<a/>");
        File.WriteAllText(Path.Combine(root, "b.json"), "{}");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.WriteAllText(Path.Combine(root, ".git", "HEAD"), revision + "\n");
        var source = new LockedSource
        {
            Id = "s",
            Required = true,
            Revision = revision,
            RevisionKind = "commit",
            Files = SourceLock.Pin(root, new[] { ("data/a.xml", "input"), ("b.json", "reference") })
        };
        return (root, source);
    }

    [Fact]
    public void AnIntactCheckout_IsHashVerified_AndAnUnknownLicenceStaysUnknown()
    {
        var (root, source) = Checkout();
        var result = SourceLock.Verify(source, root);

        Assert.Equal(SourceStatus.HashVerified, result.Status);
        Assert.True(result.Verified);
        Assert.Equal((2, 2, true), (result.PinnedFiles, result.VerifiedFiles, result.RevisionMatches));
        Assert.Equal("UNKNOWN", result.License.Status);

        // A reviewed licence is a separate, stronger state — and needs an identifier.
        Assert.Equal(SourceStatus.LicenseReviewed, SourceLock.Verify(source with { License = new SourceLicense("REVIEWED", "MIT") }, root).Status);
        Assert.Equal(SourceStatus.HashVerified, SourceLock.Verify(source with { License = new SourceLicense("REVIEWED") }, root).Status);
    }

    [Fact]
    public void Tampering_IsAMismatch()
    {
        var (root, source) = Checkout();
        File.WriteAllText(Path.Combine(root, "data", "a.xml"), "<a></a>");

        var result = SourceLock.Verify(source, root);
        Assert.Equal(SourceStatus.Mismatch, result.Status);
        Assert.False(result.Verified);
        Assert.Equal(new[] { "data/a.xml" }, result.MismatchedFiles);
    }

    [Fact]
    public void MissingFiles_ArePartialOrMissing_NeverVerified()
    {
        var (root, source) = Checkout();
        File.Delete(Path.Combine(root, "b.json"));
        var partial = SourceLock.Verify(source, root);
        Assert.Equal(SourceStatus.Partial, partial.Status);
        Assert.Equal(new[] { "b.json" }, partial.MissingFiles);

        File.Delete(Path.Combine(root, "data", "a.xml"));
        Assert.Equal(SourceStatus.Missing, SourceLock.Verify(source, root).Status);
        Assert.Equal(SourceStatus.Missing, SourceLock.Verify(source, null).Status);
        Assert.Equal(SourceStatus.Missing, SourceLock.Verify(source, Path.Combine(root, "nowhere")).Status);
    }

    [Fact]
    public void AWrongRevision_IsAMismatch_EvenWhenEveryFileMatches()
    {
        var (root, source) = Checkout();
        var result = SourceLock.Verify(source with { Revision = new string('c', 40) }, root);
        Assert.Equal(SourceStatus.Mismatch, result.Status);
        Assert.False(result.RevisionMatches);
        Assert.Equal(2, result.VerifiedFiles);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("data/../../outside.txt")]
    [InlineData("/etc/hostname")]
    [InlineData("data\\a.xml")]
    [InlineData("./b.json")]
    [InlineData("")]
    public void PathsThatLeaveTheRoot_AreRejected_AndNeverOpened(string path)
    {
        var (root, source) = Checkout();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(root)!, "outside.txt"), "x");
        var hostile = source with { Files = new[] { new LockedFile(path, new string('0', 64)) } };

        var result = SourceLock.Verify(hostile, root);
        Assert.Equal(SourceStatus.Mismatch, result.Status);
        Assert.Equal(new[] { path }, result.RejectedPaths);
        Assert.Null(SourceLock.SafeResolve(Path.GetFullPath(root), path));
    }

    [Fact]
    public void ALinkOutOfTheRoot_IsRejected()
    {
        var (root, source) = Checkout();
        var outside = Path.Combine(Path.GetTempPath(), "modelsync-outside-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(outside, "secret");
        try
        {
            File.CreateSymbolicLink(Path.Combine(root, "link.txt"), outside);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // links are not available on this platform; nothing to test
        }

        Assert.Null(SourceLock.SafeResolve(Path.GetFullPath(root), "link.txt"));
        Assert.Equal(SourceStatus.Mismatch, SourceLock.Verify(source with { Files = new[] { new LockedFile("link.txt", new string('0', 64)) } }, root).Status);
    }

    [Fact]
    public void ACopyWithoutPinnedHashes_IsOnlyAcquired()
    {
        var (root, source) = Checkout();
        var result = SourceLock.Verify(source with { Files = Array.Empty<LockedFile>() }, root);
        Assert.Equal(SourceStatus.Acquired, result.Status);
        Assert.False(result.Verified);
    }

    [Fact]
    public void TheLockFile_RoundTrips_AndRejectsAnotherSchema()
    {
        var (_, source) = Checkout();
        var path = Path.Combine(Path.GetTempPath(), "modelsync-lock-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, SourceLock.Serialize(new SourceLockFile { Sources = new[] { source } }));
        var read = SourceLock.Read(path);
        Assert.Equal(source.Files, read.Sources.Single().Files);

        File.WriteAllText(path, "{\"schema\":\"something-else\",\"sources\":[]}");
        Assert.Throws<InvalidDataException>(() => SourceLock.Read(path));
    }

    [Fact]
    public void TheCommittedLock_IsWellFormed_AndMarksNoLicenceItDoesNotKnow()
    {
        string? root = null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ModelSync.sln")))
            {
                root = directory.FullName;
                break;
            }
        }

        var file = SourceLock.Read(Path.Combine(root!, "research", "sources.lock.json"));
        Assert.Contains(file.Sources, s => s.Id == "eisenberg2025" && s.Revision == OriginalSource.PinnedRevision && s.Files.Count >= 30);
        Assert.All(file.Sources, s => Assert.True(s.License.Status != "REVIEWED" || !string.IsNullOrWhiteSpace(s.License.Identifier)));
        Assert.All(file.Sources.SelectMany(s => s.Files), f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
    }
}

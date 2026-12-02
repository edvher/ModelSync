using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using ModelSync.Research;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Original;
using Xunit;
using static ModelSync.Tests.Original.OriginalFixtures;

namespace ModelSync.Tests.Original;

/// <summary>The loss-aware adapter for the two source formats, on self-authored inputs.</summary>
public class OriginalAdapterTests
{
    private static readonly Rec Wrapper = new("Class", "SubElementModified", Book, "Book", "Book");

    [Theory]
    [InlineData("{2a33763c-DE84-4b49-A5F2-7C3449CF8C27}", "2A33763C-DE84-4B49-A5F2-7C3449CF8C27")]
    [InlineData("EAID_2A33763C_DE84_4b49_A5F2_7C3449CF8C27", "2A33763C-DE84-4B49-A5F2-7C3449CF8C27")]
    [InlineData("EAPK_2A33763C_DE84_4b49_A5F2_7C3449CF8C27", "2A33763C-DE84-4B49-A5F2-7C3449CF8C27")]
    [InlineData("{enum+enumerationliteral}", null)]
    [InlineData("EAJava_int", null)]
    [InlineData("EAID_src3763C_DE84_4b49_A5F2_7C3449CF8C27", null)]
    [InlineData("", null)]
    public void Identifiers_AreNormalized_OnlyInVerifiedSpellings(string raw, string? expected) =>
        Assert.Equal(expected, UmlGraph.NormalizeGuid(raw));

    [Fact]
    public void BaseModel_IsReadIntoTheProjection_WithEndsAsAssociationProperties()
    {
        var (graph, log) = EaXmiReader.Read(WriteFile(BaseXml()));

        Assert.Empty(log.Unresolved);
        Assert.Equal(11, graph.Nodes.Count); // package, 5 classes, 2 attributes, 1 generalization, 2 associations
        Assert.Equal(UmlKinds.Package, graph.Find(Package)!.Kind);
        Assert.Equal("true", graph.Find(Member)!.Properties["isAbstract"]);
        Assert.Equal("char", graph.Find(Title)!.Properties["type"]);
        Assert.Equal("1", graph.Find(Title)!.Properties["lower"]);
        Assert.Equal(Book, graph.Find(Title)!.OwnerId);
        Assert.False(graph.Find(Isbn)!.Properties.ContainsKey("lower"));

        // The generalization is owned by the specific class and points at the general one.
        Assert.Equal(EBook, graph.Find(EBookIsBook)!.OwnerId);
        Assert.Equal("ref:" + Book, graph.Find(EBookIsBook)!.Properties["general"]);

        // Ends have synthetic ids: they are properties of their association, wherever the export stores them.
        var borrows = graph.Find(MemberLoan)!;
        Assert.Equal(("ref:" + Member, "ref:" + Loan), (borrows.Properties["source"], borrows.Properties["target"]));
        Assert.Equal(("1", "1", "0", "*"), (borrows.Properties["sourceLower"], borrows.Properties["sourceUpper"],
            borrows.Properties["targetLower"], borrows.Properties["targetUpper"]));
        var shelved = graph.Find(BookShelf)!;
        Assert.Equal(("ref:" + Book, "ref:" + Shelf, "0", "1"), (shelved.Properties["source"], shelved.Properties["target"],
            shelved.Properties["targetLower"], shelved.Properties["targetUpper"]));

        // An end stored inside a class is not an attribute of that class.
        Assert.Equal(2, graph.ChildrenOf(Book).Count());
        Assert.True(log.Excluded.Values.Sum() > 0); // the tool extension is excluded by rule, and counted
    }

    [Fact]
    public void ExternalEntities_AreNeverProcessed()
    {
        var hostile = "<?xml version=\"1.0\"?><!DOCTYPE r [<!ENTITY x SYSTEM \"file:///etc/hostname\">]><report xmlns=\"http://www.lieberlieber.com\"><changes>&x;</changes></report>";
        Assert.Throws<XmlException>(() => LemonTreeDiffReader.Read(WriteFile(hostile)));
    }

    [Fact]
    public void AdditionsRemovalsAndPropertyChanges_BecomeEdits_InDependencyOrder()
    {
        const string newClass = "33333333-0000-4000-8000-000000000001";
        const string newAttribute = "33333333-0000-4000-8000-000000000002";
        const string newGeneralization = "33333333-0000-4000-8000-000000000003";
        var diff = Interpret(DiffXml(
            new[]
            {
                new Rec("Generalization", "New", newGeneralization, Props: new[]
                {
                    ("General", "", Ref("Book", Book), "New"), ("Specific", "", Ref("Audio", newClass), "New")
                }, Connected: new[] { newClass, Book }),
                new Rec("Generalization", "Modified", EBookIsBook, Props: new[]
                {
                    ("General", Ref("Book", Book), Ref("Audio", newClass), "Modified"),
                    ("Target", Ref("Book", Book), Ref("Audio", newClass), "Modified"),
                    ("EA Specifics 1.0::PtEndX", "1", "2", "Modified")
                }, Connected: new[] { EBook, newClass })
            },
            (newClass, new[]
            {
                new Rec("Class", "New", newClass, "Audio", "Audio", new[] { ("Name", "", "Audio", "New"), ("IsAbstract", "", "false", "New") }),
                new Rec("Property", "New", newAttribute, "length", "length:int", new[]
                {
                    ("Name", "", "length", "New"), ("EA Specifics 1.0::TypeString", "", "int", "New"),
                    ("Class", "", Ref("Audio", newClass), "New"), ("Lower", "", "1", "New"), ("Upper", "", "1", "New"),
                    ("AggregationKind", "", "None", "New")
                }),
                new Rec("LiteralString", "New", "44444444-0000-4000-8000-000000000001")
            }),
            (Book, new[]
            {
                Wrapper,
                new Rec("Property", "Modified", Title, "caption", "caption:char", new[] { ("Name", "title", "caption", "Modified") }),
                new Rec("Property", "Removed", Isbn, "isbn", "isbn:int")
            })));

        Assert.Equal(ConversionStatus.Converted, diff.Status);
        Assert.Equal(
            new[] { $"Add {newClass}", $"Add {newAttribute}", $"Add {newGeneralization}", $"Set {EBookIsBook}.general", $"Set {Title}.name", $"Remove {Isbn}" },
            diff.Edits.Select(e => e.Kind == EditKind.Set ? $"Set {e.NodeId}.{e.Property}" : $"{e.Kind} {e.NodeId}").ToArray());

        var attribute = diff.Edits.Single(e => e.NodeId == newAttribute).Node!;
        Assert.Equal((newClass, "int", "1", false), (attribute.OwnerId, attribute.Properties["type"], attribute.Properties["lower"],
            attribute.Properties.ContainsKey("aggregation")));
        Assert.Equal("ref:" + newClass, diff.Edits.Single(e => e.NodeId == EBookIsBook).New);

        // Everything that was left out is counted under a stated rule.
        Assert.Contains(diff.Log.Excluded.Keys, k => k.StartsWith("LiteralString", StringComparison.Ordinal));
        Assert.Contains(diff.Log.Excluded.Keys, k => k.StartsWith("SubElementModified", StringComparison.Ordinal));
        Assert.Contains(diff.Log.Excluded.Keys, k => k.StartsWith("diagram", StringComparison.Ordinal));
        Assert.Contains(diff.Log.Excluded.Keys, k => k.StartsWith("tool presentation", StringComparison.Ordinal));
    }

    [Fact]
    public void RetypingAnAttribute_ReplacesAPrimitiveTypeNameByAReference()
    {
        const string enumeration = "33333333-0000-4000-8000-000000000010";
        var diff = Interpret(DiffXml(Array.Empty<Rec>(), (Book, new[]
        {
            new Rec("Property", "Modified", Title, "title", "title:Lang", new[]
            {
                ("EA Specifics 1.0::TypeString", "char", "", "Removed"), ("Type", "", Ref("Lang", enumeration, "Enumeration"), "New")
            })
        })));

        var edit = Assert.Single(diff.Edits);
        Assert.Equal(("type", "char", "ref:" + enumeration), (edit.Property, edit.Old, edit.New));
        Assert.Empty(diff.Mismatches);
    }

    [Fact]
    public void AStatedOldValueThatContradictsTheBase_IsReported_NotAccepted()
    {
        var diff = Interpret(DiffXml(Array.Empty<Rec>(), (Book, new[]
        {
            new Rec("Property", "Modified", Title, "caption", "caption", new[] { ("Name", "heading", "caption", "Modified") })
        })));

        Assert.Equal(ConversionStatus.Partial, diff.Status);
        Assert.Contains(diff.Mismatches, m => m.Contains("heading", StringComparison.Ordinal) && m.Contains("title", StringComparison.Ordinal));
    }

    [Fact]
    public void NewElementsMustBeNew_AndRemovedOnesMustExist()
    {
        var diff = Interpret(DiffXml(Array.Empty<Rec>(), (Book, new[]
        {
            new Rec("Class", "New", Member, "Member", "Member", new[] { ("Name", "", "Member", "New") }),
            new Rec("Property", "Removed", "55555555-0000-4000-8000-000000000001", "ghost", "ghost")
        })));

        Assert.Equal(ConversionStatus.Partial, diff.Status);
        Assert.Equal(2, diff.Mismatches.Count);
        Assert.Empty(diff.Edits);
    }

    [Fact]
    public void AModifiedEnd_ChangesTheBoundsOfTheOneAssociationItCanBeAttributedTo()
    {
        var end = new Rec("ConnectorEnd", "Modified", "66666666-0000-4000-8000-000000000001", Label: ":Loan",
            Props: new[] { ("Lower", "0", "1", "Modified"), ("Upper", "*", "5", "Modified") });
        var touched = new Rec("Association", "SubElementModified", MemberLoan, "borrows", "borrows", Connected: new[] { Member, Loan });
        var diff = Interpret(DiffXml(new[] { touched }, (Member, new[] { end })));

        Assert.Equal(ConversionStatus.Converted, diff.Status);
        Assert.Equal(new[] { "targetLower:0>1", "targetUpper:*>5" },
            diff.Edits.Select(e => $"{e.Property}:{e.Old}>{e.New}").ToArray());
        Assert.All(diff.Edits, e => Assert.Equal(MemberLoan, e.NodeId));
        Assert.Contains(diff.Log.Notes, n => n.Contains("target end", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEndThatCannotBeAttributed_IsUnresolved_NeverGuessed()
    {
        // No association is marked as touched at the enclosing classifier.
        var orphan = Interpret(DiffXml(Array.Empty<Rec>(), (Member, new[]
        {
            new Rec("ConnectorEnd", "Modified", "66666666-0000-4000-8000-000000000002", Label: ":Loan", Props: new[] { ("Upper", "*", "5", "Modified") })
        })));
        Assert.Equal(ConversionStatus.Partial, orphan.Status);
        Assert.Empty(orphan.Edits);

        // The label names neither end.
        var unnamed = Interpret(DiffXml(
            new[] { new Rec("Association", "SubElementModified", MemberLoan, Connected: new[] { Member, Loan }) },
            (Member, new[]
            {
                new Rec("ConnectorEnd", "Modified", "66666666-0000-4000-8000-000000000003", Label: ":Nobody", Props: new[] { ("Upper", "*", "5", "Modified") })
            })));
        Assert.Equal(ConversionStatus.Partial, unnamed.Status);
        Assert.Empty(unnamed.Edits);

        // A removed end without a removed relation.
        var removed = Interpret(DiffXml(Array.Empty<Rec>(), (Member, new[]
        {
            new Rec("ConnectorEnd", "Removed", "66666666-0000-4000-8000-000000000004", Label: ":Loan")
        })));
        Assert.Equal(ConversionStatus.Partial, removed.Status);
    }

    [Fact]
    public void ANewAssociation_TakesItsBoundsFromItsNewEnds()
    {
        const string association = "77777777-0000-4000-8000-000000000001";
        var diff = Interpret(DiffXml(
            new[] { new Rec("Association", "New", association, Props: new[] { ("IsAbstract", "", "false", "New") }, Connected: new[] { Loan, Book }) },
            (Loan, new[]
            {
                new Rec("ConnectorEnd", "New", "77777777-0000-4000-8000-000000000002", Label: ":Book", Props: new[]
                {
                    ("Type", "", Ref("Book", Book), "New"), ("OwningClassifier", "", Ref("Loan", Loan), "New"), ("Lower", "", "1", "New"), ("Upper", "", "*", "New")
                }),
                new Rec("ConnectorEnd", "New", "77777777-0000-4000-8000-000000000003", Label: ":Loan", Props: new[]
                {
                    ("Type", "", Ref("Loan", Loan), "New"), ("OwningClassifier", "", Ref("Book", Book), "New"), ("Lower", "", "0", "New"), ("Upper", "", "1", "New")
                })
            })));

        Assert.Equal(ConversionStatus.Converted, diff.Status);
        var node = Assert.Single(diff.Edits).Node!;
        Assert.Equal(("ref:" + Loan, "ref:" + Book, "0", "1", "1", "*"), (node.Properties["source"], node.Properties["target"],
            node.Properties["sourceLower"], node.Properties["sourceUpper"], node.Properties["targetLower"], node.Properties["targetUpper"]));
    }

    [Fact]
    public void RemovingAClassifier_RemovesWhatItOwns_AndSaysSoWhenTheReportDoesNot()
    {
        var diff = Interpret(DiffXml(Array.Empty<Rec>(), (Book, new[]
        {
            new Rec("Class", "Removed", Book, "Book", "Book"),
            new Rec("Property", "Removed", Isbn, "isbn", "isbn")
        })));

        // isbn is listed; title is not and is removed as an implied edit. Children go before their owner.
        Assert.Equal(new[] { (Title, true), (Isbn, false), (Book, false) }, diff.Edits.Select(e => (e.NodeId, e.Implied)).ToArray());
        Assert.Contains(diff.Log.Notes, n => n.Contains(Title, StringComparison.Ordinal));
    }

    [Fact]
    public void ModelInformationOutsideTheProjection_IsReportedAsLoss()
    {
        var diff = Interpret(DiffXml(Array.Empty<Rec>(), (Book, new[]
        {
            new Rec("Class", "Modified", Book, "Book", "Book", new[] { ("Alias", "B", "Bk", "Modified") }),
            new Rec("Stereotype", "New", "enum+literal", "enum", "enum", new[] { ("Name", "", "enum", "New") })
        })));

        Assert.Equal(ConversionStatus.ConvertedWithLoss, diff.Status);
        Assert.Single(diff.OutOfProfile);
        Assert.Empty(diff.Edits);
        Assert.Contains(diff.Log.Excluded.Keys, k => k.Contains("without a GUID", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnsupportedPropertyChange_MakesTheConversionPartial()
    {
        var diff = Interpret(DiffXml(Array.Empty<Rec>(), (Book, new[]
        {
            new Rec("Property", "Modified", Title, "title", "title", new[] { ("DefaultValue", "", "untitled", "New") })
        })));

        Assert.Equal(ConversionStatus.Partial, diff.Status);
        Assert.Contains(diff.Log.Unresolved, u => u.Contains("DefaultValue", StringComparison.Ordinal));
    }
}

/// <summary>Import as a benchmark case: native encoding, reconstruction check, identity.</summary>
public class OriginalCaseImportTests
{
    private const string NewAttribute = "88888888-0000-4000-8000-000000000001";

    private static string DeleteShelf() => DiffXml(
        new[] { new Rec("Association", "Removed", BookShelf, Connected: new[] { Book, Shelf }) },
        (Shelf, new[] { new Rec("Class", "Removed", Shelf, "Shelf", "Shelf") }));

    private static string ExtendShelf() => DiffXml(Array.Empty<Rec>(), (Shelf, new[]
    {
        new Rec("Property", "New", NewAttribute, "capacity", "capacity:int", new[]
        {
            ("Name", "", "capacity", "New"), ("EA Specifics 1.0::TypeString", "", "int", "New"), ("Class", "", Ref("Shelf", Shelf), "New")
        })
    }));

    private static OriginalCaseImport Import(string root) =>
        OriginalCaseLibrary.Import(new OriginalSource(root, null), "conflict_in_model/T1", "conflict_in_model", new[] { "T" }, "");

    [Fact]
    public void ACase_ReplaysNatively_ToExactlyTheGraphLevelReconstruction()
    {
        var import = Import(WriteSource(BaseXml(), DeleteShelf(), ExtendShelf()));

        Assert.Equal(ConversionStatus.Converted, import.Status);
        Assert.True(import.RoundTrips);
        Assert.Equal(import.Left!.ExpectedGraphHash, import.Left.ReplayedGraphHash);
        Assert.Equal(import.Right!.ExpectedGraphHash, import.Right.ReplayedGraphHash);
        Assert.NotEqual(import.Left.ExpectedGraphHash, import.Right.ExpectedGraphHash);

        // The unchanged native detector sees the delete/modify conflict on the removed class.
        Assert.Equal(1, import.Native!.Mandatory);

        var @case = import.Definition!.Case;
        Assert.Equal(CaseProvenance.SourceReconstructed, @case.Provenance);
        Assert.False(CaseProvenance.IsSynthetic(@case.Provenance));
        Assert.Empty(@case.Requirements); // none in the source: none invented
        Assert.Equal(3, import.Files.Count);
        Assert.All(import.Files, f => Assert.Equal(64, f.Sha256.Length));
        Assert.Equal(import.Files[0].Sha256, @case.Factors["baseSha256"]);
        Assert.Equal("UNKNOWN", @case.Factors["sourceRevision"]);
        Assert.Equal("INCOMPLETE: T", import.OracleStatus); // an unknown family has no authored oracle — and says so
    }

    [Fact]
    public void Import_IsDeterministic_AndTheIdentityFollowsTheSourceBytes()
    {
        var first = Import(WriteSource(BaseXml(), DeleteShelf(), ExtendShelf()));
        var second = Import(WriteSource(BaseXml(), DeleteShelf(), ExtendShelf()));
        Assert.Equal(first.Definition!.Case.ContentHashV2, second.Definition!.Case.ContentHashV2);
        Assert.Equal(64, first.Definition.Case.ContentHashV2.Length);

        // The same model with a different (ignored) tool extension is a different source file, hence a different case.
        var other = Import(WriteSource(BaseXml("<diagrams/>"), DeleteShelf(), ExtendShelf()));
        Assert.Equal(first.BaseGraphHash, other.BaseGraphHash);
        Assert.NotEqual(first.Definition.Case.ContentHashV2, other.Definition!.Case.ContentHashV2);
    }

    [Fact]
    public void AFailedImport_IsReportedAsFailed_AndYieldsNoCase()
    {
        var root = WriteSource(BaseXml(), DeleteShelf(), ExtendShelf());
        File.Delete(Path.Combine(root, "evaluation_examples", "conflict_in_model", "T1", "diff2.xml"));

        var import = Import(root);
        Assert.Equal(ConversionStatus.Failed, import.Status);
        Assert.Null(import.Definition);
        Assert.NotNull(import.Error);

        var malformed = Import(WriteSource("<not-xmi/>", DeleteShelf(), ExtendShelf()));
        Assert.Equal(ConversionStatus.Failed, malformed.Status);
        Assert.Null(malformed.Definition);
    }

    [Fact]
    public void TheSourceIsLocatedOnlyWhereTheOperatorSays()
    {
        Assert.Null(OriginalSource.Locate(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N"))));
        var root = WriteSource(BaseXml(), DeleteShelf(), ExtendShelf());
        var source = OriginalSource.Locate(root);
        Assert.NotNull(source);
        Assert.Null(source!.Revision);

        Directory.CreateDirectory(Path.Combine(root, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(root, ".git", "refs", "heads", "main"), new string('a', 40) + "\n");
        Assert.Equal(new string('a', 40), OriginalSource.ReadRevision(root));

        File.WriteAllText(Path.Combine(root, ".git", "HEAD"), "ref: ../../outside\n");
        Assert.Null(OriginalSource.ReadRevision(root));
    }

    [Fact]
    public void ACaseBuiltFromEdits_GoesThroughTheWholePipeline_OnTheUnchangedEngine()
    {
        var definition = Import(WriteSource(BaseXml(), DeleteShelf(), ExtendShelf())).Definition!;
        var runner = new BenchmarkRunner(() => new ModelSync.Research.Analysis.MockProvider());
        var (record, _, _) = runner.RunAsync(definition, ModelSync.Research.Selection.SelectionMethods.OperationGuided,
            new ExperimentConfig(), 1).GetAwaiter().GetResult();

        Assert.Equal("MERGED", record.Status);
        Assert.True(record.Converged);
        Assert.Equal(1, record.NativeMandatory);
        Assert.Equal(CaseProvenance.SourceReconstructed, record.SourceProvenance);
        Assert.Equal(definition.Case.ContentHashV2, record.CaseHashV2);
    }
}

/// <summary>
/// The ten published cases, against the committed manifest. These tests need a
/// local checkout and are reported as skipped without one.
/// </summary>
public class PublishedCasesTests
{
    private static string RepositoryFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ModelSync.sln")))
            {
                return Path.Combine(new[] { directory.FullName }.Concat(parts).ToArray());
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    [OriginalSourceFact]
    public void AllTenCases_ImportExactlyAsTheCommittedManifestSays()
    {
        var source = OriginalSource.Locate()!;
        Assert.Equal(OriginalSource.PinnedRevision, source.Revision);

        var fresh = JsonNode.Parse(JsonSerializer.Serialize(OriginalReport.BuildManifest(source), Canonical.Json))!;
        var committed = JsonNode.Parse(File.ReadAllText(RepositoryFile("research", "original", "manifest.json")))!;
        Assert.Equal(Canonical.SerializeNode(committed), Canonical.SerializeNode(fresh));
    }

    [OriginalSourceFact]
    public void EveryCase_IsImported_RoundTrips_AndHasAnAuthoredOracle()
    {
        var imports = OriginalCaseLibrary.ImportAll(OriginalSource.Locate()!);

        Assert.Equal(10, imports.Count);
        Assert.All(imports, i =>
        {
            Assert.NotNull(i.Definition);
            Assert.True(i.RoundTrips, i.Id);
            Assert.Equal("AUTHORED", i.OracleStatus);
            Assert.Empty(i.Left!.Interpretation.Log.Unresolved);
            Assert.Empty(i.Right!.Interpretation.Log.Unresolved);
            Assert.Empty(i.Left.Interpretation.Mismatches);
            Assert.Empty(i.Right.Interpretation.Mismatches);
            Assert.Equal(i.Families.Count, i.Definition!.Oracle.Conflicts.Count(c => c.Origin == OriginalOracles.Published));
        });

        // OV1 is the syntactic family: the native detector finds it without any analyst.
        Assert.All(imports.Where(i => i.Families.Contains("OV1")), i => Assert.True(i.Native!.Mandatory >= 1));
        // The other isolated families carry no mandatory native conflict — except OV2, whose published
        // change reports also contain a delete/modify on an association (listed as artifact-observed).
        Assert.All(imports.Where(i => i.Families.Count == 1 && i.Families[0] is "OV3" or "OV4" or "V1" or "V2"),
            i => Assert.Equal(0, i.Native!.Mandatory));
        var ov2 = imports.Single(i => i.Id == "orig-ov2");
        Assert.Equal(1, ov2.Native!.Mandatory);
        Assert.Single(ov2.Definition!.Oracle.Conflicts, c => c.Origin == OriginalOracles.ArtifactObserved);
    }

    [OriginalSourceFact]
    public async Task NoPrompt_OfAnyArm_ContainsCaseLabelsPathsHashesOrOracleContent()
    {
        var source = OriginalSource.Locate()!;
        foreach (var import in OriginalCaseLibrary.ImportAll(source))
        {
            var definition = import.Definition!;
            var forbidden = new List<string>
            {
                definition.Case.Id, "orig-", "truth-", "conflict_in_model", "evaluation_examples", source.Root,
                OriginalOracles.Published, OriginalOracles.ArtifactObserved, CaseProvenance.SourceReconstructed,
                definition.Case.Title, definition.Case.ContentHashV2, definition.Oracle.Hash, OriginalCaseLibrary.AdapterVersion
            };
            forbidden.AddRange(import.Files.Select(f => f.Sha256));
            forbidden.AddRange(definition.Oracle.AllowedOutcomes.Select(o => o.Note).Where(n => n.Length > 0));

            var requests = 0;
            foreach (var method in ModelSync.Research.Selection.SelectionMethods.Known)
            {
                var provider = new ModelSync.Tests.Research.HybridProvider(payload => ModelSync.Tests.Research.HybridProvider.Ok(
                    ModelSync.Tests.Research.HybridProvider.Decision(payload, "LEFT", ModelSync.Tests.Research.HybridProvider.PlanId(payload, "LEFT"))));
                var runtime = CaseRuntime.Materialize(definition.Case);
                await new ModelSync.Research.Pipeline.ResearchPipeline(provider).RunAsync(runtime.Service, CaseRuntime.LeftWorkspace,
                    new ModelSync.Research.Pipeline.PipelineOptions
                    {
                        Method = method,
                        Context = new ModelSync.Research.Context.ContextPolicy { IncludeStaticHints = true, MaxScopedInputTokens = 200_000 }
                    });

                requests += provider.Requests.Count;
                foreach (var request in provider.Requests)
                {
                    var text = request.SystemPrompt + string.Join("\n", request.DataMessages);
                    Assert.All(forbidden, f => Assert.DoesNotContain(f, text, StringComparison.Ordinal));
                    // Family labels of the publication never occur in the model itself.
                    Assert.DoesNotMatch(@"\b(OV[1-4]|V[12])\b", text);
                }
            }

            Assert.True(requests > 0, definition.Case.Id); // the check must have looked at something
        }
    }

    [OriginalSourceFact]
    public void TheReferenceArm_BuildsEveryPublishedPrompt_AndKeepsPublishedOutputsApart()
    {
        var source = OriginalSource.Locate()!;
        var report = OriginalReport.BuildReference(source);

        Assert.Equal("NOT_RUN", report.Status);
        Assert.Empty(report.Errors);
        Assert.Equal(20, report.Prompts.Count); // ten cases, with and without the lexicon
        Assert.All(report.Prompts.GroupBy(p => p.CaseDirectory), g => Assert.True(
            g.Single(p => p.Variant == "primed").EstimatedInputTokens > g.Single(p => p.Variant == "plain").EstimatedInputTokens));
        Assert.Equal(16, report.Published.Count);

        // The prompt is the published one: instructions from the notebook, lexicon embedded, labelled inputs.
        var config = ReferenceOriginal.LoadConfig(source);
        var prompt = ReferenceOriginal.BuildPrompt(source, config, "conflict_in_model/OV1", primed: true);
        Assert.StartsWith("base_model: '<umlModel>", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("diff_a: '<changes>", prompt.UserPrompt, StringComparison.Ordinal);
        Assert.Contains("'''", prompt.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("diagram", prompt.UserPrompt, StringComparison.Ordinal);
        // Published responses are not part of any prompt.
        Assert.DoesNotContain("resolution_options", prompt.UserPrompt, StringComparison.Ordinal);
    }
}

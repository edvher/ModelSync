using System.Text;
using System.Text.Json.Nodes;
using ModelSync.Research.Corpus.Ingestion;
using ModelSync.Research.Corpus.Mapping;
using ModelSync.Research.Corpus.Reporting;
using ModelSync.Research.Corpus.Runner;
using Xunit;

namespace ModelSync.Tests.Corpus;

/// <summary>
/// The sweep runner end to end on a tiny self-built corpus: stage results stay
/// explicit, a broken file does not stop the run, outputs are complete and
/// reproducible, and resume only reuses results of the same input and code.
/// </summary>
public class CoverageRunnerTests
{
    private const string LibraryId = "repo-ecore-all/data/alice/lib/model/library.ecore";
    private const string ShelfId = "repo-ecore-all/data/bob/other/library.ecore";
    private const string UnboundId = "repo-ecore-all/data/carol/broken/unbound.ecore";
    private const string UnknownFeatureId = "repo-ecore-all/data/dave/odd/unknownFeature.ecore";

    private static FileResult Result(CoverageRun run, string id) => run.Results.Single(r => r.ModelId == id);

    /// <summary>Splits one CSV record, honouring quoted fields.</summary>
    private static List<string> CsvFields(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }

    [Fact]
    public void EveryFileGetsEveryStage_AndFailuresLeaveLaterStagesExplicitlyNotRun()
    {
        using var temp = new TempCorpus();
        var (run, source) = temp.RunStandard();
        using var _ = source;

        Assert.Equal(4, run.Results.Count);
        Assert.All(run.Results, r => Assert.Equal(Stages.All.OrderBy(s => s, StringComparer.Ordinal), r.Stages.Keys));

        // Malformed XML: fails at the XML stage; nothing downstream is a pass or silently missing.
        var unbound = Result(run, UnboundId);
        Assert.Equal(StageStatus.Pass, unbound.Stage(Stages.Discovered).Status);
        Assert.Equal(StageStatus.Failed, unbound.Stage(Stages.XmlParsed).Status);
        Assert.Equal("XmlException", unbound.Stage(Stages.XmlParsed).ErrorType);
        Assert.Contains("xsi", unbound.Stage(Stages.XmlParsed).Detail);
        foreach (var stage in new[] { Stages.EcoreLoaded, Stages.ReferencesResolved, Stages.Mapped, Stages.FidelityChecked, Stages.InstanceConstruction, Stages.NativeEditReplay })
        {
            Assert.Equal(StageStatus.NotRun, unbound.Stage(stage).Status);
        }

        Assert.Equal("ERROR", unbound.Category);
        Assert.False(unbound.ProfileSupported);
        Assert.Contains(unbound.Errors, e => e is { Stage: Stages.XmlParsed, Category: "XML_NOT_WELL_FORMED" });

        // Well-formed XML that is not valid Ecore: a different layer fails.
        var unknown = Result(run, UnknownFeatureId);
        Assert.Equal(StageStatus.Pass, unknown.Stage(Stages.XmlParsed).Status);
        Assert.Equal(StageStatus.Failed, unknown.Stage(Stages.EcoreLoaded).Status);
        Assert.Equal(StageStatus.NotRun, unknown.Stage(Stages.Mapped).Status);
        Assert.Equal(1, unknown.DiagnosticCodes["UNKNOWN_FEATURE"]);
        Assert.Equal("ERROR", unknown.Category);

        // The library: all stages pass, but it is not exact — ordered sets are approximated and it has a bag.
        var library = Result(run, LibraryId);
        foreach (var stage in new[] { Stages.XmlParsed, Stages.EcoreLoaded, Stages.ReferencesResolved, Stages.Mapped, Stages.FidelityChecked, Stages.InstanceConstruction, Stages.NativeEditReplay })
        {
            Assert.Equal(StageStatus.Pass, library.Stage(stage).Status);
        }

        Assert.Equal(StageStatus.NotRun, library.Stage(Stages.ConstraintsChecked).Status);
        Assert.Equal("UNSUPPORTED", library.Category);
        Assert.False(library.StrictExact);
        Assert.False(library.ProfileExact);
        Assert.True(library.ProfileSupported);
        Assert.Contains("collection.bag", library.OutOfProfileConstructs);
        Assert.Equal(0, library.FidelityMismatches);
        Assert.Equal(13, library.Features.Count);

        // The second "library.ecore" is a different model; its supertype is resolved in the first file.
        var shelf = Result(run, ShelfId);
        Assert.Equal(StageStatus.Pass, shelf.Stage(Stages.ReferencesResolved).Status);
        Assert.Equal(1, shelf.ReferencesResolvedCorpus);
        Assert.Equal(StageStatus.Pass, shelf.Stage(Stages.NativeEditReplay).Status);
        Assert.True(shelf.StrictExact);                 // a class and a resolved supertype: nothing approximated
        Assert.False(shelf.StrictExactWithEnforcement); // but type conformance of the supertype is not enforced
    }

    [Fact]
    public void AFileWithOnlyExactConstructs_IsStrictExact_ButNotExactOnEnforcement()
    {
        using var temp = new TempCorpus();
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["repo-ecore-all/data/a/exact.ecore"] = Fixtures.Package($"""
                <eClassifiers xsi:type="ecore:EClass" name="A">
                  <eStructuralFeatures xsi:type="ecore:EAttribute" name="label" lowerBound="1" eType="{Fixtures.EString}"/>
                  <eStructuralFeatures xsi:type="ecore:EAttribute" name="notes" unique="false" upperBound="-1" eType="{Fixtures.EString}"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="peers" ordered="false" upperBound="-1" eType="#//A"/>
                </eClassifiers>
                """),
            ["repo-ecore-all/data/a/empty.ecore"] = Fixtures.Package("<eClassifiers xsi:type=\"ecore:EClass\" name=\"Marker\"/>"),
            ["repo-ecore-all/data/a/unresolved.ecore"] = Fixtures.Package(
                "<eClassifiers xsi:type=\"ecore:EClass\" name=\"A\" eSuperTypes=\"http://www.eclipse.org/uml2/5.0.0/UML#//Class\"/>")
        };
        using var source = CorpusSource.Open(temp.CreateZip("m.zip", files, temp.CreateDatabase("ecore.db", files.Keys)));
        var run = new CoverageRunner(source, DatasetManifest.Build(source, null), new CoverageOptions { Workers = 1 }).Run();

        var exact = Result(run, "repo-ecore-all/data/a/exact.ecore");
        Assert.Equal("EXACT", exact.Category);
        Assert.True(exact.StrictExact);
        Assert.True(exact.ProfileExact);
        Assert.True(exact.ProfileSupported);
        Assert.Equal("EXACT", exact.WorstRepresentation);
        Assert.Equal("UNSUPPORTED", exact.WorstEnforcement);   // required bound, value kinds, reference targets
        Assert.False(exact.StrictExactWithEnforcement);

        // Nothing to enforce in a class without features.
        Assert.True(Result(run, "repo-ecore-all/data/a/empty.ecore").StrictExactWithEnforcement);

        // An unresolved reference keeps a file out of every coverage verdict, although it is imported.
        var unresolved = Result(run, "repo-ecore-all/data/a/unresolved.ecore");
        Assert.Equal(StageStatus.Partial, unresolved.Stage(Stages.ReferencesResolved).Status);
        Assert.Equal(StageStatus.Pass, unresolved.Stage(Stages.Mapped).Status);
        Assert.Equal(StageStatus.Pass, unresolved.Stage(Stages.FidelityChecked).Status);
        Assert.Equal(StageStatus.NotFeasible, unresolved.Stage(Stages.InstanceConstruction).Status);
        Assert.Equal(StageStatus.NotAttempted, unresolved.Stage(Stages.NativeEditReplay).Status);
        Assert.Equal("UNRESOLVED", unresolved.Category);
        Assert.False(unresolved.ProfileSupported);
        Assert.Contains(unresolved.Errors, e => e.Category == "UNRESOLVED_REFERENCE:ExternalNotAvailable");
    }

    [Fact]
    public void Outputs_HaveOneRowPerFile_FailuresIncluded_AndAreReproducibleApartFromTimings()
    {
        using var temp = new TempCorpus();
        string[] WriteRun(string name)
        {
            var (run, source) = temp.RunStandard();
            using var _ = source;
            var output = temp.PathOf(name);
            CoverageReport.WriteAll(run, output, new RunEnvironment("abc123", false, "test command"), featureDetail: true);
            return new[]
            {
                CoverageReport.ManifestFile, CoverageReport.CoverageFile, CoverageReport.FeaturesFile,
                CoverageReport.FeatureDetailFile, CoverageReport.ErrorsFile, CoverageReport.SummaryFile, CoverageReport.ReportFile
            }.Select(f => Path.Combine(output, f)).ToArray();
        }

        var first = WriteRun("out1");
        var second = WriteRun("out2");
        Assert.All(first, f => Assert.True(File.Exists(f), f));

        // Manifest, construct table, errors and feature detail carry no timing: byte-identical between runs.
        foreach (var index in new[] { 0, 2, 3, 4 })
        {
            Assert.Equal(File.ReadAllText(first[index]), File.ReadAllText(second[index]));
        }

        // Coverage CSV: one row per corpus member, sorted, failures included; identical once timing columns are dropped.
        var lines = File.ReadAllLines(first[1]);
        var header = lines[0].Split(',');
        Assert.Equal(5, lines.Length);
        Assert.Equal(new[] { LibraryId, ShelfId, UnboundId, UnknownFeatureId }, lines.Skip(1).Select(l => CsvFields(l)[0]));
        Assert.Contains("xml_parsed", header);
        Assert.Contains("native_edit_replay_ms", header);
        string WithoutTimings(string path) => string.Join('\n', File.ReadAllLines(path)
            .Select(l => string.Join('\t', CsvFields(l).Where((_, i) => !header[i].EndsWith("_ms", StringComparison.Ordinal)))));
        Assert.All(lines, l => Assert.Equal(header.Length, CsvFields(l).Count));
        Assert.Equal(WithoutTimings(first[1]), WithoutTimings(second[1]));

        var summary = JsonNode.Parse(File.ReadAllText(first[5]))!;
        Assert.Equal(4, summary["denominators"]!["files_in_this_run"]!.GetValue<int>());
        Assert.Equal(4, summary["inventory"]!["raw_ecore_files"]!.GetValue<int>());
        Assert.Equal(5, summary["inventory"]!["models_table_rows_not_a_denominator"]!.GetValue<int>());
        Assert.Equal(3, summary["stages"]![Stages.XmlParsed]!["pass"]!.GetValue<int>());
        Assert.Equal(2, summary["stages"]![Stages.EcoreLoaded]!["pass"]!.GetValue<int>());
        Assert.Equal(4, summary["stages"]![Stages.EcoreLoaded]!["full_denominator"]!.GetValue<int>());
        Assert.Equal(3, summary["stages"]![Stages.EcoreLoaded]!["conditional_denominator"]!.GetValue<int>());
        Assert.Equal(0.5, summary["stages"]![Stages.EcoreLoaded]!["pass_rate_full"]!.GetValue<double>());
        Assert.Null(summary["stages"]![Stages.ConstraintsChecked]!["pass_rate_conditional"]); // 0/0 is null, not 0 or 1
        Assert.Equal(UnboundId, summary["errors"]!["xml_failures"]![0]!["model_id"]!.GetValue<string>());
        Assert.Equal("abc123", summary["code"]!["git_commit"]!.GetValue<string>());
        Assert.Equal(EcoreProfile.Id, summary["code"]!["profile_id"]!.GetValue<string>());

        // The comparison table carries the published figures as theirs and N/A where stages are not equivalent.
        var rows = summary["comparison_with_arachne"]!["rows"]!.AsArray();
        Assert.Contains(rows, r => r!["arachne_published"]?.GetValue<int>() == 2699);
        Assert.Contains(rows, r => r!["arachne_published"]?.GetValue<int>() == 2376 && r["modelsync_measured"] is null);
        var report = File.ReadAllText(first[6]);
        Assert.Contains("| generated and compiled (Arachne); not applicable to ModelSync, which generates no code | 2,376 | N/A | no |", report);
        Assert.Contains("No superiority claim", report);

        // The construct table has one row per profile rule with its occurrences.
        var features = File.ReadAllLines(first[2]);
        Assert.Equal(EcoreProfile.Rules.Count + 1, features.Length);
        Assert.Contains(features, l => l.StartsWith("collection.orderedSet,true,APPROXIMATED,UNSUPPORTED,APPROXIMATED,3,1,", StringComparison.Ordinal));
        Assert.Contains(features, l => l.StartsWith("collection.bag,false,UNSUPPORTED,UNSUPPORTED,UNSUPPORTED,1,1,", StringComparison.Ordinal));
    }

    [Fact]
    public void Resume_ReusesResultsOfTheSameInputAndCode_AndNothingElse()
    {
        using var temp = new TempCorpus();
        var work = temp.PathOf("work");
        var options = new CoverageOptions { Workers = 1, WorkDirectory = work };

        var (first, source1) = temp.RunStandard(options);
        source1.Dispose();
        Assert.Equal(0, first.ResumedFiles);
        Assert.True(File.Exists(Path.Combine(work, "coverage-checkpoint.jsonl")));
        Assert.True(File.Exists(Path.Combine(work, "progress.log")));

        var (resumed, source2) = temp.RunStandard(options with { Resume = true });
        source2.Dispose();
        Assert.Equal(4, resumed.ResumedFiles);
        Assert.Equal(first.RunIdentity, resumed.RunIdentity);
        Assert.Equal(
            first.Results.Select(r => (r.ModelId, r.Category, r.ImportStateDigest, r.Exercise?.StateDigest)),
            resumed.Results.Select(r => (r.ModelId, r.Category, r.ImportStateDigest, r.Exercise?.StateDigest)));
        Assert.Equal(first.Results.Sum(r => r.Features.Count), resumed.Results.Sum(r => r.Features.Count));

        // A different configuration is a different identity: the checkpoint is ignored.
        var (other, source3) = temp.RunStandard(options with { Resume = true, Seed = 7 });
        source3.Dispose();
        Assert.Equal(0, other.ResumedFiles);
        Assert.NotEqual(first.RunIdentity, other.RunIdentity);

        // Without --resume nothing is reused either.
        var (fresh, source4) = temp.RunStandard(options with { Seed = 7 });
        source4.Dispose();
        Assert.Equal(0, fresh.ResumedFiles);
    }

    [Fact]
    public void PilotSample_IsStableForASeed_AndInventoryProcessesNothing()
    {
        using var temp = new TempCorpus();
        var files = Enumerable.Range(0, 40).ToDictionary(
            i => $"repo-ecore-all/data/gen/m{i:D2}/model.ecore",
            i => Fixtures.Package($"<eClassifiers xsi:type=\"ecore:EClass\" name=\"C{i}\"/>", "g" + i),
            StringComparer.Ordinal);
        using var source = CorpusSource.Open(temp.CreateZip("m.zip", files, temp.CreateDatabase("ecore.db", files.Keys)));
        var manifest = DatasetManifest.Build(source, null);

        var pilot = CoverageRunner.SelectPilot(manifest.Entries, 42, 10).Select(e => e.ModelId).ToList();
        var again = CoverageRunner.SelectPilot(manifest.Entries.Reverse().ToList(), 42, 10).Select(e => e.ModelId).ToList();
        var otherSeed = CoverageRunner.SelectPilot(manifest.Entries, 43, 10).Select(e => e.ModelId).ToList();
        Assert.Equal(10, pilot.Count);
        Assert.Equal(pilot, again);
        Assert.NotEqual(pilot, otherSeed);
        Assert.Equal(pilot.OrderBy(p => p, StringComparer.Ordinal), pilot);

        var run = new CoverageRunner(source, manifest, new CoverageOptions { Mode = CoverageMode.Pilot, PilotSize = 10, Workers = 2 }).Run();
        Assert.Equal(pilot, run.Results.Select(r => r.ModelId));

        var inventory = new CoverageRunner(source, manifest, new CoverageOptions { Mode = CoverageMode.Inventory }).Run();
        Assert.Empty(inventory.Results);
        var output = temp.PathOf("inventory");
        CoverageReport.WriteAll(inventory, output, new RunEnvironment(null, null, "inventory"), featureDetail: false);
        Assert.True(File.Exists(Path.Combine(output, CoverageReport.ManifestFile)));
        Assert.False(File.Exists(Path.Combine(output, CoverageReport.CoverageFile)));
        Assert.Equal(40, File.ReadAllLines(Path.Combine(output, CoverageReport.ManifestFile)).Length);
    }

    [Fact]
    public void AFileThatExceedsItsTimeBudget_IsATimeout_AndTheSweepContinues()
    {
        using var temp = new TempCorpus();
        var big = new StringBuilder();
        for (var i = 0; i < 6000; i++)
        {
            big.Append("<eClassifiers xsi:type=\"ecore:EClass\" name=\"C").Append(i).Append("\"><eStructuralFeatures xsi:type=\"ecore:EAttribute\" name=\"a\" eType=\"")
                .Append(Fixtures.EString).Append("\"/></eClassifiers>\n");
        }

        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["repo-ecore-all/data/a/big.ecore"] = Fixtures.Package(big.ToString()),
            ["repo-ecore-all/data/a/small.ecore"] = Fixtures.Package("<eClassifiers xsi:type=\"ecore:EClass\" name=\"A\"/>")
        };
        using var source = CorpusSource.Open(temp.CreateZip("m.zip", files, temp.CreateDatabase("ecore.db", files.Keys)));
        var manifest = DatasetManifest.Build(source, null);

        // One millisecond is not enough for 6,000 classes; the pipeline must notice at one of its checkpoints.
        var run = new CoverageRunner(source, manifest, new CoverageOptions { Workers = 1, TimeoutMs = 1 }).Run();

        var result = Result(run, "repo-ecore-all/data/a/big.ecore");
        var timedOut = result.Stages.Where(s => s.Value.Status == StageStatus.Timeout).ToList();
        Assert.Single(timedOut);
        Assert.Equal("Timeout", timedOut[0].Value.ErrorType);
        Assert.Contains(result.Errors, e => e.Category == "TIMEOUT");
        Assert.NotEqual(StageStatus.Pass, result.Stage(Stages.NativeEditReplay).Status);
        Assert.False(result.ProfileSupported);
        Assert.Contains(result.Category, new[] { "UNASSESSED", "ERROR" });
        Assert.Equal(2, run.Results.Count);
    }

    [RealArchiveFact]
    public void RealArchive_SimpleTree_IsRecordedAsAnXmlFailure_NotRepairedOrDropped()
    {
        const string id = "repo-ecore-all/data/srijanighosh87/MasterThesisDev/com.kaleidoscope.core.aux.simpletree/model/SimpleTree.ecore";
        using var source = CorpusSource.Open(RealArchiveFactAttribute.ArchivePath!);
        var manifest = DatasetManifest.Build(source, null);
        var entry = manifest.Entries.Single(e => e.ModelId == id);

        var result = new CoverageRunner(source, manifest, new CoverageOptions()).ProcessFile(entry);

        Assert.Equal(StageStatus.Failed, result.Stage(Stages.XmlParsed).Status);
        Assert.Equal(StageStatus.NotRun, result.Stage(Stages.EcoreLoaded).Status);
        Assert.Equal("ERROR", result.Category);
    }
}

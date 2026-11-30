using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelSync.Research.Corpus.Ingestion;
using ModelSync.Research.Corpus.Mapping;
using ModelSync.Research.Corpus.Runner;

namespace ModelSync.Research.Corpus.Reporting;

/// <summary>Facts about the run that the library cannot know by itself.</summary>
public sealed record RunEnvironment(string? GitCommit, bool? GitDirty, string Command);

/// <summary>
/// Writes the result files of a coverage run. Every number is aggregated from
/// the per-file <see cref="FileResult"/> rows of this run — the writer has no
/// other source — and every rate is printed with its numerator and
/// denominator. A ratio with a zero denominator is <c>null</c>, not 0 or 1.
/// The published Arachne figures are constants of the comparison table and are
/// labelled as theirs.
/// </summary>
public static class CoverageReport
{
    public const string ManifestFile = "dataset-manifest.jsonl";
    public const string CoverageFile = "modelset-coverage.csv";
    public const string FeaturesFile = "modelset-features.csv";
    public const string FeatureDetailFile = "modelset-feature-detail.csv";
    public const string ErrorsFile = "modelset-errors.jsonl";
    public const string SummaryFile = "modelset-summary.json";
    public const string ReportFile = "modelset-report.md";

    // Olivier et al., MODELS 2026, Table 2 — Arachne's pipeline, not ModelSync's.
    private const int ArachneFiles = 5475;
    private const int ArachneParsed = 2699;
    private const int ArachneGeneratedCompiled = 2376;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void WriteAll(CoverageRun run, string outputDirectory, RunEnvironment environment, bool featureDetail)
    {
        Directory.CreateDirectory(outputDirectory);
        run.Manifest.WriteJsonl(Path.Combine(outputDirectory, ManifestFile));
        var summary = BuildSummary(run, environment);
        var json = summary.ToJsonString(Indented);
        File.WriteAllText(Path.Combine(outputDirectory, SummaryFile), json + "\n", Utf8);

        // The report is rendered from the serialized summary, so it cannot contain a number the JSON does not.
        File.WriteAllText(Path.Combine(outputDirectory, ReportFile), BuildMarkdown(JsonNode.Parse(json)!.AsObject()), Utf8);
        if (run.Options.Mode == CoverageMode.Inventory)
        {
            return;
        }

        WriteCoverageCsv(run, Path.Combine(outputDirectory, CoverageFile));
        WriteFeaturesCsv(run, Path.Combine(outputDirectory, FeaturesFile));
        WriteErrorsJsonl(run, Path.Combine(outputDirectory, ErrorsFile));
        if (featureDetail)
        {
            WriteFeatureDetailCsv(run, Path.Combine(outputDirectory, FeatureDetailFile));
        }
    }

    // ------------------------------------------------------------------ CSV / JSONL

    private static string Csv(object? value)
    {
        var text = value switch
        {
            null => string.Empty,
            bool b => b ? "true" : "false",
            double d => d.ToString("0.###", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
        return text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private static StreamWriter Open(string path) => new(path, append: false, Utf8) { NewLine = "\n" };

    private static readonly (string Column, string Construct)[] ConstructColumns =
    {
        ("packages", "package"), ("classes_concrete_declared", "class.concrete"), ("classes_abstract", "class.abstract"),
        ("classes_interface", "class.interface"), ("datatypes", "datatype.custom"), ("enums", "enum"),
        ("attributes", "attribute"), ("references_containment", "reference.containment"), ("references_cross", "reference.cross"),
        ("references_with_opposite", "reference.opposite"), ("operations", "operation"), ("annotations", "annotation"),
        ("collection_single", "collection.single"), ("collection_list", "collection.list"), ("collection_set", "collection.set"),
        ("collection_ordered_set", "collection.orderedSet"), ("collection_bag", "collection.bag"),
        ("collection_prohibited", "collection.prohibited"), ("collection_unspecified", "collection.unspecified"),
        ("collection_invalid", "collection.invalid")
    };

    private static void WriteCoverageCsv(CoverageRun run, string path)
    {
        using var writer = Open(path);
        var header = new List<string> { "model_id", "sha256", "size_bytes", "category", "strict_exact", "strict_exact_with_enforcement", "profile_exact", "profile_supported" };
        foreach (var stage in Stages.All)
        {
            header.Add(stage);
            header.Add(stage + "_ms");
            header.Add(stage + "_error");
        }

        header.AddRange(new[] { "diagnostic", "has_xmi_root", "roots", "objects", "load_errors", "load_warnings" });
        header.AddRange(ConstructColumns.Select(c => c.Column));
        header.AddRange(new[]
        {
            "structural_features", "refs_total", "refs_local", "refs_builtin", "refs_other_corpus_file", "refs_unresolved",
            "worst_representation", "worst_representation_in_profile", "worst_enforcement", "worst_operations", "out_of_profile_constructs",
            "import_operations", "fidelity_objects", "fidelity_attributes", "fidelity_references", "fidelity_targets_confirmed",
            "fidelity_targets_not_checkable", "fidelity_mismatches",
            "classes_total", "classes_concrete", "classes_constructed", "classes_not_feasible", "classes_unsupported", "classes_failed",
            "instances_created", "features_exercised", "features_passed", "features_failed", "features_not_feasible",
            "features_unsupported", "features_skipped", "native_operations", "replay_equal", "commit_checkout_equal", "total_ms"
        });
        writer.WriteLine(string.Join(',', header));

        foreach (var r in run.Results)
        {
            var row = new List<object?> { r.ModelId, r.Sha256, r.SizeBytes, r.Category, r.StrictExact, r.StrictExactWithEnforcement, r.ProfileExact, r.ProfileSupported };
            string? diagnostic = null;
            foreach (var stage in Stages.All)
            {
                var s = r.Stage(stage);
                row.Add(s.Status);
                row.Add(s.ElapsedMs);
                row.Add(s.ErrorType);
                if (diagnostic is null && s.Status is StageStatus.Failed or StageStatus.Timeout)
                {
                    diagnostic = stage + ": " + s.Detail;
                }
            }

            row.Add(diagnostic);
            row.Add(r.HasXmiRoot);
            row.Add(r.Roots);
            row.Add(r.Objects);
            row.Add(r.LoadErrors);
            row.Add(r.LoadWarnings);
            row.AddRange(ConstructColumns.Select(c => (object?)r.Count(c.Construct)));
            var e = r.Exercise;
            row.AddRange(new object?[]
            {
                r.Features.Count, r.ReferencesTotal, r.ReferencesResolvedLocal, r.ReferencesResolvedBuiltin, r.ReferencesResolvedCorpus, r.ReferencesUnresolved,
                r.WorstRepresentation, r.WorstRepresentationInProfile, r.WorstEnforcement, r.WorstOperations, string.Join('|', r.OutOfProfileConstructs),
                r.ImportOperations, r.FidelityObjects, r.FidelityAttributes, r.FidelityReferences, r.FidelityTargetsConfirmed,
                r.FidelityTargetsNotCheckable, r.FidelityMismatches,
                e?.ClassesTotal, e?.ClassesConcrete, e?.ClassesConstructed, e?.ClassesNotFeasible, e?.ClassesUnsupported, e?.ClassesFailed,
                e?.InstancesCreated, e?.FeaturesExercised, e?.FeaturesPassed, e?.FeaturesFailed, e?.FeaturesNotFeasible,
                e?.FeaturesUnsupported, e?.FeaturesSkipped, e?.OperationsApplied, e?.ReplayEqual, e?.CommitCheckoutEqual, r.TotalMs
            });
            writer.WriteLine(string.Join(',', row.Select(Csv)));
        }
    }

    private static void WriteFeaturesCsv(CoverageRun run, string path)
    {
        using var writer = Open(path);
        writer.WriteLine("construct,in_profile,representation,enforcement,operations,occurrences,files,reason");
        foreach (var rule in EcoreProfile.Rules)
        {
            var occurrences = run.Results.Sum(r => (long)r.Count(rule.Key));
            var files = run.Results.Count(r => r.Count(rule.Key) > 0);
            writer.WriteLine(string.Join(',', new object?[]
            {
                rule.Key, rule.InProfile, rule.Representation.ToString(), rule.Enforcement.ToString(), rule.Operations.ToString(),
                occurrences, files, rule.Reason
            }.Select(Csv)));
        }
    }

    private static void WriteFeatureDetailCsv(CoverageRun run, string path)
    {
        using var writer = Open(path);
        writer.WriteLine("model_id,location,element_id,kind,lower_bound,upper_bound,ordered,unique,collection_semantics,native_kind,value_type,type,constructs,representation,enforcement,operations");
        foreach (var r in run.Results)
        {
            foreach (var f in r.Features)
            {
                writer.WriteLine(string.Join(',', new object?[]
                {
                    r.ModelId, f.Location, f.ElementId, f.Kind, f.Lower, f.Upper, f.Ordered, f.Unique, f.Semantics, f.NativeKind,
                    f.ValueType, f.TypeLabel, f.Constructs, f.Representation, f.Enforcement, f.Operations
                }.Select(Csv)));
            }
        }
    }

    private static void WriteErrorsJsonl(CoverageRun run, string path)
    {
        using var writer = Open(path);
        foreach (var r in run.Results)
        {
            foreach (var error in r.Errors)
            {
                var node = new JsonObject
                {
                    ["model_id"] = r.ModelId,
                    ["stage"] = error.Stage,
                    ["category"] = error.Category,
                    ["count"] = error.Count,
                    ["diagnostic"] = error.Diagnostic
                };
                writer.WriteLine(node.ToJsonString(Compact));
            }
        }
    }

    // ------------------------------------------------------------------ summary

    private static JsonNode? Rate(long numerator, long denominator) =>
        denominator == 0 ? null : JsonValue.Create(Math.Round((double)numerator / denominator, 4));

    private static JsonObject Ratio(long numerator, long denominator) => new()
    {
        ["count"] = numerator,
        ["denominator"] = denominator,
        ["rate"] = Rate(numerator, denominator)
    };

    private static JsonArray List(IEnumerable<string> values, int limit = 50)
    {
        var array = new JsonArray();
        foreach (var value in values.Take(limit))
        {
            array.Add(value);
        }

        return array;
    }

    public static JsonObject BuildSummary(CoverageRun run, RunEnvironment environment)
    {
        var manifest = run.Manifest;
        var identity = manifest.Identity;
        var results = run.Results;
        var n = results.Count;
        var corpus = manifest.Entries.Count;

        var summary = new JsonObject
        {
            ["schema"] = "modelsync-modelset-summary/1",
            ["result_kind"] = "MEASURED (offline, deterministic, no LLM, no network). Applicability evidence for the native model representation; not a merge or conflict-resolution result.",
            ["mode"] = run.Options.Mode.ToString().ToLowerInvariant(),
            ["command"] = environment.Command,
            ["started_utc"] = run.StartedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        };

        summary["provenance"] = new JsonObject
        {
            ["dataset"] = new JsonObject
            {
                ["name"] = "ModelSet v0.9.4 (supplied archive; hash of the supplied file, not a verified upstream checksum)",
                ["kind"] = manifest.DatasetKind,
                ["sha256"] = manifest.DatasetSha256,
                ["matches_pinned_sha256"] = manifest.DatasetSha256 is null ? null : manifest.DatasetSha256 == DatasetManifest.PinnedDatasetSha256,
                ["raw_wrapper"] = manifest.RawWrapper
            },
            ["metadata_source"] = new JsonObject
            {
                ["kind"] = manifest.MetadataSourceKind,
                ["sha256"] = manifest.MetadataSourceSha256,
                ["matches_pinned_sha256"] = manifest.MetadataSourceSha256 is null ? null : manifest.MetadataSourceSha256 == DatasetManifest.PinnedMetadataSourceSha256,
                ["database_path"] = manifest.MetadataDatabasePath,
                ["database_sha256"] = manifest.MetadataDatabaseSha256,
                ["dataset_own_database_sha256"] = manifest.DatasetDatabaseSha256,
                ["databases_identical"] = manifest.MetadataDatabaseSha256 is null || manifest.DatasetDatabaseSha256 is null
                    ? null
                    : manifest.MetadataDatabaseSha256 == manifest.DatasetDatabaseSha256,
                ["provenance_documents_sha256"] = new JsonObject(manifest.ProvenanceDocuments.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)))
            },
            ["manifest_sha256"] = manifest.ManifestSha256
        };

        summary["code"] = new JsonObject
        {
            ["git_commit"] = environment.GitCommit,
            ["git_dirty"] = environment.GitDirty,
            ["pipeline_version"] = CoverageRunner.PipelineVersion,
            ["profile_id"] = EcoreProfile.Id,
            ["code_identity_sha256"] = run.CodeIdentity,
            ["run_identity_sha256"] = run.RunIdentity
        };

        summary["environment"] = new JsonObject
        {
            ["os"] = RuntimeInformation.OSDescription,
            ["architecture"] = RuntimeInformation.OSArchitecture.ToString(),
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["logical_processors"] = Environment.ProcessorCount,
            ["workers"] = run.Options.Workers,
            ["timeout_ms_per_file"] = run.Options.TimeoutMs,
            ["seed"] = run.Options.Seed,
            ["wall_seconds"] = Math.Round(run.WallSeconds, 1),
            ["files_taken_from_resume_checkpoint"] = run.ResumedFiles,
            ["sum_of_per_file_ms"] = Math.Round(results.Sum(r => r.TotalMs), 0)
        };

        summary["inventory"] = new JsonObject
        {
            ["raw_ecore_files"] = identity.RawEcoreFiles,
            ["metadata_available"] = identity.MetadataAvailable,
            ["models_table_rows_not_a_denominator"] = identity.ModelsRows,
            ["metadata_table_rows"] = identity.MetadataRows,
            ["annotated_join_rows"] = identity.AnnotatedJoinRows,
            ["raw_without_metadata"] = identity.RawWithoutMetadata.Count,
            ["metadata_without_raw"] = identity.MetadataWithoutRaw.Count,
            ["raw_without_models_row"] = identity.RawWithoutModelsRow.Count,
            ["repo_filename_mismatches"] = identity.RepoFilenameMismatches.Count,
            ["invalid_annotation_json"] = identity.InvalidAnnotationJson.Count,
            ["id_mismatches_total"] = identity.MismatchCount,
            ["pinned_expected_count"] = identity.PinnedExpectedCount,
            ["identity_verified"] = identity.Verified,
            ["distinct_content_hashes"] = identity.DistinctContentHashes,
            ["files_with_duplicate_content"] = identity.FilesWithDuplicateContent,
            ["distinct_file_names"] = manifest.Entries.Select(e => e.ModelId[(e.ModelId.LastIndexOf('/') + 1)..]).Distinct(StringComparer.Ordinal).Count(),
            ["mismatch_examples"] = new JsonObject
            {
                ["raw_without_metadata"] = List(identity.RawWithoutMetadata, 10),
                ["metadata_without_raw"] = List(identity.MetadataWithoutRaw, 10),
                ["raw_without_models_row"] = List(identity.RawWithoutModelsRow, 10),
                ["repo_filename_mismatches"] = List(identity.RepoFilenameMismatches, 10)
            }
        };

        summary["denominators"] = new JsonObject
        {
            ["corpus_files"] = corpus,
            ["files_in_this_run"] = n,
            ["note"] = run.Options.Mode == CoverageMode.Pilot
                ? $"pilot: a seeded sample of {n} files (seed {run.Options.Seed}); rates below are for the sample, not the corpus"
                : "rates use the number of files in this run as the full denominator, and the stated basis as the conditional denominator"
        };

        if (run.Options.Mode == CoverageMode.Inventory)
        {
            return summary;
        }

        // ---- stages
        bool Is(FileResult r, string stage, params string[] statuses) => statuses.Contains(r.Stage(stage).Status);
        var stageBasis = new Dictionary<string, (string Basis, Func<FileResult, bool> In)>(StringComparer.Ordinal)
        {
            [Stages.Discovered] = ("all files in this run", _ => true),
            [Stages.XmlParsed] = ("discovered PASS", r => Is(r, Stages.Discovered, StageStatus.Pass)),
            [Stages.EcoreLoaded] = ("xml_parsed PASS", r => Is(r, Stages.XmlParsed, StageStatus.Pass)),
            [Stages.ReferencesResolved] = ("ecore_loaded PASS", r => Is(r, Stages.EcoreLoaded, StageStatus.Pass)),
            [Stages.Mapped] = ("ecore_loaded PASS", r => Is(r, Stages.EcoreLoaded, StageStatus.Pass)),
            [Stages.FidelityChecked] = ("mapped PASS", r => Is(r, Stages.Mapped, StageStatus.Pass)),
            [Stages.InstanceConstruction] = ("mapped PASS and at least one concrete EClass", r => Is(r, Stages.Mapped, StageStatus.Pass) && !Is(r, Stages.InstanceConstruction, StageStatus.NotApplicable)),
            [Stages.NativeEditReplay] = ("instance_construction PASS or PARTIAL", r => Is(r, Stages.InstanceConstruction, StageStatus.Pass, StageStatus.Partial)),
            [Stages.ConstraintsChecked] = ("not run for any file", _ => false)
        };

        var stages = new JsonObject();
        foreach (var stage in Stages.All)
        {
            var counts = new JsonObject();
            foreach (var group in results.GroupBy(r => r.Stage(stage).Status, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                counts[group.Key] = group.Count();
            }

            var (basis, inBasis) = stageBasis[stage];
            var pass = results.Count(r => Is(r, stage, StageStatus.Pass));
            var conditional = results.Count(inBasis);
            stages[stage] = new JsonObject
            {
                ["status_counts"] = counts,
                ["pass"] = pass,
                ["full_denominator"] = n,
                ["pass_rate_full"] = Rate(pass, n),
                ["conditional_denominator"] = conditional,
                ["conditional_basis"] = basis,
                ["pass_rate_conditional"] = Rate(results.Count(r => inBasis(r) && Is(r, stage, StageStatus.Pass)), conditional),
                ["sum_ms"] = Math.Round(results.Sum(r => r.Stage(stage).ElapsedMs), 0)
            };
        }

        summary["stages"] = stages;

        var checkedFiles = results.Where(r => Is(r, Stages.FidelityChecked, StageStatus.Pass, StageStatus.Failed)).ToList();
        long confirmed = checkedFiles.Sum(r => (long)r.FidelityTargetsConfirmed);
        long notCheckable = checkedFiles.Sum(r => (long)r.FidelityTargetsNotCheckable);
        long comparedReferences = checkedFiles.Sum(r => (long)r.FidelityReferences);
        summary["fidelity_check"] = new JsonObject
        {
            ["what"] = "native model after replay, compared with an independent streaming scan of the source bytes (metamodel-as-model layer)",
            ["files_checked"] = checkedFiles.Count,
            ["files_passed"] = checkedFiles.Count(r => Is(r, Stages.FidelityChecked, StageStatus.Pass)),
            ["objects_compared"] = checkedFiles.Sum(r => (long)r.FidelityObjects),
            ["attribute_values_compared"] = checkedFiles.Sum(r => (long)r.FidelityAttributes),
            ["references_compared"] = comparedReferences,
            ["resolved_targets_confirmed_by_name"] = confirmed,
            ["resolved_targets_not_independently_checkable"] = notCheckable,
            ["references_compared_as_unresolved_literals_or_superseded"] = comparedReferences - confirmed - notCheckable,
            ["mismatches"] = checkedFiles.Sum(r => (long)r.FidelityMismatches),
            ["native_import_operations"] = results.Sum(r => (long)r.ImportOperations)
        };

        var slowest = new JsonArray();
        foreach (var r in results.OrderByDescending(r => r.TotalMs).ThenBy(r => r.ModelId, StringComparer.Ordinal).Take(3))
        {
            slowest.Add(new JsonObject { ["model_id"] = r.ModelId, ["total_ms"] = Math.Round(r.TotalMs, 0) });
        }

        summary["slowest_files_timing_varies_between_runs"] = slowest;

        // ---- verdicts
        var assessed = results.Count(r => Is(r, Stages.FidelityChecked, StageStatus.Pass));
        var loaded = results.Count(r => Is(r, Stages.EcoreLoaded, StageStatus.Pass));
        var categories = new JsonObject();
        foreach (var group in results.GroupBy(r => r.Category, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            categories[group.Key] = group.Count();
        }

        JsonObject Verdict(Func<FileResult, bool> predicate, string definition)
        {
            var count = results.Count(predicate);
            return new JsonObject
            {
                ["definition"] = definition,
                ["count"] = count,
                ["rate_full"] = Rate(count, n),
                ["full_denominator"] = n,
                ["rate_of_ecore_loaded"] = Rate(count, loaded),
                ["ecore_loaded_denominator"] = loaded,
                ["rate_of_fidelity_passed"] = Rate(count, assessed),
                ["fidelity_passed_denominator"] = assessed
            };
        }

        summary["verdicts"] = new JsonObject
        {
            ["strict_whole_file_exact"] = Verdict(r => r.StrictExact,
                "fidelity check passed, every reference resolved, no construct outside the profile, every construct EXACT on the representation layer"),
            ["strict_whole_file_exact_including_enforcement"] = Verdict(r => r.StrictExactWithEnforcement,
                "strict whole-file exact and every construct EXACT or not applicable on the runtime-enforcement layer"),
            ["declared_profile_exact"] = Verdict(r => r.ProfileExact,
                "fidelity check passed, every reference resolved, every in-profile construct EXACT on the representation layer; out-of-profile constructs are listed, not judged"),
            ["declared_profile_supported"] = Verdict(r => r.ProfileSupported,
                "fidelity check passed, every reference resolved, every in-profile construct EXACT or APPROXIMATED as the profile declares (ordered sets held in a native List, opaque literals for custom data types)"),
            ["files_with_out_of_profile_constructs"] = Ratio(results.Count(r => r.OutOfProfileConstructs.Count > 0), loaded),
            ["file_categories"] = categories,
            ["category_definitions"] = new JsonObject
            {
                ["EXACT"] = "strict whole-file exact",
                ["PARTIAL"] = "assessed and resolved; worst representation outcome is APPROXIMATED, or EXACT with out-of-profile constructs present",
                ["UNSUPPORTED"] = "assessed and resolved; at least one construct has no native representation",
                ["INVALID_CONSTRUCT"] = "assessed and resolved; contains a construct that is invalid Ecore",
                ["UNRESOLVED"] = "assessed; at least one reference could not be resolved",
                ["UNASSESSED"] = "loaded, but the import or the fidelity check did not complete",
                ["ERROR"] = "not well-formed XML, Ecore load error, import failure or fidelity mismatch"
            }
        };

        // ---- features
        var features = results.SelectMany(r => r.Features).ToList();
        JsonObject CountBy(Func<FeatureRow, string> key)
        {
            var node = new JsonObject();
            foreach (var group in features.GroupBy(key, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                node[group.Key] = group.Count();
            }

            return node;
        }

        long Semantic(string name) => features.LongCount(f => f.Semantics == name);
        var multi = Semantic("OrderedSet") + Semantic("List") + Semantic("Set") + Semantic("Bag");
        summary["features"] = new JsonObject
        {
            ["structural_features_total"] = features.Count,
            ["files_with_features"] = results.Count(r => r.Features.Count > 0),
            ["by_collection_semantics"] = CountBy(f => f.Semantics),
            ["multi_valued"] = new JsonObject
            {
                ["definition"] = "upperBound > 1 or -1 with valid bounds; classified by the declared (ordered, unique)",
                ["total"] = multi,
                ["ordered_set_NOT_native_approximated_by_list"] = Ratio(Semantic("OrderedSet"), multi),
                ["list_native"] = Ratio(Semantic("List"), multi),
                ["set_native"] = Ratio(Semantic("Set"), multi),
                ["bag_NOT_native_unsupported"] = Ratio(Semantic("Bag"), multi)
            },
            ["single_valued"] = Semantic("Single"),
            ["prohibited_upper_bound_0"] = Semantic("Prohibited"),
            ["unspecified_upper_bound_minus_2"] = Semantic("Unspecified"),
            ["invalid_multiplicity"] = Semantic("Invalid"),
            ["by_kind"] = CountBy(f => f.Kind),
            ["by_native_collection_kind"] = CountBy(f => f.NativeKind),
            ["by_value_type_class"] = CountBy(f => f.ValueType),
            ["by_representation_outcome"] = CountBy(f => f.Representation),
            ["by_enforcement_outcome"] = CountBy(f => f.Enforcement),
            ["by_operations_outcome"] = CountBy(f => f.Operations),
            ["containment_references_declared_non_unique"] = results.Sum(r => r.ContainmentDeclaredNonUnique),
            ["files_with_ordered_set_feature"] = results.Count(r => r.Count("collection.orderedSet") > 0),
            ["files_with_bag_feature"] = results.Count(r => r.Count("collection.bag") > 0)
        };

        // ---- references
        long refsTotal = results.Sum(r => (long)r.ReferencesTotal);
        long refsUnresolved = results.Sum(r => (long)r.ReferencesUnresolved);
        var unresolvedByStatus = new JsonObject();
        foreach (var rule in EcoreProfile.Rules.Where(r => r.Key.StartsWith("ref.unresolved.", StringComparison.Ordinal)))
        {
            unresolvedByStatus[rule.Key["ref.unresolved.".Length..]] = new JsonObject
            {
                ["references"] = results.Sum(r => (long)r.Count(rule.Key)),
                ["files"] = results.Count(r => r.Count(rule.Key) > 0)
            };
        }

        summary["references"] = new JsonObject
        {
            ["total"] = refsTotal,
            ["resolved_same_document"] = results.Sum(r => (long)r.ReferencesResolvedLocal),
            ["resolved_builtin_package"] = results.Sum(r => (long)r.ReferencesResolvedBuiltin),
            ["resolved_other_corpus_file"] = results.Sum(r => (long)r.ReferencesResolvedCorpus),
            ["unresolved"] = refsUnresolved,
            ["unresolved_rate"] = Rate(refsUnresolved, refsTotal),
            ["files_with_unresolved"] = results.Count(r => r.ReferencesUnresolved > 0),
            ["files_with_cross_file_references_resolved"] = results.Count(r => r.ReferencesResolvedCorpus > 0),
            ["unresolved_by_reason"] = unresolvedByStatus
        };

        // ---- constructs (the same rows as modelset-features.csv)
        var constructs = new JsonArray();
        foreach (var rule in EcoreProfile.Rules)
        {
            constructs.Add(new JsonObject
            {
                ["construct"] = rule.Key,
                ["in_profile"] = rule.InProfile,
                ["representation"] = rule.Representation.ToString(),
                ["enforcement"] = rule.Enforcement.ToString(),
                ["operations"] = rule.Operations.ToString(),
                ["occurrences"] = results.Sum(r => (long)r.Count(rule.Key)),
                ["files"] = results.Count(r => r.Count(rule.Key) > 0)
            });
        }

        summary["constructs"] = constructs;

        // ---- instance level
        var exercised = results.Where(r => r.Exercise is not null).Select(r => r.Exercise!).ToList();
        JsonObject Merge(Func<ExerciseResult, SortedDictionary<string, int>> select)
        {
            var totals = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var e in exercised)
            {
                foreach (var (key, count) in select(e))
                {
                    totals[key] = totals.GetValueOrDefault(key) + count;
                }
            }

            return new JsonObject(totals.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value))));
        }

        long concrete = exercised.Sum(e => (long)e.ClassesConcrete);
        long featuresExercised = exercised.Sum(e => (long)e.FeaturesExercised);
        long probed = exercised.Sum(e => (long)e.OrderedSetDuplicatesProbed);
        summary["instance_level"] = new JsonObject
        {
            ["scope"] = "all files whose import passed (no sampling); one small conforming instance per concrete class, seed-deterministic",
            ["files_exercised"] = exercised.Count,
            ["classes_total"] = exercised.Sum(e => (long)e.ClassesTotal),
            ["classes_concrete"] = concrete,
            ["classes_constructed"] = Ratio(exercised.Sum(e => (long)e.ClassesConstructed), concrete),
            ["classes_not_feasible"] = Ratio(exercised.Sum(e => (long)e.ClassesNotFeasible), concrete),
            ["classes_not_feasible_of_which_builder_gave_up"] = exercised.Sum(e => (long)e.ClassesBuilderGaveUp),
            ["classes_unsupported"] = Ratio(exercised.Sum(e => (long)e.ClassesUnsupported), concrete),
            ["classes_failed_native_operation"] = Ratio(exercised.Sum(e => (long)e.ClassesFailed), concrete),
            ["classes_not_attempted"] = Ratio(exercised.Sum(e => (long)e.ClassesNotAttempted), concrete),
            ["class_reasons"] = Merge(e => e.ClassReasons),
            ["instances_created"] = exercised.Sum(e => (long)e.InstancesCreated),
            ["feature_edits"] = new JsonObject
            {
                ["note"] = "counted per (constructed class, feature of the class incl. inherited); an inherited feature is exercised once per class",
                ["exercised"] = featuresExercised,
                ["passed"] = Ratio(exercised.Sum(e => (long)e.FeaturesPassed), featuresExercised),
                ["failed"] = Ratio(exercised.Sum(e => (long)e.FeaturesFailed), featuresExercised),
                ["not_feasible"] = exercised.Sum(e => (long)e.FeaturesNotFeasible),
                ["unsupported"] = exercised.Sum(e => (long)e.FeaturesUnsupported),
                ["skipped_not_applicable"] = exercised.Sum(e => (long)e.FeaturesSkipped),
                ["reasons"] = Merge(e => e.FeatureReasons)
            },
            ["native_operations_applied"] = exercised.Sum(e => e.OperationsApplied),
            ["lifecycle_checks"] = exercised.Sum(e => (long)e.LifecycleChecks),
            ["replay_equal_files"] = Ratio(exercised.Count(e => e.ReplayEqual == true), exercised.Count(e => e.ReplayEqual is not null)),
            ["commit_checkout_equal_files"] = Ratio(exercised.Count(e => e.CommitCheckoutEqual == true), exercised.Count(e => e.CommitCheckoutEqual is not null)),
            ["measured_absence_of_enforcement"] = new JsonObject
            {
                ["note"] = "probes executed against the core; an accepted probe is evidence that the core does not enforce the declaration",
                ["ordered_set_duplicate_inserts_accepted"] = Ratio(exercised.Sum(e => (long)e.OrderedSetDuplicatesAccepted), probed),
                ["edits_above_a_finite_upper_bound_accepted"] = exercised.Sum(e => (long)e.UpperBoundExceededAccepted),
                ["unsets_of_a_required_single_feature_accepted"] = exercised.Sum(e => (long)e.RequiredUnsetAccepted),
                ["instantiations_of_abstract_classes_accepted"] = exercised.Sum(e => (long)e.AbstractInstantiationsAccepted),
                ["invalid_operations_rejected_by_the_service"] = exercised.Sum(e => (long)e.InvalidOperationsRejected)
            }
        };

        // ---- errors
        var errorGroups = results
            .SelectMany(r => r.Errors.Select(e => (r.ModelId, e)))
            .GroupBy(x => (x.e.Stage, x.e.Category))
            .OrderBy(g => Stages.All.ToList().IndexOf(g.Key.Stage)).ThenBy(g => g.Key.Category, StringComparer.Ordinal);
        var errors = new JsonArray();
        foreach (var group in errorGroups)
        {
            errors.Add(new JsonObject
            {
                ["stage"] = group.Key.Stage,
                ["category"] = group.Key.Category,
                ["files"] = group.Select(x => x.ModelId).Distinct(StringComparer.Ordinal).Count(),
                ["occurrences"] = group.Sum(x => (long)x.e.Count),
                ["example"] = group.First().ModelId + " — " + group.First().e.Diagnostic
            });
        }

        var xmlFailures = new JsonArray();
        foreach (var r in results.Where(r => Is(r, Stages.XmlParsed, StageStatus.Failed)))
        {
            xmlFailures.Add(new JsonObject { ["model_id"] = r.ModelId, ["error_type"] = r.Stage(Stages.XmlParsed).ErrorType, ["error"] = r.Stage(Stages.XmlParsed).Detail });
        }

        summary["errors"] = new JsonObject
        {
            ["by_stage_and_category"] = errors,
            ["xml_failures"] = xmlFailures,
            ["timeouts"] = results.Count(r => r.Stages.Values.Any(s => s.Status == StageStatus.Timeout))
        };

        // ---- sensitivity: duplicate content
        var byHash = results.GroupBy(r => r.Sha256, StringComparer.Ordinal).ToList();
        summary["dedup_sensitivity"] = new JsonObject
        {
            ["note"] = "secondary view only: files with identical bytes counted once (a hash counts when any of its files qualifies). The primary denominator stays file-level.",
            ["distinct_content_hashes"] = byHash.Count,
            ["ecore_loaded"] = Ratio(byHash.Count(g => g.Any(r => Is(r, Stages.EcoreLoaded, StageStatus.Pass))), byHash.Count),
            ["declared_profile_supported"] = Ratio(byHash.Count(g => g.Any(r => r.ProfileSupported)), byHash.Count),
            ["strict_whole_file_exact"] = Ratio(byHash.Count(g => g.Any(r => r.StrictExact)), byHash.Count)
        };

        // ---- comparison
        int Pass(string stage) => results.Count(r => Is(r, stage, StageStatus.Pass));
        summary["comparison_with_arachne"] = new JsonObject
        {
            ["source"] = "Olivier, Del Fabro, Gérard, Combemale: Automatic Generation of Local-First, Collaborative Modeling Languages, MODELS 2026, Table 2, DOI 10.1145/3822455.3830305",
            ["caveat"] = "Different pipelines. Arachne parses Ecore with its own front end and generates and compiles code; ModelSync loads Ecore into a generic runtime and generates nothing. The rows are placed side by side for the shared denominator only. No superiority claim follows from them.",
            ["rows"] = new JsonArray
            {
                new JsonObject { ["stage"] = "Ecore files in the corpus", ["arachne_published"] = ArachneFiles, ["modelsync_measured"] = n, ["equivalent"] = true },
                new JsonObject { ["stage"] = "well-formed XML (XML only; not Arachne's parser stage)", ["arachne_published"] = null, ["modelsync_measured"] = Pass(Stages.XmlParsed), ["equivalent"] = false },
                new JsonObject { ["stage"] = "parsed (Arachne) / loaded as Ecore without load error (ModelSync)", ["arachne_published"] = ArachneParsed, ["modelsync_measured"] = Pass(Stages.EcoreLoaded), ["equivalent"] = false },
                new JsonObject { ["stage"] = "all references resolved offline", ["arachne_published"] = null, ["modelsync_measured"] = Pass(Stages.ReferencesResolved), ["equivalent"] = false },
                new JsonObject { ["stage"] = "imported as a native model, replay equal, fidelity check passed", ["arachne_published"] = null, ["modelsync_measured"] = Pass(Stages.FidelityChecked), ["equivalent"] = false },
                new JsonObject { ["stage"] = "generated and compiled (Arachne); not applicable to ModelSync, which generates no code", ["arachne_published"] = ArachneGeneratedCompiled, ["modelsync_measured"] = null, ["equivalent"] = false },
                new JsonObject { ["stage"] = "instances constructed for every concrete class (ModelSync)", ["arachne_published"] = null, ["modelsync_measured"] = Pass(Stages.InstanceConstruction), ["equivalent"] = false },
                new JsonObject { ["stage"] = "native edit and replay passed (ModelSync)", ["arachne_published"] = null, ["modelsync_measured"] = Pass(Stages.NativeEditReplay), ["equivalent"] = false },
                new JsonObject { ["stage"] = "declared profile supported (ModelSync; ordered sets approximated by lists)", ["arachne_published"] = null, ["modelsync_measured"] = results.Count(r => r.ProfileSupported), ["equivalent"] = false },
                new JsonObject { ["stage"] = "strict whole-file exact (ModelSync)", ["arachne_published"] = null, ["modelsync_measured"] = results.Count(r => r.StrictExact), ["equivalent"] = false }
            }
        };

        summary["limitations"] = new JsonArray
        {
            "The Ecore reader is a C# implementation driven by a hand-written table of the Ecore metamodel. EMF (Java) was not available and was not used; load errors are our reading of EMF's XMLHandler behaviour and were not cross-checked against EMF.",
            "References are resolved only inside the same document, to the built-in Ecore / XMLType / XML-namespace packages, and through relative paths to other files of the corpus. Registered-package nsURIs, platform:/ URIs and absolute paths are recorded as unresolved; nothing was fetched.",
            "The built-in Ecore package is generated from the reader's metamodel table; XMLType and XML namespace list classifiers by name only.",
            "Collection semantics are classified from the declared (ordered, unique, bounds). EMF's own runtime ignores 'ordered' and treats containment lists as unique regardless of the flag; this evaluation follows the declaration.",
            "Representation, runtime enforcement and operation support are separate layers. The core enforces no bounds, types, containment, opposites or uniqueness of ordered collections; 'declared profile supported' does not mean these are enforced.",
            "The fidelity checker reads the same bytes with the same XML library; it confirms resolved reference targets by name only and counts positional, annotation and cross-document id targets as not independently checkable.",
            "Instance construction builds one small conforming instance per concrete class and edits each feature once. It is evidence for representative instances, not a proof for all instances; NOT_FEASIBLE includes cases the deterministic builder could not close (reason codes BUILDER_*).",
            "EOperation behaviour, generics beyond erasure, feature maps, derived features and OCL or other constraints are outside the profile and were not executed or evaluated.",
            "ModelSet provides metamodels and labels, not editing histories or conflict ground truth. No merge, conflict detection or LLM result follows from this sweep.",
            "The per-file timeout is cooperative; wall-clock columns are the only values that differ between two runs."
        };

        return summary;
    }

    // ------------------------------------------------------------------ markdown

    private static string N(JsonNode? node)
    {
        if (node is null)
        {
            return "N/A";
        }

        if (node.GetValueKind() != JsonValueKind.Number)
        {
            return node.ToString();
        }

        // Go through the JSON text so the helper works for parsed and for freshly created values alike.
        var value = double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);
        return value % 1 == 0 ? ((long)value).ToString("N0", CultureInfo.InvariantCulture) : value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static string Pct(JsonNode? rate) => rate is null ? "n/a" : (rate.GetValue<double>() * 100).ToString("0.00", CultureInfo.InvariantCulture) + " %";

    private static string RatioText(JsonNode? ratio) =>
        ratio is null ? "N/A" : $"{N(ratio["count"])} / {N(ratio["denominator"])} ({Pct(ratio["rate"])})";

    public static string BuildMarkdown(JsonObject s)
    {
        var md = new StringBuilder();
        var inventory = s["inventory"]!;
        var provenance = s["provenance"]!;
        var code = s["code"]!;
        var env = s["environment"]!;
        md.AppendLine("# ModelSet v0.9.4 — Ecore applicability of ModelSync's native representation");
        md.AppendLine();
        md.AppendLine("Generated by `modelsync-research coverage`. Every number below is aggregated from the per-file rows of this run.");
        md.AppendLine("**Measured, offline, no LLM, no network.** This is applicability evidence for the native model representation;");
        md.AppendLine("it is not a merge, conflict-detection or conflict-resolution result, and it reproduces no published result.");
        md.AppendLine();
        md.AppendLine("```text");
        md.AppendLine(s["command"]!.ToString());
        md.AppendLine("```");
        md.AppendLine();
        md.AppendLine("## Provenance and environment");
        md.AppendLine();
        md.AppendLine("| Item | Value |");
        md.AppendLine("|---|---|");
        md.AppendLine($"| Mode | {s["mode"]} |");
        md.AppendLine($"| Dataset input | {provenance["dataset"]!["kind"]}, sha256 `{provenance["dataset"]!["sha256"] ?? "n/a (directory)"}` (matches pinned: {provenance["dataset"]!["matches_pinned_sha256"] ?? "n/a"}) |");
        md.AppendLine($"| Metadata source | {provenance["metadata_source"]!["kind"] ?? "dataset's own database"}, sha256 `{provenance["metadata_source"]!["sha256"] ?? "n/a"}` (matches pinned: {provenance["metadata_source"]!["matches_pinned_sha256"] ?? "n/a"}) |");
        md.AppendLine($"| Metadata database | `{provenance["metadata_source"]!["database_path"]}`, sha256 `{provenance["metadata_source"]!["database_sha256"]}`; identical to the dataset's own copy: {provenance["metadata_source"]!["databases_identical"] ?? "n/a"} |");
        md.AppendLine($"| Manifest sha256 | `{provenance["manifest_sha256"]}` |");
        md.AppendLine($"| Git commit | `{code["git_commit"] ?? "unknown"}` (dirty: {code["git_dirty"] ?? "unknown"}) |");
        md.AppendLine($"| Pipeline / profile | `{code["pipeline_version"]}` / `{code["profile_id"]}` |");
        md.AppendLine($"| Code identity | `{code["code_identity_sha256"]}` |");
        md.AppendLine($"| Environment | {env["os"]} ({env["architecture"]}), {env["runtime"]}, {env["logical_processors"]} logical processors |");
        md.AppendLine($"| Workers / timeout / seed | {env["workers"]} / {env["timeout_ms_per_file"]} ms per file / {env["seed"]} |");
        md.AppendLine($"| Wall time | {env["wall_seconds"]} s ({env["files_taken_from_resume_checkpoint"]} files taken from a resume checkpoint) |");
        md.AppendLine($"| Started (UTC) | {s["started_utc"]} |");
        md.AppendLine();
        md.AppendLine("The dataset hashes are hashes of the supplied files, not verified upstream release checksums.");
        md.AppendLine();
        md.AppendLine("## Inventory");
        md.AppendLine();
        md.AppendLine("| Item | Count |");
        md.AppendLine("|---|---:|");
        md.AppendLine($"| Raw `.ecore` files (primary corpus, file-level denominator) | {N(inventory["raw_ecore_files"])} |");
        md.AppendLine($"| `metadata` rows / `models JOIN metadata` rows | {N(inventory["metadata_table_rows"])} / {N(inventory["annotated_join_rows"])} |");
        md.AppendLine($"| `models` rows (all registered models — **not** a denominator) | {N(inventory["models_table_rows_not_a_denominator"])} |");
        md.AppendLine($"| Raw files without metadata | {N(inventory["raw_without_metadata"])} |");
        md.AppendLine($"| Metadata ids without a raw file | {N(inventory["metadata_without_raw"])} |");
        md.AppendLine($"| Raw files without a `models` row | {N(inventory["raw_without_models_row"])} |");
        md.AppendLine($"| Repo / filename mismatches | {N(inventory["repo_filename_mismatches"])} |");
        md.AppendLine($"| Identity verified (strict) | {inventory["identity_verified"]} (expected count for the pinned archive: {inventory["pinned_expected_count"] ?? "none — input is not the pinned archive"}) |");
        md.AppendLine($"| Distinct content hashes / files sharing their content with another file | {N(inventory["distinct_content_hashes"])} / {N(inventory["files_with_duplicate_content"])} |");
        md.AppendLine($"| Distinct file names (ids are full paths, not names) | {N(inventory["distinct_file_names"])} |");
        md.AppendLine();

        if (s["stages"] is not JsonObject stages)
        {
            md.AppendLine("Inventory mode: no file was processed.");
            return md.ToString();
        }

        var denominators = s["denominators"]!;
        md.AppendLine($"Files in this run: **{N(denominators["files_in_this_run"])}** of {N(denominators["corpus_files"])} corpus files ({denominators["note"]}).");
        md.AppendLine();
        md.AppendLine("## Stage results");
        md.AppendLine();
        md.AppendLine("| Stage | PASS | of all files | conditional denominator (basis) | conditional rate | other statuses | time, summed over files |");
        md.AppendLine("|---|---:|---:|---|---:|---|---:|");
        foreach (var (name, node) in stages)
        {
            var others = string.Join(", ", node!["status_counts"]!.AsObject().Where(p => p.Key != StageStatus.Pass).Select(p => $"{p.Key} {N(p.Value)}"));
            md.AppendLine($"| `{name}` | {N(node["pass"])} | {Pct(node["pass_rate_full"])} | {N(node["conditional_denominator"])} ({node["conditional_basis"]}) | {Pct(node["pass_rate_conditional"])} | {(others.Length == 0 ? "–" : others)} | {N(node["sum_ms"])} ms |");
        }

        md.AppendLine();
        md.AppendLine("`references_resolved` PARTIAL means at least one reference stayed unresolved; the import still runs and stores the literal as unresolved.");
        md.AppendLine("`constraints_checked` is NOT_RUN for every file: there is no constraint evaluator, and OCL / validation delegates are outside the profile.");
        md.AppendLine("Per-file stage times are in `modelset-coverage.csv`; times are wall-clock under parallel load and differ between runs. Slowest files of this run: "
                      + string.Join("; ", s["slowest_files_timing_varies_between_runs"]!.AsArray().Select(x => $"`{x!["model_id"]}` {N(x["total_ms"])} ms")) + ".");
        md.AppendLine();

        var fidelity = s["fidelity_check"]!;
        md.AppendLine("## Independent fidelity check");
        md.AppendLine();
        md.AppendLine($"What is compared: {fidelity["what"]}.");
        md.AppendLine();
        md.AppendLine("| Item | Count |");
        md.AppendLine("|---|---:|");
        md.AppendLine($"| Files checked / passed | {N(fidelity["files_checked"])} / {N(fidelity["files_passed"])} |");
        md.AppendLine($"| Native operations of the imports | {N(fidelity["native_import_operations"])} |");
        md.AppendLine($"| Objects compared (metaclass, containment position) | {N(fidelity["objects_compared"])} |");
        md.AppendLine($"| Attribute values compared (explicit or Ecore default) | {N(fidelity["attribute_values_compared"])} |");
        md.AppendLine($"| References compared | {N(fidelity["references_compared"])} |");
        md.AppendLine($"| &nbsp;&nbsp;resolved target confirmed by name | {N(fidelity["resolved_targets_confirmed_by_name"])} |");
        md.AppendLine($"| &nbsp;&nbsp;resolved target **not** independently checkable (positional, annotation or cross-document id fragment) | {N(fidelity["resolved_targets_not_independently_checkable"])} |");
        md.AppendLine($"| &nbsp;&nbsp;unresolved on both sides with the same literal, or superseded value of a single-valued reference | {N(fidelity["references_compared_as_unresolved_literals_or_superseded"])} |");
        md.AppendLine($"| Mismatches | {N(fidelity["mismatches"])} |");
        md.AppendLine();
        md.AppendLine("The checker is a second, separately written scan; it shares the XML library and the bytes with the reader and confirms targets by name only (see Limitations).");
        md.AppendLine();

        var verdicts = s["verdicts"]!;
        md.AppendLine("## Coverage verdicts");
        md.AppendLine();
        md.AppendLine("| Verdict | Files | of all files | of Ecore-loaded | of fidelity-passed |");
        md.AppendLine("|---|---:|---:|---:|---:|");
        foreach (var key in new[] { "strict_whole_file_exact_including_enforcement", "strict_whole_file_exact", "declared_profile_exact", "declared_profile_supported" })
        {
            var v = verdicts[key]!;
            md.AppendLine($"| {key.Replace('_', ' ')} | {N(v["count"])} | {Pct(v["rate_full"])} ({N(v["full_denominator"])}) | {Pct(v["rate_of_ecore_loaded"])} ({N(v["ecore_loaded_denominator"])}) | {Pct(v["rate_of_fidelity_passed"])} ({N(v["fidelity_passed_denominator"])}) |");
        }

        md.AppendLine();
        foreach (var key in new[] { "strict_whole_file_exact", "strict_whole_file_exact_including_enforcement", "declared_profile_exact", "declared_profile_supported" })
        {
            md.AppendLine($"- **{key.Replace('_', ' ')}** — {verdicts[key]!["definition"]}.");
        }

        md.AppendLine($"- Files that contain at least one out-of-profile construct: {RatioText(verdicts["files_with_out_of_profile_constructs"])} of Ecore-loaded files.");
        md.AppendLine();
        md.AppendLine("File categories (mutually exclusive):");
        md.AppendLine();
        md.AppendLine("| Category | Files | Meaning |");
        md.AppendLine("|---|---:|---|");
        foreach (var (category, count) in verdicts["file_categories"]!.AsObject())
        {
            md.AppendLine($"| {category} | {N(count)} | {verdicts["category_definitions"]![category]} |");
        }

        md.AppendLine();
        var features = s["features"]!;
        var multi = features["multi_valued"]!;
        md.AppendLine("## Collection semantics of structural features");
        md.AppendLine();
        md.AppendLine($"Structural features (EAttribute + EReference of classes) in loaded files: **{N(features["structural_features_total"])}**.");
        md.AppendLine();
        md.AppendLine("| Declared semantics | Features | Share of multi-valued | Native kind | Representation |");
        md.AppendLine("|---|---:|---:|---|---|");
        md.AppendLine($"| single (upperBound = 1) | {N(features["single_valued"])} | – | Single | EXACT |");
        md.AppendLine($"| ordered + unique → **OrderedSet** | {N(multi["ordered_set_NOT_native_approximated_by_list"]!["count"])} | {Pct(multi["ordered_set_NOT_native_approximated_by_list"]!["rate"])} | none — held in a List | APPROXIMATED |");
        md.AppendLine($"| ordered + not unique → List | {N(multi["list_native"]!["count"])} | {Pct(multi["list_native"]!["rate"])} | List | EXACT |");
        md.AppendLine($"| not ordered + unique → Set | {N(multi["set_native"]!["count"])} | {Pct(multi["set_native"]!["rate"])} | UnorderedSet | EXACT |");
        md.AppendLine($"| not ordered + not unique → **Bag** | {N(multi["bag_NOT_native_unsupported"]!["count"])} | {Pct(multi["bag_NOT_native_unsupported"]!["rate"])} | none | UNSUPPORTED |");
        md.AppendLine($"| upperBound = 0 (prohibited) | {N(features["prohibited_upper_bound_0"])} | – | none | UNSUPPORTED |");
        md.AppendLine($"| upperBound = -2 (unspecified) | {N(features["unspecified_upper_bound_minus_2"])} | – | none | UNSUPPORTED |");
        md.AppendLine($"| invalid multiplicity | {N(features["invalid_multiplicity"])} | – | none | ERROR |");
        md.AppendLine();
        md.AppendLine($"Multi-valued features in total: {N(multi["total"])}. Files with at least one OrderedSet feature: {N(features["files_with_ordered_set_feature"])}; with a Bag feature: {N(features["files_with_bag_feature"])}.");
        md.AppendLine($"Containment references declared `unique=\"false\"` (EMF treats containment lists as unique regardless): {N(features["containment_references_declared_non_unique"])}.");
        md.AppendLine();
        md.AppendLine("Per-feature worst outcome by layer:");
        md.AppendLine();
        md.AppendLine("| Layer | " + string.Join(" | ", Enum.GetNames<Outcome>()) + " |");
        md.AppendLine("|---|" + string.Join("", Enum.GetNames<Outcome>().Select(_ => "---:|")));
        foreach (var (label, key) in new[] { ("representation", "by_representation_outcome"), ("runtime enforcement", "by_enforcement_outcome"), ("operation support", "by_operations_outcome") })
        {
            md.AppendLine($"| {label} | " + string.Join(" | ", Enum.GetNames<Outcome>().Select(o => N(features[key]![o] ?? JsonValue.Create(0)))) + " |");
        }

        md.AppendLine();
        md.AppendLine("Value types: " + string.Join(", ", features["by_value_type_class"]!.AsObject().Select(p => $"{p.Key} {N(p.Value)}")) + ".");
        md.AppendLine();

        var references = s["references"]!;
        md.AppendLine("## References between metamodel elements");
        md.AppendLine();
        md.AppendLine("| Resolution | References | Files |");
        md.AppendLine("|---|---:|---:|");
        md.AppendLine($"| same document | {N(references["resolved_same_document"])} | |");
        md.AppendLine($"| built-in package (Ecore, XMLType, XML namespace) | {N(references["resolved_builtin_package"])} | |");
        md.AppendLine($"| other file of the corpus (relative path) | {N(references["resolved_other_corpus_file"])} | {N(references["files_with_cross_file_references_resolved"])} |");
        md.AppendLine($"| **unresolved** | {N(references["unresolved"])} ({Pct(references["unresolved_rate"])} of {N(references["total"])}) | {N(references["files_with_unresolved"])} |");
        foreach (var (reason, node) in references["unresolved_by_reason"]!.AsObject())
        {
            if (node!["references"]!.GetValue<long>() > 0)
            {
                md.AppendLine($"| &nbsp;&nbsp;unresolved: {reason} | {N(node["references"])} | {N(node["files"])} |");
            }
        }

        md.AppendLine();
        md.AppendLine("## Constructs against the declared profile");
        md.AppendLine();
        md.AppendLine($"Profile `{code["profile_id"]}`. Outcomes are declared in code before the run; the table shows where each construct occurs. Reasons are in `modelset-features.csv`.");
        md.AppendLine();
        md.AppendLine("| Construct | In profile | Representation | Enforcement | Operations | Occurrences | Files |");
        md.AppendLine("|---|---|---|---|---|---:|---:|");
        foreach (var c in s["constructs"]!.AsArray())
        {
            md.AppendLine($"| `{c!["construct"]}` | {(c["in_profile"]!.GetValue<bool>() ? "yes" : "**no**")} | {c["representation"]} | {c["enforcement"]} | {c["operations"]} | {N(c["occurrences"])} | {N(c["files"])} |");
        }

        md.AppendLine();
        var instance = s["instance_level"]!;
        var edits = instance["feature_edits"]!;
        var probes = instance["measured_absence_of_enforcement"]!;
        md.AppendLine("## Instance construction and native edit / replay");
        md.AppendLine();
        md.AppendLine($"Scope: {instance["scope"]}. Files exercised: {N(instance["files_exercised"])}.");
        md.AppendLine();
        md.AppendLine("| Item | Count |");
        md.AppendLine("|---|---:|");
        md.AppendLine($"| EClasses / concrete EClasses | {N(instance["classes_total"])} / {N(instance["classes_concrete"])} |");
        md.AppendLine($"| Concrete classes with a constructed, host-validated instance | {RatioText(instance["classes_constructed"])} |");
        md.AppendLine($"| Concrete classes NOT_FEASIBLE | {RatioText(instance["classes_not_feasible"])} |");
        md.AppendLine($"| &nbsp;&nbsp;of which the builder gave up without proving infeasibility (`BUILDER_*`) | {N(instance["classes_not_feasible_of_which_builder_gave_up"])} |");
        md.AppendLine($"| Concrete classes UNSUPPORTED | {RatioText(instance["classes_unsupported"])} |");
        md.AppendLine($"| Concrete classes FAILED (native operation rejected) | {RatioText(instance["classes_failed_native_operation"])} |");
        md.AppendLine($"| Concrete classes not attempted (budget or timeout) | {RatioText(instance["classes_not_attempted"])} |");
        md.AppendLine($"| Instances created | {N(instance["instances_created"])} |");
        md.AppendLine($"| Feature edit scripts exercised | {N(edits["exercised"])} |");
        md.AppendLine($"| &nbsp;&nbsp;passed | {RatioText(edits["passed"])} |");
        md.AppendLine($"| &nbsp;&nbsp;failed | {RatioText(edits["failed"])} |");
        md.AppendLine($"| Features not feasible / unsupported / skipped (not applicable) | {N(edits["not_feasible"])} / {N(edits["unsupported"])} / {N(edits["skipped_not_applicable"])} |");
        md.AppendLine($"| Native operations applied through `ModelService.Apply` | {N(instance["native_operations_applied"])} |");
        md.AppendLine($"| Files whose history replay equals the live model | {RatioText(instance["replay_equal_files"])} |");
        md.AppendLine($"| Files whose committed public model and fresh checkout equal the live model | {RatioText(instance["commit_checkout_equal_files"])} |");
        md.AppendLine();
        md.AppendLine("Feature edits are counted per (constructed class, feature incl. inherited). Reasons for classes without an instance: "
                      + ReasonList(instance["class_reasons"]) + ".");
        md.AppendLine();
        md.AppendLine("Reasons for features not exercised: " + ReasonList(edits["reasons"]) + ".");
        md.AppendLine();
        md.AppendLine("Measured absence of enforcement (probes executed against the core; an accepted probe shows the core does not enforce the declaration):");
        md.AppendLine();
        md.AppendLine($"- duplicate insert into a feature declared ordered + unique: accepted {RatioText(probes["ordered_set_duplicate_inserts_accepted"])};");
        md.AppendLine($"- edits that exceeded a finite upper bound and were accepted: {N(probes["edits_above_a_finite_upper_bound_accepted"])};");
        md.AppendLine($"- unsets of a required single-valued feature accepted: {N(probes["unsets_of_a_required_single_feature_accepted"])};");
        md.AppendLine($"- elements typed by an abstract class accepted: {N(probes["instantiations_of_abstract_classes_accepted"])};");
        md.AppendLine($"- invalid operations correctly rejected by the service (edit of a deleted element, second removal of a list item): {N(probes["invalid_operations_rejected_by_the_service"])}.");
        md.AppendLine();

        var errors = s["errors"]!;
        md.AppendLine("## Errors and diagnostics");
        md.AppendLine();
        md.AppendLine("| Stage | Category | Files | Occurrences | Example |");
        md.AppendLine("|---|---|---:|---:|---|");
        foreach (var e in errors["by_stage_and_category"]!.AsArray())
        {
            var example = e!["example"]!.ToString().Replace("|", "\\|").Replace("\n", " ");
            md.AppendLine($"| {e["stage"]} | {e["category"]} | {N(e["files"])} | {N(e["occurrences"])} | {(example.Length > 220 ? example[..220] + "…" : example)} |");
        }

        md.AppendLine();
        md.AppendLine($"Files with a stage timeout: {N(errors["timeouts"])}. Files that are not well-formed XML:");
        md.AppendLine();
        foreach (var x in errors["xml_failures"]!.AsArray())
        {
            md.AppendLine($"- `{x!["model_id"]}` — {x["error_type"]}: {x["error"]}");
        }

        if (errors["xml_failures"]!.AsArray().Count == 0)
        {
            md.AppendLine("- none");
        }

        md.AppendLine();
        md.AppendLine("These files are counted in every denominator. Nothing was repaired, dropped or retried with altered content.");
        md.AppendLine();

        var dedup = s["dedup_sensitivity"]!;
        md.AppendLine("## Sensitivity: duplicate content");
        md.AppendLine();
        md.AppendLine($"{dedup["note"]}");
        md.AppendLine();
        md.AppendLine($"- distinct content hashes: {N(dedup["distinct_content_hashes"])}");
        md.AppendLine($"- Ecore-loaded: {RatioText(dedup["ecore_loaded"])}");
        md.AppendLine($"- declared profile supported: {RatioText(dedup["declared_profile_supported"])}");
        md.AppendLine($"- strict whole-file exact: {RatioText(dedup["strict_whole_file_exact"])}");
        md.AppendLine();

        var comparison = s["comparison_with_arachne"]!;
        md.AppendLine("## Comparison with the published Arachne figures");
        md.AppendLine();
        md.AppendLine($"Source: {comparison["source"]}.");
        md.AppendLine();
        md.AppendLine($"{comparison["caveat"]}");
        md.AppendLine();
        md.AppendLine("| Stage | Arachne (published) | ModelSync (measured, this run) | Equivalent stage? |");
        md.AppendLine("|---|---:|---:|---|");
        foreach (var row in comparison["rows"]!.AsArray())
        {
            md.AppendLine($"| {row!["stage"]} | {N(row["arachne_published"])} | {N(row["modelsync_measured"])} | {(row["equivalent"]!.GetValue<bool>() ? "yes" : "no")} |");
        }

        md.AppendLine();
        md.AppendLine("## Limitations");
        md.AppendLine();
        foreach (var limitation in s["limitations"]!.AsArray())
        {
            md.AppendLine($"- {limitation}");
        }

        md.AppendLine();
        md.AppendLine("## Files");
        md.AppendLine();
        md.AppendLine($"`{SummaryFile}` (this report as data), `{FeaturesFile}` (constructs with reasons), `{ErrorsFile}` (per-file diagnostics),");
        md.AppendLine($"`{CoverageFile}` (one row per file, failures included), `{ManifestFile}` (one line per raw Ecore file).");
        md.AppendLine("The two per-file tables are regenerated by the command above; whether they are committed is stated in `docs/modelset-applicability.md`.");
        return md.ToString();
    }

    private static string ReasonList(JsonNode? reasons)
    {
        if (reasons is not JsonObject obj || obj.Count == 0)
        {
            return "none";
        }

        // Most frequent first; ties by code so the text is stable.
        return string.Join(", ", obj
            .Select(p => (Code: p.Key, Count: p.Value!.GetValue<long>()))
            .OrderByDescending(p => p.Count).ThenBy(p => p.Code, StringComparer.Ordinal)
            .Select(p => $"{p.Code} {p.Count.ToString("N0", CultureInfo.InvariantCulture)}"));
    }
}

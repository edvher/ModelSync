using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelSync.Core;
using ModelSync.Research.Corpus.Ecore;
using ModelSync.Research.Corpus.Ingestion;
using ModelSync.Research.Corpus.Mapping;

namespace ModelSync.Research.Corpus.Runner;

/// <summary>How much of the corpus a run covers.</summary>
public enum CoverageMode
{
    /// <summary>Manifest and identity check only.</summary>
    Inventory,

    /// <summary>A stable, seeded sample of the corpus.</summary>
    Pilot,

    /// <summary>Every corpus member.</summary>
    Full
}

/// <summary>The configuration of a coverage run; everything that can change a per-file result is part of <see cref="CoverageRunner.RunIdentity"/>.</summary>
public sealed record CoverageOptions
{
    public CoverageMode Mode { get; init; } = CoverageMode.Full;
    public int Seed { get; init; } = 42;
    public int TimeoutMs { get; init; } = 60_000;
    public int Workers { get; init; } = Math.Max(1, Environment.ProcessorCount);
    public int PilotSize { get; init; } = 200;
    public bool Resume { get; init; }

    /// <summary>Where the checkpoint and the progress log go; null disables both.</summary>
    public string? WorkDirectory { get; init; }

    public Action<string>? Log { get; init; }
}

/// <summary>The outcome of a run: the manifest, one result per selected file, and how the run went.</summary>
public sealed class CoverageRun
{
    public required DatasetManifest Manifest { get; init; }
    public required CoverageOptions Options { get; init; }
    public required IReadOnlyList<FileResult> Results { get; init; }
    public required string RunIdentity { get; init; }
    public required string CodeIdentity { get; init; }
    public DateTimeOffset StartedUtc { get; init; }
    public double WallSeconds { get; init; }
    public int ResumedFiles { get; init; }
    public int CorpusFilesLoadedAsReferenceTargets { get; init; }
}

/// <summary>
/// Runs the per-file pipeline over a corpus: XML check, Ecore load, reference
/// resolution, native import with replay, independent fidelity check, instance
/// construction and native edit/replay.
///
/// Isolation and bounds: every file runs inside its own try/catch and under
/// its own cancellation deadline; an exception or a timeout marks the stage it
/// happened in and leaves the later stages NOT_RUN — it never stops the sweep
/// and is never counted as a pass. The deadline is cooperative (.NET cannot
/// kill a thread): all loops of the pipeline poll the token.
///
/// Determinism: files are processed in parallel but results are keyed and
/// emitted by model id, and no result depends on processing order (the shared
/// resource set only caches parsed documents). Wall-clock columns are the only
/// values that differ between two runs.
/// </summary>
public sealed class CoverageRunner
{
    /// <summary>Bumped whenever the pipeline's observable behaviour changes; part of the resume key.</summary>
    public const string PipelineVersion = "modelset-coverage/1";

    private const int MaxErrorRecordsPerKind = 10;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly CorpusSource _dataset;
    private readonly DatasetManifest _manifest;
    private readonly CoverageOptions _options;
    private readonly Dictionary<string, ManifestEntry> _byId;
    private readonly EcoreResourceSet _resources;

    public CoverageRunner(CorpusSource dataset, DatasetManifest manifest, CoverageOptions options)
    {
        _dataset = dataset;
        _manifest = manifest;
        _options = options;
        _byId = manifest.Entries.ToDictionary(e => e.ModelId, StringComparer.Ordinal);
        _resources = new EcoreResourceSet(id => _byId.TryGetValue(id, out var entry) ? _dataset.Read(entry.SourcePath) : null);
    }

    /// <summary>SHA-256 of the assemblies that implement the pipeline and the core it exercises.</summary>
    public static string CodeIdentity()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(PipelineVersion + "\n" + EcoreProfile.Id + "\n"));
        foreach (var assembly in new[] { typeof(CoverageRunner).Assembly, typeof(ModelService).Assembly })
        {
            var location = assembly.Location;
            hash.AppendData(location.Length > 0 && File.Exists(location)
                ? File.ReadAllBytes(location)
                : Encoding.UTF8.GetBytes(assembly.FullName ?? "unknown"));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The resume key: the corpus, the code and every option that can change a per-file result.</summary>
    public static string RunIdentity(DatasetManifest manifest, CoverageOptions options, string codeIdentity) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            manifest.ManifestSha256, codeIdentity, PipelineVersion, EcoreProfile.Id,
            "seed=" + options.Seed.ToString(CultureInfo.InvariantCulture),
            "timeout=" + options.TimeoutMs.ToString(CultureInfo.InvariantCulture)))));

    /// <summary>
    /// The pilot sample: the files with the smallest SHA-256 of "seed, model id".
    /// It depends only on the seed and the ids, so it is the same on every machine.
    /// </summary>
    public static IReadOnlyList<ManifestEntry> SelectPilot(IReadOnlyList<ManifestEntry> entries, int seed, int size) =>
        entries
            .Select(e => (Entry: e, Key: Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed.ToString(CultureInfo.InvariantCulture) + "\n" + e.ModelId)))))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Take(size)
            .Select(p => p.Entry)
            .OrderBy(e => e.ModelId, StringComparer.Ordinal)
            .ToList();

    public CoverageRun Run(CancellationToken cancellation = default)
    {
        var started = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        var codeIdentity = CodeIdentity();
        var identity = RunIdentity(_manifest, _options, codeIdentity);

        IReadOnlyList<ManifestEntry> selected = _options.Mode switch
        {
            CoverageMode.Inventory => Array.Empty<ManifestEntry>(),
            CoverageMode.Pilot => SelectPilot(_manifest.Entries, _options.Seed, _options.PilotSize),
            _ => _manifest.Entries
        };

        var results = new FileResult?[selected.Count];
        var resumed = 0;
        var checkpointPath = _options.WorkDirectory is null ? null : Path.Combine(_options.WorkDirectory, "coverage-checkpoint.jsonl");
        if (checkpointPath is not null)
        {
            Directory.CreateDirectory(_options.WorkDirectory!);
            if (_options.Resume)
            {
                var previous = ReadCheckpoint(checkpointPath, identity);
                for (var i = 0; i < selected.Count; i++)
                {
                    if (previous.TryGetValue(selected[i].ModelId, out var result) && result.Sha256 == selected[i].Sha256)
                    {
                        results[i] = result;
                        resumed++;
                    }
                }

                Log($"resume: {resumed} of {selected.Count} files taken from the checkpoint (identity {identity[..12]})");
            }
        }

        using var checkpoint = checkpointPath is null ? null : new StreamWriter(checkpointPath, append: false, new UTF8Encoding(false)) { NewLine = "\n" };
        var checkpointLock = new object();
        checkpoint?.WriteLine(JsonSerializer.Serialize(new CheckpointHeader(identity), Json));
        foreach (var result in results)
        {
            if (result is not null)
            {
                checkpoint?.WriteLine(JsonSerializer.Serialize(result, Json));
            }
        }

        checkpoint?.Flush();

        var done = resumed;
        var lastLog = Stopwatch.StartNew();
        var pending = Enumerable.Range(0, selected.Count).Where(i => results[i] is null).ToList();
        Parallel.ForEach(
            pending,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _options.Workers), CancellationToken = cancellation },
            index =>
            {
                var result = ProcessFile(selected[index]);
                results[index] = result;
                lock (checkpointLock)
                {
                    checkpoint?.WriteLine(JsonSerializer.Serialize(result, Json));
                    done++;
                    if (done % 250 == 0 || done == selected.Count || lastLog.Elapsed.TotalSeconds >= 10)
                    {
                        checkpoint?.Flush();
                        lastLog.Restart();
                        Log($"progress: {done}/{selected.Count} files, {clock.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} s, last {result.ModelId}");
                    }
                }
            });

        clock.Stop();
        return new CoverageRun
        {
            Manifest = _manifest,
            Options = _options,
            Results = results.Select(r => r!).OrderBy(r => r.ModelId, StringComparer.Ordinal).ToList(),
            RunIdentity = identity,
            CodeIdentity = codeIdentity,
            StartedUtc = started,
            WallSeconds = clock.Elapsed.TotalSeconds,
            ResumedFiles = resumed,
            CorpusFilesLoadedAsReferenceTargets = _resources.LoadedCount
        };
    }

    private sealed record CheckpointHeader(string RunIdentity);

    private Dictionary<string, FileResult> ReadCheckpoint(string path, string identity)
    {
        var loaded = new Dictionary<string, FileResult>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return loaded;
        }

        using var reader = new StreamReader(path, Encoding.UTF8);
        var header = reader.ReadLine();
        try
        {
            if (header is null || JsonSerializer.Deserialize<CheckpointHeader>(header, Json)?.RunIdentity != identity)
            {
                Log("resume: the checkpoint belongs to a different input, code or configuration and is ignored");
                return loaded;
            }
        }
        catch (JsonException)
        {
            return loaded;
        }

        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize<FileResult>(line, Json) is { ModelId.Length: > 0 } result)
                {
                    loaded[result.ModelId] = result;
                }
            }
            catch (JsonException)
            {
                // A line cut off by an interrupted run: that file is simply processed again.
            }
        }

        return loaded;
    }

    private void Log(string message)
    {
        var line = $"[{DateTimeOffset.UtcNow:HH:mm:ss}] {message}";
        _options.Log?.Invoke(line);
        if (_options.WorkDirectory is not null)
        {
            lock (this)
            {
                File.AppendAllText(Path.Combine(_options.WorkDirectory, "progress.log"), line + "\n");
            }
        }
    }

    // ------------------------------------------------------------------ one file

    /// <summary>Runs the whole pipeline for one file. Never throws.</summary>
    public FileResult ProcessFile(ManifestEntry entry)
    {
        var result = new FileResult { ModelId = entry.ModelId, Sha256 = entry.Sha256, SizeBytes = entry.SizeBytes };
        foreach (var stage in Stages.All)
        {
            result.Stage(stage);
        }

        result.Stage(Stages.ConstraintsChecked).Detail =
            "no constraint evaluator: OCL and validation delegates are outside the declared profile";

        var total = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(_options.TimeoutMs);
        var token = deadline.Token;
        var current = Stages.Discovered;
        var clock = Stopwatch.StartNew();

        StageResult Begin(string stage)
        {
            current = stage;
            clock.Restart();
            return result.Stage(stage);
        }

        void End(StageResult stage, string status, string? detail = null, string? errorType = null)
        {
            stage.Status = status;
            stage.ElapsedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 3);
            stage.Detail = detail;
            stage.ErrorType = errorType;
        }

        try
        {
            // 1. discovered — the bytes exist and are the ones the manifest hashed.
            var stage = Begin(Stages.Discovered);
            var bytes = _dataset.Read(entry.SourcePath);
            if (CorpusSource.Sha256(bytes) != entry.Sha256)
            {
                End(stage, StageStatus.Failed, "content hash differs from the manifest", "HashMismatch");
                result.Errors.Add(new ErrorRecord(Stages.Discovered, "HASH_MISMATCH", "content hash differs from the manifest"));
                return Finish(result, total);
            }

            End(stage, StageStatus.Pass);

            // 2. xml_parsed — well-formed, namespace-valid XML; says nothing about Ecore.
            stage = Begin(Stages.XmlParsed);
            var (wellFormed, xmlErrorType, xmlError) = EcoreXmiReader.CheckWellFormed(bytes, token);
            if (!wellFormed)
            {
                End(stage, StageStatus.Failed, xmlError, xmlErrorType);
                result.Errors.Add(new ErrorRecord(Stages.XmlParsed, "XML_NOT_WELL_FORMED", xmlError ?? string.Empty));
                return Finish(result, total);
            }

            End(stage, StageStatus.Pass);

            // 3. ecore_loaded — interpreted as Ecore; any error EMF's default load would raise fails the stage.
            stage = Begin(Stages.EcoreLoaded);
            var resource = _resources.Load(entry.ModelId)!;
            result.HasXmiRoot = resource.HasXmiRoot;
            result.Roots = resource.Roots.Count;
            result.LoadErrors = resource.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
            result.LoadWarnings = resource.Diagnostics.Count - result.LoadErrors;
            foreach (var group in resource.Diagnostics.GroupBy(d => d.Code, StringComparer.Ordinal))
            {
                result.DiagnosticCodes[group.Key] = group.Count();
                var first = group.First();
                result.Errors.Add(new ErrorRecord(
                    Stages.EcoreLoaded,
                    (first.Severity == DiagnosticSeverity.Error ? "ECORE_LOAD_ERROR:" : "ECORE_LOAD_WARNING:") + group.Key,
                    $"line {first.Line}: {first.Message}",
                    group.Count()));
            }

            if (resource.HasErrors || resource.Roots.Count == 0)
            {
                var codes = string.Join(",", resource.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal));
                End(stage, StageStatus.Failed, $"{result.LoadErrors} load error(s): {codes}", "EcoreLoadError");
                return Finish(result, total);
            }

            result.Objects = resource.AllObjects.Count();
            End(stage, StageStatus.Pass, result.LoadWarnings > 0 ? $"{result.LoadWarnings} warning(s)" : null);

            // 4. references_resolved — same document, built-in packages, other corpus files; nothing else.
            stage = Begin(Stages.ReferencesResolved);
            _resources.Resolve(resource, token);
            var analysis = ConstructAnalyzer.Analyze(resource, _resources, token);
            RecordAnalysis(result, resource, analysis);
            End(
                stage,
                analysis.ReferencesUnresolved == 0 ? StageStatus.Pass : StageStatus.Partial,
                $"{analysis.ReferencesTotal} references: {analysis.ReferencesResolvedLocal} local, {analysis.ReferencesResolvedBuiltin} built-in, " +
                $"{analysis.ReferencesResolvedCorpus} other corpus file, {analysis.ReferencesUnresolved} unresolved");

            // 5. mapped — the metamodel as a native model, through ModelService, and replayed.
            stage = Begin(Stages.Mapped);
            const string workspace = "import";
            var service = new ModelService();
            service.Checkout(workspace);
            var factory = new OperationFactory(entry.ModelId, workspace);
            var operations = MetamodelImporter.BuildOperations(resource, factory, token);
            foreach (var operation in operations)
            {
                token.ThrowIfCancellationRequested();
                service.Apply(workspace, operation);
            }

            var live = service.GetModel(workspace);
            var replay = new ModelState("replay");
            replay.ApplyAll(service.History(workspace));
            result.ImportOperations = operations.Count;
            result.ImportStateDigest = NativeStateDump.Digest(live);
            if (NativeStateDump.Digest(replay) != result.ImportStateDigest)
            {
                End(stage, StageStatus.Failed, "replay of the import history differs from the live model", "ReplayDivergence");
                result.Errors.Add(new ErrorRecord(Stages.Mapped, "REPLAY_DIVERGENCE", "replay of the import history differs from the live model"));
                return Finish(result, total);
            }

            End(stage, StageStatus.Pass, $"{operations.Count} native operations");

            // 6. fidelity_checked — native model against an independent scan of the source bytes.
            stage = Begin(Stages.FidelityChecked);
            var fidelity = FidelityChecker.Compare(live, FidelityChecker.Scan(bytes, token), token);
            result.FidelityObjects = fidelity.ObjectsCompared;
            result.FidelityAttributes = fidelity.AttributesCompared;
            result.FidelityReferences = fidelity.ReferencesCompared;
            result.FidelityTargetsConfirmed = fidelity.ReferenceTargetsConfirmed;
            result.FidelityTargetsNotCheckable = fidelity.ReferenceTargetsNotCheckable;
            result.FidelityMismatches = fidelity.MismatchCount;
            foreach (var mismatch in fidelity.Mismatches)
            {
                result.Errors.Add(new ErrorRecord(Stages.FidelityChecked, "FIDELITY_MISMATCH", mismatch));
            }

            End(
                stage,
                fidelity.Passed ? StageStatus.Pass : StageStatus.Failed,
                $"{fidelity.ObjectsCompared} objects, {fidelity.AttributesCompared} attributes, {fidelity.ReferencesCompared} references compared; " +
                $"{fidelity.ReferenceTargetsNotCheckable} targets not independently checkable; {fidelity.MismatchCount} mismatches",
                fidelity.Passed ? null : "FidelityMismatch");

            // 7 + 8. instance construction and native edit/replay (the exerciser times and bounds both itself).
            stage = Begin(Stages.InstanceConstruction);
            var exerciser = new InstanceExerciser(service, workspace, resource, _resources, factory, _options.Seed, token);
            var exercise = exerciser.Run();
            result.Exercise = exercise;
            End(stage, exercise.Construction.ToString(), exercise.ConstructionDetail, exercise.Construction == ExerciseStatus.TIMEOUT ? "Timeout" : null);
            stage.ElapsedMs = exercise.ConstructionMs;
            var edit = result.Stage(Stages.NativeEditReplay);
            edit.Status = exercise.EditReplay.ToString();
            edit.Detail = exercise.EditReplayDetail;
            edit.ElapsedMs = exercise.EditReplayMs;
            edit.ErrorType = exercise.EditReplay == ExerciseStatus.TIMEOUT ? "Timeout" : null;
            if (exercise.Construction == ExerciseStatus.TIMEOUT)
            {
                result.Errors.Add(new ErrorRecord(Stages.InstanceConstruction, "TIMEOUT", exercise.ConstructionDetail));
            }

            if (exercise.EditReplay == ExerciseStatus.TIMEOUT)
            {
                result.Errors.Add(new ErrorRecord(Stages.NativeEditReplay, "TIMEOUT", exercise.EditReplayDetail));
            }

            if (exercise.Construction == ExerciseStatus.FAILED)
            {
                result.Errors.Add(new ErrorRecord(Stages.InstanceConstruction, "NATIVE_OPERATION_REJECTED", exercise.ConstructionDetail));
            }

            if (exercise.EditReplay == ExerciseStatus.FAILED)
            {
                result.Errors.Add(new ErrorRecord(Stages.NativeEditReplay, "EDIT_OR_REPLAY_MISMATCH", exercise.EditReplayDetail));
            }
        }
        catch (OperationCanceledException)
        {
            var stage = result.Stage(current);
            stage.Status = StageStatus.Timeout;
            stage.ElapsedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 3);
            stage.ErrorType = "Timeout";
            stage.Detail = $"exceeded the per-file budget of {_options.TimeoutMs} ms";
            result.Errors.Add(new ErrorRecord(current, "TIMEOUT", stage.Detail));
        }
        catch (Exception ex)
        {
            // Error isolation: whatever a single file provokes is recorded against that file and stage.
            var stage = result.Stage(current);
            stage.Status = StageStatus.Failed;
            stage.ElapsedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 3);
            stage.ErrorType = ex.GetType().Name;
            stage.Detail = Clip(ex.Message);
            result.Errors.Add(new ErrorRecord(current, "EXCEPTION:" + ex.GetType().Name, Clip(ex.Message)));
        }

        return Finish(result, total);
    }

    private static void RecordAnalysis(FileResult result, EcoreResource resource, ConstructAnalysis analysis)
    {
        result.ReferencesTotal = analysis.ReferencesTotal;
        result.ReferencesResolvedLocal = analysis.ReferencesResolvedLocal;
        result.ReferencesResolvedBuiltin = analysis.ReferencesResolvedBuiltin;
        result.ReferencesResolvedCorpus = analysis.ReferencesResolvedCorpus;
        result.ReferencesUnresolved = analysis.ReferencesUnresolved;
        result.ContainmentDeclaredNonUnique = analysis.ContainmentDeclaredNonUnique;
        foreach (var (key, count) in analysis.Counts)
        {
            result.Constructs[key] = count;
        }

        foreach (var feature in analysis.Features)
        {
            result.Features.Add(new FeatureRow
            {
                Location = feature.Location,
                ElementId = feature.ElementId,
                Kind = feature.Kind,
                Lower = feature.LowerBound,
                Upper = feature.UpperBound,
                Ordered = feature.Ordered,
                Unique = feature.Unique,
                Semantics = feature.Semantics.ToString(),
                NativeKind = feature.NativeKind?.ToString() ?? "none",
                ValueType = feature.ValueTypeClass.ToString(),
                TypeLabel = feature.TypeLabel,
                Constructs = string.Join('|', feature.Constructs),
                Representation = feature.Representation.ToString(),
                Enforcement = feature.Enforcement.ToString(),
                Operations = feature.Operations.ToString()
            });
        }

        result.WorstRepresentation = analysis.Worst(r => r.Representation, false).ToString();
        result.WorstRepresentationInProfile = analysis.Worst(r => r.Representation, true).ToString();
        result.WorstEnforcement = analysis.Worst(r => r.Enforcement, false).ToString();
        result.WorstOperations = analysis.Worst(r => r.Operations, false).ToString();
        result.OutOfProfileConstructs = analysis.Counts.Keys.Where(k => !EcoreProfile.Get(k).InProfile).ToList();

        // Unresolved references, grouped by reason with a few literal examples.
        foreach (var group in resource.AllReferences
                     .Where(r => r.Resolution is not { IsResolved: true })
                     .GroupBy(r => r.Resolution?.Status ?? ReferenceStatus.Malformed)
                     .OrderBy(g => g.Key.ToString(), StringComparer.Ordinal))
        {
            var examples = string.Join(" ; ", group.Select(r => r.Literal).Distinct(StringComparer.Ordinal).OrderBy(l => l, StringComparer.Ordinal).Take(3).Select(Clip));
            var detail = group.First().Resolution?.Detail;
            result.Errors.Add(new ErrorRecord(
                Stages.ReferencesResolved,
                "UNRESOLVED_REFERENCE:" + group.Key,
                $"{detail}; e.g. {examples}",
                group.Count()));
        }
    }

    private static FileResult Finish(FileResult result, Stopwatch total)
    {
        Categorize(result);
        if (result.Errors.Count > MaxErrorRecordsPerKind * 6)
        {
            result.Errors = result.Errors.Take(MaxErrorRecordsPerKind * 6).ToList();
        }

        result.TotalMs = Math.Round(total.Elapsed.TotalMilliseconds, 3);
        return result;
    }

    /// <summary>
    /// Derives the file-level verdicts from the stages and the construct outcomes.
    ///
    /// A file is only assessed when it was loaded, mapped and its fidelity check
    /// ran and passed. On top of that:
    /// <list type="bullet">
    /// <item><b>strict exact</b> — every reference resolved, no construct outside the profile, every construct EXACT (or not applicable) on the representation layer;</item>
    /// <item><b>strict exact with enforcement</b> — additionally EXACT on the enforcement layer;</item>
    /// <item><b>profile exact</b> — every reference resolved and every <i>in-profile</i> construct EXACT; out-of-profile constructs are listed, not judged;</item>
    /// <item><b>profile supported</b> — every reference resolved and every in-profile construct EXACT or APPROXIMATED as the profile declares.</item>
    /// </list>
    /// </summary>
    public static void Categorize(FileResult result)
    {
        string Status(string stage) => result.Stages.TryGetValue(stage, out var s) ? s.Status : StageStatus.NotRun;

        var loaded = Status(Stages.XmlParsed) == StageStatus.Pass && Status(Stages.EcoreLoaded) == StageStatus.Pass;
        var mapped = loaded && Status(Stages.Mapped) == StageStatus.Pass;
        var fidelity = Status(Stages.FidelityChecked);
        var resolved = Status(Stages.ReferencesResolved) == StageStatus.Pass;
        var assessed = mapped && fidelity == StageStatus.Pass;

        var worstAll = ParseOutcome(result.WorstRepresentation);
        var worstProfile = ParseOutcome(result.WorstRepresentationInProfile);
        var worstEnforcement = ParseOutcome(result.WorstEnforcement);
        var hasOutOfProfile = result.OutOfProfileConstructs.Count > 0;

        result.StrictExact = assessed && resolved && !hasOutOfProfile && worstAll <= Outcome.EXACT;
        result.StrictExactWithEnforcement = result.StrictExact && worstEnforcement <= Outcome.EXACT;
        result.ProfileExact = assessed && resolved && worstProfile <= Outcome.EXACT;
        result.ProfileSupported = assessed && resolved && worstProfile <= Outcome.APPROXIMATED;

        if (!loaded || (Status(Stages.Mapped) is StageStatus.Failed) || fidelity == StageStatus.Failed)
        {
            result.Category = "ERROR";
        }
        else if (!assessed)
        {
            result.Category = "UNASSESSED";
        }
        else if (!resolved)
        {
            result.Category = "UNRESOLVED";
        }
        else if (worstAll >= Outcome.ERROR)
        {
            // Loaded and resolved, but it contains a construct that is invalid Ecore (bounds, missing type, cycle).
            result.Category = "INVALID_CONSTRUCT";
        }
        else if (worstAll == Outcome.UNSUPPORTED)
        {
            result.Category = "UNSUPPORTED";
        }
        else if (result.StrictExact)
        {
            result.Category = "EXACT";
        }
        else
        {
            result.Category = "PARTIAL";
        }
    }

    private static Outcome ParseOutcome(string value) =>
        Enum.TryParse<Outcome>(value, out var outcome) ? outcome : Outcome.NOT_APPLICABLE;

    private static string Clip(string value) => value.Length <= 240 ? value : value[..240] + "…";
}

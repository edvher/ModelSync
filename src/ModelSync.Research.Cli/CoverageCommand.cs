using System.Diagnostics;
using System.Globalization;
using ModelSync.Research.Corpus.Ingestion;
using ModelSync.Research.Corpus.Reporting;
using ModelSync.Research.Corpus.Runner;

// Like Cli and Args in Program.cs, this type lives in the global namespace of the executable.

/// <summary>
/// <c>modelsync-research coverage</c>: the ModelSet / Ecore applicability sweep.
/// This class only parses arguments, calls <c>ModelSync.Research.Corpus</c> and
/// prints; the pipeline lives in the library. It is fully offline: no model
/// call, no network access, and the dataset is only ever read.
/// </summary>
internal static class CoverageCommand
{
    public const string Usage = """
        Corpus coverage (offline; reads the dataset, never modifies or extracts it)
          coverage [--dataset <modelset.zip|dir>] --output <dir> [--metadata-source <zip|dir>]
                   [--mode inventory|pilot|full] [--seed 42] [--timeout-ms 60000] [--workers N]
                   [--pilot-size 200] [--resume] [--feature-detail] [--allow-mismatch] [--work-dir DIR]
                                                  Ecore applicability of the native representation on ModelSet:
                                                  manifest + identity check (inventory), a seeded sample (pilot)
                                                  or every file (full). Exit 1 when the identity check fails.
                                                  Without --dataset, MODELSYNC_MODELSET_DIR names a directory that
                                                  holds modelset.zip and modelset-dataset-0.9.4.zip.
        """;

    /// <summary>The environment variable <c>research/sources.lock.json</c> uses to locate the two ModelSet archives.</summary>
    public const string DatasetDirectoryVariable = "MODELSYNC_MODELSET_DIR";

    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "resume", "feature-detail", "allow-mismatch" };
    private static readonly HashSet<string> Values = new(StringComparer.Ordinal)
    {
        "dataset", "metadata-source", "output", "mode", "seed", "timeout-ms", "workers", "pilot-size", "work-dir"
    };

    public static int Run(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            if (Flags.Contains(name))
            {
                flags.Add(name);
            }
            else if (Values.Contains(name))
            {
                values[name] = i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Option --{name} needs a value.");
            }
            else
            {
                throw new ArgumentException($"Unknown option --{name} for 'coverage'.");
            }
        }

        // Default location: the directory the source lock points at through MODELSYNC_MODELSET_DIR. Options override it.
        var defaultDirectory = System.Environment.GetEnvironmentVariable(DatasetDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(defaultDirectory))
        {
            var defaultDataset = Path.Combine(defaultDirectory, "modelset.zip");
            var defaultMetadata = Path.Combine(defaultDirectory, "modelset-dataset-0.9.4.zip");
            if (!values.ContainsKey("dataset") && File.Exists(defaultDataset))
            {
                values["dataset"] = defaultDataset;
                if (!values.ContainsKey("metadata-source") && File.Exists(defaultMetadata))
                {
                    values["metadata-source"] = defaultMetadata;
                }
            }
        }

        var datasetPath = values.GetValueOrDefault("dataset")
            ?? throw new ArgumentException($"coverage needs --dataset <modelset.zip|dir>, or {DatasetDirectoryVariable} set to a directory that contains modelset.zip.");
        var output = values.GetValueOrDefault("output") ?? throw new ArgumentException("coverage needs --output <dir>.");
        var mode = values.GetValueOrDefault("mode", "full") switch
        {
            "inventory" => CoverageMode.Inventory,
            "pilot" => CoverageMode.Pilot,
            "full" => CoverageMode.Full,
            var other => throw new ArgumentException($"--mode must be inventory, pilot or full (got '{other}').")
        };

        int Int(string name, int fallback) => values.TryGetValue(name, out var text)
            ? int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value
                : throw new ArgumentException($"--{name} must be a positive integer.")
            : fallback;

        var seed = values.TryGetValue("seed", out var seedText)
            ? int.TryParse(seedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeed) ? parsedSeed : throw new ArgumentException("--seed must be an integer.")
            : 42;
        var options = new CoverageOptions
        {
            Mode = mode,
            Seed = seed,
            TimeoutMs = Int("timeout-ms", 60_000),
            Workers = Int("workers", Math.Max(1, Environment.ProcessorCount)),
            PilotSize = Int("pilot-size", 200),
            Resume = flags.Contains("resume"),
            WorkDirectory = mode == CoverageMode.Inventory ? null : values.GetValueOrDefault("work-dir") ?? Path.Combine(output, ".work"),
            Log = Console.Error.WriteLine
        };

        try
        {
            using var dataset = CorpusSource.Open(datasetPath);
            using var metadataSource = values.TryGetValue("metadata-source", out var metadataPath) ? CorpusSource.Open(metadataPath) : null;

            Console.Error.WriteLine($"inventory: reading {dataset.Kind} '{datasetPath}'");
            var manifest = DatasetManifest.Build(dataset, metadataSource);
            var identity = manifest.Identity;
            Console.WriteLine($"raw .ecore files          {identity.RawEcoreFiles}");
            Console.WriteLine($"metadata rows / joined    {identity.MetadataRows?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} / {identity.AnnotatedJoinRows?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}");
            Console.WriteLine($"models rows (not used as denominator) {identity.ModelsRows?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}");
            Console.WriteLine($"id mismatches             {identity.MismatchCount} (raw without metadata {identity.RawWithoutMetadata.Count}, metadata without raw {identity.MetadataWithoutRaw.Count}, " +
                              $"raw without models row {identity.RawWithoutModelsRow.Count}, repo/filename {identity.RepoFilenameMismatches.Count})");
            Console.WriteLine($"dataset sha256            {manifest.DatasetSha256 ?? "n/a (directory input)"}");
            Console.WriteLine($"manifest sha256           {manifest.ManifestSha256}");
            Console.WriteLine($"identity verified         {identity.Verified}{(identity.PinnedExpectedCount is { } expected ? $" (pinned archive, expected {expected})" : " (input is not the pinned archive; no expected count)")}");

            if (!identity.Verified && !flags.Contains("allow-mismatch"))
            {
                // Still write the manifest and the inventory report so the mismatch can be inspected.
                var inventoryOnly = new CoverageRunner(dataset, manifest, options with { Mode = CoverageMode.Inventory, WorkDirectory = null }).Run();
                CoverageReport.WriteAll(inventoryOnly, output, RunInfo(args), featureDetail: false);
                Console.Error.WriteLine(identity.MetadataAvailable
                    ? "Strict verification failed: the raw corpus and the metadata database do not describe the same set of models. See the report; use --allow-mismatch to run anyway."
                    : "Strict verification failed: no metadata database (datasets/dataset.ecore/data/ecore.db) was found. Pass --metadata-source or --allow-mismatch.");
                return 1;
            }

            var run = new CoverageRunner(dataset, manifest, options).Run();
            CoverageReport.WriteAll(run, output, RunInfo(args), flags.Contains("feature-detail"));

            if (mode != CoverageMode.Inventory)
            {
                Console.WriteLine($"files processed           {run.Results.Count} in {run.WallSeconds.ToString("F1", CultureInfo.InvariantCulture)} s with {options.Workers} worker(s), {run.ResumedFiles} resumed");
                foreach (var stage in Stages.All)
                {
                    var counts = run.Results.GroupBy(r => r.Stage(stage).Status, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => $"{g.Key} {g.Count()}");
                    Console.WriteLine($"  {stage,-22} {string.Join(", ", counts)}");
                }

                Console.WriteLine($"strict whole-file exact   {run.Results.Count(r => r.StrictExact)}");
                Console.WriteLine($"declared profile exact    {run.Results.Count(r => r.ProfileExact)}");
                Console.WriteLine($"declared profile supported {run.Results.Count(r => r.ProfileSupported)}");
            }

            Console.WriteLine($"results written to        {Path.GetFullPath(output)}");
            return 0;
        }
        catch (Exception ex) when (ex is CorpusSecurityException or CorpusFormatException or FileNotFoundException)
        {
            Console.Error.WriteLine($"coverage: {ex.Message}");
            return 1;
        }
    }

    private static RunEnvironment RunInfo(string[] args)
    {
        var commit = Git("rev-parse HEAD");
        var status = Git("status --porcelain --untracked-files=no");
        return new RunEnvironment(
            commit,
            commit is null ? null : !string.IsNullOrWhiteSpace(status),
            "modelsync-research " + string.Join(' ', args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a))
            + (args.Contains("--dataset") ? string.Empty : $"   (dataset located through {DatasetDirectoryVariable})"));
    }

    /// <summary>Asks git for the revision of the working directory; null when git or a repository is not available.</summary>
    private static string? Git(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(10_000);
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}

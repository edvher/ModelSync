using ModelSync.Research.Original;

/// <summary>
/// <c>original …</c> — the published MODELS 2025 benchmark cases, read from a
/// local checkout (<c>--source DIR</c> or <c>MODELSYNC_ORIGINAL_CASES</c>).
/// This file only parses arguments and prints.
/// </summary>
internal static class OriginalCommand
{
    public static int Run(Args options)
    {
        var source = OriginalSource.Locate(options.Value("source"));
        if (source is null)
        {
            Console.Error.WriteLine(
                $"No checkout of the original benchmark found. Clone {OriginalSource.RepositoryUrl} and pass --source DIR " +
                $"or set {OriginalSource.EnvironmentVariable}. The files are not redistributed with this repository.");
            return 1;
        }

        return options.Positional(1) switch
        {
            "verify" => Verify(source, options),
            "reference" => Reference(source, options),
            "manifest" => Manifest(source, options),
            _ => throw new ArgumentException("original needs: verify | reference | manifest")
        };
    }

    /// <summary>Writes the dataset manifest and the conversion report (hashes, counts and findings — no source content).</summary>
    private static int Manifest(OriginalSource source, Args options)
    {
        var directory = options.Value("out") ?? Path.Combine("research", "original");
        Directory.CreateDirectory(directory);
        var manifest = OriginalReport.BuildManifest(source);
        File.WriteAllText(Path.Combine(directory, "manifest.json"),
            System.Text.Json.JsonSerializer.Serialize(manifest, ModelSync.Research.Canonical.JsonIndented) + "\n");
        File.WriteAllText(Path.Combine(directory, "conversion-report.md"), OriginalReport.ConversionMarkdown(manifest));
        Console.WriteLine($"attempted {manifest.Attempted} · imported {manifest.Imported} · round-tripping {manifest.RoundTripping}");
        Console.WriteLine($"Wrote manifest.json and conversion-report.md to {directory}");
        return manifest.Imported == manifest.Attempted && manifest.RoundTripping == manifest.Attempted ? 0 : 1;
    }

    /// <summary>The reference-original arm, offline: prompt sizes and the published responses. No provider is called.</summary>
    private static int Reference(OriginalSource source, Args options)
    {
        var report = OriginalReport.BuildReference(source);
        Console.WriteLine($"reference-original — published method, input and protocol only (adapter {ReferenceOriginal.AdapterVersion})");
        Console.WriteLine($"published model {report.Model} · temperature {report.Temperature} · top_p {report.TopP} · status NOT_RUN (no provider call is made by this command)");
        Console.WriteLine();
        Console.WriteLine($"{"case",-28} {"variant",-7} {"est. input tokens",17} {"model chars",11} {"diff_a",8} {"diff_b",8}");
        foreach (var p in report.Prompts)
        {
            Console.WriteLine($"{OriginalCaseLibrary.CaseId(p.CaseDirectory),-28} {p.Variant,-7} {p.EstimatedInputTokens,17} {p.ModelCharacters,11} {p.DiffACharacters,8} {p.DiffBCharacters,8}");
        }

        foreach (var error in report.Errors)
        {
            Console.WriteLine($"NOT BUILT {error}");
        }

        Console.WriteLine();
        Console.WriteLine("Published responses (reference outputs of the publication; element-level comparison with this repository's oracle):");
        Console.WriteLine($"{"case",-28} {"variant",-7} {"reported",8} {"expected",8} {"matched",7}  options");
        foreach (var r in report.Published)
        {
            Console.WriteLine($"{r.CaseId,-28} {r.Variant,-7} {r.Reported,8} {r.Expected,8} {r.Matched,7}  {string.Join(" ", r.Options.Select(o => $"{o.Key}:{o.Value}"))}");
        }

        if (options.Value("dump") is { } dump)
        {
            // Preprocessed inputs are derived from the unlicensed source: write them only where the operator asks.
            Directory.CreateDirectory(dump);
            var config = ReferenceOriginal.LoadConfig(source);
            foreach (var p in OriginalCaseLibrary.Published)
            {
                var folder = Path.Combine(source.Root, "evaluation_examples", p.Directory);
                var id = OriginalCaseLibrary.CaseId(p.Directory);
                File.WriteAllText(Path.Combine(dump, id + ".model.txt"), ReferenceOriginal.CleanModel(Path.Combine(folder, "base.xml"), config.ModelAttributesToRemove));
                File.WriteAllText(Path.Combine(dump, id + ".diff1.txt"), ReferenceOriginal.CleanDiff(Path.Combine(folder, "diff1.xml"), config.DiffAttributesToRemove));
                File.WriteAllText(Path.Combine(dump, id + ".diff2.txt"), ReferenceOriginal.CleanDiff(Path.Combine(folder, "diff2.xml"), config.DiffAttributesToRemove));
            }

            File.WriteAllText(Path.Combine(dump, "instructions.primed.txt"), config.PrimedInstructions);
            Console.WriteLine($"Wrote preprocessed inputs to {dump} (do not commit: derived from a source without a licence).");
        }

        if (options.Value("out") is { } directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "reference-original.json"), System.Text.Json.JsonSerializer.Serialize(report, ModelSync.Research.Canonical.JsonIndented));
            Console.WriteLine($"Wrote reference-original.json to {directory}");
        }

        return report.Errors.Count == 0 ? 0 : 1;
    }

    private static int Verify(OriginalSource source, Args options)
    {
        var imports = OriginalCaseLibrary.ImportAll(source);
        Console.WriteLine($"source   {source.Root}");
        Console.WriteLine($"revision {source.Revision ?? "UNKNOWN"} (adapter pinned to {OriginalSource.PinnedRevision})");
        Console.WriteLine();
        foreach (var import in imports)
        {
            Console.WriteLine($"{import.Id,-28} {import.Status,-20} round-trip {(import.RoundTrips ? "yes" : "NO")}  oracle {import.OracleStatus}");
            if (import.Error is not null)
            {
                Console.WriteLine($"    error: {import.Error}");
            }

            foreach (var side in new[] { import.Left, import.Right })
            {
                if (side is null)
                {
                    continue;
                }

                var d = side.Interpretation;
                Console.WriteLine($"    {side.Side,-5} {d.Status,-20} edits {d.Edits.Count} (implied {d.Edits.Count(e => e.Implied)}) · excluded {d.Log.Excluded.Values.Sum()} · unresolved {d.Log.Unresolved.Count} · out-of-profile {d.OutOfProfile.Count} · contradictions {d.Mismatches.Count} · dangling {side.DanglingReferences.Count}");
                if (!options.Flag("verbose"))
                {
                    continue;
                }

                for (var i = 0; i < d.Edits.Count; i++)
                {
                    var e = d.Edits[i];
                    var what = e.Kind switch
                    {
                        EditKind.Add => $"ADD    {e.Node!.Render()}",
                        EditKind.Set => $"SET    {e.NodeId} {e.Property}: '{e.Old}' -> '{e.New}'",
                        _ => $"REMOVE {e.NodeId}{(e.Implied ? " (implied)" : "")}"
                    };
                    Console.WriteLine($"      [{string.Join(",", side.Aliases[i])}] {what}");
                }

                foreach (var (rule, count) in d.Log.Excluded) Console.WriteLine($"      excluded x{count}: {rule}");
                foreach (var line in d.Log.Unresolved) Console.WriteLine($"      UNRESOLVED: {line}");
                foreach (var line in d.OutOfProfile) Console.WriteLine($"      out-of-profile: {line}");
                foreach (var line in d.Mismatches) Console.WriteLine($"      CONTRADICTION: {line}");
                foreach (var line in d.Log.Notes) Console.WriteLine($"      note: {line}");
                foreach (var line in side.DanglingReferences) Console.WriteLine($"      dangling: {line}");
                foreach (var line in side.Differences) Console.WriteLine($"      ROUND-TRIP DIFFERENCE: {line}");
            }

            if (import.Native is { } native)
            {
                Console.WriteLine($"    native conflicts: {native.Mandatory} mandatory, {native.Automatic} automatic");
                if (options.Flag("verbose"))
                {
                    foreach (var line in native.Lines) Console.WriteLine($"      {line}");
                }
            }
        }

        return imports.All(i => i.Definition is not null && i.RoundTrips) ? 0 : 1;
    }
}

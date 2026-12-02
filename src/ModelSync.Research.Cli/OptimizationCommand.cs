using System.Text.Json;
using ModelSync.Research;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Original;


/// <summary>
/// Commands of the optimization phase (v3): offline rescoring and the selection-only, planning
/// and reporting commands of the new arms. Like the rest of the CLI this file parses arguments
/// and prints; the logic is in <c>ModelSync.Research</c>.
/// </summary>
internal static class OptimizationCommand
{
    /// <summary>Every case this checkout can rebuild: the built-in sets, the seeded generator and — with a checkout — the original cases.</summary>
    internal static Func<string, CaseDefinition?> CaseFinder(int seed)
    {
        var known = SyntheticCaseLibrary.All().Concat(SyntheticCaseLibrary.History()).Concat(CaseGenerator.Matrix(seed))
            .GroupBy(c => c.Case.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        if (OriginalSource.Locate() is { } source)
        {
            foreach (var import in OriginalCaseLibrary.ImportAll(source).Where(i => i.Definition is not null))
            {
                known.TryAdd(import.Definition!.Case.Id, import.Definition);
            }
        }

        return id => known.GetValueOrDefault(id);
    }

    /// <summary>
    /// <c>benchmark rescore DIR [DIR ..] --out DIR</c>: adds the canonical view to stored sessions and
    /// prints the raw and the canonical figures side by side. The sessions are only read.
    /// </summary>
    internal static int Rescore(Args options)
    {
        var directories = new List<string>();
        for (var i = 2; options.Positional(i) is { } directory; i++)
        {
            directories.Add(directory);
        }

        if (directories.Count == 0)
        {
            throw new ArgumentException("benchmark rescore needs at least one session directory.");
        }

        var output = options.Value("out");
        if (output is not null && directories.Any(d => Path.GetFullPath(d) == Path.GetFullPath(output)))
        {
            throw new ArgumentException("--out must not be one of the sessions: stored sessions are never written to.");
        }

        var rows = new List<object>();
        Console.WriteLine($"rules {FindingCanonicalizer.Version}; raw = the stored score, canonical = each conflict once");
        Console.WriteLine($"{"session",-22} {"method",-17} {"runs",4} {"rescored",8} {"raw TP/FP/FN",14} {"canon TP/FP/FN",15} {"sem raw TP/FP/FN",17} {"sem canon",12} {"dupl",5} {"confirm",7} {"disagr",6} {"near",5}");
        foreach (var directory in directories)
        {
            var runs = RunStore.ReadEffectiveRuns(Path.Combine(directory, "runs.jsonl"));
            var session = Path.GetFileName(Path.GetFullPath(directory));
            var rescored = CanonicalRescorer.Rescore(runs, CaseFinder(runs.Select(r => r.Seed).FirstOrDefault(42)));
            foreach (var group in rescored.GroupBy(r => r.Run.Method).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var done = group.Where(r => r.Status == CanonicalRescorer.Rescored).Select(r => r.Run).ToList();
                static string Triple(IEnumerable<DetectionScore?> scores)
                {
                    var list = scores.Where(s => s is not null).Select(s => s!).ToList();
                    return $"{list.Sum(s => s.Tp)}/{list.Sum(s => s.Fp)}/{list.Sum(s => s.Fn)}";
                }

                Console.WriteLine($"{session,-22} {group.Key,-17} {group.Count(),4} {done.Count,8} {Triple(done.Select(r => r.DetectionCombined)),14} " +
                                  $"{Triple(done.Select(r => r.Canonical!.DetectionCombined)),15} {Triple(done.Select(r => r.Canonical!.SemanticRaw)),17} " +
                                  $"{Triple(done.Select(r => r.Canonical!.SemanticCanonical)),12} {done.Sum(r => r.Canonical!.DuplicateReports),5} " +
                                  $"{done.Sum(r => r.Canonical!.NativeConfirmations),7} {done.Sum(r => r.Canonical!.Disagreements),6} {done.Sum(r => r.Canonical!.NearDuplicates),5}");
            }

            foreach (var reason in rescored.Where(r => r.Status == CanonicalRescorer.Unavailable).GroupBy(r => r.Reason).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                Console.WriteLine($"{session,-22} UNAVAILABLE {reason.Count()} run(s): {reason.Key}");
            }

            if (output is not null)
            {
                var target = Path.Combine(output, session);
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "canonical.csv"), ReportWriter.CanonicalCsv(rescored.Select(r => r.Run)));
                var mode = runs.Select(r => r.ProviderMode).FirstOrDefault(m => m != "none") ?? "mock";
                var summary = ReportWriter.Summarize(runs.Select(r => r.ExperimentId).FirstOrDefault() ?? session, mode,
                    runs.Select(r => r.Model).FirstOrDefault(m => m is not null), rescored.Select(r => r.Run).ToList());
                File.WriteAllText(Path.Combine(target, "summary-rescored.json"), JsonSerializer.Serialize(summary, Canonical.JsonIndented));
                File.WriteAllText(Path.Combine(target, "rescore.json"), JsonSerializer.Serialize(new
                {
                    rules = FindingCanonicalizer.Version,
                    source = session,
                    note = "Derived from stored run records; the stored session was not modified. Raw scores are the stored ones.",
                    runs = rescored.Count,
                    rescored = rescored.Count(r => r.Status == CanonicalRescorer.Rescored),
                    unavailable = rescored.Where(r => r.Status == CanonicalRescorer.Unavailable).GroupBy(r => r.Reason!)
                        .OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count())
                }, Canonical.JsonIndented));
            }
        }

        if (output is not null)
        {
            Console.WriteLine($"Wrote canonical.csv, summary-rescored.json and rescore.json per session to {output}");
        }

        return 0;
    }
}

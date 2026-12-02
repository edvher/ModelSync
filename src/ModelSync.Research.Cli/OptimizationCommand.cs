using System.Text.Json;
using ModelSync.Research;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Original;
using ModelSync.Research.Resolution;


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
        var known = SyntheticCaseLibrary.All().Concat(SyntheticCaseLibrary.History()).Concat(HistoryCasesV2.All()).Concat(RequirementCases.All()).Concat(CaseGenerator.Matrix(seed))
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
    /// <c>benchmark select --cases SEL --methods A,B [--out DIR] [--detail CASE]</c>: selection, context and
    /// packing of every case under every arm, without a provider. Prints one line per arm and writes
    /// <c>selection.jsonl</c> / <c>selection.csv</c> when a directory is given.
    /// </summary>
    internal static int Select(Args options, IReadOnlyList<CaseDefinition> cases, ModelSync.Research.Pipeline.PipelineOptions pipeline)
    {
        var methods = options.Value("methods")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                      ?? ModelSync.Research.Selection.SelectionMethods.Known.ToArray();
        foreach (var method in methods)
        {
            if (!ModelSync.Research.Selection.SelectionMethods.Known.Contains(method))
            {
                throw new ArgumentException($"Unknown method '{method}'. Known: {string.Join(", ", ModelSync.Research.Selection.SelectionMethods.Known)}.");
            }
        }

        pipeline = pipeline with
        {
            Context = pipeline.Context with
            {
                IncludeStaticHints = options.Flag("static-hints"),
                MaxScopedInputTokens = options.Int("scoped-token-cap", pipeline.Context.MaxScopedInputTokens),
                MaxFullInputTokens = options.Int("full-token-cap", pipeline.Context.MaxFullInputTokens)
            }
        };
        var records = new List<SelectionRecord>();
        foreach (var definition in cases)
        {
            foreach (var method in methods)
            {
                records.Add(SelectionStudy.Run(definition, method, pipeline, direct: options.Flag("direct")));
            }
        }

        Console.WriteLine($"selection only — no provider, no model call · {cases.Count} case(s) × {methods.Length} arm(s)");
        Console.WriteLine("coverage = expected conflicts whose evidence is inside one task within budget; it is not detection");
        Console.WriteLine($"{"method",-28} {"cases",5} {"tasks",6} {"limit",5} {"requests",8} {"covered",9} {"evidence",9} {"unique",7} {"elements",8} {"payload tok",11} {"request tok",11} {"max req",8} {"ms",6}");
        foreach (var group in records.GroupBy(r => r.Method).OrderBy(g => Array.IndexOf(methods, g.Key)))
        {
            var expected = group.Sum(r => r.Coverage.Expected);
            Console.WriteLine(
                $"{group.Key,-28} {group.Count(),5} {group.Sum(r => r.Candidates),6} {group.Sum(r => r.ContextLimit),5} {group.Sum(r => r.Requests),8} " +
                $"{group.Sum(r => r.Coverage.Covered) + "/" + expected,9} {group.Sum(r => r.EvidenceInTasks),9} {group.Sum(r => r.UniqueEvidenceInTasks),7} " +
                $"{group.Sum(r => r.SelectedElements),8} {group.Sum(r => r.EstimatedPayloadTokens),11} {group.Sum(r => r.EstimatedRequestTokens),11} " +
                $"{group.Max(r => r.MaxRequestTokens),8} {group.Sum(r => r.TimingsMs.GetValueOrDefault("total")),6}" +
                (group.Any(r => !r.DiscoveryRun) ? "  (discovery stage not run: it needs a provider)" : ""));
        }

        if (options.Value("detail") is { } detail)
        {
            foreach (var record in records.Where(r => r.CaseId == detail))
            {
                Console.WriteLine($"\n{record.CaseId} · {record.Method}: {record.Candidates} task(s), covered {record.Coverage.Covered}/{record.Coverage.Expected}" +
                                  (record.Coverage.MissedIds.Count > 0 ? $", missed {string.Join(", ", record.Coverage.MissedIds)}" : ""));
                foreach (var line in record.Events)
                {
                    Console.WriteLine($"  event  {line}");
                }

                foreach (var pair in record.Trace?.Ranking ?? Array.Empty<ModelSync.Research.Selection.RankedPair>())
                {
                    Console.WriteLine($"  pair   {pair.Left,-6} × {pair.Right,-6} {pair.Score,6:F3} {string.Join("+", pair.Kinds),-40} via {pair.Via ?? "-",-14} " +
                                      $"{(pair.Kept ? "kept" : pair.Pruned)}{(pair.Transient ? " (transient)" : "")}");
                }

                foreach (var line in record.Trace?.PruningLog ?? Array.Empty<string>())
                {
                    Console.WriteLine($"  log    {line}");
                }
            }
        }

        if (options.Value("out") is { } output)
        {
            Directory.CreateDirectory(output);
            // --summary-only: counts without the ranking and pruning trace (for very large sets, and for
            // sources whose element ids must not be redistributed).
            if (!options.Flag("summary-only"))
            {
                File.WriteAllLines(Path.Combine(output, "selection.jsonl"), records.Select(r => JsonSerializer.Serialize(r, Canonical.Json)));
            }

            File.WriteAllText(Path.Combine(output, "selection.csv"), SelectionStudy.Csv(records));
            Console.WriteLine($"\nWrote {(options.Flag("summary-only") ? "" : "selection.jsonl and ")}selection.csv to {output}");
        }

        return 0;
    }

    /// <summary>
    /// <c>benchmark resolve --cases SEL [--strategies A,B] [--profile-gate …] [--repair …] [--out DIR]</c>: the
    /// resolution-only study. Every strategy decides the same oracle-derived groups; no model is called.
    /// </summary>
    internal static async Task<int> Resolve(Args options, IReadOnlyList<CaseDefinition> cases, ModelSync.Research.Pipeline.PipelineOptions pipeline)
    {
        var strategies = options.Value("strategies")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                         ?? DecisionStrategies.All.ToArray();
        var seed = options.Int("seed", 42);
        var records = new List<ResolutionRecord>();
        foreach (var definition in cases)
        {
            foreach (var strategy in strategies)
            {
                records.Add(await ResolutionStudy.RunAsync(definition, strategy, seed, pipeline.Profile, pipeline.Selection));
            }
        }

        Console.WriteLine($"resolution-only study — groups are {ResolutionStudy.GroupSource} (not detections), no model is called · {cases.Count} case(s)");
        Console.WriteLine($"profile gate {pipeline.Profile.Gate}, repair {pipeline.Profile.Repair}, seed {seed}");
        Console.WriteLine($"{"strategy",-18} {"cases",5} {"published",9} {"conv",5} {"decided",8} {"allowed",8} {"abstain",7} {"mand.abst",9} {"fallback",8} {"req held",9} {"introduced",10} {"preserved",10}");
        foreach (var group in records.GroupBy(r => r.Strategy).OrderBy(g => Array.IndexOf(strategies, g.Key)))
        {
            var published = group.Where(r => r.Published).ToList();
            Console.WriteLine(
                $"{group.Key,-18} {group.Count(),5} {published.Count,9} {published.Count(r => r.Converged == true),5} " +
                $"{group.Sum(r => r.DecidedConflicts) + "/" + group.Sum(r => r.ExpectedConflicts),8} {group.Sum(r => r.AllowedDecisions),8} {group.Sum(r => r.Abstained),7} " +
                $"{group.Sum(r => r.MandatoryAbstentions),9} {group.Sum(r => r.Decisions.Count(d => d.Fallback)),8} " +
                $"{published.Sum(r => r.RequirementsHeld ?? 0) + "/" + published.Sum(r => r.Requirements),9} {published.Sum(r => r.IntroducedViolations ?? 0),10} " +
                $"{published.Sum(r => r.PreservationHeld ?? 0) + "/" + published.Sum(r => (r.PreservationHeld ?? 0) + (r.PreservationFailed ?? 0)),10}");
        }

        if (options.Flag("verbose"))
        {
            foreach (var r in records)
            {
                Console.WriteLine($"  {r.CaseId,-28} {r.Strategy,-18} {r.TransactionStatus,-16} " +
                                  string.Join(" ", r.Decisions.Select(d => $"{d.Kind}:{d.Decision ?? d.Status}/{d.ReasonCode}")));
            }
        }

        if (options.Value("out") is { } output)
        {
            Directory.CreateDirectory(output);
            File.WriteAllLines(Path.Combine(output, "resolution.jsonl"), records.Select(r => JsonSerializer.Serialize(r, Canonical.Json)));
            Console.WriteLine($"\nWrote resolution.jsonl to {output}");
        }

        return records.Any(r => r.MandatoryAbstentions > 0) ? 1 : 0;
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
            var session = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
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

    internal static ProfileOptions Profile(Args options) => new(
        (options.Value("profile-gate") ?? "report-only") switch
        {
            "strict" => ProfileGate.Strict,
            "report-only" => ProfileGate.ReportOnly,
            var other => throw new ArgumentException($"Unknown --profile-gate '{other}' (report-only | strict).")
        },
        (options.Value("repair") ?? "none") switch
        {
            "dependency-aware" => RepairPolicy.DependencyAware,
            "none" => RepairPolicy.None,
            var other => throw new ArgumentException($"Unknown --repair '{other}' (none | dependency-aware).")
        });

    /// <summary>
    /// <c>benchmark replay-resolution DIR [DIR ..] [--profile-gate ..] [--repair ..] [--out DIR]</c>: recomposes the
    /// stored findings and decisions of sessions under a profile treatment. Calls nothing; the sessions are only read.
    /// </summary>
    internal static int ReplayResolution(Args options)
    {
        var profile = Profile(options);
        var output = options.Value("out");
        var all = new List<(string Session, ReplayedResolution Run)>();
        Console.WriteLine($"resolution replay · gate {profile.Gate} · repair {profile.Repair} · stored findings and decisions, no provider");
        Console.WriteLine($"{"session",-20} {"method",-17} {"runs",4} {"replayed",8} {"published",9} {"viol.runs stored>now",20} {"repairs",7} {"profile-rej",11} {"blocked",7} {"inadm",5} {"preserved now",13} {"conv",5}");
        for (var i = 2; options.Positional(i) is { } directory; i++)
        {
            if (output is not null && Path.GetFullPath(directory) == Path.GetFullPath(output))
            {
                throw new ArgumentException("--out must not be one of the sessions: stored sessions are never written to.");
            }

            var runs = RunStore.ReadEffectiveRuns(Path.Combine(directory, "runs.jsonl"));
            var session = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
            var replayed = ResolutionReplay.Replay(runs, CaseFinder(runs.Select(r => r.Seed).FirstOrDefault(42)), profile);
            all.AddRange(replayed.Select(r => (session, r)));
            foreach (var group in replayed.GroupBy(r => r.Method).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var done = group.Where(r => r.Status == ResolutionReplay.Replayed).ToList();
                Console.WriteLine($"{session,-20} {group.Key,-17} {group.Count(),4} {done.Count,8} {done.Count(r => r.Published),9} " +
                                  $"{done.Count(r => r.StoredIntroduced > 0) + ">" + done.Count(r => r.IntroducedViolations.Count > 0),20} {done.Sum(r => r.Repairs.Count),7} " +
                                  $"{done.Count(r => r.TransactionStatus == TransactionStatuses.ProfileRejected),11} {done.Count(r => r.TransactionStatus is TransactionStatuses.Blocked or TransactionStatuses.Rejected),7} " +
                                  $"{done.Sum(r => r.DecisionsNoLongerAdmissible),5} {done.Sum(r => r.PreservationHeld ?? 0) + "/" + done.Sum(r => r.PreservationChecked ?? 0),13} {done.Count(r => r.Converged == true),5}");
            }
        }

        if (all.Count == 0)
        {
            throw new ArgumentException("benchmark replay-resolution needs at least one session directory.");
        }

        var replayedAll = all.Where(r => r.Run.Status == ResolutionReplay.Replayed).Select(r => r.Run).ToList();
        Console.WriteLine($"total: {all.Count} runs · {replayedAll.Count} replayed · {replayedAll.Count(r => r.Published)} published · " +
                          $"runs with introduced violations stored {replayedAll.Count(r => r.StoredIntroduced > 0)} → now {replayedAll.Count(r => r.IntroducedViolations.Count > 0)} · " +
                          $"repairs {replayedAll.Sum(r => r.Repairs.Count)} · profile-rejected {replayedAll.Count(r => r.TransactionStatus == TransactionStatuses.ProfileRejected)}");
        foreach (var reason in all.Where(r => r.Run.Status == ResolutionReplay.Unavailable).GroupBy(r => r.Run.Reason).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"UNAVAILABLE {reason.Count()} run(s): {reason.Key}");
        }

        if (output is not null)
        {
            Directory.CreateDirectory(output);
            File.WriteAllLines(Path.Combine(output, "replay.jsonl"), all.Select(r => JsonSerializer.Serialize(new { session = r.Session, r.Run }, Canonical.Json)));
            File.WriteAllText(Path.Combine(output, "replay.json"), JsonSerializer.Serialize(new
            {
                kind = "resolution replay",
                note = "Stored findings and decisions recomposed under the stated profile treatment. No provider was called; detection is unchanged by construction.",
                gate = profile.Gate.ToString(), repair = profile.Repair.ToString(), profileId = ProfileOptions.ProfileId,
                runs = all.Count, replayed = replayedAll.Count, published = replayedAll.Count(r => r.Published),
                runsWithIntroducedStored = replayedAll.Count(r => r.StoredIntroduced > 0),
                runsWithIntroducedNow = replayedAll.Count(r => r.IntroducedViolations.Count > 0),
                repairs = replayedAll.Sum(r => r.Repairs.Count),
                repairsByRule = replayedAll.SelectMany(r => r.Repairs).GroupBy(s => s.Rule).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
                profileRejected = replayedAll.Count(r => r.TransactionStatus == TransactionStatuses.ProfileRejected),
                blocked = replayedAll.Count(r => r.TransactionStatus is TransactionStatuses.Blocked or TransactionStatuses.Rejected),
                decisionsNoLongerAdmissible = replayedAll.Sum(r => r.DecisionsNoLongerAdmissible),
                preservationHeld = replayedAll.Sum(r => r.PreservationHeld ?? 0), preservationChecked = replayedAll.Sum(r => r.PreservationChecked ?? 0),
                converged = replayedAll.Count(r => r.Converged == true),
                remainingViolations = replayedAll.SelectMany(r => r.IntroducedViolations).GroupBy(v => v).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
                unavailable = all.Where(r => r.Run.Status == ResolutionReplay.Unavailable).GroupBy(r => r.Run.Reason!).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count())
            }, Canonical.JsonIndented));
            Console.WriteLine($"Wrote replay.jsonl and replay.json to {output}");
        }

        return 0;
    }
}

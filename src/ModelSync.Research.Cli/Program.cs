using System.Text.Json;
using System.Text.Json.Nodes;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Live;
using ModelSync.Research.Original;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;
using ModelSync.Research.Sources;

// modelsync-research — the scriptable entry point of the research extension.
//
// Every command is offline by default. Live model calls require BOTH
// `--provider live` and the explicit `--live` switch, plus a budget.
// Exit codes: 0 success, 1 a check or run did not fully succeed, 2 usage error.

return await Cli.RunAsync(args);

internal static class Cli
{
    private const string Usage = """
        modelsync-research <command> [options]

        Cases and inspection (offline)
          cases [--source DIR]                    List the built-in synthetic cases and, with a checkout, the original ones
          inspect <case> [--show-operations]      Show a case's histories and native conflicts
          detect <case>                           Native syntactic conflicts of a case
          context <case> [--method M] [--radius N] [--payload]
                                                  Candidate selection and context tasks
          resolve <case> [--method M] [--radius N] [--analyst flag|none|insufficient]
                         [--decider left|right|abstain] [--no-publish]
                                                  Run the whole pipeline on one case

        Original MODELS 2025 cases (offline; need --source DIR or MODELSYNC_ORIGINAL_CASES)
          original verify [--verbose]             Import all ten published cases; show edits, exclusions, losses, round trip
          original manifest [--out DIR]           Write manifest.json and conversion-report.md (hashes and findings, no source content)
          original reference [--out DIR] [--dump DIR]
                                                  reference-original arm: published prompt sizes and published responses (NOT_RUN: no call)

        Benchmark
          benchmark plan  [same options as run] [--out DIR]
                                                  Dry run: what the experiment would send at most. No provider is called.
          benchmark run [--out DIR] [--experiment ID] [--resume]
                        [--cases all|library|isolated|combined|controls|generated|history
                                |original|original-isolated|original-combined|id,id,..]
                        [--methods a,b,..] [--repetitions N] [--seed N] [--radius N] [--static-hints]
                        [--scoped-token-cap N] [--full-token-cap N]
                        [--analyst ..] [--decider ..] [--skip-semantic-on-error]
                        [--provider mock|recorded|live] [--recording FILE] [--record FILE]
                        [--model ID] [--effort LEVEL] [--live]
                        [--max-calls N] [--max-tokens N]                        budget of one scenario run
                        [--analysis-max-output-tokens N] [--resolution-max-output-tokens N] [--max-retries N]
                        [--capture-requests DIR]                                local copy of every request as sent (off by default)
                        [--profile-gate report-only|strict] [--repair none|dependency-aware]
                                                  profile treatment of the resolution stage (default: report-only, none)
                        [--experiment-max-calls N] [--experiment-max-tokens N]  budget of the whole experiment
          benchmark report <DIR>                  Rebuild and print the summary from runs.jsonl (last record per run)
          benchmark table <DIR> [<DIR> ..]        Paper table (Markdown) per experiment, case group and arm, from run records
          benchmark replay-resolution <DIR> [<DIR> ..] [--profile-gate ..] [--repair ..] [--out DIR]
                                                  Recompose stored findings and decisions under a profile treatment (no provider)
          benchmark rescore <DIR> [<DIR> ..] [--out DIR]
                                                  Canonical view of stored sessions (each conflict once); the sessions are only read
          benchmark export-cases --out DIR [--cases ..] [--seed N]
                                                  Write cases in the fixture layout (oracle kept separate)

          A run writes an append-only session (experiment.json, journal.jsonl, runs.jsonl, calls.jsonl).
          An existing session is never overwritten: continue it with --resume or choose another --out.
          Synthetic and original cases cannot be mixed in one experiment.

        Contract checks
          smoke [--kit DIR]                       Selector parity with the research kit's smoke results
          sources verify [--manifest FILE] [--source DIR] [--modelset DIR] [--arachne DIR]
                                                  Recompute SHA-256 of local upstream copies against the source lock
          sources pin --id SOURCE [--source DIR]  Rewrite a source's pinned file hashes from an inspected local copy

        Methods: state-full, operations-full, state-scoped, static-only, changed-only, operation-guided
        Live calls need --provider live --live, both per-run budget options, and the owner's approval of the budget.
        """ + "\n\n" + CoverageCommand.Usage;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        try
        {
            if (args[0] == "coverage") return CoverageCommand.Run(args); // own option set (flags such as --resume)
            var options = new Args(args);
            return options.Positional(0) switch
            {
                "cases" => Cases(options),
                "inspect" => Inspect(options),
                "detect" => Detect(options),
                "context" => Context(options),
                "resolve" => await Resolve(options),
                "benchmark" => options.Positional(1) switch
                {
                    "run" => await BenchmarkRun(options),
                    "plan" => BenchmarkPlan(options),
                    "report" => BenchmarkReport(options),
                    "table" => BenchmarkTable(options),
                    "stress-design" => StressDesign(options),
                    "select" => OptimizationCommand.Select(options, SelectCases(options, options.Value("cases") ?? "all", options.Int("seed", 42)), BuildOptions(options)),
                    "resolve" => await OptimizationCommand.Resolve(options, SelectCases(options, options.Value("cases") ?? "requirements", options.Int("seed", 42)), BuildOptions(options)),
                    "rescore" => OptimizationCommand.Rescore(options),
                    "replay-resolution" => OptimizationCommand.ReplayResolution(options),
                    "export-cases" => ExportCases(options),
                    _ => Fail("benchmark needs: run | plan | select | resolve | stress-design | report | table | rescore | replay-resolution | export-cases")
                },
                "original" => OriginalCommand.Run(options),
                "smoke" => Smoke(options),
                "sources" when options.Positional(1) == "verify" => SourcesVerify(options),
                "sources" when options.Positional(1) == "pin" => SourcesPin(options),
                _ => Fail($"Unknown command '{args[0]}'.")
            };
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine("Run 'modelsync-research --help' for usage.");
        return 2;
    }

    // ------------------------------------------------------------------ cases

    private static int Cases(Args options)
    {
        Console.WriteLine($"{"id",-28} {"family",-15} {"provenance",-20} title");
        foreach (var definition in SyntheticCaseLibrary.All())
        {
            var c = definition.Case;
            Console.WriteLine($"{c.Id,-28} {c.Family,-15} {c.Provenance,-20} {c.Title}");
        }

        Console.WriteLine();
        Console.WriteLine("The cases above are self-authored and synthetic. They are not the published MODELS 2025 artifacts.");
        if (OriginalSource.Locate(options.Value("source")) is { } source)
        {
            Console.WriteLine();
            foreach (var import in OriginalCaseLibrary.ImportAll(source))
            {
                Console.WriteLine($"{import.Id,-28} {string.Join("+", import.Families),-15} {CaseProvenance.SourceReconstructed,-20} {import.SourcePath}  [{import.Status}, oracle {import.OracleStatus}]");
            }

            Console.WriteLine();
            Console.WriteLine($"The orig-* cases are reconstructed from the published inputs at {source.Root} (revision {source.Revision ?? "UNKNOWN"}).");
        }
        else
        {
            Console.WriteLine($"The original cases (orig-*) need a local checkout: --source DIR or {OriginalSource.EnvironmentVariable}.");
        }

        return 0;
    }

    private static IReadOnlyList<CaseDefinition> OriginalCases(Args options)
    {
        var source = OriginalSource.Locate(options.Value("source")) ?? throw new ArgumentException(
            $"The original cases need a local checkout of {OriginalSource.RepositoryUrl}: pass --source DIR or set {OriginalSource.EnvironmentVariable}.");
        var imports = OriginalCaseLibrary.ImportAll(source);
        foreach (var failed in imports.Where(i => i.Definition is null))
        {
            // A case that cannot be imported is reported; it is never replaced by a synthetic analogue.
            Console.Error.WriteLine($"NOT IMPORTED {failed.Id}: {failed.Error}");
        }

        foreach (var incomplete in imports.Where(i => i.Definition is not null && i.OracleStatus != "AUTHORED"))
        {
            Console.Error.WriteLine($"ORACLE {incomplete.Id}: {incomplete.OracleStatus}");
        }

        return imports.Where(i => i.Definition is not null).Select(i => i.Definition!).ToList();
    }

    private static CaseDefinition RequireCase(Args options, int position = 1)
    {
        var id = options.Positional(position) ?? throw new ArgumentException("A case id is required (see 'cases').");
        if (id.StartsWith("orig-", StringComparison.Ordinal))
        {
            return OriginalCases(options).FirstOrDefault(c => c.Case.Id == id) ?? throw new ArgumentException($"Unknown or not importable case '{id}'.");
        }

        return SyntheticCaseLibrary.Find(id) ?? throw new ArgumentException($"Unknown case '{id}'.");
    }

    private static int Inspect(Args options)
    {
        var definition = RequireCase(options);
        var c = definition.Case;
        var frozen = CaseRuntime.Materialize(c).Freeze();
        Console.WriteLine($"{c.Id} — {c.Title}");
        Console.WriteLine(c.Description);
        Console.WriteLine($"family {c.Family} · provenance {c.Provenance} · hash {c.ContentHash}");
        Console.WriteLine($"base {c.BaseOperations.Count} ops · left {frozen.LeftOps.Count} ops · right {frozen.RightOps.Count} ops · native conflicts {frozen.NativeConflicts.Count}");
        foreach (var requirement in c.Requirements)
        {
            Console.WriteLine($"requirement: {requirement}");
        }

        if (options.Flag("show-operations"))
        {
            foreach (var op in frozen.AllOps)
            {
                Console.WriteLine($"  {op.Id}  {op.Native}");
            }
        }

        return 0;
    }

    private static int Detect(Args options)
    {
        var frozen = CaseRuntime.Materialize(RequireCase(options).Case).Freeze();
        if (frozen.NativeConflicts.Count == 0)
        {
            Console.WriteLine("No native syntactic conflicts.");
        }

        foreach (var conflict in frozen.NativeConflicts)
        {
            Console.WriteLine($"{conflict.Id}  {conflict.NativeType,-34} need={conflict.Need,-9} {conflict.LeftOperationId} × {conflict.RightOperationId}  key={conflict.Native.ConflictKey}");
        }

        return 0;
    }

    private static int Context(Args options)
    {
        var definition = RequireCase(options);
        var frozen = CaseRuntime.Materialize(definition.Case).Freeze();
        var method = options.Value("method") ?? SelectionMethods.OperationGuided;
        var selection = NativeSelector.Select(frozen, method, new SelectionPolicy { Radius = options.Int("radius", 1) });
        var tasks = new ContextBuilder(frozen, selection, new ContextPolicy { Requirements = definition.Case.Requirements }).BuildAll();

        Console.WriteLine($"method {method} · radius {selection.Policy.Radius} · hubs [{string.Join(", ", selection.Hubs)}] · candidates {selection.Candidates.Count}");
        foreach (var message in selection.Events)
        {
            Console.WriteLine($"  event: {message}");
        }

        foreach (var (candidate, task) in selection.Candidates.Zip(tasks))
        {
            Console.WriteLine($"candidate {candidate.Id}  reasons [{string.Join(", ", candidate.Reasons)}]  ~{task.EstimatedInputTokens} tokens  {task.Status}");
            Console.WriteLine($"  left  [{string.Join(", ", candidate.Left)}]");
            Console.WriteLine($"  right [{string.Join(", ", candidate.Right)}]");
            Console.WriteLine($"  elements [{string.Join(", ", task.ElementIds)}]");
            if (options.Flag("payload"))
            {
                Console.WriteLine(JsonNode.Parse(task.PayloadJson)!.ToJsonString(Canonical.JsonIndented));
            }
        }

        return 0;
    }

    private static async Task<int> Resolve(Args options)
    {
        var definition = RequireCase(options);
        var runtime = CaseRuntime.Materialize(definition.Case);
        var pipelineOptions = BuildOptions(options) with
        {
            Method = options.Value("method") ?? SelectionMethods.OperationGuided,
            Publish = !options.Flag("no-publish"),
            Context = new ContextPolicy { Requirements = definition.Case.Requirements, IncludeStaticHints = options.Flag("static-hints") }
        };
        var trace = await new ResearchPipeline(MockFrom(options)).RunAsync(runtime.Service, CaseRuntime.LeftWorkspace, pipelineOptions);

        Console.WriteLine($"candidates {trace.Selection.Candidates.Count} · findings {trace.Findings.Count} · groups {trace.Groups.Count} · calls {trace.Calls.Count} (provider: mock)");
        foreach (var group in trace.Groups)
        {
            var decision = trace.Decisions.First(d => d.GroupId == group.Id);
            Console.WriteLine($"group {group.Id}  {group.KindLabel,-9} decision={decision.Decision ?? "-",-7} status={decision.Status}");
            foreach (var plan in trace.Plans[group.Id])
            {
                Console.WriteLine($"  plan {plan.Id} {plan.Side,-5} {plan.Status,-11} {plan.ResolutionOperations.Count} op(s) {plan.StatusDetail}");
                foreach (var effect in plan.Effects)
                {
                    Console.WriteLine($"      {effect}");
                }
            }
        }

        Console.WriteLine($"transaction {trace.Transaction.Status} · {trace.Transaction.Operations.Count} resolution op(s) · unresolved findings {trace.Transaction.UnresolvedFindingIds.Count}");
        foreach (var issue in trace.Transaction.Issues)
        {
            Console.WriteLine($"  issue: {issue}");
        }

        if (trace.Apply is not null)
        {
            Console.WriteLine($"apply {trace.Apply.Status} {trace.Apply.Detail}");
        }

        return trace.Transaction.Status == TransactionStatuses.Ready ? 0 : 1;
    }

    // ------------------------------------------------------------------ benchmark

    private static async Task<int> BenchmarkRun(Args options)
    {
        var providerName = options.Value("provider") ?? ProviderModes.Mock;
        Func<ILlmProvider> factory;
        switch (providerName)
        {
            case ProviderModes.Mock:
                factory = () => MockFrom(options);
                break;
            case ProviderModes.Recorded:
            {
                var path = options.Value("recording") ?? throw new ArgumentException("--provider recorded needs --recording FILE.");
                factory = () => new RecordedProvider(path);
                break;
            }
            case ProviderModes.Live:
            {
                // Two independent gates: the switch and an explicit budget.
                if (!options.Flag("live"))
                {
                    throw new ArgumentException("Live calls are disabled. Add --live to enable them explicitly.");
                }

                if (options.Value("max-calls") is null || options.Value("max-tokens") is null)
                {
                    throw new ArgumentException("A live run needs an explicit budget: --max-calls N and --max-tokens N (per scenario run).");
                }

                var live = new AnthropicProviderOptions(
                    options.Value("model") ?? new AnthropicProviderOptions().Model,
                    options.Value("effort") ?? "medium");
                var record = options.Value("record");
                factory = () =>
                {
                    ILlmProvider provider = new AnthropicProvider(live, liveApproved: true);
                    return record is null ? provider : new RecordingProvider(provider, record);
                };
                break;
            }
            default:
                throw new ArgumentException($"Unknown provider '{providerName}'.");
        }

        var (config, cases) = BuildExperiment(options, providerName);
        var directory = options.Value("out") ?? Path.Combine("results", config.ExperimentId);

        // Optional, local only: every request exactly as sent. Off unless asked for; never holds a credential.
        if (options.Value("capture-requests") is { } captureDirectory)
        {
            var uncaptured = factory;
            factory = () => new RequestCaptureProvider(uncaptured(), captureDirectory);
        }

        // Durable session: records are appended as they are produced and never overwritten.
        var probe = factory();
        RunStore store;
        try
        {
            store = RunStore.Open(directory, ExperimentIdentity.Of(config, cases, probe.Mode, probe.Model), options.Flag("resume"));
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        if (store.Resumed)
        {
            Console.WriteLine($"Resuming session in {directory}: {store.Completed.Count} stored run(s), {store.InterruptedRunIds.Count} interrupted, " +
                              $"{store.CarriedCalls} call(s) and {store.CarriedTokens} token(s) already used.");
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        var result = await new BenchmarkRunner(factory).RunExperimentAsync(config, cases, cancellation.Token, store, store.Completed,
            store.CarriedCalls, store.CarriedTokens);
        var summary = ReportWriter.Write(directory, result, writeRecords: false);
        PrintSummary(summary);
        Console.WriteLine($"\nplanned {result.PlannedRuns} · recorded {result.Runs.Count} · resumed {result.ResumedRuns} · " +
                          string.Join(" · ", result.Runs.GroupBy(r => r.Execution).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}")));
        Console.WriteLine($"Wrote runs.jsonl, calls.jsonl, journal.jsonl (append-only), experiment.json, metrics.csv, coverage.csv, summary.json, manifest.json to {directory}");

        // Non-zero when any run did not complete its merge: nothing is hidden behind a green exit code.
        return result.Runs.Count == result.PlannedRuns && result.Runs.All(r => r.Status == "MERGED") ? 0 : 1;
    }

    private static (ExperimentConfig Config, IReadOnlyList<CaseDefinition> Cases) BuildExperiment(Args options, string providerName)
    {
        var seed = options.Int("seed", 42);
        var cases = SelectCases(options, options.Value("cases") ?? "all", seed);
        var experimentCalls = options.Value("experiment-max-calls");
        var experimentTokens = options.Value("experiment-max-tokens");
        if ((experimentCalls is null) != (experimentTokens is null))
        {
            throw new ArgumentException("An experiment budget needs both --experiment-max-calls and --experiment-max-tokens.");
        }

        var config = new ExperimentConfig
        {
            ExperimentId = options.Value("experiment") ?? $"offline-{providerName}",
            Methods = options.Value("methods")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                      ?? SelectionMethods.All.ToArray(),
            Repetitions = options.Int("repetitions", 1),
            Seed = seed,
            Options = BuildOptions(options) with
            {
                Context = new ContextPolicy
                {
                    IncludeStaticHints = options.Flag("static-hints"),
                    MaxScopedInputTokens = options.Int("scoped-token-cap", new ContextPolicy().MaxScopedInputTokens),
                    MaxFullInputTokens = options.Int("full-token-cap", new ContextPolicy().MaxFullInputTokens)
                }
            },
            ExperimentBudget = experimentCalls is null
                ? null
                : new LlmBudget(options.Int("experiment-max-calls", 0), options.Int("experiment-max-tokens", 0)),
            CodeCommit = CodeCommit()
        };

        foreach (var method in config.Methods)
        {
            if (!SelectionMethods.Known.Contains(method))
            {
                throw new ArgumentException($"Unknown method '{method}'. Known: {string.Join(", ", SelectionMethods.Known)}.");
            }
        }

        return (config, cases);
    }

    /// <summary>HEAD of the repository the tool is run from, read from .git (no git process).</summary>
    private static string? CodeCommit()
    {
        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) || File.Exists(Path.Combine(directory.FullName, ".git")))
            {
                return OriginalSource.ReadRevision(directory.FullName);
            }
        }

        return null;
    }

    private static int BenchmarkPlan(Args options)
    {
        var (config, cases) = BuildExperiment(options, options.Value("provider") ?? ProviderModes.Mock);
        var plan = ExperimentPlanner.Plan(config, cases);
        Console.WriteLine($"experiment {plan.ExperimentId} · definition {plan.DefinitionHash} · {plan.Cases} cases · {plan.Methods.Count} arms · {plan.Repetitions} repetition(s)");
        Console.WriteLine($"planned runs {plan.PlannedRuns} ({plan.RunsWithCalls} with model calls)");
        Console.WriteLine($"calls   min {plan.MinCalls} · max {plan.MaxCalls}");
        Console.WriteLine($"tokens  detection input (estimate) {plan.DetectionInputTokens} · upper bound {plan.MaxTokens}");
        Console.WriteLine($"per-run budget {plan.PerRunBudget.MaxCalls} calls / {plan.PerRunBudget.MaxTotalTokens} tokens" +
                          (plan.RunsExceedingPerRunBudget.Count == 0 ? " — every run fits" : $" — {plan.RunsExceedingPerRunBudget.Count} run(s) can exceed it"));
        Console.WriteLine(plan.ExperimentBudget is null
            ? "experiment budget: none set"
            : $"experiment budget {plan.ExperimentBudget.MaxCalls} calls / {plan.ExperimentBudget.MaxTotalTokens} tokens — upper bound {(plan.FitsExperimentBudget == true ? "fits" : "DOES NOT FIT")}");
        Console.WriteLine();
        Console.WriteLine($"{"method",-17} {"runs",5} {"ready",6} {"ctx-limit",9} {"min calls",9} {"max calls",9} {"detect in",10} {"max call",9} {"max tokens",11}");
        foreach (var group in plan.Runs.GroupBy(r => r.Method).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"{group.Key,-17} {group.Count(),5} {group.Sum(r => r.ReadyTasks),6} {group.Sum(r => r.ContextLimitTasks),9} {group.Sum(r => r.MinCalls),9} " +
                              $"{group.Sum(r => r.MaxCalls),9} {group.Sum(r => r.DetectionInputTokens),10} {group.Max(r => r.MaxCallInputTokens),9} {group.Sum(r => r.MaxTokens),11}");
        }

        Console.WriteLine();
        Console.WriteLine(plan.Basis);
        Console.WriteLine("No provider was called.");
        if (options.Value("out") is { } directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "plan.json"), JsonSerializer.Serialize(plan, Canonical.JsonIndented));
            Console.WriteLine($"Wrote plan.json to {directory}");
        }

        return 0;
    }

    private static int BenchmarkReport(Args options)
    {
        var directory = options.Positional(2) ?? throw new ArgumentException("benchmark report needs a results directory.");
        var runs = RunStore.ReadEffectiveRuns(Path.Combine(directory, "runs.jsonl"));
        if (runs.Count == 0)
        {
            Console.Error.WriteLine("No run records found.");
            return 1;
        }

        var mode = runs.Select(r => r.ProviderMode).FirstOrDefault(m => m != "none") ?? ProviderModes.Mock;
        PrintSummary(ReportWriter.Summarize(runs[0].ExperimentId, mode, runs.Select(r => r.Model).FirstOrDefault(m => m is not null), runs));
        return 0;
    }

    /// <summary>Prints the paper table for one or more result directories (records only; one experiment per directory).</summary>
    private static int BenchmarkTable(Args options)
    {
        var runs = new List<RunRecord>();
        for (var i = 2; options.Positional(i) is { } directory; i++)
        {
            runs.AddRange(RunStore.ReadEffectiveRuns(Path.Combine(directory, "runs.jsonl")));
        }

        if (runs.Count == 0)
        {
            throw new ArgumentException("benchmark table needs at least one results directory with run records.");
        }

        Console.Write(ReportWriter.PaperTable(runs));
        return 0;
    }

    private static int ExportCases(Args options)
    {
        var directory = options.Value("out") ?? throw new ArgumentException("export-cases needs --out DIR.");
        foreach (var definition in SelectCases(options, options.Value("cases") ?? "all", options.Int("seed", 42)))
        {
            var c = definition.Case;
            var target = Path.Combine(directory, c.Id);
            Directory.CreateDirectory(target);
            static object Ops(IEnumerable<ModelSync.Core.Operation> operations, string prefix) => operations.Select((o, i) => new
            {
                id = $"{prefix}-{i + 1:D4}",
                nativeId = o.Id.ToString("N"),
                kind = o.Type.ToString(),
                elementId = o.ElementId,
                typeId = o.ElementTypeId,
                property = o.PropertyName,
                value = o.Value?.Content,
                valueKind = o.Value?.Kind.ToString(),
                itemId = o.ItemId,
                afterItemId = o.AfterItemId,
                mapKey = o.MapKey,
                provenance = "GENERATED"
            });

            void Write(string name, object value) =>
                File.WriteAllText(Path.Combine(target, name), JsonSerializer.Serialize(value, Canonical.JsonIndented));

            Write("manifest.json", new { c.Id, c.Family, c.Title, c.Description, hash = c.ContentHash, c.Factors, c.Requirements });
            Write("provenance.json", new { provenance = c.Provenance, note = "Self-authored synthetic case; not an upstream artifact." });
            Write("base.operations.json", Ops(c.BaseOperations, "B"));
            Write("left.operations.json", Ops(c.LeftOperations, "L"));
            Write("right.operations.json", Ops(c.RightOperations, "R"));
            // The oracle is written last and separately; no pipeline component ever reads this file.
            Write("oracle.json", definition.Oracle);
        }

        Console.WriteLine($"Exported cases to {directory}");
        return 0;
    }

    private static IReadOnlyList<CaseDefinition> SelectCases(Args options, string selector, int seed) => selector switch
    {
        "original" => OriginalCases(options),
        "original-isolated" => OriginalCases(options).Where(c => c.Case.Family != "COMBINED").ToList(),
        "original-combined" => OriginalCases(options).Where(c => c.Case.Family == "COMBINED").ToList(),
        "all" => SyntheticCaseLibrary.All().Concat(CaseGenerator.Matrix(seed)).ToList(),
        "library" => SyntheticCaseLibrary.All(),
        "isolated" => SyntheticCaseLibrary.Isolated(),
        "combined" => SyntheticCaseLibrary.Combined(),
        "controls" => SyntheticCaseLibrary.Controls(),
        "history" => SyntheticCaseLibrary.History(),
        "history-v2" => HistoryCasesV2.All(),
        "requirements" => RequirementCases.All(),
        "requirements-swapped" => RequirementCases.All().Select(RequirementCases.Swap).ToList(),
        "generated" => CaseGenerator.Matrix(seed),
        "stress" => StressCases(options),
        _ when selector.Split(',').All(id => id.Trim().StartsWith("orig-", StringComparison.Ordinal)) =>
            selector.Split(',').Select(id => OriginalCases(options).FirstOrDefault(c => c.Case.Id == id.Trim())
                ?? throw new ArgumentException($"Unknown or not importable case '{id}'.")).ToList(),
        _ => selector.Split(',').Select(id => SyntheticCaseLibrary.Find(id.Trim()) ?? throw new ArgumentException($"Unknown case '{id}'.")).ToList()
    };

    /// <summary>
    /// The predeclared stress design (<c>--seeds N</c>, default 5; <c>--max-elements N</c>, default 10000),
    /// or one point given by <c>--stress domain=class,elements=1000,changes=10,conflicts=1,distance=0,features=4,…</c>.
    /// Infeasible combinations are printed with their reason.
    /// </summary>
    private static IReadOnlyList<CaseDefinition> StressCases(Args options)
    {
        var seeds = Enumerable.Range(1, options.Int("seeds", 5)).ToList();
        if (options.Value("stress") is { } spec)
        {
            var f = new StressFactors();
            foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pair = part.Split('=', 2);
                var value = pair.Length == 2 ? pair[1] : throw new ArgumentException($"--stress: '{part}' is not name=value.");
                f = pair[0] switch
                {
                    "domain" => f with { Domain = value },
                    "elements" => f with { Elements = int.Parse(value) },
                    "changes" => f with { ChangesPerBranch = int.Parse(value) },
                    "conflicts" => f with { Conflicts = int.Parse(value) },
                    "distance" => f with { DependencyDistance = int.Parse(value) },
                    "features" => f with { FeaturesPerNode = int.Parse(value) },
                    "shared-types" => f with { SharedTypes = bool.Parse(value) },
                    "distractors" => f with { DistractorShare = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture) },
                    "ambiguity" => f with { LexicalAmbiguity = bool.Parse(value) },
                    "history" => f with { HistoryFactor = int.Parse(value) },
                    "seed" => f with { Seed = int.Parse(value) },
                    var other => throw new ArgumentException($"--stress: unknown factor '{other}'.")
                };
            }

            // A spec that names its seed is one case; otherwise one case per seed.
            return spec.Contains("seed=", StringComparison.Ordinal)
                ? new[] { StressGenerator.Generate(f) }
                : seeds.Select(seed => StressGenerator.Generate(f with { Seed = seed })).ToList();
        }

        var (feasible, rejected) = StressGenerator.Design(seeds, options.Int("max-elements", 10_000));
        foreach (var (factors, reason) in rejected)
        {
            Console.WriteLine($"REJECTED {factors.Id}: {reason}");
        }

        return feasible.Select(StressGenerator.Generate).ToList();
    }

    /// <summary>
    /// <c>benchmark stress-design [--seeds N] [--max-elements N]</c>: prints the predeclared design, one
    /// <c>--stress</c> specification per line (rejected combinations as comments with their reason), so
    /// that each point can be run in a process of its own.
    /// </summary>
    private static int StressDesign(Args options)
    {
        var (feasible, rejected) = StressGenerator.Design(Enumerable.Range(1, options.Int("seeds", 5)).ToList(), options.Int("max-elements", 10_000));
        foreach (var f in feasible)
        {
            Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"domain={f.Domain},elements={f.Elements},changes={f.ChangesPerBranch},conflicts={f.Conflicts},distance={f.DependencyDistance},features={f.FeaturesPerNode},shared-types={f.SharedTypes},distractors={f.DistractorShare},ambiguity={f.LexicalAmbiguity},history={f.HistoryFactor},seed={f.Seed}"));
        }

        foreach (var (factors, reason) in rejected)
        {
            Console.WriteLine($"# REJECTED {factors.Id}: {reason}");
        }

        return 0;
    }

    private static void PrintSummary(ExperimentSummary summary)
    {
        static string Pct(double? value) => value is null ? "   n/a" : $"{value.Value * 100,5:F1}%";
        Console.WriteLine($"experiment {summary.ExperimentId} · provider {summary.ProviderMode}{(summary.Model is null ? "" : " " + summary.Model)} · {summary.Cases} cases · {summary.Runs} runs");
        Console.WriteLine(summary.Notice);
        Console.WriteLine();
        Console.WriteLine($"{"method",-17} {"runs",4} {"merged",6} {"conv",5} {"coverage",9} {"recall",7} {"prec",7} {"FP(neg)",7} {"mand ok",8} {"sem L/R",8} {"abst",5} {"calls",6} {"est.in tok",10} {"saving",7}");
        foreach (var m in summary.Methods)
        {
            Console.WriteLine(
                $"{m.Method,-17} {m.Runs,4} {m.Merged,6} {m.Converged,5} {Pct(m.CandidateCoverage),9} {Pct(m.DetectionCombined.Recall),7} {Pct(m.DetectionCombined.Precision),7} " +
                $"{m.FalsePositivesOnNegatives,7} {m.MandatoryAccepted + "/" + m.MandatoryExpected,8} {m.SemanticExecuted + "/" + m.SemanticGroups,8} {m.SemanticAbstained,5} " +
                $"{m.Calls,6} {m.EstimatedInputTokens,10} {Pct(m.EstimatedInputSavingsVsOperationsFull),7}");
        }
    }

    // ------------------------------------------------------------------ contract checks

    private static int Smoke(Args options)
    {
        var kit = options.Value("kit") ?? KitFixtures.LocateKit()
            ?? throw new ArgumentException("Research kit not found; pass --kit DIR.");
        var rows = KitFixtures.Smoke(kit);
        var reference = JsonNode.Parse(File.ReadAllText(Path.Combine(kit, "smoke-results.json")))!["results"]!.AsArray();

        var mismatches = 0;
        foreach (var expected in reference)
        {
            var row = rows.FirstOrDefault(r => r.Case == expected!["case"]!.GetValue<string>() &&
                                               r.Method == expected["method"]!.GetValue<string>() &&
                                               r.Radius == expected["radius"]!.GetValue<int>());
            var coverage = expected!["coverage"]!;
            var same = row is not null && row.CandidateCount == expected["candidate_count"]!.GetValue<int>() &&
                       row.Covered == coverage["covered"]!.GetValue<int>() && row.Expected == coverage["expected"]!.GetValue<int>();
            if (!same)
            {
                mismatches++;
                Console.WriteLine($"MISMATCH {expected["case"]} {expected["method"]} r={expected["radius"]}");
            }
        }

        Console.WriteLine($"{rows.Count} selector runs; {reference.Count - mismatches}/{reference.Count} match the kit's reference smoke results.");
        return mismatches == 0 && rows.Count == reference.Count ? 0 : 1;
    }

    private static IReadOnlyDictionary<string, string> SourceRoots(Args options)
    {
        // Explicit roots override the environment variables named in the lock.
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        if (options.Value("source") is { } original)
        {
            roots["eisenberg2025"] = original;
        }

        if (options.Value("modelset") is { } modelset)
        {
            roots["modelset"] = modelset;
        }

        if (options.Value("arachne") is { } arachne)
        {
            roots["olivier2026"] = arachne;
        }

        return roots;
    }

    private static int SourcesVerify(Args options)
    {
        var path = options.Value("manifest") ?? Path.Combine("research", "sources.lock.json");
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"Source lock '{path}' not found.");
            return 1;
        }

        SourceLockFile lockFile;
        try
        {
            lockFile = SourceLock.Read(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        var results = SourceLock.Verify(lockFile, SourceRoots(options));
        foreach (var r in results)
        {
            Console.WriteLine($"{r.Status,-16} {r.Id,-14} {(r.Required ? "required" : "optional"),-8} files {r.VerifiedFiles}/{r.PinnedFiles}" +
                              $" · revision {(r.RevisionMatches is null ? "not checked" : r.RevisionMatches == true ? "matches" : "DIFFERS")}" +
                              $" · licence {r.License.Status}{(r.License.Identifier is null ? "" : " " + r.License.Identifier)}");
            foreach (var message in r.Messages)
            {
                Console.WriteLine($"    {message}");
            }

            foreach (var file in r.MissingFiles.Take(5))
            {
                Console.WriteLine($"    missing: {file}");
            }

            if (r.MissingFiles.Count > 5)
            {
                Console.WriteLine($"    … and {r.MissingFiles.Count - 5} more missing file(s)");
            }
        }

        var failing = results.Where(r => r.Required && !r.Verified).ToList();
        Console.WriteLine(failing.Count == 0
            ? "Every required source is hash-verified. Hashes are recomputed from the local files; a licence marked UNKNOWN stays unknown."
            : $"{failing.Count} required source(s) not verified: {string.Join(", ", failing.Select(r => r.Id))}. Results that depend on them cannot be reproduced from this machine.");
        return failing.Count == 0 && results.All(r => r.Status != SourceStatus.Mismatch) ? 0 : 1;
    }

    /// <summary>Rewrites the pinned file list of one source from a local copy the operator has inspected.</summary>
    private static int SourcesPin(Args options)
    {
        var path = options.Value("manifest") ?? Path.Combine("research", "sources.lock.json");
        var id = options.Value("id") ?? throw new ArgumentException("sources pin needs --id SOURCE.");
        var lockFile = SourceLock.Read(path);
        var source = lockFile.Sources.FirstOrDefault(s => s.Id == id) ?? throw new ArgumentException($"Unknown source '{id}'.");
        var root = SourceRoots(options).GetValueOrDefault(id) ?? (source.LocateEnv is null ? null : Environment.GetEnvironmentVariable(source.LocateEnv))
            ?? throw new ArgumentException($"No local copy named for '{id}'.");

        IEnumerable<(string, string)> files;
        if (id == "eisenberg2025")
        {
            static string Role(string file) => file is "base.xml" or "diff1.xml" or "diff2.xml" ? "input" : "published-output";
            files = OriginalCaseLibrary.Published
                .SelectMany(p => Directory.GetFiles(Path.Combine(root, "evaluation_examples", p.Directory))
                    .Select(Path.GetFileName).Where(f => f!.EndsWith(".xml", StringComparison.Ordinal) || f.EndsWith(".json", StringComparison.Ordinal))
                    .Select(f => ($"evaluation_examples/{p.Directory}/{f}", Role(f!))))
                .Concat(ReferenceOriginal.SourceFiles.Select(f => (f, "reference")));
        }
        else
        {
            files = source.Files.Select(f => (f.Path, f.Role ?? "archive"));
        }

        var pinned = SourceLock.Pin(root, files);
        var revision = source.Kind == "git-checkout" ? OriginalSource.ReadRevision(root) ?? source.Revision : source.Revision;
        var updated = lockFile with
        {
            Sources = lockFile.Sources.Select(s => s.Id == id
                ? s with { Files = pinned, Revision = revision, RetrievedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd") }
                : s).ToList()
        };
        File.WriteAllText(path, SourceLock.Serialize(updated));
        Console.WriteLine($"Pinned {pinned.Count} file(s) of '{id}' at revision {revision ?? "UNKNOWN"} in {path}. Review the diff before committing.");
        return 0;
    }

    // ------------------------------------------------------------------ helpers

    private static PipelineOptions BuildOptions(Args options) => new()
    {
        Selection = new SelectionPolicy { Radius = options.Int("radius", 1) },
        Budget = new LlmBudget(options.Int("max-calls", 100), options.Int("max-tokens", 500_000)),
        // Profile treatment of the resolution stage: report-only without repair unless asked for.
        Profile = new ProfileOptions(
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
            }),
        // Output caps and retries default to the library's values; reasoning models may need a higher cap (they spend it on reasoning too).
        Analyzer = new AnalyzerOptions(
            options.Int("analysis-max-output-tokens", new AnalyzerOptions().MaxOutputTokens),
            options.Int("max-retries", new AnalyzerOptions().MaxRetries)),
        Reconciler = new ReconcilerOptions(
            options.Int("resolution-max-output-tokens", new ReconcilerOptions().MaxOutputTokens),
            options.Int("max-retries", new ReconcilerOptions().MaxRetries),
            options.Flag("skip-semantic-on-error") ? SemanticFailurePolicy.SkipSemanticOnError : SemanticFailurePolicy.Block)
        {
            DecisionProtocol = (options.Value("decision-protocol") ?? "v1") switch
            {
                "v1" => null,
                "v2" => DecisionProtocols.V2,
                var other => throw new ArgumentException($"Unknown --decision-protocol '{other}' (v1 | v2).")
            }
        },
        LexiconVariant = (options.Value("lexicon") ?? "placeholder") switch
        {
            "placeholder" => null,
            "category-only" => PipelineOptions.CategoryOnlyLexicon,
            var other => throw new ArgumentException($"Unknown --lexicon '{other}' (placeholder | category-only).")
        },
        Optimization = OptimizationFrom(options)
    };

    /// <summary>Settings of the optimization arms; without an option these are the frozen defaults.</summary>
    private static OptimizationOptions OptimizationFrom(Args options)
    {
        var defaults = new OptimizationOptions();
        var packing = options.Value("packing") ?? defaults.Packing;
        if (!PackingModes.All.Contains(packing))
        {
            throw new ArgumentException($"Unknown --packing '{packing}' ({string.Join(" | ", PackingModes.All)}).");
        }

        return defaults with
        {
            Packing = packing,
            MaxTasksPerPack = options.Int("max-tasks-per-pack", defaults.MaxTasksPerPack),
            EventView = options.Flag("event-view"),
            Refinement = defaults.Refinement with { Enabled = options.Flag("refine-evidence") },
            DiscoveryInAdaptive = options.Flag("discovery-in-adaptive"),
            MaxDiscoveryCalls = options.Int("max-discovery-calls", defaults.MaxDiscoveryCalls),
            Retrieval = defaults.Retrieval with
            {
                MaxRounds = options.Int("retrieval-rounds", defaults.Retrieval.MaxRounds),
                MaxTurns = options.Int("retrieval-turns", defaults.Retrieval.MaxTurns),
                MaxItems = options.Int("retrieval-max-items", defaults.Retrieval.MaxItems),
                MaxCumulativeInputTokens = options.Int("retrieval-input-cap", defaults.Retrieval.MaxCumulativeInputTokens)
            },
            Hybrid = defaults.Hybrid with
            {
                MaxDepth = options.Int("hybrid-depth", defaults.Hybrid.MaxDepth),
                TopKPerUnit = options.Int("hybrid-top-k", defaults.Hybrid.TopKPerUnit),
                LexicalTopK = options.Int("lexical-top-k", defaults.Hybrid.LexicalTopK)
            }
        };
    }

    private static MockProvider MockFrom(Args options) => new(
        (options.Value("analyst") ?? "flag") switch
        {
            "flag" => MockAnalyst.FlagEveryCandidate,
            "none" => MockAnalyst.NoConflict,
            "insufficient" => MockAnalyst.InsufficientContext,
            var other => throw new ArgumentException($"Unknown analyst policy '{other}'.")
        },
        (options.Value("decider") ?? "left") switch
        {
            "left" => MockDecider.PreferLeft,
            "right" => MockDecider.PreferRight,
            "abstain" => MockDecider.AbstainWhenAllowed,
            var other => throw new ArgumentException($"Unknown decider policy '{other}'.")
        });
}

/// <summary>Minimal argument parser: positionals, <c>--name value</c> options and <c>--flag</c> switches.</summary>
internal sealed class Args
{
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
    {
        "show-operations", "payload", "no-publish", "static-hints", "skip-semantic-on-error", "live", "verbose", "resume",
        "event-view", "refine-evidence", "discovery-in-adaptive", "direct", "summary-only"
    };

    private readonly List<string> _positional = new();
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    public Args(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                _positional.Add(args[i]);
                continue;
            }

            var name = args[i][2..];
            if (Flags.Contains(name))
            {
                _flags.Add(name);
            }
            else if (i + 1 < args.Length)
            {
                _values[name] = args[++i];
            }
            else
            {
                throw new ArgumentException($"Option --{name} needs a value.");
            }
        }

        // --config FILE: the "options" object of a JSON experiment file supplies defaults for the
        // options of this command; anything given on the command line wins. The file is plain
        // configuration — it never holds a credential, and loading it calls nothing.
        if (_values.TryGetValue("config", out var path))
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject
                       ?? throw new ArgumentException($"{path} is not a JSON object.");
            if (root["options"] is not System.Text.Json.Nodes.JsonObject configured)
            {
                throw new ArgumentException($"{path} has no \"options\" object.");
            }

            foreach (var (name, value) in configured)
            {
                if (Flags.Contains(name))
                {
                    if (value is not null && value.GetValueKind() == System.Text.Json.JsonValueKind.True)
                    {
                        _flags.Add(name);
                    }
                }
                else if (!_values.ContainsKey(name) && value is not null)
                {
                    _values[name] = value is System.Text.Json.Nodes.JsonArray list
                        ? string.Join(",", list.Select(item => item!.ToString()))
                        : value.ToString();
                }
            }
        }
    }

    public string? Positional(int index) => index < _positional.Count ? _positional[index] : null;
    public string? Value(string name) => _values.GetValueOrDefault(name);
    public bool Flag(string name) => _flags.Contains(name);

    public int Int(string name, int fallback) => Value(name) is { } text
        ? int.TryParse(text, out var value) ? value : throw new ArgumentException($"--{name} must be an integer.")
        : fallback;
}

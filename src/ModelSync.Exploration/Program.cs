using ModelSync.Exploration;

// State-space graph generator for papers and docs.
//
//   dotnet run --project src/ModelSync.Exploration -- [scenario ...] [--depth N] [--out DIR] [--check]
//
// Scenarios: paper-list (default figure), lifecycle, list, mixed, or "all".
// Writes <out>/state-space-<scenario>.dot and .mmd and prints exploration stats.
// With --check every reached state is also run through the oracle (StateSpaceOracle) and
// <out>/state-space-<scenario>.verdict.json is written; the exit code is 1 if any state fails.

var scenarios = new List<string>();
var outDir = "docs/figures";
int? depth = null;
var check = false;
var failed = false;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out":
            outDir = args[++i];
            break;
        case "--depth":
            depth = int.Parse(args[++i]);
            break;
        case "--check":
            check = true;
            break;
        case "--help" or "-h":
            Console.WriteLine("usage: modelsync-exploration [paper-list|lifecycle|list|mixed|all ...] [--depth N] [--out DIR] [--check]");
            return 0;
        default:
            scenarios.Add(args[i]);
            break;
    }
}

if (scenarios.Count == 0)
{
    scenarios.Add("all");
}

if (scenarios.Remove("all"))
{
    scenarios.AddRange(ExplorationScenarios.Catalog.Select(c => c.Name));
}

Directory.CreateDirectory(outDir);

foreach (var name in scenarios.Distinct())
{
    var scenario = ExplorationScenarios.ByName(name, depth);
    var started = System.Diagnostics.Stopwatch.StartNew();
    var result = StateSpaceExplorer.Explore(scenario);
    started.Stop();

    var dotPath = Path.Combine(outDir, $"state-space-{scenario.Name}.dot");
    var mmdPath = Path.Combine(outDir, $"state-space-{scenario.Name}.mmd");
    File.WriteAllText(dotPath, GraphExport.ToDot(result));
    File.WriteAllText(mmdPath, GraphExport.ToMermaid(result));

    var stats = result.Stats;
    Console.WriteLine($"[{scenario.Name}] {scenario.Description}");
    Console.WriteLine(
        $"  states: {stats.UniqueStates} (in-sync {stats.InSyncStates}, diverged {stats.DivergedStates}, conflicted {stats.ConflictedStates}), " +
        $"transitions: {result.Graph.Transitions.Count}, visits: {stats.TotalVisits} ({stats.RevisitedStates} states reached via multiple paths)");
    Console.WriteLine($"  conflict coverage: categories [{string.Join(", ", stats.Categories.OrderBy(c => c))}], " +
                      $"merge types [{string.Join(", ", stats.MergeTypes.OrderBy(c => c))}]");
    Console.WriteLine($"  wrote {dotPath} and {mmdPath} in {started.ElapsedMilliseconds} ms");
    var svgPath = Path.ChangeExtension(dotPath, ".svg");
    Console.WriteLine($"  render: dot -Tsvg {dotPath} -o {svgPath}");

    if (check)
    {
        var (_, verdict) = StateSpaceOracle.CheckAll(scenario, result);
        var verdictPath = Path.Combine(outDir, $"state-space-{scenario.Name}.verdict.json");
        File.WriteAllText(verdictPath, System.Text.Json.JsonSerializer.Serialize(verdict,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
        Console.WriteLine($"  oracle: {verdict.StatesPassed}/{verdict.States} states passed, {verdict.ChecksRun} checks in {verdict.CheckMilliseconds} ms" +
                          (verdict.Truncated ? " (exploration TRUNCATED by the expansion cap)" : "") + $"; wrote {verdictPath}");
        foreach (var failure in verdict.Failures.Take(5))
        {
            Console.WriteLine($"  FAILED {failure.NodeId} [{string.Join(" -> ", failure.Path)}]: {string.Join("; ", failure.Details)}");
        }

        failed |= verdict.StatesFailed > 0;
    }
}

return failed ? 1 : 0;

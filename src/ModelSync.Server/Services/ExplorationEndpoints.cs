using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ModelSync.Exploration;

namespace ModelSync.Server.Services;

/// <summary>
/// The JSON API behind the frontend's state-space page.
///
/// An exploration runs in its own sandbox services — one fresh
/// <see cref="ModelSync.Core.ModelService"/> per replayed path — and never touches the live
/// server state. Explorations are bounded twice: by a depth the scenario catalog caps, and by
/// the explorer's expansion cap, whose effect is reported as <c>truncated</c> instead of being
/// passed off as a complete space.
///
/// <list type="bullet">
/// <item><c>GET  /api/exploration/scenarios</c> — the scenarios and the oracle's invariants.</item>
/// <item><c>GET  /api/exploration/graph</c> — every reached state and every transition.</item>
/// <item><c>GET  /api/exploration/state</c> — one state in full: the path that reaches it, every
///   replica with its tombstones, pending conflicts, enabled actions and neighbours.</item>
/// <item><c>POST /api/exploration/check</c> — the oracle on one state.</item>
/// <item><c>POST /api/exploration/check-all</c> — the oracle on every state.</item>
/// <item><c>GET  /api/exploration/export</c> — the graph as DOT or Mermaid, or the verdict as JSON.</item>
/// </list>
/// </summary>
public static class ExplorationEndpoints
{
    /// <summary>One explored space, kept so that states can be revisited without exploring again.</summary>
    private sealed class Explored
    {
        public required ExplorationScenario Scenario { get; init; }
        public required ExplorationResult Result { get; init; }
        public required IReadOnlyDictionary<string, IReadOnlyList<StateTransition>> Paths { get; init; }
        public required IReadOnlyDictionary<string, StateNode> Nodes { get; init; }
        public required long ExploreMilliseconds { get; init; }
        public Lazy<SpaceVerdict>? Verdict { get; set; }
    }

    private static readonly ConcurrentDictionary<string, Lazy<Explored>> Cache = new(StringComparer.Ordinal);
    private const int CacheLimit = 12;

    private static Explored Explore(string? scenarioName, int? depth)
    {
        var entry = ExplorationScenarios.Catalog.FirstOrDefault(c => c.Name == (scenarioName ?? ExplorationScenarios.Catalog[0].Name));
        if (entry.Name is null)
        {
            throw new ArgumentException($"Unknown scenario '{scenarioName}'.");
        }

        var effectiveDepth = depth ?? entry.DefaultDepth;
        if (effectiveDepth < 1 || effectiveDepth > entry.MaxInteractiveDepth)
        {
            throw new ArgumentException($"Depth for '{entry.Name}' must be between 1 and {entry.MaxInteractiveDepth}.");
        }

        if (Cache.Count >= CacheLimit)
        {
            Cache.Clear();
        }

        return Cache.GetOrAdd($"{entry.Name}|{effectiveDepth}", _ => new Lazy<Explored>(() =>
        {
            var scenario = ExplorationScenarios.ByName(entry.Name, effectiveDepth);
            var watch = Stopwatch.StartNew();
            var result = StateSpaceExplorer.Explore(scenario);
            watch.Stop();
            var explored = new Explored
            {
                Scenario = scenario,
                Result = result,
                Paths = result.Graph.ShortestPaths(),
                Nodes = result.Graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal),
                ExploreMilliseconds = watch.ElapsedMilliseconds
            };
            explored.Verdict = new Lazy<SpaceVerdict>(() => StateSpaceOracle.CheckAll(scenario, result).Verdict);
            return explored;
        })).Value;
    }

    private static IResult Guard(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static object NodeDto(Explored e, StateNode n) => new
    {
        id = n.Id,
        label = n.Label,
        kind = n.Kind.ToString(),
        depth = e.Paths[n.Id].Count,
        expanded = e.Result.Graph.ExpandedNodeIds.Contains(n.Id)
    };

    public static void MapExploration(this WebApplication app)
    {
        app.MapGet("/api/exploration/scenarios", () => Results.Json(new
        {
            scenarios = ExplorationScenarios.Catalog.Select(c => new
            {
                name = c.Name,
                summary = c.Summary,
                description = ExplorationScenarios.ByName(c.Name).Description,
                defaultDepth = c.DefaultDepth,
                maxDepth = c.MaxInteractiveDepth
            }),
            invariants = StateSpaceOracle.Invariants.Select(i => new { id = i.Id, scope = i.Scope, description = i.Description }),
            strategies = StateSpaceOracle.Strategies.Select(s => s.ToString())
        }));

        app.MapGet("/api/exploration/graph", (string? scenario, int? depth) => Guard(() =>
        {
            var e = Explore(scenario, depth);
            var stats = e.Result.Stats;
            return Results.Json(new
            {
                scenario = e.Scenario.Name,
                description = e.Scenario.Description,
                depth = e.Scenario.MaxDepth,
                workspaces = new[] { "P" }.Concat(e.Scenario.PrivateWorkspaces),
                truncated = e.Result.Truncated,
                expansionCap = e.Scenario.MaxExpansions,
                exploreMilliseconds = e.ExploreMilliseconds,
                stats = new
                {
                    states = stats.UniqueStates,
                    transitions = e.Result.Graph.Transitions.Count,
                    inSync = stats.InSyncStates,
                    diverged = stats.DivergedStates,
                    conflicted = stats.ConflictedStates,
                    frontier = e.Result.Graph.Nodes.Count(n => !e.Result.Graph.ExpandedNodeIds.Contains(n.Id)),
                    visits = stats.TotalVisits,
                    reachedByMultiplePaths = stats.RevisitedStates,
                    categories = stats.Categories.Select(c => c.ToString()).OrderBy(c => c, StringComparer.Ordinal),
                    mergeTypes = stats.MergeTypes.Select(c => c.ToString()).OrderBy(c => c, StringComparer.Ordinal),
                    severities = stats.Severities.Select(c => c.ToString()).OrderBy(c => c, StringComparer.Ordinal)
                },
                nodes = e.Result.Graph.Nodes.Select(n => NodeDto(e, n)),
                transitions = e.Result.Graph.Transitions.Select(t => new { from = t.FromId, action = t.ActionName, to = t.ToId }),
                checkedAll = e.Verdict is { IsValueCreated: true }
            });
        }));

        app.MapGet("/api/exploration/state", (string? scenario, int? depth, string? node) => Guard(() =>
        {
            var e = Explore(scenario, depth);
            var id = node ?? e.Result.Graph.InitialNode!.Id;
            if (!e.Nodes.TryGetValue(id, out var state))
            {
                throw new ArgumentException($"Unknown state '{id}'.");
            }

            var path = e.Paths[id];
            var service = e.Scenario.ReplayNames(path.Select(t => t.ActionName));
            return Results.Json(new
            {
                node = NodeDto(e, state),
                // The path, with the state each action leads to: the frontend steps through it.
                path = new[] { new { action = (string?)null, node = NodeDto(e, e.Result.Graph.InitialNode!) } }
                    .Concat(path.Select(t => new { action = (string?)t.ActionName, node = NodeDto(e, e.Nodes[t.ToId]) })),
                snapshot = Snapshots.Of(service, e.Scenario),
                outgoing = e.Result.Graph.Transitions.Where(t => t.FromId == id)
                    .Select(t => new { action = t.ActionName, node = NodeDto(e, e.Nodes[t.ToId]) }),
                incoming = e.Result.Graph.Transitions.Where(t => t.ToId == id)
                    .Select(t => new { action = t.ActionName, node = NodeDto(e, e.Nodes[t.FromId]) })
            });
        }));

        app.MapPost("/api/exploration/check", (string? scenario, int? depth, string? node) => Guard(() =>
        {
            var e = Explore(scenario, depth);
            var id = node ?? e.Result.Graph.InitialNode!.Id;
            if (!e.Paths.TryGetValue(id, out var path))
            {
                throw new ArgumentException($"Unknown state '{id}'.");
            }

            var verdict = StateSpaceOracle.Check(e.Scenario, path.Select(t => t.ActionName).ToList());
            return Results.Json(new { node = id, path = path.Select(t => t.ActionName), verdict, failedChecks = verdict.FailedChecks });
        }));

        app.MapPost("/api/exploration/check-all", (string? scenario, int? depth) => Guard(() =>
        {
            var e = Explore(scenario, depth);
            return Results.Json(e.Verdict!.Value with { ExploreMilliseconds = e.ExploreMilliseconds });
        }));

        app.MapGet("/api/exploration/export", (string? scenario, int? depth, string? format) => Guard(() =>
        {
            var e = Explore(scenario, depth);
            var name = $"state-space-{e.Scenario.Name}-d{e.Scenario.MaxDepth}";
            return format switch
            {
                "dot" => Results.Text(GraphExport.ToDot(e.Result), "text/vnd.graphviz", null, null),
                "mermaid" => Results.Text(GraphExport.ToMermaid(e.Result), "text/plain"),
                "verdict" => Results.Text(JsonSerializer.Serialize(e.Verdict!.Value with { ExploreMilliseconds = e.ExploreMilliseconds },
                    new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), "application/json"),
                _ => throw new ArgumentException("format must be dot, mermaid or verdict.")
            };
        }));
    }
}

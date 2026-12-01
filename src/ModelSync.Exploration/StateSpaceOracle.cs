using System.Diagnostics;
using ModelSync.Core;

namespace ModelSync.Exploration;

// ---------------------------------------------------------------- snapshots

/// <summary>One node of a list chain. Tombstones stay in the chain: they anchor later inserts.</summary>
public sealed record ListItemSnapshot(string ItemId, string Value, bool Deleted);

/// <summary>A property exactly as a replica holds it.</summary>
public sealed record PropertySnapshot(
    string Name,
    string Cardinality,
    string? Single,
    IReadOnlyList<string>? Set,
    IReadOnlyDictionary<string, string>? Map,
    IReadOnlyList<ListItemSnapshot>? List);

/// <summary>An element exactly as a replica holds it, soft-deleted ones included.</summary>
public sealed record ElementSnapshot(string Id, string? Type, bool Alive, IReadOnlyList<PropertySnapshot> Properties);

/// <summary>The complete state of one workspace.</summary>
/// <param name="Workspace">Workspace id (<c>P</c> is the public branch).</param>
/// <param name="Ahead">Operations of this branch that the public branch does not have.</param>
/// <param name="Behind">Operations of the public branch that this branch does not have.</param>
/// <param name="Operations">Length of the branch's history.</param>
/// <param name="Elements">Every element, alive or deleted, sorted by id.</param>
public sealed record WorkspaceSnapshot(string Workspace, int Ahead, int Behind, int Operations, IReadOnlyList<ElementSnapshot> Elements);

/// <summary>A conflict a private workspace would meet if it updated now.</summary>
public sealed record ConflictSnapshot(
    string Workspace, string Category, string MergeType, string Severity, string Policy, bool RequiresResolution,
    string PublicOperation, string WorkspaceOperation);

/// <summary>Everything observable about one state of the exploration.</summary>
public sealed record StateSnapshot(
    IReadOnlyList<WorkspaceSnapshot> Workspaces,
    IReadOnlyList<ConflictSnapshot> Conflicts,
    IReadOnlyList<string> EnabledActions);

/// <summary>Reads snapshots from a service. Nothing here changes a model.</summary>
public static class Snapshots
{
    public static StateSnapshot Of(ModelService service, ExplorationScenario scenario)
    {
        var workspaces = new[] { ModelService.PublicWorkspaceId }.Concat(scenario.PrivateWorkspaces).ToList();
        var conflicts = new List<ConflictSnapshot>();
        foreach (var ws in scenario.PrivateWorkspaces)
        {
            conflicts.AddRange(PendingConflicts(service, ws).Select(c => new ConflictSnapshot(
                ws, c.Category.ToString(), c.MergeType.ToString(), c.Severity.ToString(), c.Policy.ToString(), c.RequiresResolution,
                c.ParentOperation.ToString(), c.ChildOperation.ToString())));
        }

        return new StateSnapshot(
            workspaces.Select(ws => Of(service, ws)).ToList(),
            conflicts,
            scenario.StepsOf(service).Select(s => s.Name).ToList());
    }

    public static WorkspaceSnapshot Of(ModelService service, string workspace)
    {
        var (ahead, behind) = Divergence(service, workspace);
        return new WorkspaceSnapshot(workspace, ahead, behind, service.History(workspace).Count, Of(service.GetModel(workspace)));
    }

    public static IReadOnlyList<ElementSnapshot> Of(ModelState model) => model.AllElements.Values
        .OrderBy(e => e.Id, StringComparer.Ordinal)
        .Select(e => new ElementSnapshot(e.Id, e.TypeId, e.IsAlive, e.Properties.Values
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new PropertySnapshot(
                p.Name,
                p.Cardinality.ToString(),
                p.Cardinality == PropertyCardinality.Single ? p.SingleValue?.Content : null,
                p.Cardinality == PropertyCardinality.UnorderedSet
                    ? p.SetValues.Select(v => v.Content).OrderBy(v => v, StringComparer.Ordinal).ToList()
                    : null,
                p.Cardinality == PropertyCardinality.Map
                    ? new SortedDictionary<string, string>(p.MapValues.ToDictionary(m => m.Key, m => m.Value.Content), StringComparer.Ordinal)
                    : null,
                p.Cardinality == PropertyCardinality.List
                    ? p.ListNodes.Select(n => new ListItemSnapshot(n.ItemId, n.Value.Content, n.IsDeleted)).ToList()
                    : null))
            .ToList()))
        .ToList();

    public static (int Ahead, int Behind) Divergence(ModelService service, string workspace)
    {
        if (workspace == ModelService.PublicWorkspaceId)
        {
            return (0, 0);
        }

        var lca = service.Tree.Lca(workspace, ModelService.PublicWorkspaceId);
        return (service.Tree.PathBetween(lca, service.Tree.Head(workspace)).Count,
            service.Tree.PathBetween(lca, service.Tree.Head(ModelService.PublicWorkspaceId)).Count);
    }

    /// <summary>The conflicts the unchanged native detector reports between a workspace and the public branch.</summary>
    public static IReadOnlyList<Conflict> PendingConflicts(ModelService service, string workspace)
    {
        var lca = service.Tree.Lca(workspace, ModelService.PublicWorkspaceId);
        var publicDelta = service.Tree.PathBetween(lca, service.Tree.Head(ModelService.PublicWorkspaceId));
        var childDelta = service.Tree.PathBetween(lca, service.Tree.Head(workspace));
        return publicDelta.Count > 0 && childDelta.Count > 0 ? ConflictDetector.Detect(publicDelta, childDelta) : Array.Empty<Conflict>();
    }

    /// <summary>
    /// Differences between two replicas, as readable lines; empty when they are identical.
    /// Soft-deleted elements, values kept under a deleted element and tombstoned list nodes are
    /// compared too: two replicas that look the same but differ in a tombstone will behave
    /// differently on the next insert.
    /// </summary>
    public static IReadOnlyList<string> Differences(ModelState expected, ModelState actual)
    {
        var differences = new List<string>();
        var left = Of(expected).ToDictionary(e => e.Id, StringComparer.Ordinal);
        var right = Of(actual).ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var id in left.Keys.Union(right.Keys).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (!left.TryGetValue(id, out var l))
            {
                differences.Add($"element {id}: only in the second replica");
                continue;
            }

            if (!right.TryGetValue(id, out var r))
            {
                differences.Add($"element {id}: only in the first replica");
                continue;
            }

            if (l.Alive != r.Alive)
            {
                differences.Add($"element {id}: {(l.Alive ? "alive" : "deleted")} vs {(r.Alive ? "alive" : "deleted")}");
            }

            if (l.Type != r.Type)
            {
                differences.Add($"element {id}: type {l.Type} vs {r.Type}");
            }

            var lp = l.Properties.ToDictionary(p => p.Name, Render, StringComparer.Ordinal);
            var rp = r.Properties.ToDictionary(p => p.Name, Render, StringComparer.Ordinal);
            foreach (var name in lp.Keys.Union(rp.Keys).OrderBy(x => x, StringComparer.Ordinal))
            {
                var a = lp.GetValueOrDefault(name, "(absent)");
                var b = rp.GetValueOrDefault(name, "(absent)");
                if (a != b)
                {
                    differences.Add($"{id}.{name}: {a} vs {b}");
                }
            }
        }

        return differences;
    }

    public static string Render(PropertySnapshot p) => p.Cardinality switch
    {
        nameof(PropertyCardinality.UnorderedSet) => "{" + string.Join(", ", p.Set ?? Array.Empty<string>()) + "}",
        nameof(PropertyCardinality.Map) => "{" + string.Join(", ", (p.Map ?? new Dictionary<string, string>()).Select(m => $"{m.Key}={m.Value}")) + "}",
        nameof(PropertyCardinality.List) => "[" + string.Join(" ", (p.List ?? Array.Empty<ListItemSnapshot>())
            .Select(i => (i.Deleted ? "†" : "") + i.ItemId + (i.Value == i.ItemId ? "" : "=" + i.Value))) + "]",
        _ => p.Single ?? "∅"
    };
}

// ---------------------------------------------------------------- the oracle

/// <summary>One named invariant and whether it held.</summary>
/// <param name="Id">Stable id of the invariant (see <see cref="StateSpaceOracle.Invariants"/>).</param>
/// <param name="Passed">Whether it held.</param>
/// <param name="Detail">What was observed when it did not hold (or a short note when it did).</param>
public sealed record OracleCheck(string Id, bool Passed, string? Detail = null);

/// <summary>The synchronization round under one winner strategy, with its checks and its outcome.</summary>
/// <param name="Strategy">ChildWins or ParentWins.</param>
/// <param name="Passed">Whether every check passed.</param>
/// <param name="Checks">The checks.</param>
/// <param name="Steps">What the round did, step by step, with the conflicts each update met.</param>
/// <param name="Converged">The public model after the round (null when the round did not complete).</param>
/// <param name="WinnerNeeded">Whether any update of the round met a conflict that needs a winner.</param>
public sealed record StrategyVerdict(
    string Strategy, bool Passed, IReadOnlyList<OracleCheck> Checks, IReadOnlyList<string> Steps, WorkspaceSnapshot? Converged,
    bool WinnerNeeded = false);

/// <summary>The verdict on one state.</summary>
public sealed record StateVerdict(bool Passed, IReadOnlyList<OracleCheck> StateChecks, IReadOnlyList<StrategyVerdict> Strategies)
{
    /// <summary>Ids of the checks that failed, across the state checks and both strategies.</summary>
    public IReadOnlyList<string> FailedChecks => StateChecks.Where(c => !c.Passed).Select(c => c.Id)
        .Concat(Strategies.SelectMany(s => s.Checks.Where(c => !c.Passed).Select(c => $"{s.Strategy}/{c.Id}")))
        .ToList();
}

/// <summary>A state that failed, with the path that reproduces it.</summary>
public sealed record OracleFailure(string NodeId, string Label, IReadOnlyList<string> Path, IReadOnlyList<string> FailedChecks, IReadOnlyList<string> Details);

/// <summary>The verdict on a whole explored state space.</summary>
public sealed record SpaceVerdict(
    string Scenario,
    int Depth,
    int States,
    int Transitions,
    int ChecksRun,
    int StatesPassed,
    int StatesFailed,
    bool Truncated,
    int FrontierStates,
    long ExploreMilliseconds,
    long CheckMilliseconds,
    IReadOnlyDictionary<string, int> StatesByKind,
    IReadOnlyDictionary<string, int> ChecksPassed,
    IReadOnlyDictionary<string, int> ChecksFailed,
    IReadOnlyList<string> ConflictCategories,
    IReadOnlyList<string> MergeTypes,
    IReadOnlyList<string> Severities,
    IReadOnlyList<OracleFailure> Failures,
    IReadOnlyDictionary<string, bool> PassedByNode);

/// <summary>
/// The test oracle of the state-space exploration, as a library so that the test suite, the
/// command line and the frontend run exactly the same checks.
///
/// For one state it asks two questions. First, about the state as it stands: is it reproducible,
/// well-formed, and — if it claims to be in sync — are all replicas really identical? Second,
/// about its future: from here, does one full synchronization round bring every replica to the
/// same model, under both winner strategies, tombstones included, and does it stay there?
///
/// The oracle only uses the public API of <see cref="ModelService"/>; it replays the state from
/// its action path, so a verdict never depends on what was explored before.
/// </summary>
public static class StateSpaceOracle
{
    /// <summary>The invariants, in the order they are reported. Id → what it means.</summary>
    public static readonly IReadOnlyList<(string Id, string Scope, string Description)> Invariants = new[]
    {
        ("replay-deterministic", "state", "Replaying the action path twice gives the same state, tombstones included."),
        ("in-sync-means-identical", "state", "If no branch is ahead or behind, the public model and every private model are identical, tombstones included."),
        ("chains-well-formed", "state", "In every replica every list chain has unique item ids and at most the bounded number of alive items."),
        ("round-completes", "sync round", "Update A, commit A, update B, commit B, update A all succeed."),
        ("replicas-converge", "sync round", "After the round the public model and every private model are identical, tombstones included."),
        ("fresh-replay-equal", "sync round", "A fresh checkout — a pure replay of the public history — equals the public model."),
        ("heads-aligned", "sync round", "After the round no branch is ahead of or behind the public branch."),
        ("no-residual-conflicts", "sync round", "After the round the detector reports no conflict for any workspace."),
        ("list-invariants", "sync round", "The converged model's lists have unique alive item ids and respect the bound."),
        ("round-is-stable", "sync round", "A second round changes nothing."),
        ("strategies-agree-without-conflict", "state", "When no conflict met during the round needs a winner, both strategies converge to the same model.")
    };

    public static readonly ResolutionStrategy[] Strategies = { ResolutionStrategy.ChildWins, ResolutionStrategy.ParentWins };

    /// <summary>Checks one state, identified by its action path.</summary>
    public static StateVerdict Check(ExplorationScenario scenario, IReadOnlyList<string> path)
    {
        var stateChecks = new List<OracleCheck>();
        ModelService state;
        try
        {
            state = scenario.ReplayNames(path);
            var again = scenario.ReplayNames(path);
            stateChecks.Add(new OracleCheck("replay-deterministic",
                StateSpaceExplorer.Signature(state, scenario) == StateSpaceExplorer.Signature(again, scenario)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return new StateVerdict(false, new[] { new OracleCheck("replay-deterministic", false, $"{ex.GetType().Name}: {ex.Message}") },
                Array.Empty<StrategyVerdict>());
        }

        var workspaces = scenario.PrivateWorkspaces;
        var inSync = workspaces.All(ws => Snapshots.Divergence(state, ws) == (0, 0));
        var publicModel = state.GetModel(ModelService.PublicWorkspaceId);
        var replicaDifferences = workspaces
            .SelectMany(ws => Snapshots.Differences(publicModel, state.GetModel(ws)).Select(d => $"{ws}: {d}")).ToList();
        stateChecks.Add(!inSync
            ? new OracleCheck("in-sync-means-identical", true, "not applicable: a branch is ahead or behind")
            : new OracleCheck("in-sync-means-identical", replicaDifferences.Count == 0, Join(replicaDifferences)));

        var chainProblems = new[] { ModelService.PublicWorkspaceId }.Concat(workspaces)
            .SelectMany(ws => ChainProblems(state.GetModel(ws)).Select(p => $"{ws}: {p}")).ToList();
        stateChecks.Add(new OracleCheck("chains-well-formed", chainProblems.Count == 0, Join(chainProblems)));

        var verdicts = Strategies.Select(strategy => Round(scenario, path, strategy)).ToList();

        // Only conflicts that need a winner may make the outcome depend on the strategy. Such a
        // conflict can also arise inside the round (between the two private branches, once the
        // first has committed), so the rounds themselves say whether one was met.
        var needsWinner = verdicts.Any(v => v.WinnerNeeded);
        if (verdicts.All(v => v.Converged is not null))
        {
            var first = Canonical(verdicts[0].Converged!);
            var same = verdicts.All(v => Canonical(v.Converged!) == first);
            stateChecks.Add(needsWinner
                ? new OracleCheck("strategies-agree-without-conflict", true,
                    same ? "a winner was needed; both strategies happen to agree" : "a winner was needed; the strategies differ, as they may")
                : new OracleCheck("strategies-agree-without-conflict", same,
                    same ? null : "no conflict of the round needed a winner, yet ChildWins and ParentWins converge to different models"));
        }

        return new StateVerdict(stateChecks.All(c => c.Passed) && verdicts.All(v => v.Passed), stateChecks, verdicts);
    }

    private static StrategyVerdict Round(ExplorationScenario scenario, IReadOnlyList<string> path, ResolutionStrategy strategy)
    {
        var checks = new List<OracleCheck>();
        var steps = new List<string>();
        var service = scenario.ReplayNames(path);
        var workspaces = scenario.PrivateWorkspaces;
        bool winnerNeeded;
        try
        {
            winnerNeeded = SyncRound(service, workspaces, strategy, steps);
            checks.Add(new OracleCheck("round-completes", true));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            checks.Add(new OracleCheck("round-completes", false, $"{ex.GetType().Name}: {ex.Message}"));
            return new StrategyVerdict(strategy.ToString(), false, checks, steps, null);
        }

        var publicModel = service.GetModel(ModelService.PublicWorkspaceId);
        var differences = workspaces.SelectMany(ws => Snapshots.Differences(publicModel, service.GetModel(ws)).Select(d => $"{ws}: {d}")).ToList();
        checks.Add(new OracleCheck("replicas-converge", differences.Count == 0, Join(differences)));

        var fresh = Snapshots.Differences(publicModel, service.Checkout("oracle-fresh-replay"));
        checks.Add(new OracleCheck("fresh-replay-equal", fresh.Count == 0, Join(fresh)));

        var misaligned = workspaces.Select(ws => (ws, d: Snapshots.Divergence(service, ws))).Where(x => x.d != (0, 0))
            .Select(x => $"{x.ws} is ahead {x.d.Ahead}, behind {x.d.Behind}").ToList();
        checks.Add(new OracleCheck("heads-aligned", misaligned.Count == 0, Join(misaligned)));

        var residual = workspaces.SelectMany(ws => Snapshots.PendingConflicts(service, ws).Select(c => $"{ws}: {c}")).ToList();
        checks.Add(new OracleCheck("no-residual-conflicts", residual.Count == 0, Join(residual)));

        var chains = ChainProblems(publicModel);
        checks.Add(new OracleCheck("list-invariants", chains.Count == 0, Join(chains)));

        var before = StateSpaceExplorer.Signature(service, scenario);
        var converged = Snapshots.Of(service, ModelService.PublicWorkspaceId);
        try
        {
            SyncRound(service, workspaces, strategy, new List<string>());
            checks.Add(new OracleCheck("round-is-stable", StateSpaceExplorer.Signature(service, scenario) == before,
                "a second synchronization round changed a model or a branch"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            checks.Add(new OracleCheck("round-is-stable", false, $"{ex.GetType().Name}: {ex.Message}"));
        }

        // A passing check carries no detail.
        checks = checks.Select(c => c.Passed ? c with { Detail = null } : c).ToList();
        return new StrategyVerdict(strategy.ToString(), checks.All(c => c.Passed), checks, steps, converged, winnerNeeded);
    }

    /// <summary>
    /// The full synchronization round: every workspace updates (resolving conflicts with the
    /// given strategy) and commits in turn, then the first one updates once more to receive
    /// what the others published.
    /// </summary>
    /// <returns>Whether any update met a conflict that needs a winner.</returns>
    public static bool SyncRound(ModelService service, IReadOnlyList<string> workspaces, ResolutionStrategy strategy, List<string> steps)
    {
        var winnerNeeded = false;
        foreach (var ws in workspaces)
        {
            var update = service.Update(ws, strategy);
            winnerNeeded |= update.Conflicts.Any(c => c.RequiresResolution);
            steps.Add(Describe(ws, update));
            var commit = service.Commit(ws);
            if (!commit.Success)
            {
                throw new InvalidOperationException($"Commit of '{ws}' failed after its update: {commit.Reason}");
            }

            steps.Add($"{ws} commits {commit.CommittedOperations.Count} operation(s)");
        }

        foreach (var ws in workspaces.Take(workspaces.Count - 1))
        {
            var update = service.Update(ws, strategy);
            winnerNeeded |= update.Conflicts.Any(c => c.RequiresResolution);
            steps.Add(Describe(ws, update));
        }

        return winnerNeeded;
    }

    private static string Describe(string ws, UpdateResult update)
    {
        if (update.Conflicts.Count == 0)
        {
            return $"{ws} updates: no conflict";
        }

        var real = update.Conflicts.Count(c => c.RequiresResolution);
        return $"{ws} updates: {update.Conflicts.Count} conflict(s), {real} needing a winner — " +
               string.Join("; ", update.Conflicts.Select(c => $"{c.Severity} {c.MergeType} {c.Category}"));
    }

    private static List<string> ChainProblems(ModelState model)
    {
        var problems = new List<string>();
        foreach (var element in model.AllElements.Values)
        {
            foreach (var property in element.Properties.Values.Where(p => p.Cardinality == PropertyCardinality.List))
            {
                var ids = property.ListNodes.Select(n => n.ItemId).ToList();
                if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count())
                {
                    problems.Add($"{element.Id}.{property.Name}: an item id occurs twice in the chain");
                }

                if (property.ListItems.Count > ExplorationScenarios.MaxListItems)
                {
                    problems.Add($"{element.Id}.{property.Name}: {property.ListItems.Count} alive items exceed the bound of {ExplorationScenarios.MaxListItems}");
                }
            }
        }

        return problems;
    }

    private static string Canonical(WorkspaceSnapshot snapshot) => string.Join("/", snapshot.Elements.Select(e =>
        $"{e.Id}|{e.Type}|{(e.Alive ? '+' : '-')}|" + string.Join(";", e.Properties.Select(p => $"{p.Name}:{Snapshots.Render(p)}"))));

    private static string? Join(IReadOnlyList<string> lines) => lines.Count == 0 ? null : string.Join(" · ", lines.Take(6)) +
        (lines.Count > 6 ? $" · … {lines.Count - 6} more" : "");

    /// <summary>
    /// Explores a scenario and checks every state that was reached. Frontier states (reached at
    /// the depth bound, successors not enumerated) are checked like any other: the oracle only
    /// needs the state itself.
    /// </summary>
    public static (ExplorationResult Result, SpaceVerdict Verdict) CheckAll(ExplorationScenario scenario, ExplorationResult? explored = null)
    {
        var exploreWatch = Stopwatch.StartNew();
        var result = explored ?? StateSpaceExplorer.Explore(scenario);
        exploreWatch.Stop();

        var checkWatch = Stopwatch.StartNew();
        var paths = result.Graph.ShortestPaths();
        var passedChecks = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var failedChecks = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var failures = new List<OracleFailure>();
        var passedByNode = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        var checksRun = 0;
        foreach (var node in result.Graph.Nodes)
        {
            var path = paths[node.Id].Select(t => t.ActionName).ToList();
            var verdict = Check(scenario, path);
            passedByNode[node.Id] = verdict.Passed;
            foreach (var check in verdict.StateChecks.Concat(verdict.Strategies.SelectMany(s => s.Checks)))
            {
                checksRun++;
                var counter = check.Passed ? passedChecks : failedChecks;
                counter[check.Id] = counter.GetValueOrDefault(check.Id) + 1;
            }

            if (!verdict.Passed)
            {
                failures.Add(new OracleFailure(node.Id, node.Label, path, verdict.FailedChecks,
                    verdict.StateChecks.Where(c => !c.Passed).Select(c => $"{c.Id}: {c.Detail}")
                        .Concat(verdict.Strategies.SelectMany(s => s.Checks.Where(c => !c.Passed).Select(c => $"{s.Strategy}/{c.Id}: {c.Detail}")))
                        .ToList()));
            }
        }

        checkWatch.Stop();
        var stats = result.Stats;
        return (result, new SpaceVerdict(
            scenario.Name, scenario.MaxDepth, result.Graph.Nodes.Count, result.Graph.Transitions.Count, checksRun,
            passedByNode.Count(p => p.Value), failures.Count, result.Truncated,
            result.Graph.Nodes.Count(n => !result.Graph.ExpandedNodeIds.Contains(n.Id)),
            explored is null ? exploreWatch.ElapsedMilliseconds : 0, checkWatch.ElapsedMilliseconds,
            result.Graph.Nodes.GroupBy(n => n.Kind.ToString()).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            passedChecks, failedChecks,
            stats.Categories.Select(c => c.ToString()).OrderBy(c => c, StringComparer.Ordinal).ToList(),
            stats.MergeTypes.Select(c => c.ToString()).OrderBy(c => c, StringComparer.Ordinal).ToList(),
            stats.Severities.Select(c => c.ToString()).OrderBy(c => c, StringComparer.Ordinal).ToList(),
            failures, passedByNode));
    }
}

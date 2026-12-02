using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelSync.Core;
using ModelSync.Exploration;
using Xunit;

namespace ModelSync.Tests;

/// <summary>
/// The oracle as a library (<see cref="StateSpaceOracle"/>) — the same checks the frontend's
/// state-space page and the exploration command line run — and the server API in front of it.
/// </summary>
public class StateSpaceOracleLibraryTests
{
    public static TheoryData<string> Scenarios()
    {
        var data = new TheoryData<string>();
        foreach (var entry in ExplorationScenarios.Catalog)
        {
            data.Add(entry.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void EveryReachedState_PassesEveryInvariant_UnderBothStrategies(string name)
    {
        var scenario = ExplorationScenarios.ByName(name);
        var (result, verdict) = StateSpaceOracle.CheckAll(scenario);

        Assert.False(verdict.Truncated);
        Assert.Equal(result.Graph.Nodes.Count, verdict.States);
        Assert.Empty(verdict.Failures);
        Assert.Equal(verdict.States, verdict.StatesPassed);
        Assert.Empty(verdict.ChecksFailed);

        // Every state gets four state checks and seven checks per strategy: nothing was skipped.
        Assert.Equal(verdict.States * (4 + 2 * 7), verdict.ChecksRun);
        Assert.All(StateSpaceOracle.Invariants, i => Assert.True(verdict.ChecksPassed[i.Id] > 0, i.Id));
        // Frontier states are checked too.
        Assert.True(verdict.FrontierStates > 0);
        Assert.Equal(verdict.States, verdict.PassedByNode.Count);
    }

    /// <summary>
    /// Completeness within the bound, checked against brute force: every action sequence of at
    /// most N actions is enumerated without any deduplication, and the set of states it reaches
    /// must be exactly the explorer's. (A depth-first search that expands a state only on its
    /// first visit fails this: a state first met at the bound is never expanded.)
    /// </summary>
    [Theory]
    [InlineData("paper-list", 5)]
    [InlineData("lifecycle", 4)]
    [InlineData("list", 4)]
    [InlineData("mixed", 2)]
    public void TheExplorer_FindsExactlyTheStatesReachableWithinTheBound(string name, int depth)
    {
        var scenario = ExplorationScenarios.ByName(name, depth);
        var result = StateSpaceExplorer.Explore(scenario);

        var bruteForce = new Dictionary<string, int>(StringComparer.Ordinal); // signature -> shortest length seen
        void Enumerate(List<string> path)
        {
            var service = scenario.ReplayNames(path);
            var signature = StateSpaceExplorer.Signature(service, scenario);
            bruteForce[signature] = Math.Min(bruteForce.GetValueOrDefault(signature, int.MaxValue), path.Count);
            if (path.Count == depth)
            {
                return;
            }

            foreach (var action in scenario.StepsOf(service).Select(s => s.Name).ToList())
            {
                path.Add(action);
                Enumerate(path);
                path.RemoveAt(path.Count - 1);
            }
        }

        Enumerate(new List<string>());

        Assert.False(result.Truncated);
        Assert.Equal(bruteForce.Count, result.Graph.Nodes.Count);
        var paths = result.Graph.ShortestPaths();
        foreach (var (signature, shortest) in bruteForce)
        {
            var node = result.Graph.Find(signature);
            Assert.NotNull(node);
            Assert.Equal(shortest, paths[node!.Id].Count); // and each is reached by a shortest path
            // Expanded exactly when its successors are within the bound.
            Assert.Equal(shortest < depth, result.Graph.ExpandedNodeIds.Contains(node.Id));
        }
    }

    [Fact]
    public void ADeeperBound_OnlyAddsStates_AndACappedSearchSaysSo()
    {
        var shallow = StateSpaceExplorer.Explore(ExplorationScenarios.Lifecycle(4));
        var deep = StateSpaceExplorer.Explore(ExplorationScenarios.Lifecycle(6));
        Assert.True(deep.Graph.Nodes.Count > shallow.Graph.Nodes.Count);
        Assert.True(deep.Stats.InSyncStates >= shallow.Stats.InSyncStates);
        Assert.All(shallow.Graph.Nodes, n => Assert.Contains(deep.Graph.Nodes, d => d.Label == n.Label));

        var full = ExplorationScenarios.Lifecycle(4);
        var capped = new ExplorationScenario
        {
            Name = full.Name, Description = full.Description, Seed = full.Seed, StepsOf = full.StepsOf, Label = full.Label,
            PrivateWorkspaces = full.PrivateWorkspaces, MaxDepth = full.MaxDepth, MaxExpansions = 5
        };
        var partial = StateSpaceExplorer.Explore(capped);
        Assert.True(partial.Truncated);
        Assert.Equal(5, partial.Graph.ExpandedNodeIds.Count);
        Assert.True(partial.Graph.Nodes.Count < shallow.Graph.Nodes.Count);
        Assert.False(shallow.Truncated);
    }

    [Fact]
    public void AShortestPath_ReplayedByActionNames_ReachesExactlyItsState()
    {
        var scenario = ExplorationScenarios.Lifecycle();
        var result = StateSpaceExplorer.Explore(scenario);
        var paths = result.Graph.ShortestPaths();

        Assert.Equal(result.Graph.Nodes.Count, paths.Count); // every state is reachable from the start
        Assert.Empty(paths[result.Graph.InitialNode!.Id]);
        foreach (var node in result.Graph.Nodes)
        {
            var service = scenario.ReplayNames(paths[node.Id].Select(t => t.ActionName));
            Assert.Equal(node.Id, result.Graph.Find(StateSpaceExplorer.Signature(service, scenario))!.Id);
            Assert.True(paths[node.Id].Count <= scenario.MaxDepth);
        }

        Assert.Throws<InvalidOperationException>(() => scenario.ReplayNames(new[] { "A:create" })); // not enabled at the start
    }

    [Fact]
    public void TheLifecycleScenario_ReachesDeleteModifyConflictsAndResurrection()
    {
        var result = StateSpaceExplorer.Explore(ExplorationScenarios.Lifecycle());
        var stats = result.Stats;

        Assert.Contains(ConflictCategory.ElementExistence, stats.Categories);
        Assert.Contains(ConflictCategory.SingleValue, stats.Categories);
        Assert.Contains(MergeConflictType.Dmc, stats.MergeTypes);
        Assert.Contains(MergeConflictType.Mdc, stats.MergeTypes);
        Assert.Contains(MergeConflictType.Ddc, stats.MergeTypes);
        // A deleted element is shown with its tombstoned value, and can come back.
        Assert.Contains(result.Graph.Nodes, n => n.Label.Contains("×(s=", StringComparison.Ordinal));
        Assert.Contains(result.Graph.Transitions, t => t.ActionName.EndsWith(":create", StringComparison.Ordinal));
    }

    [Fact]
    public void ReplicaComparison_SeesTombstones_NotOnlyWhatAUserSees()
    {
        ModelState Build(params Operation[] operations)
        {
            var state = new ModelState("w");
            state.ApplyAll(operations);
            return state;
        }

        var seed = new[] { Op.Create("e"), Op.Insert("e", "list", "a", "a", null) };
        var plain = Build(seed);
        var withTombstone = Build(seed.Concat(new[] { Op.Insert("e", "list", "b", "b", "a"), Op.RemoveItem("e", "list", "b") }).ToArray());

        // Both replicas show the list [a]; only one of them carries the tombstone of b.
        ModelAssert.Equivalent(plain, withTombstone);
        var difference = Assert.Single(Snapshots.Differences(plain, withTombstone));
        Assert.Contains("†b", difference, StringComparison.Ordinal);
        Assert.Empty(Snapshots.Differences(plain, Build(seed)));

        // A deleted element is still there, with its value.
        var deleted = Build(Op.Create("e"), Op.Set("e", "s", "v"), Op.Delete("e"));
        var alive = Build(Op.Create("e"), Op.Set("e", "s", "v"));
        Assert.Contains(Snapshots.Differences(alive, deleted), d => d.Contains("alive vs deleted", StringComparison.Ordinal));
        var snapshot = Assert.Single(Snapshots.Of(deleted));
        Assert.False(snapshot.Alive);
        Assert.Equal("v", Assert.Single(snapshot.Properties).Single);
    }

    [Fact]
    public void TheOracle_Fails_WhenAnInvariantDoesNotHold()
    {
        // A scenario whose base already violates the list bound the scenarios promise.
        var broken = new ExplorationScenario
        {
            Name = "broken",
            Description = "four alive items in a list bounded to three",
            Seed = s =>
            {
                s.Apply(ExplorationScenarios.A, Op.Create(ExplorationScenarios.ElementId));
                string? after = null;
                foreach (var item in new[] { "i1", "i2", "i3", "i4" })
                {
                    s.Apply(ExplorationScenarios.A, Op.Insert(ExplorationScenarios.ElementId, ExplorationScenarios.ListProperty, item, item, after));
                    after = item;
                }
            },
            StepsOf = s => ExplorationScenarios.SyncSteps(s, new[] { ExplorationScenarios.A, ExplorationScenarios.B }),
            Label = _ => "broken",
            PrivateWorkspaces = new[] { ExplorationScenarios.A, ExplorationScenarios.B },
            MaxDepth = 1
        };

        var verdict = StateSpaceOracle.Check(broken, Array.Empty<string>());
        Assert.False(verdict.Passed);
        Assert.Contains("chains-well-formed", verdict.FailedChecks);
        Assert.Contains("ChildWins/list-invariants", verdict.FailedChecks);
        // The other invariants still hold: the oracle reports which one broke, not just "failed".
        Assert.DoesNotContain("ChildWins/replicas-converge", verdict.FailedChecks);

        var (_, space) = StateSpaceOracle.CheckAll(broken);
        Assert.Equal(space.States, space.StatesFailed);
        Assert.NotEmpty(space.Failures[0].Details);

        // A path that cannot be replayed is a failure, not an exception and not a pass.
        var unreachable = StateSpaceOracle.Check(ExplorationScenarios.PaperList(), new[] { "A:rm:x" });
        Assert.False(unreachable.Passed);
        Assert.Equal(new[] { "replay-deterministic" }, unreachable.FailedChecks);
    }

    [Fact]
    public async Task TheServer_ServesTheGraph_AState_AndTheVerdicts()
    {
        await using var server = new WebApplicationFactory<Program>();
        var client = server.CreateClient();

        var catalog = await client.GetFromJsonAsync<JsonElement>("/api/exploration/scenarios");
        Assert.Equal(ExplorationScenarios.Catalog.Count, catalog.GetProperty("scenarios").GetArrayLength());
        Assert.Equal(StateSpaceOracle.Invariants.Count, catalog.GetProperty("invariants").GetArrayLength());

        var graph = await client.GetFromJsonAsync<JsonElement>("/api/exploration/graph?scenario=paper-list&depth=4");
        var expected = StateSpaceExplorer.Explore(ExplorationScenarios.PaperList(4));
        Assert.Equal(expected.Graph.Nodes.Count, graph.GetProperty("nodes").GetArrayLength());
        Assert.Equal(expected.Graph.Transitions.Count, graph.GetProperty("transitions").GetArrayLength());
        Assert.False(graph.GetProperty("truncated").GetBoolean());

        // A conflicted state: both replicas, the pending conflict and the way there are all in the answer.
        var conflicted = graph.GetProperty("nodes").EnumerateArray().First(n => n.GetProperty("kind").GetString() == "Conflicted").GetProperty("id").GetString();
        var state = await client.GetFromJsonAsync<JsonElement>($"/api/exploration/state?scenario=paper-list&depth=4&node={conflicted}");
        Assert.Equal(3, state.GetProperty("snapshot").GetProperty("workspaces").GetArrayLength());
        Assert.True(state.GetProperty("snapshot").GetProperty("conflicts").GetArrayLength() > 0);
        Assert.Equal(state.GetProperty("node").GetProperty("depth").GetInt32() + 1, state.GetProperty("path").GetArrayLength());

        var check = await (await client.PostAsync($"/api/exploration/check?scenario=paper-list&depth=4&node={conflicted}", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(check.GetProperty("verdict").GetProperty("passed").GetBoolean());
        Assert.Equal(2, check.GetProperty("verdict").GetProperty("strategies").GetArrayLength());

        var all = await (await client.PostAsync("/api/exploration/check-all?scenario=paper-list&depth=4", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expected.Graph.Nodes.Count, all.GetProperty("statesPassed").GetInt32());
        Assert.Equal(0, all.GetProperty("statesFailed").GetInt32());

        Assert.StartsWith("digraph", await client.GetStringAsync("/api/exploration/export?scenario=paper-list&depth=4&format=dot"));

        // Bounds are enforced, not silently clamped.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/exploration/graph?scenario=mixed&depth=99")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/exploration/graph?scenario=nope")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/exploration/state?scenario=paper-list&node=S99999")).StatusCode);
    }
}

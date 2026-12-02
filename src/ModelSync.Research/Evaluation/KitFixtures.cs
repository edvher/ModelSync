using System.Text.Json.Nodes;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Evaluation;

/// <summary>
/// One of the research kit's synthetic selector fixtures
/// (<c>research/llm-conflict-management/fixtures/&lt;name&gt;/{input,oracle}.json</c>).
/// These are simplified footprints and graph edges — not replayable native
/// operations — and serve only as contract tests for the selector port.
/// </summary>
public sealed record KitFixture(
    string Name,
    IReadOnlyList<SelectorOperation> Left,
    IReadOnlyList<SelectorOperation> Right,
    IReadOnlyList<SelectorEdge> Edges,
    IReadOnlyList<(string Left, string Right)> StaticPairs,
    IReadOnlyList<string> Hubs,
    IReadOnlyList<EvidenceItem> Oracle);

/// <summary>One row of the selector smoke report (same shape as the kit's <c>smoke-results.json</c>).</summary>
public sealed record SmokeRow(string Case, string Method, int Radius, int CandidateCount, int Covered, int Expected, double? Recall);

/// <summary>Loads the kit fixtures and reproduces the kit's offline selector smoke run.</summary>
public static class KitFixtures
{
    /// <summary>Finds the kit directory by walking up from <paramref name="start"/> (default: the current directory).</summary>
    public static string? LocateKit(string? start = null)
    {
        var directory = new DirectoryInfo(start ?? Directory.GetCurrentDirectory());
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "research", "llm-conflict-management");
            if (Directory.Exists(Path.Combine(candidate, "fixtures")))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }

    /// <summary>Loads one fixture directory.</summary>
    public static KitFixture Load(string directory)
    {
        var input = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "input.json")))!;
        var oracle = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "oracle.json")))!;

        static List<string> Strings(JsonNode? node) => node!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        static List<SelectorOperation> Ops(JsonNode? node) => node!.AsArray()
            .Select(o => new SelectorOperation(o!["id"]!.GetValue<string>(), Strings(o["footprint"]))).ToList();

        return new KitFixture(
            Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar)),
            Ops(input["left"]),
            Ops(input["right"]),
            input["edges"]!.AsArray().Select(e => new SelectorEdge(e![0]!.GetValue<string>(), e[1]!.GetValue<string>())).ToList(),
            input["static_pairs"]!.AsArray().Select(p => (p![0]!.GetValue<string>(), p[1]!.GetValue<string>())).ToList(),
            input["hubs"] is null ? new List<string>() : Strings(input["hubs"]),
            oracle["conflicts"]!.AsArray().Select(c => new EvidenceItem(
                c!["kind"]!.GetValue<string>(), c["type"]!.GetValue<string>(),
                Strings(c["left"]), Strings(c["right"]), Strings(c["elements"]))).ToList());
    }

    /// <summary>Loads every fixture below <c>&lt;kit&gt;/fixtures</c>, sorted by name.</summary>
    public static IReadOnlyList<KitFixture> LoadAll(string kitDirectory) =>
        Directory.GetDirectories(Path.Combine(kitDirectory, "fixtures")).OrderBy(d => d, StringComparer.Ordinal).Select(Load).ToList();

    /// <summary>Runs the selector on a fixture.</summary>
    public static IReadOnlyList<Candidate> Select(KitFixture fixture, string method = SelectionMethods.OperationGuided, int radius = 1) =>
        CandidateSelector.Select(fixture.Left, fixture.Right, fixture.Edges, fixture.StaticPairs, radius, fixture.Hubs, method);

    /// <summary>Candidate coverage of a fixture's oracle.</summary>
    public static CoverageScore Coverage(KitFixture fixture, IReadOnlyList<Candidate> candidates) =>
        EvidenceScorer.Coverage(fixture.Oracle, candidates.Select(c => new EvidenceItem("", null, c.Left, c.Right, c.Elements)).ToList());

    /// <summary>
    /// The kit's smoke matrix: every fixture × (static-only, changed-only,
    /// operation-guided at radius 0/1/2, operations-full) — 36 selector runs.
    /// </summary>
    public static IReadOnlyList<SmokeRow> Smoke(string kitDirectory)
    {
        var rows = new List<SmokeRow>();
        foreach (var fixture in LoadAll(kitDirectory))
        {
            foreach (var method in new[] { SelectionMethods.StaticOnly, SelectionMethods.ChangedOnly, SelectionMethods.OperationGuided, SelectionMethods.OperationsFull })
            {
                foreach (var radius in method == SelectionMethods.OperationGuided ? new[] { 0, 1, 2 } : new[] { 1 })
                {
                    var candidates = Select(fixture, method, radius);
                    var coverage = Coverage(fixture, candidates);
                    rows.Add(new SmokeRow(fixture.Name, method, radius, candidates.Count, coverage.Covered, coverage.Expected, coverage.Recall));
                }
            }
        }

        return rows;
    }
}

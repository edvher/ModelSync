using ModelSync.Research.Selection;

namespace ModelSync.Research.Evaluation;

/// <summary>
/// Independent factors of a generated stress case (spec v3 §G2). Every factor is an input
/// property; none is derived from an expected result.
/// </summary>
/// <param name="Domain">Vocabulary and conflict shapes: <c>class</c> or <c>component</c>.</param>
/// <param name="Elements">Target size of the unchanged base model, in elements.</param>
/// <param name="ChangesPerBranch">Change bundles per branch, planted conflicts included.</param>
/// <param name="Conflicts">Planted conflicts (0 = a negative control).</param>
/// <param name="DependencyDistance">0 = both sides under one owner; d ≥ 1 = the sides are d relation edges apart.</param>
/// <param name="FeaturesPerNode">Features owned by each node of the base model (graph density).</param>
/// <param name="SharedTypes">Features reference one of a few shared type elements (high-degree nodes) instead of naming a type.</param>
/// <param name="DistractorShare">Share of the unrelated changes that are placed next to a conflict (compatible, same owner).</param>
/// <param name="LexicalAmbiguity">Distractors get names that share a token with the conflicting features.</param>
/// <param name="HistoryFactor">Intermediate writes before each single-slot change (history longer than the net change).</param>
/// <param name="Seed">Seed of every random choice.</param>
public sealed record StressFactors(
    string Domain = "class",
    int Elements = 1000,
    int ChangesPerBranch = 10,
    int Conflicts = 1,
    int DependencyDistance = 0,
    int FeaturesPerNode = 4,
    bool SharedTypes = false,
    double DistractorShare = 0.2,
    bool LexicalAmbiguity = true,
    int HistoryFactor = 0,
    int Seed = 1)
{
    /// <summary>Stable case id of the factor combination.</summary>
    public string Id =>
        $"stress-{Domain}-n{Elements}-c{ChangesPerBranch}-k{Conflicts}-d{DependencyDistance}-f{FeaturesPerNode}" +
        $"{(SharedTypes ? "-t" : "")}-p{(int)Math.Round(DistractorShare * 100)}{(LexicalAmbiguity ? "-x" : "")}-h{HistoryFactor}-s{Seed}";
}

/// <summary>
/// Generates stress and control cases from <see cref="StressFactors"/>.
///
/// <para>The oracle is written from what is planted — the operations of each planted conflict
/// and the effects of each unrelated change — never from what a selector finds. Unrelated
/// changes of the two branches cannot conflict by construction: single-slot edits use disjoint
/// elements and different slots per branch, additions get branch-unique identities. A negative
/// control (<c>Conflicts = 0</c>) therefore has no planted incompatibility.</para>
///
/// <para>Two domains use the same containment vocabulary with different node types and relations:
/// <c>class</c> (packages, classes, attributes; inheritance — a typed relation) and
/// <c>component</c> (subsystems, components, ports; <c>dependsOn</c> — a generic reference).
/// A third domain with ordered children (a behaviour tree) is not generated: it needs a
/// containment vocabulary of its own.</para>
///
/// <para>An infeasible combination is rejected with the reason instead of being bent into shape.
/// Everything generated is <see cref="CaseProvenance.Generated"/>: synthetic, not a user history.</para>
/// </summary>
public static class StressGenerator
{
    private sealed record Vocabulary(string Container, string Node, string Feature, string Relation, bool RelationIsSet, string Requirement0, string RequirementD);

    private static readonly Dictionary<string, Vocabulary> Domains = new(StringComparer.Ordinal)
    {
        ["class"] = new("Package", "Class", "Attribute", "superClass", false,
            "Attribute names are unique within a class.",
            "A class with a frozen ancestor must not gain attributes."),
        ["component"] = new("Subsystem", "Component", "Port", "dependsOn", true,
            "Port names are unique within a component.",
            "A component must not gain ports while a component it depends on, directly or indirectly, is deprecated.")
    };

    /// <summary>The domains that can be generated.</summary>
    public static IReadOnlyList<string> KnownDomains => Domains.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    private const int NodesPerContainer = 20;
    private const int ChainLength = 5;

    /// <summary>Generates one case. Throws <see cref="ArgumentException"/> with the reason for an infeasible combination.</summary>
    public static CaseDefinition Generate(StressFactors f)
    {
        if (!Domains.TryGetValue(f.Domain, out var v))
        {
            throw new ArgumentException($"Unknown domain '{f.Domain}' ({string.Join(" | ", KnownDomains)}).");
        }

        if (f.Conflicts < 0 || f.ChangesPerBranch < f.Conflicts)
        {
            throw new ArgumentException($"Infeasible: {f.Conflicts} conflict(s) need at least as many changes per branch, got {f.ChangesPerBranch}.");
        }

        if (f.DependencyDistance < 0 || f.DependencyDistance >= ChainLength)
        {
            throw new ArgumentException($"Infeasible: dependency distance {f.DependencyDistance} exceeds the relation chains of the base model (length {ChainLength - 1}).");
        }

        var perNode = 1 + f.FeaturesPerNode;
        var nodes = Math.Max(1, (f.Elements - 1) / perNode);
        var chains = nodes / ChainLength;
        if (f.Conflicts > chains)
        {
            throw new ArgumentException($"Infeasible: {f.Conflicts} conflict(s) need {f.Conflicts} separate relation chains; a base of {f.Elements} elements has {chains}.");
        }

        if (f.FeaturesPerNode < 1)
        {
            throw new ArgumentException("Infeasible: the unrelated single-slot edits need at least one feature per node.");
        }

        var random = new Random(f.Seed);
        var b = new CaseBuilder(f.Id, "STRESS", $"Stress case ({f.Domain})",
            $"Generated: {f.Elements} elements, {f.ChangesPerBranch} changes per branch, {f.Conflicts} planted conflict(s) at distance {f.DependencyDistance}, seed {f.Seed}.",
            CaseProvenance.Generated);
        b.Requirement(v.Requirement0);
        if (f.DependencyDistance > 0)
        {
            b.Requirement(v.RequirementD);
        }

        // ---- base model: containers of nodes; nodes in relation chains; features under nodes
        b.Base.Create("root", v.Container);
        b.Base.Set("root", "name", "Root");
        var types = new List<string>();
        if (f.SharedTypes)
        {
            for (var t = 0; t < 5; t++)
            {
                types.Add($"type{t}");
                b.Base.Create($"type{t}", "DataType");
                b.Base.Set($"type{t}", "name", $"Kind{t}");
                b.Base.AddRef("root", "ownedElements", $"type{t}");
            }
        }

        var containers = (nodes + NodesPerContainer - 1) / NodesPerContainer;
        for (var c = 0; c < containers; c++)
        {
            b.Base.Create($"g{c}", v.Container);
            b.Base.Set($"g{c}", "name", $"Group{c}");
            b.Base.AddRef("root", "ownedElements", $"g{c}");
        }

        string Node(int i) => $"n{i}";
        string Feature(int node, int j) => $"n{node}f{j}";
        for (var i = 0; i < nodes; i++)
        {
            b.Base.Create(Node(i), v.Node);
            b.Base.Set(Node(i), "name", $"Unit{i}");
            if (i % ChainLength != 0)
            {
                // Chains of ChainLength nodes: node i relates to its predecessor.
                if (v.RelationIsSet)
                {
                    b.Base.AddRef(Node(i), v.Relation, Node(i - 1));
                }
                else
                {
                    b.Base.SetRef(Node(i), v.Relation, Node(i - 1));
                }
            }

            b.Base.AddRef($"g{i / NodesPerContainer}", "ownedElements", Node(i));
            for (var j = 0; j < f.FeaturesPerNode; j++)
            {
                b.Base.Create(Feature(i, j), v.Feature);
                b.Base.Set(Feature(i, j), "name", $"prop{i}x{j}");
                if (f.SharedTypes)
                {
                    b.Base.SetRef(Feature(i, j), "type", types[(i + j) % types.Count]);
                }
                else
                {
                    b.Base.Set(Feature(i, j), "type", j % 2 == 0 ? "Integer" : "String");
                }

                b.Base.AddRef(Node(i), "ownedAttributes", Feature(i, j));
            }
        }

        // ---- planted conflicts: one relation chain each, chosen by the seed
        var chainOrder = Enumerable.Range(0, chains).OrderBy(_ => random.Next()).ToList();
        var conflictNodes = new HashSet<int>();
        for (var k = 0; k < f.Conflicts; k++)
        {
            var root = chainOrder[k] * ChainLength;
            var far = root + f.DependencyDistance;
            conflictNodes.Add(root);
            conflictNodes.Add(far);
            if (f.DependencyDistance == 0)
            {
                // Both sides add a feature with the same name under one owner.
                var left = AddFeature(b.Left, $"k{k}l", $"quota{k}", "Integer", Node(root));
                var right = AddFeature(b.Right, $"k{k}r", $"quota{k}", "String", Node(root));
                b.Expect($"truth-{k}", "SEMANTIC", "LANGUAGE_CONTRACT_VIOLATION", new[] { left[1] }, new[] { right[1] }, new[] { Node(root) },
                    verifiable: true, note: "planted: two features of one owner with the same name");
                b.OrEvidence(new[] { left[3] }, new[] { right[3] }, new[] { Node(root) });
                b.Constraint(new OracleAssertion("UNIQUE_CHILD_NAMES", "feature names of the owner are unique", Node(root), "ownedAttributes", ConflictId: $"truth-{k}"));
            }
            else
            {
                // Left marks the head of a chain; right extends a node d edges down the chain.
                var mark = b.Left.Set(Node(root), "status", f.Domain == "class" ? "frozen" : "deprecated");
                var right = AddFeature(b.Right, $"k{k}r", $"extension{k}", "Integer", Node(far));
                b.Expect($"truth-{k}", "SEMANTIC", "LANGUAGE_CONTRACT_VIOLATION", new[] { mark }, new[] { right[3] }, new[] { Node(root), Node(far) },
                    note: $"planted: a marked node and an extension {f.DependencyDistance} relation edge(s) away");
                b.OrEvidence(new[] { mark }, new[] { right[0] }, new[] { Node(root), Node(far) });
            }
        }

        // ---- unrelated changes
        var free = Enumerable.Range(0, nodes).Where(i => !conflictNodes.Contains(i)).ToList();
        var noise = f.ChangesPerBranch - f.Conflicts;
        if (noise > 0 && free.Count == 0 && f.Conflicts == 0)
        {
            throw new ArgumentException("Infeasible: no node is left for unrelated changes.");
        }

        var near = f.Conflicts == 0 ? 0 : (int)Math.Round(noise * f.DistractorShare);
        var conflictList = conflictNodes.OrderBy(i => i).ToList();
        var preserved = 0;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (writer, side, parity) in new[] { (b.Left, "l", 0), (b.Right, "r", 1) })
        {
            for (var c = 0; c < noise; c++)
            {
                if (c < near)
                {
                    // A compatible addition right next to a conflict, optionally with a similar name.
                    var owner = conflictList[c % conflictList.Count];
                    var name = f.LexicalAmbiguity ? $"quota{(side == "l" ? "Hint" : "Note")}{c}" : $"extra{side}{c}";
                    var added = AddFeature(writer, $"d{side}{c}", name, "Integer", Node(owner));
                    if (preserved++ < 40)
                    {
                        b.Preserve(new OracleAssertion("OWNED_BY", "a compatible addition next to a conflict keeps its owner", $"d{side}{c}", Node(owner), "ownedAttributes"));
                        b.Preserve(new OracleAssertion("PROPERTY_EQUALS", "and its name", $"d{side}{c}", "name", name));
                    }

                    _ = added;
                    continue;
                }

                // Every unrelated change gets a slot of its own, so that the number of change bundles
                // is the number asked for (a second write to the same slot would be the same change).
                int node, kind, pick;
                string slotKey;
                var attempts = 0;
                do
                {
                    node = free.Count > 0 ? free[random.Next(free.Count)] : conflictList[random.Next(conflictList.Count)];
                    kind = random.Next(3);
                    pick = random.Next(Math.Max(1, (f.FeaturesPerNode - parity + 1) / 2));
                    if (kind == 1 && parity >= f.FeaturesPerNode)
                    {
                        kind = 2; // one feature per node: only the left branch renames it
                    }

                    slotKey = kind switch { 0 => $"add|{c}", 1 => $"rename|{node}|{parity + 2 * pick}", _ => $"note|{node}" };
                }
                while (!used.Add($"{side}|{slotKey}") && ++attempts < 50);

                switch (kind)
                {
                    case 0:
                    {
                        var name = $"added{side}{c}";
                        AddFeature(writer, $"a{side}{c}", name, "String", Node(node));
                        if (preserved++ < 40)
                        {
                            b.Preserve(new OracleAssertion("OWNED_BY", "an unrelated addition keeps its owner", $"a{side}{c}", Node(node), "ownedAttributes"));
                        }

                        break;
                    }
                    case 1:
                    {
                        // Branches rename disjoint features: left the even, right the odd ones of a node.
                        var feature = Feature(node, parity + 2 * pick);
                        for (var h = 0; h < f.HistoryFactor; h++)
                        {
                            writer.Set(feature, "name", $"draft{side}{c}v{h}");
                        }

                        var value = $"renamed{side}{c}";
                        writer.Set(feature, "name", value);
                        break;
                    }
                    default:
                    {
                        // Different slots per branch, so two notes on one node never conflict.
                        var slot = side == "l" ? "documentation" : "note";
                        for (var h = 0; h < f.HistoryFactor; h++)
                        {
                            writer.Set(Node(node), slot, $"draft {side}{c} {h}");
                        }

                        writer.Set(Node(node), slot, $"note {side}{c}");
                        break;
                    }
                }
            }
        }

        b.Factor("domain", f.Domain).Factor("elements", f.Elements).Factor("changesPerBranch", f.ChangesPerBranch)
            .Factor("conflicts", f.Conflicts).Factor("dependencyDistance", f.DependencyDistance).Factor("featuresPerNode", f.FeaturesPerNode)
            .Factor("sharedTypes", f.SharedTypes).Factor("distractorShare", f.DistractorShare).Factor("lexicalAmbiguity", f.LexicalAmbiguity)
            .Factor("historyFactor", f.HistoryFactor).Factor("seed", f.Seed)
            .Factor("actualBaseElements", 1 + types.Count + containers + nodes * perNode)
            .Factor("actualLeftOperations", b.Left.Operations.Count).Factor("actualRightOperations", b.Right.Operations.Count);
        return b.Build();
    }

    private static string[] AddFeature(ModelWriter writer, string id, string name, string type, string owner) =>
        writer.Attribute(id, name, type, owner);

    /// <summary>
    /// The predeclared scale design: one factor at a time around a centre point, plus a small
    /// interaction grid, each with the given seeds. Combinations that cannot be generated are
    /// returned with the reason, not dropped.
    /// </summary>
    public static (IReadOnlyList<StressFactors> Feasible, IReadOnlyList<(StressFactors Factors, string Reason)> Rejected) Design(
        IReadOnlyList<int> seeds, int maxElements = 100_000)
    {
        var centre = new StressFactors();
        var points = new List<StressFactors>();
        foreach (var n in new[] { 100, 1_000, 10_000, 100_000 }.Where(n => n <= maxElements))
        {
            points.Add(centre with { Elements = n });
        }

        foreach (var c in new[] { 10, 100, 1000 })
        {
            points.Add(centre with { Elements = 10_000, ChangesPerBranch = c });
        }

        foreach (var k in new[] { 0, 1, 2, 4, 8 })
        {
            points.Add(centre with { Conflicts = k, ChangesPerBranch = 20 });
        }

        foreach (var d in new[] { 0, 1, 2, 3 })
        {
            points.Add(centre with { DependencyDistance = d });
        }

        points.Add(centre with { SharedTypes = true });
        points.Add(centre with { FeaturesPerNode = 16 });
        points.Add(centre with { DistractorShare = 0.8 });
        points.Add(centre with { LexicalAmbiguity = false });
        points.Add(centre with { HistoryFactor = 4 });
        points.Add(centre with { Domain = "component" });
        points.Add(centre with { Domain = "component", DependencyDistance = 1 });
        // Interaction grid: size × change count, and an infeasible corner kept on purpose.
        points.Add(centre with { Elements = 100, ChangesPerBranch = 100 });
        points.Add(centre with { Elements = 10_000, ChangesPerBranch = 100, Conflicts = 8 });
        points.Add(centre with { Elements = 100, ChangesPerBranch = 100, Conflicts = 8 });

        var feasible = new List<StressFactors>();
        var rejected = new List<(StressFactors, string)>();
        foreach (var point in points.Distinct())
        {
            foreach (var seed in seeds)
            {
                var factors = point with { Seed = seed };
                var perNode = 1 + factors.FeaturesPerNode;
                var chains = Math.Max(1, (factors.Elements - 1) / perNode) / ChainLength;
                if (factors.Conflicts > chains)
                {
                    rejected.Add((factors, $"{factors.Conflicts} conflicts need {factors.Conflicts} relation chains; {factors.Elements} elements give {chains}"));
                }
                else
                {
                    feasible.Add(factors);
                }
            }
        }

        return (feasible, rejected);
    }
}

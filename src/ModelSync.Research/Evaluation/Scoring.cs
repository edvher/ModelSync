namespace ModelSync.Research.Evaluation;

/// <summary>
/// A conflict described by its evidence: kind, lexicon type, the operations of
/// both branches and the elements involved. Used for oracle conflicts, for
/// reported findings and for candidates alike.
/// </summary>
public sealed record EvidenceItem(
    string Kind,
    string? Type,
    IReadOnlyList<string> Left,
    IReadOnlyList<string> Right,
    IReadOnlyList<string> Elements,
    string? Id = null)
{
    /// <summary>
    /// Further evidence sets that identify the same expected conflict (oracle
    /// items only). A conflict can often be pinned down by more than one
    /// minimal set of operations; an observation that contains any one of the
    /// declared sets is credited — once.
    /// </summary>
    public IReadOnlyList<EvidenceAlternative> Alternatives { get; init; } = Array.Empty<EvidenceAlternative>();

    /// <summary>The primary evidence set followed by the declared alternatives.</summary>
    public IEnumerable<EvidenceAlternative> EvidenceSets() =>
        new[] { new EvidenceAlternative(Left, Right, Elements) }.Concat(Alternatives);
}

/// <summary>One sufficient evidence set of an expected conflict.</summary>
public sealed record EvidenceAlternative(IReadOnlyList<string> Left, IReadOnlyList<string> Right, IReadOnlyList<string> Elements);

/// <summary>
/// How precisely matched observations localize their conflicts, micro-averaged
/// over matched pairs. Operation sets are the union of left and right
/// operations; for an oracle item with alternatives the evidence set with the
/// highest Jaccard index is used. All ratios are null when nothing matched.
/// </summary>
/// <param name="MatchedPairs">Number of matched (expected, observed) pairs the figures are computed over.</param>
/// <param name="Precision">Shared operations / operations cited by the observations.</param>
/// <param name="Recall">Shared operations / operations of the chosen expected evidence sets (1 under the containment rule).</param>
/// <param name="Jaccard">Mean per-pair Jaccard index of the operation sets.</param>
/// <param name="ExactMatches">Pairs whose observation cites exactly the expected operations and nothing else.</param>
/// <param name="SharedOperations">Raw count behind the ratios: operations both cited and expected.</param>
/// <param name="CitedOperations">Raw count: operations cited by the matched observations.</param>
/// <param name="ExpectedOperations">Raw count: operations of the chosen expected evidence sets.</param>
/// <param name="JaccardSum">Sum of the per-pair Jaccard indices (so that records can be aggregated).</param>
public sealed record LocalizationScore(
    int MatchedPairs, double? Precision, double? Recall, double? Jaccard, int ExactMatches,
    long SharedOperations = 0, long CitedOperations = 0, long ExpectedOperations = 0, double JaccardSum = 0)
{
    /// <summary>Micro-aggregates localization scores of several runs.</summary>
    public static LocalizationScore Sum(IEnumerable<LocalizationScore?> scores)
    {
        var list = scores.Where(s => s is not null).Select(s => s!).ToList();
        static double? Div(double a, double b) => b == 0 ? null : a / b;
        long shared = list.Sum(s => s.SharedOperations), cited = list.Sum(s => s.CitedOperations), expected = list.Sum(s => s.ExpectedOperations);
        var pairs = list.Sum(s => s.MatchedPairs);
        var jaccard = list.Sum(s => s.JaccardSum);
        return new LocalizationScore(pairs, Div(shared, cited), Div(shared, expected), pairs == 0 ? null : jaccard / pairs,
            list.Sum(s => s.ExactMatches), shared, cited, expected, jaccard);
    }
}

/// <summary>Detection score. Undefined ratios are null — never zero.</summary>
public sealed record DetectionScore(int Tp, int Fp, int Fn, double? Precision, double? Recall, double? F1)
{
    public static DetectionScore Of(int tp, int fp, int fn)
    {
        static double? Div(double a, double b) => b == 0 ? null : a / b;
        return new DetectionScore(tp, fp, fn, Div(tp, tp + fp), Div(tp, tp + fn), Div(2.0 * tp, 2.0 * tp + fp + fn));
    }
}

/// <summary>Candidate coverage: how many expected conflicts have all their required evidence inside at least one analysis task.</summary>
public sealed record CoverageScore(int Covered, int Expected, double? Recall, IReadOnlyList<string> MissedIds);

/// <summary>
/// The independent scorer — a port of the research kit's <c>score</c>,
/// <c>evidence_matches</c> and <c>coverage</c>. It is the only component that
/// reads an oracle, and it runs strictly after selection, analysis and
/// decisions are finished.
///
/// Matching rule (predeclared): an observed finding matches an expected
/// conflict when the kinds are equal and the finding's left operations, right
/// operations and elements each contain the expected ones (an observation
/// may cite more, never less). Class-aware matching additionally requires the
/// same lexicon type. Findings are assigned to expected conflicts by a
/// maximum-cardinality bipartite matching (augmenting paths), not greedily:
/// each conflict is credited at most once, every further report of it is a
/// false positive, every unmatched conflict a false negative.
/// </summary>
public static class EvidenceScorer
{
    /// <summary>
    /// The evidence-containment rule. With <paramref name="exact"/> the
    /// observation must cite exactly the operations of an expected evidence
    /// set (the stricter sensitivity variant: no additional operations).
    /// </summary>
    public static bool Matches(EvidenceItem expected, EvidenceItem observed, bool classAware = false, bool exact = false)
    {
        if (expected.Kind != observed.Kind)
        {
            return false;
        }

        if (classAware && expected.Type != observed.Type)
        {
            return false;
        }

        return expected.EvidenceSets().Any(set =>
            Contains(observed.Left, set.Left) && Contains(observed.Right, set.Right) && Contains(observed.Elements, set.Elements) &&
            (!exact || (Contains(set.Left, observed.Left) && Contains(set.Right, observed.Right))));
    }

    /// <summary>One-to-one maximum matching of observations to expected conflicts.</summary>
    public static DetectionScore Score(IReadOnlyList<EvidenceItem> expected, IReadOnlyList<EvidenceItem> observed, bool classAware = false, bool exact = false) =>
        ScoreWithMatches(expected, observed, classAware, exact).Score;

    /// <summary>As <see cref="Score"/>, also returning which observation was matched to which expected conflict (observed index → expected index).</summary>
    public static (DetectionScore Score, IReadOnlyDictionary<int, int> Matches) ScoreWithMatches(
        IReadOnlyList<EvidenceItem> expected, IReadOnlyList<EvidenceItem> observed, bool classAware = false, bool exact = false)
    {
        var adjacency = expected.Select(e => Enumerable.Range(0, observed.Count)
            .Where(j => Matches(e, observed[j], classAware, exact)).ToList()).ToList();

        var matches = new Dictionary<int, int>(); // observed index -> expected index
        bool Augment(int i, HashSet<int> seen)
        {
            foreach (var j in adjacency[i])
            {
                if (!seen.Add(j))
                {
                    continue;
                }

                if (!matches.TryGetValue(j, out var other) || Augment(other, seen))
                {
                    matches[j] = i;
                    return true;
                }
            }

            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            Augment(i, new HashSet<int>());
        }

        var tp = matches.Count;
        return (DetectionScore.Of(tp, observed.Count - tp, expected.Count - tp), matches);
    }

    /// <summary>
    /// Candidate coverage over the evidence that was actually serialized into
    /// analysis tasks. A conflict whose evidence is split across tasks, was
    /// dropped by a budget, or was never selected counts as missed — it stays
    /// in the denominator.
    /// </summary>
    public static CoverageScore Coverage(IReadOnlyList<EvidenceItem> expected, IReadOnlyList<EvidenceItem> candidates)
    {
        var missed = new List<string>();
        var covered = 0;
        for (var i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            if (candidates.Any(c => e.EvidenceSets().Any(set =>
                    Contains(c.Left, set.Left) && Contains(c.Right, set.Right) && Contains(c.Elements, set.Elements))))
            {
                covered++;
            }
            else
            {
                missed.Add(e.Id ?? $"#{i}");
            }
        }

        return new CoverageScore(covered, expected.Count, expected.Count == 0 ? null : (double)covered / expected.Count, missed);
    }

    /// <summary>
    /// Localization quality of a set of matched pairs (observed index → expected
    /// index, as returned by <see cref="ScoreWithMatches"/>). Reported next to
    /// detection so that an arm cannot win by citing everything it was shown.
    /// </summary>
    public static LocalizationScore Localization(
        IReadOnlyList<EvidenceItem> expected, IReadOnlyList<EvidenceItem> observed, IReadOnlyDictionary<int, int> matches)
    {
        long shared = 0, cited = 0, required = 0;
        double jaccard = 0;
        var exact = 0;
        foreach (var (observedIndex, expectedIndex) in matches.OrderBy(m => m.Key))
        {
            var o = observed[observedIndex].Left.Concat(observed[observedIndex].Right).ToHashSet(StringComparer.Ordinal);
            var best = expected[expectedIndex].EvidenceSets()
                .Select(set => set.Left.Concat(set.Right).ToHashSet(StringComparer.Ordinal))
                .Select(e => (Set: e, Shared: e.Count(o.Contains)))
                .Select(x => (x.Set, x.Shared, Union: x.Set.Count + o.Count - x.Shared))
                .OrderByDescending(x => x.Union == 0 ? 1.0 : (double)x.Shared / x.Union)
                .First();
            shared += best.Shared;
            cited += o.Count;
            required += best.Set.Count;
            jaccard += best.Union == 0 ? 1.0 : (double)best.Shared / best.Union;
            if (best.Shared == o.Count && best.Shared == best.Set.Count)
            {
                exact++;
            }
        }

        static double? Div(double a, double b) => b == 0 ? null : a / b;
        return new LocalizationScore(matches.Count, Div(shared, cited), Div(shared, required),
            matches.Count == 0 ? null : jaccard / matches.Count, exact, shared, cited, required, jaccard);
    }

    private static bool Contains(IReadOnlyList<string> haystack, IReadOnlyList<string> needles)
    {
        var set = haystack.ToHashSet(StringComparer.Ordinal);
        return needles.All(set.Contains);
    }
}

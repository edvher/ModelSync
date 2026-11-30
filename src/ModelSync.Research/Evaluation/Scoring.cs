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
    string? Id = null);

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
    /// <summary>The evidence-containment rule.</summary>
    public static bool Matches(EvidenceItem expected, EvidenceItem observed, bool classAware = false)
    {
        if (expected.Kind != observed.Kind)
        {
            return false;
        }

        if (classAware && expected.Type != observed.Type)
        {
            return false;
        }

        return Contains(observed.Left, expected.Left) && Contains(observed.Right, expected.Right) &&
               Contains(observed.Elements, expected.Elements);
    }

    /// <summary>One-to-one maximum matching of observations to expected conflicts.</summary>
    public static DetectionScore Score(IReadOnlyList<EvidenceItem> expected, IReadOnlyList<EvidenceItem> observed, bool classAware = false) =>
        ScoreWithMatches(expected, observed, classAware).Score;

    /// <summary>As <see cref="Score"/>, also returning which observation was matched to which expected conflict (observed index → expected index).</summary>
    public static (DetectionScore Score, IReadOnlyDictionary<int, int> Matches) ScoreWithMatches(
        IReadOnlyList<EvidenceItem> expected, IReadOnlyList<EvidenceItem> observed, bool classAware = false)
    {
        var adjacency = expected.Select(e => Enumerable.Range(0, observed.Count)
            .Where(j => Matches(e, observed[j], classAware)).ToList()).ToList();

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
            if (candidates.Any(c => Contains(c.Left, e.Left) && Contains(c.Right, e.Right) && Contains(c.Elements, e.Elements)))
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

    private static bool Contains(IReadOnlyList<string> haystack, IReadOnlyList<string> needles)
    {
        var set = haystack.ToHashSet(StringComparer.Ordinal);
        return needles.All(set.Contains);
    }
}

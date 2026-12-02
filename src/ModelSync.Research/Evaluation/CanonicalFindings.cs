using ModelSync.Research.Analysis;
using ModelSync.Research.Freezing;

namespace ModelSync.Research.Evaluation;

/// <summary>Where a raw report came from.</summary>
public static class ReportSources
{
    public const string Native = "NATIVE";
    public const string Llm = "LLM";
}

/// <summary>Why a canonical finding looks the way it does. Flags are diagnoses, not corrections.</summary>
public static class CanonicalFlags
{
    /// <summary>A model report was recognised as the same conflict the native detector reported, and folded into it.</summary>
    public const string ConfirmsNative = "CONFIRMS_NATIVE";
    /// <summary>A syntactic model report whose evidence spans more than one native conflict: it identifies none of them.</summary>
    public const string AmbiguousNative = "AMBIGUOUS_NATIVE";
    /// <summary>A syntactic model report that matches no native conflict. It stays a finding: a wrong label must not vanish.</summary>
    public const string UnmatchedSyntactic = "UNMATCHED_SYNTACTIC";
    /// <summary>A syntactic model report on a pair the native detector classifies as a pseudo conflict.</summary>
    public const string NativePseudo = "NATIVE_PSEUDO";
    /// <summary>A semantic model report on exactly the pair of a native conflict: the two disagree about the kind.</summary>
    public const string KindDisagreesWithNative = "KIND_DISAGREES_WITH_NATIVE";
    /// <summary>Several reports with identical kind, type, evidence and elements were folded into this one.</summary>
    public const string ExactDuplicate = "EXACT_DUPLICATE";
    /// <summary>Another finding has the same or nested evidence but differs in type or elements. Kept separate.</summary>
    public const string NearDuplicate = "NEAR_DUPLICATE";
    /// <summary>Another finding on identical evidence carries a different lexicon type.</summary>
    public const string TypeDisagreement = "TYPE_DISAGREEMENT";
}

/// <summary>One report exactly as it was produced: by the native detector or by the analyst for one task.</summary>
public sealed record RawReport(
    string Id, string Source, string Kind, string Type,
    IReadOnlyList<string> Left, IReadOnlyList<string> Right, IReadOnlyList<string> Elements, string? TaskId);

/// <summary>
/// One conflict as the system as a whole reports it, with the raw reports it was built from.
/// The evidence is that of the report the identity was taken from — it is never widened by
/// merging, so canonicalization cannot turn two reports that match nothing into one that does.
/// </summary>
public sealed record CanonicalFinding(
    string Id, string Kind, string Type,
    IReadOnlyList<string> Left, IReadOnlyList<string> Right, IReadOnlyList<string> Elements,
    IReadOnlyList<string> SourceReportIds, string? NativeConflictId, IReadOnlyList<string> Flags)
{
    public EvidenceItem ToEvidence() => new(Kind, Type, Left, Right, Elements, Id);
}

/// <summary>Raw reports, canonical findings and the counts that explain the difference.</summary>
/// <param name="DuplicateReports">Raw reports folded into another finding (raw count − canonical count).</param>
/// <param name="NativeConfirmations">Model reports recognised as an already reported native conflict.</param>
/// <param name="Disagreements">Findings flagged with a kind or type disagreement.</param>
/// <param name="AmbiguousReports">Syntactic model reports spanning several native conflicts.</param>
/// <param name="UnmatchedSyntacticReports">Syntactic model reports matching no native conflict.</param>
/// <param name="NearDuplicates">Findings flagged as near duplicates (kept separate).</param>
public sealed record Canonicalization(
    IReadOnlyList<RawReport> Raw, IReadOnlyList<CanonicalFinding> Findings,
    int DuplicateReports, int NativeConfirmations, int Disagreements, int AmbiguousReports, int UnmatchedSyntacticReports, int NearDuplicates);

/// <summary>
/// Turns raw reports into canonical findings. The rules are deliberately conservative and use
/// nothing but the reports themselves and the native detector's own conflicts — no oracle, no
/// case label:
/// <list type="number">
/// <item>Every native conflict that needs a resolution is one finding with the detector's evidence.</item>
/// <item>A syntactic model report is the same conflict as a native one only if its evidence contains
/// the pair of exactly one native conflict. Then it is folded into that finding. Spanning several
/// native conflicts it identifies none (ambiguous); matching none it stays a finding of its own.</item>
/// <item>A semantic report is never folded into a native conflict, and two semantic reports are the
/// same finding only when kind, lexicon type, both evidence sets and the element set are identical.
/// Sharing an element, overlapping evidence or coming from the same task is not identity.</item>
/// <item>Everything that looks related but is not identical is kept and flagged.</item>
/// </list>
/// The raw reports and the mapping are kept, so the raw score stays reproducible next to the
/// canonical one.
/// </summary>
public static class FindingCanonicalizer
{
    public const string Version = "canonical-findings/1";

    public static Canonicalization Canonicalize(IReadOnlyList<NativeConflictRecord> nativeConflicts, IReadOnlyList<Finding> findings)
    {
        var raw = new List<RawReport>();
        var canonical = new List<Draft>();
        var byNative = new Dictionary<string, Draft>(StringComparer.Ordinal);

        foreach (var conflict in nativeConflicts.Where(c => c.Need != NativeDecisionNeed.None).OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            var report = new RawReport(conflict.Id, ReportSources.Native, "SYNTACTIC", "CONTRADICTING_CHANGE",
                new[] { conflict.LeftOperationId }, new[] { conflict.RightOperationId }, conflict.ElementIds, null);
            raw.Add(report);
            var draft = new Draft(report) { NativeConflictId = conflict.Id };
            canonical.Add(draft);
            byNative[conflict.Id] = draft;
        }

        int confirmations = 0, ambiguous = 0, unmatched = 0;
        foreach (var finding in findings.OrderBy(f => f.Id, StringComparer.Ordinal))
        {
            var report = new RawReport(finding.Id, ReportSources.Llm, finding.Kind, finding.LexiconType,
                Sorted(finding.LeftOperationIds), Sorted(finding.RightOperationIds), Sorted(finding.ElementIds), finding.CandidateId);
            raw.Add(report);

            // Native conflicts (of any need) whose pair lies inside the report's evidence.
            var contained = nativeConflicts.Where(c => report.Left.Contains(c.LeftOperationId) && report.Right.Contains(c.RightOperationId))
                .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();

            if (finding.Kind == "SYNTACTIC")
            {
                if (contained.Count == 1 && contained[0].Need != NativeDecisionNeed.None)
                {
                    var target = byNative[contained[0].Id];
                    target.Sources.Add(report.Id);
                    target.Flags.Add(CanonicalFlags.ConfirmsNative);
                    confirmations++;
                    continue;
                }

                var draft = new Draft(report);
                if (contained.Count > 1)
                {
                    draft.Flags.Add(CanonicalFlags.AmbiguousNative);
                    ambiguous++;
                }
                else if (contained.Count == 1)
                {
                    draft.Flags.Add(CanonicalFlags.NativePseudo);
                    draft.NativeConflictId = contained[0].Id;
                }
                else
                {
                    draft.Flags.Add(CanonicalFlags.UnmatchedSyntactic);
                    unmatched++;
                }

                AddOrFold(canonical, draft);
                continue;
            }

            var semantic = new Draft(report);
            if (contained.Any(c => report.Left.Count == 1 && report.Right.Count == 1))
            {
                // Exactly a native pair, reported as something other than syntactic.
                semantic.Flags.Add(CanonicalFlags.KindDisagreesWithNative);
            }

            AddOrFold(canonical, semantic);
        }

        // Related-but-not-identical findings are flagged, never merged.
        var llmDrafts = canonical.Where(d => d.Report.Source == ReportSources.Llm).ToList();
        for (var i = 0; i < llmDrafts.Count; i++)
        {
            for (var j = i + 1; j < llmDrafts.Count; j++)
            {
                var (a, b) = (llmDrafts[i], llmDrafts[j]);
                if (a.Report.Kind != b.Report.Kind)
                {
                    continue;
                }

                var sameEvidence = Same(a.Report.Left, b.Report.Left) && Same(a.Report.Right, b.Report.Right);
                var nested = !sameEvidence && (Nested(a.Report, b.Report) || Nested(b.Report, a.Report));
                if (sameEvidence && a.Report.Type != b.Report.Type)
                {
                    a.Flags.Add(CanonicalFlags.TypeDisagreement);
                    b.Flags.Add(CanonicalFlags.TypeDisagreement);
                }

                if (sameEvidence || nested)
                {
                    a.Flags.Add(CanonicalFlags.NearDuplicate);
                    b.Flags.Add(CanonicalFlags.NearDuplicate);
                }
            }
        }

        var result = canonical.Select(d => new CanonicalFinding(
            d.NativeConflictId is not null && d.Report.Source == ReportSources.Native ? d.Report.Id : "cf-" + Canonical.ShortHash(new[]
            {
                d.Report.Kind, d.Report.Type, string.Join(",", d.Report.Left), string.Join(",", d.Report.Right), string.Join(",", d.Report.Elements)
            }, 12),
            d.Report.Kind, d.Report.Type, d.Report.Left, d.Report.Right, d.Report.Elements,
            d.Sources.OrderBy(s => s, StringComparer.Ordinal).ToList(), d.NativeConflictId,
            d.Flags.OrderBy(f => f, StringComparer.Ordinal).ToList())).ToList();

        return new Canonicalization(raw, result,
            raw.Count - result.Count, confirmations,
            result.Count(f => f.Flags.Contains(CanonicalFlags.KindDisagreesWithNative) || f.Flags.Contains(CanonicalFlags.TypeDisagreement) || f.Flags.Contains(CanonicalFlags.NativePseudo)),
            ambiguous, unmatched, result.Count(f => f.Flags.Contains(CanonicalFlags.NearDuplicate)));
    }

    /// <summary>Folds a report into an identical earlier one (same kind, type, evidence and elements), or adds it.</summary>
    private static void AddOrFold(List<Draft> canonical, Draft draft)
    {
        var twin = canonical.FirstOrDefault(d => d.Report.Source == ReportSources.Llm &&
            d.Report.Kind == draft.Report.Kind && d.Report.Type == draft.Report.Type &&
            Same(d.Report.Left, draft.Report.Left) && Same(d.Report.Right, draft.Report.Right) && Same(d.Report.Elements, draft.Report.Elements));
        if (twin is null)
        {
            canonical.Add(draft);
            return;
        }

        twin.Sources.Add(draft.Report.Id);
        twin.Flags.Add(CanonicalFlags.ExactDuplicate);
        foreach (var flag in draft.Flags)
        {
            twin.Flags.Add(flag);
        }
    }

    private static IReadOnlyList<string> Sorted(IEnumerable<string> ids) => ids.Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal).ToList();

    private static bool Same(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.Count == b.Count && a.SequenceEqual(b, StringComparer.Ordinal);

    private static bool Nested(RawReport inner, RawReport outer) =>
        inner.Left.All(outer.Left.Contains) && inner.Right.All(outer.Right.Contains);

    private sealed class Draft(RawReport report)
    {
        public RawReport Report { get; } = report;
        public List<string> Sources { get; } = new() { report.Id };
        public SortedSet<string> Flags { get; } = new(StringComparer.Ordinal);
        public string? NativeConflictId { get; set; }
    }
}

/// <summary>The canonical view of one run, stored next to the raw scores (which are unchanged).</summary>
/// <param name="Version">Version of the canonicalization rules.</param>
/// <param name="DetectionCombined">Expected conflicts against canonical findings (native + model, each conflict once).</param>
/// <param name="SemanticRaw">Expected semantic conflicts against the raw semantic model reports.</param>
/// <param name="SemanticCanonical">Expected semantic conflicts against canonical semantic findings.</param>
public sealed record CanonicalScore(
    string Version,
    DetectionScore DetectionCombined,
    DetectionScore DetectionCombinedExact,
    DetectionScore SemanticRaw,
    DetectionScore SemanticCanonical,
    LocalizationScore LocalizationCombined,
    int RawReports, int CanonicalFindings, int DuplicateReports, int NativeConfirmations, int Disagreements,
    int AmbiguousReports, int UnmatchedSyntacticReports, int NearDuplicates,
    IReadOnlyList<CanonicalFinding> Findings)
{
    /// <summary>Scores a canonicalization. Runs after analysis and decisions, like every use of the oracle.</summary>
    public static CanonicalScore Of(IReadOnlyList<EvidenceItem> expected, Canonicalization canonical)
    {
        var observed = canonical.Findings.Select(f => f.ToEvidence()).ToList();
        var matches = EvidenceScorer.ScoreWithMatches(expected, observed);
        var semanticExpected = expected.Where(e => e.Kind == "SEMANTIC").ToList();
        var semanticRaw = canonical.Raw.Where(r => r.Source == ReportSources.Llm && r.Kind == "SEMANTIC")
            .Select(r => new EvidenceItem(r.Kind, r.Type, r.Left, r.Right, r.Elements, r.Id)).ToList();
        // A native finding is syntactic by construction, so it can never be credited as a semantic true positive here.
        var semanticCanonical = observed.Where(o => o.Kind == "SEMANTIC").ToList();
        return new CanonicalScore(FindingCanonicalizer.Version,
            matches.Score, EvidenceScorer.Score(expected, observed, exact: true),
            EvidenceScorer.Score(semanticExpected, semanticRaw), EvidenceScorer.Score(semanticExpected, semanticCanonical),
            EvidenceScorer.Localization(expected, observed, matches.Matches),
            canonical.Raw.Count, canonical.Findings.Count, canonical.DuplicateReports, canonical.NativeConfirmations, canonical.Disagreements,
            canonical.AmbiguousReports, canonical.UnmatchedSyntacticReports, canonical.NearDuplicates, canonical.Findings);
    }
}

/// <summary>One run of a stored session, rescored — or the reason why it could not be.</summary>
public sealed record RescoredRun(RunRecord Run, string Status, string? Reason);

/// <summary>
/// Adds the canonical view to run records that were written before it existed. Nothing is
/// guessed: a run is rescored only when its case is available with the stored case hash and
/// oracle hash, because the native conflicts are then recomputed from exactly the same
/// histories and the stored findings are scored against exactly the same oracle. Otherwise the
/// run is reported as unavailable. The stored records are never modified.
/// </summary>
public static class CanonicalRescorer
{
    public const string Rescored = "RESCORED";
    public const string Unavailable = "UNAVAILABLE";

    public static IReadOnlyList<RescoredRun> Rescore(IReadOnlyList<RunRecord> runs, Func<string, CaseDefinition?> findCase)
    {
        var frozenByCase = new Dictionary<string, (CaseDefinition Definition, FrozenMerge Frozen)>(StringComparer.Ordinal);
        var result = new List<RescoredRun>();
        foreach (var run in runs)
        {
            if (run.Execution is ExecutionStatuses.NotRunBudget or ExecutionStatuses.Interrupted || run.Status == "ERROR")
            {
                result.Add(new RescoredRun(run, Unavailable, $"the run did not produce findings ({run.Execution})"));
                continue;
            }

            if (!frozenByCase.TryGetValue(run.CaseId, out var entry))
            {
                var definition = findCase(run.CaseId);
                if (definition is null)
                {
                    result.Add(new RescoredRun(run, Unavailable, "the case is not available here"));
                    continue;
                }

                entry = (definition, CaseRuntime.Materialize(definition.Case).Freeze());
                frozenByCase[run.CaseId] = entry;
            }

            if (run.CaseHashV2 is null || run.CaseHashV2 != entry.Definition.Case.ContentHashV2)
            {
                result.Add(new RescoredRun(run, Unavailable, "the case has changed since the run (case hash differs or was not recorded)"));
                continue;
            }

            if (run.OracleHash != entry.Definition.Oracle.Hash)
            {
                result.Add(new RescoredRun(run, Unavailable, "the oracle has changed since the run (oracle hash differs)"));
                continue;
            }

            var expected = entry.Definition.Oracle.Conflicts.Select(c => c.ToEvidence()).ToList();
            var canonical = CanonicalScore.Of(expected, FindingCanonicalizer.Canonicalize(entry.Frozen.NativeConflicts, run.Findings));
            result.Add(new RescoredRun(run with { Canonical = canonical }, Rescored, null));
        }

        return result;
    }
}

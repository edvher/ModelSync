using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>
/// A1 — canonical conflict identity: what counts as the same conflict when the native detector
/// and the analyst both report, and what must stay apart.
/// </summary>
public class CanonicalFindingTests
{
    /// <summary>Base: e with name and unit. Left and right both set name (native conflict 1) and unit (native conflict 2).</summary>
    private static FrozenMerge TwoNativeConflicts() => MergeFreezer.FromHistories(
        new[] { Op.Create("e"), Op.Set("e", "name", "base"), Op.Set("e", "unit", "base") },
        new[] { Op.Set("e", "name", "left"), Op.Set("e", "unit", "left"), Op.Set("e", "note", "x") },
        new[] { Op.Set("e", "name", "right"), Op.Set("e", "unit", "right"), Op.Set("e", "limit", "5") });

    private static Finding Report(string id, string kind, string[] left, string[] right, string type = "CONTRADICTING_CHANGE", string task = "c-1", string[]? elements = null) =>
        new(id, task, kind, type, left, right, elements ?? new[] { "e" }, "because", left, right);

    private static EvidenceItem Expected(string id, string kind, string[] left, string[] right) => new(kind, "T", left, right, new[] { "e" }, id);

    [Fact]
    public void ANativeConflictTheModelRepeats_IsOneFinding_NotATruePositiveAndAFalseOne()
    {
        var frozen = TwoNativeConflicts();
        Assert.Equal(2, frozen.NativeConflicts.Count);
        var name = frozen.NativeConflicts.Single(c => c.LeftOperationId == "L-0001");

        var canonical = FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, new[] { Report("f-1", "SYNTACTIC", new[] { "L-0001" }, new[] { "R-0001" }) });

        Assert.Equal(3, canonical.Raw.Count);
        Assert.Equal(2, canonical.Findings.Count);
        Assert.Equal(1, canonical.DuplicateReports);
        Assert.Equal(1, canonical.NativeConfirmations);
        var finding = canonical.Findings.Single(f => f.NativeConflictId == name.Id);
        Assert.Equal(name.Id, finding.Id); // the native id stays the id
        Assert.Equal(new[] { name.Id, "f-1" }.OrderBy(x => x, StringComparer.Ordinal), finding.SourceReportIds);
        Assert.Contains(CanonicalFlags.ConfirmsNative, finding.Flags);

        // Raw: the repeat is a false positive. Canonical: it is not. Both are kept.
        var expected = new[] { Expected("t-name", "SYNTACTIC", new[] { "L-0001" }, new[] { "R-0001" }), Expected("t-unit", "SYNTACTIC", new[] { "L-0002" }, new[] { "R-0002" }) };
        var score = CanonicalScore.Of(expected, canonical);
        var raw = EvidenceScorer.Score(expected, canonical.Raw.Select(r => new EvidenceItem(r.Kind, r.Type, r.Left, r.Right, r.Elements, r.Id)).ToList());
        Assert.Equal((2, 1, 0), (raw.Tp, raw.Fp, raw.Fn));
        Assert.Equal((2, 0, 0), (score.DetectionCombined.Tp, score.DetectionCombined.Fp, score.DetectionCombined.Fn));
    }

    [Fact]
    public void TwoConflictsOnTheSameElement_StayTwo()
    {
        var frozen = TwoNativeConflicts();
        var canonical = FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, new[]
        {
            Report("f-1", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }, "UNIT_MISMATCH"),
            Report("f-2", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0001" }, "NAMING")
        });

        Assert.Equal(4, canonical.Findings.Count); // two native, two semantic: same element, same task, overlapping left evidence
        Assert.Equal(0, canonical.DuplicateReports);
        Assert.All(canonical.Findings.Where(f => f.Kind == "SEMANTIC"), f => Assert.Single(f.SourceReportIds));
    }

    [Fact]
    public void ASyntacticReportSpanningTwoNativeConflicts_IdentifiesNeither()
    {
        var frozen = TwoNativeConflicts();
        var canonical = FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, new[]
        {
            Report("f-broad", "SYNTACTIC", new[] { "L-0001", "L-0002" }, new[] { "R-0001", "R-0002" })
        });

        Assert.Equal(3, canonical.Findings.Count);
        Assert.Equal(1, canonical.AmbiguousReports);
        Assert.Equal(0, canonical.NativeConfirmations);
        var broad = canonical.Findings.Single(f => f.SourceReportIds.Contains("f-broad"));
        Assert.Null(broad.NativeConflictId);
        Assert.Contains(CanonicalFlags.AmbiguousNative, broad.Flags);
        Assert.All(canonical.Findings.Where(f => f.NativeConflictId is not null), f => Assert.Single(f.SourceReportIds));
    }

    [Fact]
    public void ASemanticLabelOnANativePair_IsADisagreement_AndEarnsNoSemanticCredit()
    {
        var frozen = TwoNativeConflicts();
        var canonical = FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, new[]
        {
            Report("f-sem", "SEMANTIC", new[] { "L-0001" }, new[] { "R-0001" }, "NAMING")
        });

        Assert.Equal(3, canonical.Findings.Count); // not folded into the native finding
        Assert.Equal(1, canonical.Disagreements);
        Assert.Contains(CanonicalFlags.KindDisagreesWithNative, canonical.Findings.Single(f => f.Kind == "SEMANTIC").Flags);

        // The expected conflict there is syntactic: the semantic report is a false positive, and the
        // native finding is never counted as a semantic true positive.
        var expected = new[] { Expected("t-name", "SYNTACTIC", new[] { "L-0001" }, new[] { "R-0001" }), Expected("t-sem", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }) };
        var score = CanonicalScore.Of(expected, canonical);
        Assert.Equal((0, 1, 1), (score.SemanticCanonical.Tp, score.SemanticCanonical.Fp, score.SemanticCanonical.Fn));
        Assert.Equal(1, score.DetectionCombined.Tp);
    }

    [Fact]
    public void TheSameSemanticConflictFromOverlappingTasks_IsOne_ButOnlyWhenItIsExactlyTheSame()
    {
        var frozen = TwoNativeConflicts();
        var canonical = FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, new[]
        {
            Report("f-a", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }, "UNIT_MISMATCH", task: "c-1"),
            Report("f-b", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }, "UNIT_MISMATCH", task: "c-2"),
            // same evidence, another category: related, not identical
            Report("f-c", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }, "NAMING", task: "c-2"),
            // nested evidence: related, not identical
            Report("f-d", "SEMANTIC", new[] { "L-0003", "L-0002" }, new[] { "R-0003" }, "UNIT_MISMATCH", task: "c-3"),
            // same evidence and category, other elements: related, not identical
            Report("f-e", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }, "UNIT_MISMATCH", task: "c-3", elements: new[] { "e", "other" })
        });

        var semantic = canonical.Findings.Where(f => f.Kind == "SEMANTIC").ToList();
        Assert.Equal(4, semantic.Count);
        var folded = semantic.Single(f => f.SourceReportIds.Count == 2);
        Assert.Equal(new[] { "f-a", "f-b" }, folded.SourceReportIds);
        Assert.Contains(CanonicalFlags.ExactDuplicate, folded.Flags);
        Assert.Equal(1, canonical.DuplicateReports);
        Assert.All(semantic, f => Assert.Contains(CanonicalFlags.NearDuplicate, f.Flags));
        Assert.Contains(CanonicalFlags.TypeDisagreement, semantic.Single(f => f.Type == "NAMING").Flags);
        Assert.Equal(4, canonical.NearDuplicates);

        // The evidence of a canonical finding is never widened by folding.
        Assert.Equal(new[] { "e" }, folded.Elements);
        var expected = new[] { Expected("t", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }) };
        var score = CanonicalScore.Of(expected, canonical);
        Assert.Equal((1, 4, 0), (score.SemanticRaw.Tp, score.SemanticRaw.Fp, score.SemanticRaw.Fn));
        Assert.Equal((1, 3, 0), (score.SemanticCanonical.Tp, score.SemanticCanonical.Fp, score.SemanticCanonical.Fn));
    }

    [Fact]
    public void ASyntacticReportTheDetectorDoesNotKnow_DoesNotDisappear()
    {
        var frozen = TwoNativeConflicts();
        var canonical = FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, new[]
        {
            Report("f-unknown", "SYNTACTIC", new[] { "L-0003" }, new[] { "R-0003" })
        });

        Assert.Equal(3, canonical.Findings.Count);
        Assert.Equal(1, canonical.UnmatchedSyntacticReports);
        var unknown = canonical.Findings.Single(f => f.SourceReportIds.Contains("f-unknown"));
        Assert.Contains(CanonicalFlags.UnmatchedSyntactic, unknown.Flags);
        var score = CanonicalScore.Of(new[] { Expected("t", "SYNTACTIC", new[] { "L-0001" }, new[] { "R-0001" }) }, canonical);
        Assert.Equal(2, score.DetectionCombined.Fp); // the other native conflict and the unknown report
    }

    [Fact]
    public void APseudoNativeConflict_IsNotAFinding_AndAReportOnItIsFlagged()
    {
        // Both sides set the same value: the detector reports a pseudo conflict that needs no resolution.
        var frozen = MergeFreezer.FromHistories(
            new[] { Op.Create("e"), Op.Set("e", "name", "base") },
            new[] { Op.Set("e", "name", "same") },
            new[] { Op.Set("e", "name", "same") });
        Assert.Equal(NativeDecisionNeed.None, Assert.Single(frozen.NativeConflicts).Need);

        Assert.Empty(FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, Array.Empty<Finding>()).Findings);
        var reported = FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, new[] { Report("f-1", "SYNTACTIC", new[] { "L-0001" }, new[] { "R-0001" }) });
        var finding = Assert.Single(reported.Findings);
        Assert.Contains(CanonicalFlags.NativePseudo, finding.Flags);
        Assert.Equal(1, reported.Disagreements);
        Assert.Equal(0, reported.NativeConfirmations);
    }

    [Fact]
    public void Canonicalization_IsDeterministic_AndDoesNotDependOnTheOrderOfReports()
    {
        var frozen = TwoNativeConflicts();
        var reports = new[]
        {
            Report("f-2", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }, "UNIT_MISMATCH"),
            Report("f-1", "SYNTACTIC", new[] { "L-0001" }, new[] { "R-0001" }),
            Report("f-3", "SEMANTIC", new[] { "L-0003" }, new[] { "R-0003" }, "UNIT_MISMATCH", task: "c-2")
        };
        string Render(IEnumerable<Finding> order) => string.Join("|", FindingCanonicalizer.Canonicalize(frozen.NativeConflicts, order.ToList()).Findings
            .Select(f => $"{f.Id}:{string.Join(",", f.SourceReportIds)}:{string.Join(",", f.Flags)}"));

        Assert.Equal(Render(reports), Render(reports.Reverse()));
    }

    [Fact]
    public void AStoredRun_IsRescoredOnlyWhenCaseAndOracleAreTheOnesItWasRunOn()
    {
        var definition = SyntheticCaseLibrary.Find("ov1")!;
        RunRecord Stored(string? caseHash, string? oracleHash, string execution = "COMPLETE") => new()
        {
            RunId = "x/ov1/operation-guided/r1", ExperimentId = "x", CaseId = "ov1", CaseHash = definition.Case.ContentHash,
            CaseHashV2 = caseHash, OracleHash = oracleHash, Family = definition.Case.Family, SourceProvenance = definition.Case.Provenance,
            Factors = definition.Case.Factors, Method = "operation-guided", Repetition = 1, Seed = 42, ConfigHash = "c", ProviderMode = "live",
            Status = "MERGED", Execution = execution
        };
        CaseDefinition? Find(string id) => id == "ov1" ? definition : null;

        var good = Assert.Single(CanonicalRescorer.Rescore(new[] { Stored(definition.Case.ContentHashV2, definition.Oracle.Hash) }, Find));
        Assert.Equal(CanonicalRescorer.Rescored, good.Status);
        Assert.NotNull(good.Run.Canonical);

        Assert.Equal(CanonicalRescorer.Unavailable, Assert.Single(CanonicalRescorer.Rescore(new[] { Stored("another-hash", definition.Oracle.Hash) }, Find)).Status);
        Assert.Equal(CanonicalRescorer.Unavailable, Assert.Single(CanonicalRescorer.Rescore(new[] { Stored(null, definition.Oracle.Hash) }, Find)).Status);
        Assert.Equal(CanonicalRescorer.Unavailable, Assert.Single(CanonicalRescorer.Rescore(new[] { Stored(definition.Case.ContentHashV2, "another-oracle") }, Find)).Status);
        Assert.Equal(CanonicalRescorer.Unavailable, Assert.Single(CanonicalRescorer.Rescore(new[] { Stored(definition.Case.ContentHashV2, definition.Oracle.Hash) }, _ => null)).Status);
        var notRun = Assert.Single(CanonicalRescorer.Rescore(new[] { Stored(definition.Case.ContentHashV2, definition.Oracle.Hash, "NOT_RUN_BUDGET") }, Find));
        Assert.Equal(CanonicalRescorer.Unavailable, notRun.Status);
        Assert.Null(notRun.Run.Canonical);
    }
}

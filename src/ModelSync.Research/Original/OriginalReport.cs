using ModelSync.Research.Evaluation;

namespace ModelSync.Research.Original;

/// <summary>A published response compared with the oracle at element level.</summary>
public sealed record PublishedComparison(
    string CaseId, string Variant, string File, string Sha256, int Reported, int Expected, int Matched,
    IReadOnlyList<string> MissedIds, IReadOnlyDictionary<string, int> Options);

/// <summary>Prompt statistics of the reference arm (sizes and hashes only — never the prompt text).</summary>
public sealed record ReferencePromptStatistics(
    string CaseDirectory, string Variant, int EstimatedInputTokens, int ModelCharacters, int DiffACharacters, int DiffBCharacters,
    string SystemPromptSha256, string UserPromptSha256);

/// <summary>The offline report of the <c>reference-original</c> arm.</summary>
public sealed record ReferenceOriginalReport(
    string Adapter,
    string SourceRevision,
    string Status,
    string Model,
    string Temperature,
    string TopP,
    string Notice,
    IReadOnlyList<ReferencePromptStatistics> Prompts,
    IReadOnlyList<PublishedComparison> Published,
    IReadOnlyList<string> Errors);

/// <summary>One branch in the manifest.</summary>
public sealed record ManifestSide(
    string Side, string Status, int Edits, int ImpliedEdits, int Operations, int Unresolved, int Contradictions,
    IReadOnlyDictionary<string, int> ExcludedByRule, IReadOnlyList<string> OutOfProfile, IReadOnlyList<string> Notes,
    string GraphHash, bool ReplayMatches, int DanglingReferences);

/// <summary>One case in the manifest.</summary>
public sealed record ManifestCase(
    string Id, string SourcePath, string Group, IReadOnlyList<string> Families, string Noise, string Status, string? Error,
    IReadOnlyList<SourceFileHash> Files, string? BaseGraphHash, int BaseNodes, int BaseOperations,
    ManifestSide? Left, ManifestSide? Right, int? NativeMandatory, int? NativeAutomatic, int? NativePseudo,
    string OracleStatus, int ExpectedConflicts, int ExpectedPublishedFamily, int ExpectedArtifactObserved, int PreservationAssertions,
    string? CaseHashV2, string? OracleHash);

/// <summary>
/// The committed description of the original dataset as this adapter sees it: which files, with
/// which hashes, converted how completely, into which case identities. It contains hashes, counts
/// and the adapter's own findings — no content of the source files.
/// </summary>
public sealed record OriginalManifest(
    string Schema, string Repository, string PinnedRevision, string SourceRevision, string License, string Adapter,
    string ReferenceAdapter, int Attempted, int Imported, int RoundTripping, IReadOnlyList<ManifestCase> Cases);

/// <summary>Builds the reports about the original source that need no provider.</summary>
public static class OriginalReport
{
    public const string ManifestSchema = "modelsync-original-manifest/1";

    public static OriginalManifest BuildManifest(OriginalSource source)
    {
        var imports = OriginalCaseLibrary.ImportAll(source);
        static ManifestSide Side(SideImport side) => new(
            side.Side, side.Interpretation.Status, side.Interpretation.Edits.Count, side.Interpretation.Edits.Count(e => e.Implied),
            side.Aliases.Sum(a => a.Count), side.Interpretation.Log.Unresolved.Count, side.Interpretation.Mismatches.Count,
            side.Interpretation.Log.Excluded, side.Interpretation.OutOfProfile, side.Interpretation.Log.Notes,
            side.ExpectedGraphHash, side.Differences.Count == 0, side.DanglingReferences.Count);

        var cases = imports.Select(i => new ManifestCase(
            i.Id, i.SourcePath, i.Group, i.Families, i.NoiseLabel.Length == 0 ? "none" : i.NoiseLabel, i.Status, i.Error, i.Files,
            i.BaseGraphHash, i.BaseNodes, i.Definition?.Case.BaseOperations.Count ?? 0,
            i.Left is null ? null : Side(i.Left), i.Right is null ? null : Side(i.Right),
            i.Native?.Mandatory, i.Native?.Automatic, i.Native?.Pseudo,
            i.OracleStatus,
            i.Definition?.Oracle.Conflicts.Count ?? 0,
            i.Definition?.Oracle.Conflicts.Count(c => c.Origin == OriginalOracles.Published) ?? 0,
            i.Definition?.Oracle.Conflicts.Count(c => c.Origin == OriginalOracles.ArtifactObserved) ?? 0,
            i.Definition?.Oracle.Preserve.Count ?? 0,
            i.Definition?.Case.ContentHashV2, i.Definition?.Oracle.Hash)).ToList();

        return new OriginalManifest(ManifestSchema, OriginalSource.RepositoryUrl, OriginalSource.PinnedRevision, source.Revision ?? "UNKNOWN",
            "UNKNOWN (no licence file at the pinned revision; source files are not redistributed)",
            OriginalCaseLibrary.AdapterVersion, ReferenceOriginal.AdapterVersion,
            imports.Count, imports.Count(i => i.Definition is not null), imports.Count(i => i.RoundTrips), cases);
    }

    /// <summary>The conversion report as Markdown (built from the manifest only).</summary>
    public static string ConversionMarkdown(OriginalManifest m)
    {
        var b = new System.Text.StringBuilder();
        b.AppendLine("# Original cases — conversion report");
        b.AppendLine();
        b.AppendLine($"Generated by `modelsync-research original manifest` from `{m.Repository}` at revision `{m.SourceRevision}` (adapter `{m.Adapter}`).");
        b.AppendLine($"Licence: {m.License}.");
        b.AppendLine();
        b.AppendLine($"Attempted {m.Attempted} · imported {m.Imported} · native replay equals graph reconstruction {m.RoundTripping}/{m.Attempted}.");
        b.AppendLine();
        b.AppendLine("| Case | Source | Status | Base nodes | Edits L/R | Ops L/R | Unresolved | Contradictions | Out-of-profile | Native mandatory / automatic / pseudo | Expected (published + artifact-observed) | Oracle |");
        b.AppendLine("|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|");
        foreach (var c in m.Cases)
        {
            b.AppendLine($"| `{c.Id}` | `{c.SourcePath}` | {c.Status} | {c.BaseNodes} | {c.Left?.Edits}/{c.Right?.Edits} | {c.Left?.Operations}/{c.Right?.Operations} | " +
                         $"{(c.Left?.Unresolved ?? 0) + (c.Right?.Unresolved ?? 0)} | {(c.Left?.Contradictions ?? 0) + (c.Right?.Contradictions ?? 0)} | " +
                         $"{(c.Left?.OutOfProfile.Count ?? 0) + (c.Right?.OutOfProfile.Count ?? 0)} | {c.NativeMandatory} / {c.NativeAutomatic} / {c.NativePseudo} | " +
                         $"{c.ExpectedPublishedFamily} + {c.ExpectedArtifactObserved} | {c.OracleStatus} |");
        }

        b.AppendLine();
        b.AppendLine("## What the projection does not represent");
        b.AppendLine();
        foreach (var c in m.Cases)
        {
            foreach (var side in new[] { c.Left, c.Right })
            {
                foreach (var line in side?.OutOfProfile ?? Array.Empty<string>())
                {
                    b.AppendLine($"- `{c.Id}` {side!.Side}: {line}");
                }
            }
        }

        b.AppendLine();
        b.AppendLine("## Records excluded by rule (all cases, both branches)");
        b.AppendLine();
        b.AppendLine("| Rule | Records |");
        b.AppendLine("|---|---:|");
        foreach (var rule in m.Cases.SelectMany(c => new[] { c.Left, c.Right }).Where(s => s is not null).SelectMany(s => s!.ExcludedByRule)
                     .GroupBy(r => r.Key).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            b.AppendLine($"| {rule.Key} | {rule.Sum(r => r.Value)} |");
        }

        b.AppendLine();
        b.AppendLine("## Attribution notes");
        b.AppendLine();
        foreach (var c in m.Cases)
        {
            foreach (var side in new[] { c.Left, c.Right })
            {
                foreach (var line in side?.Notes ?? Array.Empty<string>())
                {
                    b.AppendLine($"- `{c.Id}` {side!.Side}: {line}");
                }
            }
        }

        b.AppendLine();
        b.AppendLine("## Source files");
        b.AppendLine();
        b.AppendLine("| File | SHA-256 | Bytes |");
        b.AppendLine("|---|---|---:|");
        foreach (var f in m.Cases.SelectMany(c => c.Files))
        {
            b.AppendLine($"| `{f.Path}` | `{f.Sha256}` | {f.Bytes} |");
        }

        return b.ToString();
    }

    public const string ReferenceNotice =
        "reference-original reproduces the published method's input preparation and prompt from the pinned source. " +
        "No provider was called: the arm is NOT_RUN. The published responses are the publication's own outputs " +
        "(model snapshot named above); they are compared with this repository's oracle at element level only, " +
        "are never used as labels, and are never sent to a model. A future run on another model reproduces " +
        "the input and the protocol, not the published result.";

    public static ReferenceOriginalReport BuildReference(OriginalSource source)
    {
        var config = ReferenceOriginal.LoadConfig(source);
        var prompts = new List<ReferencePromptStatistics>();
        var errors = new List<string>();
        var published = new List<PublishedComparison>();
        var imports = OriginalCaseLibrary.ImportAll(source).ToDictionary(i => i.SourcePath, StringComparer.Ordinal);

        foreach (var p in OriginalCaseLibrary.Published)
        {
            foreach (var primed in new[] { true, false })
            {
                try
                {
                    var prompt = ReferenceOriginal.BuildPrompt(source, config, p.Directory, primed);
                    prompts.Add(new ReferencePromptStatistics(p.Directory, prompt.Variant, prompt.EstimatedInputTokens, prompt.ModelCharacters,
                        prompt.DiffACharacters, prompt.DiffBCharacters, prompt.SystemPromptSha256, prompt.UserPromptSha256));
                }
                catch (Exception e) when (e is NotSupportedException or InvalidDataException or IOException or System.Xml.XmlException)
                {
                    errors.Add($"{p.Directory} ({(primed ? "primed" : "plain")}): {e.Message}");
                }
            }

            var oracle = imports[p.Directory].Definition?.Oracle;
            foreach (var response in ReferenceOriginal.ReadPublishedResponses(source, p.Directory))
            {
                var score = oracle is null ? null : ReferenceOriginal.ScoreElements(oracle, response);
                published.Add(new PublishedComparison(
                    OriginalCaseLibrary.CaseId(p.Directory), response.Variant, response.Path, response.Sha256, response.Conflicts.Count,
                    score?.Expected ?? 0, score?.Matched ?? 0, score?.MissedIds ?? Array.Empty<string>(),
                    response.Conflicts.SelectMany(c => c.Options).GroupBy(o => o.Option)
                        .OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal)));
            }
        }

        return new ReferenceOriginalReport(ReferenceOriginal.AdapterVersion, source.Revision ?? "UNKNOWN", "NOT_RUN", config.Model,
            config.Temperature, config.TopP, ReferenceNotice, prompts, published, errors);
    }
}

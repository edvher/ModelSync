using System.Security.Cryptography;
using ModelSync.Core;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Resolution;

namespace ModelSync.Research.Original;

/// <summary>A source file as it was found on disk.</summary>
public sealed record SourceFileHash(string Path, string Sha256, long Bytes);

/// <summary>One branch of an imported case.</summary>
/// <param name="Side">LEFT (diff1, the upstream "diff_a") or RIGHT (diff2, "diff_b").</param>
/// <param name="Interpretation">Edits, exclusions, losses and contradictions.</param>
/// <param name="Aliases">Operation aliases written per edit (same order as <c>Interpretation.Edits</c>).</param>
/// <param name="ExpectedGraphHash">Hash of "base graph + edits" (graph-level reconstruction).</param>
/// <param name="ReplayedGraphHash">Hash of the projection of the replayed native branch.</param>
/// <param name="Differences">Differences between the two; empty when the encoding round-trips.</param>
/// <param name="DanglingReferences">References of the branch-end model that point to no alive element.</param>
public sealed record SideImport(
    string Side,
    InterpretedDiff Interpretation,
    IReadOnlyList<IReadOnlyList<string>> Aliases,
    string ExpectedGraphHash,
    string ReplayedGraphHash,
    IReadOnlyList<string> Differences,
    IReadOnlyList<string> DanglingReferences);

/// <summary>The native conflicts the unchanged ModelSync detector reports for an imported case.</summary>
public sealed record NativeConflictSummary(int Mandatory, int Automatic, int Pseudo, IReadOnlyList<string> Lines);

/// <summary>
/// The result of importing one original case: what was read, how completely,
/// and — when the conversion did not fail — the case itself.
/// </summary>
public sealed record OriginalCaseImport(
    string Id,
    string SourcePath,
    string Group,
    IReadOnlyList<string> Families,
    string NoiseLabel,
    IReadOnlyList<SourceFileHash> Files,
    string Status,
    string? Error,
    string? BaseGraphHash,
    int BaseNodes,
    ImportLog? BaseLog,
    IReadOnlyList<string> BaseDifferences,
    SideImport? Left,
    SideImport? Right,
    NativeConflictSummary? Native,
    string OracleStatus,
    CaseDefinition? Definition)
{
    /// <summary>True when both branches replay to exactly the graph-level reconstruction.</summary>
    public bool RoundTrips => Left is { Differences.Count: 0 } && Right is { Differences.Count: 0 } && BaseDifferences.Count == 0;
}

/// <summary>A located checkout of the original benchmark repository.</summary>
/// <param name="Root">Repository root (contains <c>evaluation_examples</c>).</param>
/// <param name="Revision">The checked-out commit, read from <c>.git</c>; null when it cannot be determined.</param>
public sealed record OriginalSource(string Root, string? Revision)
{
    /// <summary>Environment variable naming a local checkout of the original benchmark repository.</summary>
    public const string EnvironmentVariable = "MODELSYNC_ORIGINAL_CASES";

    public const string RepositoryUrl = "https://github.com/jku-win-se/llm-model-conflict-analysis";

    /// <summary>The commit this adapter was written and verified against.</summary>
    public const string PinnedRevision = "527e9b97ed2788100abd514db879376b75a9ea3d";

    /// <summary>
    /// Locates the checkout: an explicit path, else the environment variable.
    /// Returns null when neither names a directory with the expected layout —
    /// the original files are not redistributed with this repository (the
    /// source has no licence), so their absence is a normal state.
    /// </summary>
    public static OriginalSource? Locate(string? explicitPath = null)
    {
        var path = explicitPath ?? Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var root = System.IO.Path.GetFullPath(path);
        return Directory.Exists(System.IO.Path.Combine(root, "evaluation_examples")) ? new OriginalSource(root, ReadRevision(root)) : null;
    }

    /// <summary>Reads HEAD from the <c>.git</c> directory without running git.</summary>
    public static string? ReadRevision(string root)
    {
        try
        {
            var git = System.IO.Path.Combine(root, ".git");
            var head = File.ReadAllText(System.IO.Path.Combine(git, "HEAD")).Trim();
            if (!head.StartsWith("ref: ", StringComparison.Ordinal))
            {
                return IsSha(head) ? head : null;
            }

            var reference = head[5..].Trim();
            if (reference.Contains("..", StringComparison.Ordinal))
            {
                return null;
            }

            var loose = System.IO.Path.Combine(git, reference.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (File.Exists(loose) && File.ReadAllText(loose).Trim() is var sha && IsSha(sha))
            {
                return sha;
            }

            var packed = System.IO.Path.Combine(git, "packed-refs");
            if (File.Exists(packed))
            {
                foreach (var line in File.ReadLines(packed))
                {
                    var parts = line.Split(' ', 2);
                    if (parts.Length == 2 && parts[1].Trim() == reference && IsSha(parts[0]))
                    {
                        return parts[0];
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static bool IsSha(string text) => text.Length == 40 && text.All(Uri.IsHexDigit);
}

/// <summary>
/// The original MODELS 2025 benchmark cases, imported from a local checkout
/// of the published repository. This library sits next to
/// <see cref="SyntheticCaseLibrary"/> and never replaces or falls back to it:
/// a case that cannot be imported is reported as failed, not filled with its
/// synthetic analogue.
/// </summary>
public static class OriginalCaseLibrary
{
    /// <summary>Version of the adapter (reader, interpretation rules, encoding). Part of every case's identity.</summary>
    public const string AdapterVersion = "ea-xmi-lemontree-v1";

    /// <summary>The ten published cases: (relative directory, group, families, noise label).</summary>
    public static readonly IReadOnlyList<(string Directory, string Group, string[] Families, string Noise)> Published = new[]
    {
        ("conflict_in_model/OV1", "conflict_in_model", new[] { "OV1" }, ""),
        ("conflict_in_model/OV2", "conflict_in_model", new[] { "OV2" }, ""),
        ("conflict_in_model/OV3", "conflict_in_model", new[] { "OV3" }, ""),
        ("conflict_in_model/OV4", "conflict_in_model", new[] { "OV4" }, ""),
        ("conflict_in_model/V1", "conflict_in_model", new[] { "V1" }, ""),
        ("conflict_in_model/V2", "conflict_in_model", new[] { "V2" }, ""),
        ("conflict_in_model_w_noise/OV1-OV3_2ch", "conflict_in_model_w_noise", new[] { "OV1", "OV3" }, "2ch"),
        ("conflict_in_model_w_noise/OV1-OV3_4ch", "conflict_in_model_w_noise", new[] { "OV1", "OV3" }, "4ch"),
        ("conflict_in_model_w_noise/OV1-OV3-OV4-V2_2ch", "conflict_in_model_w_noise", new[] { "OV1", "OV3", "OV4", "V2" }, "2ch"),
        ("conflict_in_model_w_noise/OV1-OV3-OV4-V2_4ch", "conflict_in_model_w_noise", new[] { "OV1", "OV3", "OV4", "V2" }, "4ch")
    };

    /// <summary>The case id used for a published directory, e.g. <c>orig-ov1-ov3-2ch</c>.</summary>
    public static string CaseId(string directory) =>
        "orig-" + directory[(directory.LastIndexOf('/') + 1)..].Replace('_', '-').ToLowerInvariant();

    /// <summary>Imports every published case. Failures are returned, not thrown.</summary>
    public static IReadOnlyList<OriginalCaseImport> ImportAll(OriginalSource source) =>
        Published.Select(p => Import(source, p.Directory, p.Group, p.Families, p.Noise)).ToList();

    /// <summary>The successfully imported cases as benchmark cases (failed ones are absent and stay visible in <see cref="ImportAll"/>).</summary>
    public static IReadOnlyList<CaseDefinition> Cases(OriginalSource source) =>
        ImportAll(source).Where(i => i.Definition is not null).Select(i => i.Definition!).ToList();

    public static OriginalCaseImport Import(OriginalSource source, string directory, string group, IReadOnlyList<string> families, string noise)
    {
        var id = CaseId(directory);
        var files = new List<SourceFileHash>();
        try
        {
            var folder = Path.Combine(source.Root, "evaluation_examples", directory.Replace('/', Path.DirectorySeparatorChar));
            string Input(string name)
            {
                var path = Path.Combine(folder, name);
                files.Add(Hash(path, $"evaluation_examples/{directory}/{name}"));
                return path;
            }

            var (baseGraph, baseLog) = EaXmiReader.Read(Input("base.xml"));
            var leftReport = LemonTreeDiffReader.Read(Input("diff1.xml"));
            var rightReport = LemonTreeDiffReader.Read(Input("diff2.xml"));
            var left = DiffInterpreter.Interpret(baseGraph, leftReport);
            var right = DiffInterpreter.Interpret(baseGraph, rightReport);

            var builder = new CaseBuilder(id, families.Count == 1 ? families[0] : "COMBINED",
                $"Original case {directory}",
                "Reconstructed from the published base model and the two published change reports.",
                CaseProvenance.SourceReconstructed);
            UmlNativeEncoder.EncodeBase(baseGraph, builder.Base);
            var leftAliases = UmlNativeEncoder.EncodeBranch(baseGraph, left.Edits, builder.Left);
            var rightAliases = UmlNativeEncoder.EncodeBranch(baseGraph, right.Edits, builder.Right);

            builder.Factor("dataset", "original")
                .Factor("group", group)
                .Factor("families", string.Join("+", families))
                .Factor("noise", noise.Length == 0 ? "none" : noise)
                .Factor("adapter", AdapterVersion)
                .Factor("sourceRevision", source.Revision ?? "UNKNOWN")
                .Factor("baseSha256", files[0].Sha256)
                .Factor("diff1Sha256", files[1].Sha256)
                .Factor("diff2Sha256", files[2].Sha256)
                .Factor("conversionLeft", left.Status)
                .Factor("conversionRight", right.Status);

            var oracleStatus = OriginalOracles.Author(builder, families, baseGraph, left, leftAliases, right, rightAliases);
            var definition = builder.Build();

            // The reconstruction check: replay the encoded histories on a real service and
            // compare the projection of each branch end with "base graph + edits".
            var runtime = CaseRuntime.Materialize(definition.Case);
            var baseDifferences = UmlGraph.Compare(baseGraph, UmlNativeEncoder.Project(Replay(definition.Case.BaseOperations)));
            var leftSide = Side("LEFT", baseGraph, left, leftAliases, runtime.Service.GetModel(CaseRuntime.LeftWorkspace));
            var rightSide = Side("RIGHT", baseGraph, right, rightAliases, runtime.Service.GetModel(CaseRuntime.RightWorkspace));
            var frozen = runtime.Freeze();

            var status = Worst(left.Status, right.Status);
            if (baseDifferences.Count > 0 || leftSide.Differences.Count > 0 || rightSide.Differences.Count > 0)
            {
                status = ConversionStatus.Failed;
            }

            return new OriginalCaseImport(id, directory, group, families, noise, files, status,
                status == ConversionStatus.Failed ? "the replayed native history does not reproduce the graph-level reconstruction" : null,
                baseGraph.Hash(), baseGraph.Nodes.Count, baseLog, baseDifferences, leftSide, rightSide, Summarize(frozen),
                oracleStatus, status == ConversionStatus.Failed ? null : definition);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Xml.XmlException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            return new OriginalCaseImport(id, directory, group, families, noise, files, ConversionStatus.Failed,
                $"{e.GetType().Name}: {e.Message}", null, 0, null, Array.Empty<string>(), null, null, null, "NOT_AUTHORED", null);
        }
    }

    private static SideImport Side(string side, UmlGraph baseGraph, InterpretedDiff diff, IReadOnlyList<IReadOnlyList<string>> aliases, ModelState replayed)
    {
        var expected = DiffInterpreter.Apply(baseGraph, diff.Edits);
        var actual = UmlNativeEncoder.Project(replayed);
        var dangling = expected.Nodes.Values
            .SelectMany(n => n.Properties.Where(p => p.Value.StartsWith(UmlNode.RefPrefix, StringComparison.Ordinal) &&
                                                     expected.Find(p.Value[UmlNode.RefPrefix.Length..]) is null)
                .Select(p => $"{n.Kind} {n.Id} '{n.Name}'.{p.Key} -> {p.Value[UmlNode.RefPrefix.Length..]}"))
            .Concat(expected.Nodes.Values.Where(n => n.OwnerId is not null && expected.Find(n.OwnerId) is null)
                .Select(n => $"{n.Kind} {n.Id} '{n.Name}' is owned by removed {n.OwnerId}"))
            .ToList();
        return new SideImport(side, diff, aliases, expected.Hash(), actual.Hash(), UmlGraph.Compare(expected, actual), dangling);
    }

    private static ModelState Replay(IEnumerable<Operation> operations)
    {
        var state = new ModelState("replay");
        state.ApplyAll(operations);
        return state;
    }

    private static NativeConflictSummary Summarize(FrozenMerge frozen) => new(
        frozen.NativeConflicts.Count(c => c.Need == NativeDecisionNeed.Mandatory),
        frozen.NativeConflicts.Count(c => c.Need == NativeDecisionNeed.Automatic),
        frozen.NativeConflicts.Count(c => c.Need == NativeDecisionNeed.None),
        frozen.NativeConflicts
            .Select(c => $"{c.Need} {c.NativeType}: {c.LeftOperationId} x {c.RightOperationId} on {string.Join(", ", c.ElementIds)}")
            .ToList());

    private static string Worst(string a, string b)
    {
        static int Rank(string s) => s switch
        {
            ConversionStatus.Converted => 0, ConversionStatus.ConvertedWithLoss => 1, ConversionStatus.Partial => 2, _ => 3
        };
        return Rank(a) >= Rank(b) ? a : b;
    }

    /// <summary>SHA-256 and size of a file, reported under a repository-relative path.</summary>
    public static SourceFileHash Hash(string path, string relative)
    {
        using var stream = File.OpenRead(path);
        return new SourceFileHash(relative, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(), stream.Length);
    }
}

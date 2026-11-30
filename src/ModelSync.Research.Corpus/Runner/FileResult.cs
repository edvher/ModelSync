using ModelSync.Research.Corpus.Mapping;

namespace ModelSync.Research.Corpus.Runner;

/// <summary>The stages every corpus member passes through, in order.</summary>
public static class Stages
{
    public const string Discovered = "discovered";
    public const string XmlParsed = "xml_parsed";
    public const string EcoreLoaded = "ecore_loaded";
    public const string ReferencesResolved = "references_resolved";
    public const string Mapped = "mapped";
    public const string FidelityChecked = "fidelity_checked";
    public const string InstanceConstruction = "instance_construction";
    public const string NativeEditReplay = "native_edit_replay";
    public const string ConstraintsChecked = "constraints_checked";

    public static readonly IReadOnlyList<string> All = new[]
    {
        Discovered, XmlParsed, EcoreLoaded, ReferencesResolved, Mapped, FidelityChecked,
        InstanceConstruction, NativeEditReplay, ConstraintsChecked
    };
}

/// <summary>
/// Status values of a stage. A stage that did not run says so
/// (<see cref="NotRun"/>, <see cref="NotAttempted"/>, <see cref="NotApplicable"/>);
/// nothing is ever converted into a pass.
/// </summary>
public static class StageStatus
{
    public const string Pass = "PASS";

    /// <summary>The stage ran to the end but not everything succeeded (e.g. some references unresolved).</summary>
    public const string Partial = "PARTIAL";

    public const string Failed = "FAILED";
    public const string Timeout = "TIMEOUT";

    /// <summary>An earlier stage failed, so this one was not started.</summary>
    public const string NotRun = "NOT_RUN";

    public const string NotApplicable = "NOT_APPLICABLE";
    public const string NotAttempted = "NOT_ATTEMPTED";
    public const string NotFeasible = "NOT_FEASIBLE";
    public const string Unsupported = "UNSUPPORTED";
}

/// <summary>Outcome, wall time and error of one stage for one file.</summary>
public sealed class StageResult
{
    public string Status { get; set; } = StageStatus.NotRun;
    public double ElapsedMs { get; set; }
    public string? ErrorType { get; set; }
    public string? Detail { get; set; }
}

/// <summary>One line of <c>modelset-errors.jsonl</c>.</summary>
public sealed record ErrorRecord(string Stage, string Category, string Diagnostic, int Count = 1);

/// <summary>A compact per-feature row (see <see cref="FeatureAssessment"/>), kept so the detail CSV survives a resume.</summary>
public sealed class FeatureRow
{
    public string Location { get; set; } = string.Empty;
    public string ElementId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public int Lower { get; set; }
    public int Upper { get; set; }
    public bool Ordered { get; set; }
    public bool Unique { get; set; }
    public string Semantics { get; set; } = string.Empty;
    public string NativeKind { get; set; } = string.Empty;
    public string ValueType { get; set; } = string.Empty;
    public string TypeLabel { get; set; } = string.Empty;
    public string Constructs { get; set; } = string.Empty;
    public string Representation { get; set; } = string.Empty;
    public string Enforcement { get; set; } = string.Empty;
    public string Operations { get; set; } = string.Empty;
}

/// <summary>
/// Everything recorded about one corpus member. It is the unit of resume (one
/// JSON line per file in the checkpoint) and the only input of every report,
/// so a report can never contain a number that is not backed by a per-file row.
/// </summary>
public sealed class FileResult
{
    public string ModelId { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public SortedDictionary<string, StageResult> Stages { get; set; } = new(StringComparer.Ordinal);
    public double TotalMs { get; set; }

    // ---- what the document contains (after ecore_loaded)
    public bool HasXmiRoot { get; set; }
    public int Roots { get; set; }
    public int Objects { get; set; }
    public int LoadErrors { get; set; }
    public int LoadWarnings { get; set; }
    public SortedDictionary<string, int> DiagnosticCodes { get; set; } = new(StringComparer.Ordinal);

    // ---- references (after references_resolved)
    public int ReferencesTotal { get; set; }
    public int ReferencesResolvedLocal { get; set; }
    public int ReferencesResolvedBuiltin { get; set; }
    public int ReferencesResolvedCorpus { get; set; }
    public int ReferencesUnresolved { get; set; }

    // ---- constructs and verdicts
    public SortedDictionary<string, int> Constructs { get; set; } = new(StringComparer.Ordinal);
    public List<FeatureRow> Features { get; set; } = new();
    public int ContainmentDeclaredNonUnique { get; set; }
    public string WorstRepresentation { get; set; } = string.Empty;
    public string WorstRepresentationInProfile { get; set; } = string.Empty;
    public string WorstEnforcement { get; set; } = string.Empty;
    public string WorstOperations { get; set; } = string.Empty;
    public List<string> OutOfProfileConstructs { get; set; } = new();

    /// <summary>EXACT, PARTIAL, UNSUPPORTED, INVALID_CONSTRUCT, UNRESOLVED, ERROR or UNASSESSED — see <c>CoverageRunner.Categorize</c>.</summary>
    public string Category { get; set; } = string.Empty;

    public bool StrictExact { get; set; }
    public bool StrictExactWithEnforcement { get; set; }
    public bool ProfileExact { get; set; }
    public bool ProfileSupported { get; set; }

    // ---- metamodel-as-model import and fidelity
    public int ImportOperations { get; set; }
    public string? ImportStateDigest { get; set; }
    public int FidelityObjects { get; set; }
    public int FidelityAttributes { get; set; }
    public int FidelityReferences { get; set; }
    public int FidelityTargetsConfirmed { get; set; }
    public int FidelityTargetsNotCheckable { get; set; }
    public int FidelityMismatches { get; set; }

    // ---- instance level
    public ExerciseResult? Exercise { get; set; }

    public List<ErrorRecord> Errors { get; set; } = new();

    public StageResult Stage(string name)
    {
        if (!Stages.TryGetValue(name, out var stage))
        {
            stage = new StageResult();
            Stages[name] = stage;
        }

        return stage;
    }

    public int Count(string construct) => Constructs.GetValueOrDefault(construct);
}

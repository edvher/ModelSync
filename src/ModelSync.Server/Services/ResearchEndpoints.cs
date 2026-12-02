using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;

namespace ModelSync.Server.Services;

/// <summary>
/// The JSON API behind the frontend's research views.
///
/// <list type="bullet">
/// <item><c>/api/research/lab</c> runs the full pipeline on a built-in case in
/// an isolated sandbox service and returns every intermediate artifact plus
/// the independent score. It never touches the live server state.</item>
/// <item><c>/api/research/merge/{workspace}</c> is the merge workbench for a
/// live workspace: GET freezes and previews (read-only), POST publishes the
/// decisions a person made — through the same decision gate and the same
/// atomic native transaction an analyst's decisions go through.</item>
/// <item><c>/api/research/benchmark</c> runs the offline mock benchmark.</item>
/// </list>
/// The server only ever uses the mock provider. Live model calls are a CLI
/// feature behind an explicit switch and budget.
/// </summary>
public static class ResearchEndpoints
{
    private static readonly ConcurrentDictionary<string, object> BenchmarkCache = new(StringComparer.Ordinal);

    public static void MapResearch(this WebApplication app)
    {
        app.MapGet("/api/research/cases", () => Results.Json(new
        {
            notice = "All cases are self-authored and synthetic. They are not the published MODELS 2025 artifacts.",
            methods = SelectionMethods.All,
            optimizationMethods = SelectionMethods.V2,
            cases = SyntheticCaseLibrary.All().Select(d => new
            {
                id = d.Case.Id,
                family = d.Case.Family,
                title = d.Case.Title,
                description = d.Case.Description,
                provenance = d.Case.Provenance,
                requirements = d.Case.Requirements,
                baseOperations = d.Case.BaseOperations.Count,
                leftOperations = d.Case.LeftOperations.Count,
                rightOperations = d.Case.RightOperations.Count,
                expectedConflicts = d.Oracle.Conflicts.Count
            })
        }));

        app.MapGet("/api/research/lab", async (string @case, string? method, int? radius, string? analyst, string? decider, bool? hints) =>
        {
            var definition = SyntheticCaseLibrary.Find(@case);
            if (definition is null)
            {
                return Results.NotFound(new { error = $"Unknown case '{@case}'." });
            }

            var chosen = method ?? SelectionMethods.OperationGuided;
            if (!SelectionMethods.Known.Contains(chosen))
            {
                return Results.BadRequest(new { error = $"Unknown method '{chosen}'." });
            }

            var config = new ExperimentConfig
            {
                ExperimentId = "lab",
                Options = new PipelineOptions
                {
                    Selection = new SelectionPolicy { Radius = Math.Clamp(radius ?? 1, 0, 4) },
                    Context = new ContextPolicy { IncludeStaticHints = hints == true }
                }
            };
            var runner = new BenchmarkRunner(() => Mock(analyst, decider));
            var (record, trace, _) = await runner.RunDetailedAsync(definition, chosen, config, 1);

            return Results.Json(new
            {
                notice = ReportWriter.Notice(ProviderModes.Mock),
                @case = new { definition.Case.Id, definition.Case.Family, definition.Case.Title, definition.Case.Description, definition.Case.Provenance, definition.Case.Requirements },
                trace = trace is null ? null : TraceDto(trace),
                // Shown next to the trace for the researcher; it was never visible to selection, analyst or decider.
                oracle = definition.Oracle,
                score = record
            }, Canonical.Json);
        });

        app.MapGet("/api/research/merge/{workspaceId}", (string workspaceId, string? method, int? radius, string? promote, ModelService service) =>
        {
            try
            {
                var session = MergeSession.Open(service, workspaceId, method, radius, promote);
                return Results.Json(session.Describe(), Canonical.Json);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/research/merge/{workspaceId}", (string workspaceId, MergeRequest request, ModelService service) =>
        {
            try
            {
                var session = MergeSession.Open(service, workspaceId, request.Method, request.Radius, string.Join(",", request.Promote ?? new List<string>()));

                // The decisions must have been taken on exactly the heads that are frozen now.
                if (request.ExpectedLeftHead != session.Frozen.Heads.Left || request.ExpectedRightHead != session.Frozen.Heads.Right)
                {
                    return Results.Json(new { status = "STALE", detail = "The workspace or the public branch changed; review the merge again." });
                }

                var decisions = session.Groups
                    .Where(g => request.Decisions is not null && request.Decisions.ContainsKey(g.Id))
                    .Select(g => Reconciler.GateExternalDecision(session.Frozen, g, session.Plans[g.Id], request.Decisions![g.Id], "Decided by a person in the merge workbench."))
                    .ToList();
                var reconciler = new Reconciler(new CallLedger(new MockProvider()));
                var transaction = reconciler.Compose(session.Frozen, session.Groups, decisions);
                var outcome = request.PreviewOnly == true ? null : Reconciler.Apply(service, session.Frozen, transaction);

                return Results.Json(new
                {
                    status = outcome?.Status ?? (transaction.Status == TransactionStatuses.Ready ? "PREVIEW" : transaction.Status),
                    detail = outcome?.Detail,
                    transaction = TransactionDto(transaction),
                    decisions
                }, Canonical.Json);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/research/benchmark", async (string? cases, int? radius, string? analyst, string? decider, int? seed) =>
        {
            var selector = cases ?? "library";
            var key = $"{selector}|{radius ?? 1}|{analyst}|{decider}|{seed ?? 42}";
            if (BenchmarkCache.TryGetValue(key, out var cached))
            {
                return Results.Json(cached, Canonical.Json);
            }

            IReadOnlyList<CaseDefinition> definitions = selector switch
            {
                "generated" => CaseGenerator.Matrix(seed ?? 42),
                "all" => SyntheticCaseLibrary.All().Concat(CaseGenerator.Matrix(seed ?? 42)).ToList(),
                "isolated" => SyntheticCaseLibrary.Isolated(),
                _ => SyntheticCaseLibrary.All()
            };
            var config = new ExperimentConfig
            {
                ExperimentId = $"web-{selector}",
                Seed = seed ?? 42,
                Options = new PipelineOptions { Selection = new SelectionPolicy { Radius = Math.Clamp(radius ?? 1, 0, 4) } }
            };
            var result = await new BenchmarkRunner(() => Mock(analyst, decider)).RunExperimentAsync(config, definitions);
            var payload = new
            {
                summary = ReportWriter.Summarize(result),
                runs = result.Runs.Select(r => new
                {
                    r.RunId, r.CaseId, r.Family, r.SourceProvenance, r.Factors, r.Method, r.Status,
                    r.NativeConflicts, r.CandidateCount, r.SelectedEvidenceUnits, r.TotalEvidenceUnits, r.SelectedElements, r.TotalElements,
                    r.Coverage, r.DetectionCombined, r.DetectionLlm, r.DetectionNative,
                    r.GroupCount, r.MandatoryExpected, r.MandatoryAccepted, r.SemanticGroups, r.SemanticExecuted, r.SemanticAbstained,
                    r.OutcomeChecks, r.PreservationChecked, r.PreservationHeld, r.Converged,
                    r.CallCount, r.EstimatedInputTokensTotal, r.MaxCallEstimatedInputTokens, r.TransactionStatus
                })
            };
            BenchmarkCache[key] = payload;
            return Results.Json(payload, Canonical.Json);
        });
    }

    private static MockProvider Mock(string? analyst, string? decider) => new(
        analyst switch { "none" => MockAnalyst.NoConflict, "insufficient" => MockAnalyst.InsufficientContext, _ => MockAnalyst.FlagEveryCandidate },
        decider switch { "right" => MockDecider.PreferRight, "abstain" => MockDecider.AbstainWhenAllowed, _ => MockDecider.PreferLeft });

    // ------------------------------------------------------------------ DTOs

    /// <summary>Everything the frontend needs to draw a frozen merge and its selection.</summary>
    internal static object FrozenDto(FrozenMerge frozen, SelectionResult selection, IReadOnlyList<ContextTask> tasks, IReadOnlyList<AnalysisOutcome>? analyses)
    {
        var known = frozen.Base.AllElements.Keys.Concat(frozen.Left.AllElements.Keys).Concat(frozen.Right.AllElements.Keys)
            .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
        object Unit(EvidenceUnit unit) => new
        {
            id = unit.Id,
            branch = unit.Branch.ToString().ToUpperInvariant(),
            text = unit.Operation is not null
                ? unit.Operation.Native.ToString()
                : unit.Atom is { } atom
                    ? $"{atom.Kind} {atom.ElementId}{(atom.Property is null ? "" : "." + atom.Property)}{(atom.Key is null ? "" : $"[{atom.Key}]")}: {atom.Old ?? "∅"} → {atom.New ?? "∅"}{(atom.Flags.Count == 0 ? "" : " (" + string.Join(", ", atom.Flags) + ")")}"
                    : $"{unit.Change!.Kind} {unit.Change.ElementId}{(unit.Change.Property is null ? "" : "." + unit.Change.Property)}: {unit.Change.Before ?? "∅"} → {unit.Change.After ?? "∅"}",
            element = unit.Operation?.Native.ElementId ?? unit.Atom?.ElementId ?? unit.Change!.ElementId,
            bundle = unit.Atom?.BundleId,
            footprint = unit.Footprint,
            sourceOperationIds = unit.SourceOperationIds
        };

        string? Name(string id) =>
            (frozen.Left.GetElementIncludingDeleted(id) ?? frozen.Right.GetElementIncludingDeleted(id) ?? frozen.Base.GetElementIncludingDeleted(id))
            ?.GetProperty("name")?.SingleValue?.Content;

        return new
        {
            workspace = frozen.WorkspaceId,
            heads = frozen.Heads,
            method = selection.Method,
            radius = selection.Policy.Radius,
            leftOperations = frozen.LeftOps.Select(o => new { o.Id, text = o.Native.ToString(), o.Provenance }),
            rightOperations = frozen.RightOps.Select(o => new { o.Id, text = o.Native.ToString(), o.Provenance }),
            units = selection.Units.Select(Unit),
            nativeConflicts = frozen.NativeConflicts.Select(c => new
            {
                c.Id, c.NativeType, need = c.Need.ToString().ToUpperInvariant(), c.LeftOperationId, c.RightOperationId,
                key = c.Native.ConflictKey, category = c.Native.Category.ToString(), severity = c.Native.Severity.ToString()
            }),
            nodes = known.Select(id => new
            {
                id,
                name = Name(id),
                type = (frozen.Left.GetElementIncludingDeleted(id) ?? frozen.Right.GetElementIncludingDeleted(id) ?? frozen.Base.GetElementIncludingDeleted(id))?.TypeId,
                inBase = frozen.Base.GetElement(id) is not null,
                inLeft = frozen.Left.GetElement(id) is not null,
                inRight = frozen.Right.GetElement(id) is not null,
                hub = selection.Hubs.Contains(id)
            }),
            edges = selection.Graph.Edges.Where(e => e.Kind != EdgeKind.Type)
                .Select(e => new { e.Source, e.Target, e.Relation, kind = e.Kind.ToString(), e.Snapshots }),
            hubs = selection.Hubs,
            events = selection.Events,
            candidates = selection.Candidates.Select((candidate, index) =>
            {
                var task = tasks[index];
                var analysis = analyses?.FirstOrDefault(a => a.CandidateId == candidate.Id);
                return new
                {
                    candidate.Id, candidate.Left, candidate.Right, candidate.Elements, candidate.Reasons,
                    mandatoryPairs = candidate.MandatoryPairs.Select(p => new[] { p.Left, p.Right }),
                    pairs = candidate.Pairs,
                    task = new
                    {
                        status = task.Status.ToString(), task.EstimatedInputTokens, task.PayloadHash, task.ExternalReferences, task.OmittedElements,
                        payload = JsonNode.Parse(task.PayloadJson)
                    },
                    analysis = analysis is null ? null : new { status = analysis.Status.ToString(), analysis.Detail, analysis.Attempts, analysis.Findings }
                };
            }),
            models = new
            {
                @base = ModelDto.Elements(frozen.Base),
                left = ModelDto.Elements(frozen.Left),
                right = ModelDto.Elements(frozen.Right)
            }
        };
    }

    internal static object GroupsDto(
        IReadOnlyList<DecisionGroup> groups,
        IReadOnlyDictionary<string, IReadOnlyList<ResolutionPlan>> plans,
        IReadOnlyList<DecisionRecord>? decisions) => groups.Select(group => new
    {
        group.Id,
        kind = group.KindLabel,
        mandatory = group.IsMandatory,
        nativeConflicts = group.MandatoryConflicts.Select(c => new { c.Id, c.NativeType, c.LeftOperationId, c.RightOperationId, key = c.Native.ConflictKey }),
        findings = group.Findings,
        group.LeftOperationIds,
        group.RightOperationIds,
        plans = plans[group.Id].Select(p => new
        {
            p.Id, p.Side, status = p.Status.ToString().ToUpperInvariant(), p.Feasible, p.StatusDetail,
            p.ChosenOperationIds, p.RejectedOperationIds, p.PreservedOperationCount, p.Effects, p.PreviewHash
        }),
        decision = decisions?.FirstOrDefault(d => d.GroupId == group.Id)
    });

    internal static object TransactionDto(MergeTransaction transaction) => new
    {
        id = transaction.Id.ToString("N"),
        transaction.Status,
        transaction.GroupOutcomes,
        transaction.Sides,
        operations = transaction.Operations.Select(o => o.ToString()),
        transaction.PreviewLogicalHash,
        transaction.Issues,
        transaction.UnresolvedFindingIds,
        transaction.OperationalFallbackUsed
    };

    private static object TraceDto(PipelineTrace trace) => new
    {
        frozen = FrozenDto(trace.Frozen, trace.Selection, trace.Tasks, trace.Analyses),
        groups = GroupsDto(trace.Groups, trace.Plans, trace.Decisions),
        transaction = TransactionDto(trace.Transaction),
        apply = trace.Apply,
        calls = trace.Calls.Select(c => new
        {
            c.CallId, c.Purpose, c.SubjectId, c.ProviderMode, c.EstimatedInputTokens, c.InputTokens, c.OutputTokens,
            c.Attempt, c.Error, c.PromptHash, c.SchemaName, c.RawResponse
        }),
        timings = trace.PhaseTimingsMs,
        configHash = trace.Options.ConfigHash
    };
}

/// <summary>Body of a merge-workbench publish request.</summary>
public sealed record MergeRequest
{
    public string? Method { get; init; }
    public int? Radius { get; init; }
    /// <summary>Candidate ids a person confirmed as semantic conflicts.</summary>
    public List<string>? Promote { get; init; }
    /// <summary>Group id → LEFT, RIGHT or ABSTAIN.</summary>
    public Dictionary<string, string>? Decisions { get; init; }
    public string? ExpectedLeftHead { get; init; }
    public string? ExpectedRightHead { get; init; }
    public bool? PreviewOnly { get; init; }
}

/// <summary>
/// A read-only view of the pending merge of a live workspace: frozen heads,
/// candidates, decision groups and previewed plans. A person can confirm a
/// candidate as a semantic conflict ("promote"); it then becomes a finding
/// and gets LEFT/RIGHT/ABSTAIN plans like any analyst finding would.
/// </summary>
internal sealed class MergeSession
{
    private MergeSession(FrozenMerge frozen, SelectionResult selection, IReadOnlyList<ContextTask> tasks,
        IReadOnlyList<DecisionGroup> groups, IReadOnlyDictionary<string, IReadOnlyList<ResolutionPlan>> plans, IReadOnlyList<string> promoted)
    {
        Frozen = frozen;
        Selection = selection;
        Tasks = tasks;
        Groups = groups;
        Plans = plans;
        Promoted = promoted;
    }

    public FrozenMerge Frozen { get; }
    public SelectionResult Selection { get; }
    public IReadOnlyList<ContextTask> Tasks { get; }
    public IReadOnlyList<DecisionGroup> Groups { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<ResolutionPlan>> Plans { get; }
    public IReadOnlyList<string> Promoted { get; }

    public static MergeSession Open(ModelService service, string workspaceId, string? method, int? radius, string? promote)
    {
        var chosen = method ?? SelectionMethods.OperationGuided;
        if (SelectionMethods.IsStateBased(chosen) || !SelectionMethods.All.Contains(chosen))
        {
            throw new ArgumentException("The merge workbench uses an operation-based method.");
        }

        var frozen = MergeFreezer.Freeze(service, workspaceId);
        var selection = NativeSelector.Select(frozen, chosen, new SelectionPolicy { Radius = Math.Clamp(radius ?? 1, 0, 4) });
        var tasks = new ContextBuilder(frozen, selection).BuildAll();

        var promoted = (promote ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => selection.Candidates.Any(c => c.Id == id)).ToList();
        var findings = selection.Candidates.Where(c => promoted.Contains(c.Id)).Select(candidate => new Finding(
            "f-" + Canonical.ShortHash(new object[] { candidate.Id, "human" }, 12), candidate.Id, "SEMANTIC", Lexicon.Unknown,
            candidate.Left, candidate.Right, candidate.Elements, "Confirmed as a semantic conflict by a person in the merge workbench.",
            candidate.Left, candidate.Right)).ToList();

        var groups = GroupBuilder.Build(frozen, findings);
        return new MergeSession(frozen, selection, tasks, groups, PlanGenerator.EnumerateAll(frozen, groups), promoted);
    }

    public object Describe() => new
    {
        upToDate = Frozen.RightOps.Count == 0,
        promoted = Promoted,
        frozen = ResearchEndpoints.FrozenDto(Frozen, Selection, Tasks, null),
        groups = ResearchEndpoints.GroupsDto(Groups, Plans, null),
        automaticRepairs = Frozen.NativeConflicts.Count(c => c.Need == NativeDecisionNeed.Automatic)
    };
}

using System.Text.Json.Nodes;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Freezing;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Selection;
using ModelSync.Tests.Research;
using Xunit;

namespace ModelSync.Tests.Optimization;

/// <summary>
/// B2 / D — protocol <c>analysis/2</c>: compact payloads, packs of tasks validated one by one,
/// conflicting evidence kept apart from support and doubt, and the bounded retrieval loop.
/// Every provider here is scripted; nothing in this file says anything about a model's quality.
/// </summary>
public class CompactAnalysisTests
{
    private sealed record Setup(FrozenMerge Frozen, SelectionResult Selection, CompactContextBuilder Builder, IReadOnlyList<ContextTask> Tasks);

    private static Setup Prepare(string caseId, string method, RetrievalPolicy? retrieval = null, ContextPolicy? context = null)
    {
        var frozen = CaseRuntime.Materialize(Lab.Case(caseId).Case).Freeze();
        var selection = NativeSelector.Select(frozen, method);
        var builder = new CompactContextBuilder(frozen, selection, context, retrieval: retrieval);
        return new Setup(frozen, selection, builder, builder.BuildAll());
    }

    private static JsonObject Finding(IEnumerable<string> left, IEnumerable<string> right, IEnumerable<string>? support = null,
        IEnumerable<string>? uncertain = null, IEnumerable<string>? elements = null, string type = "UNKNOWN") => new()
    {
        ["kind"] = "SEMANTIC",
        ["lexiconType"] = type,
        ["conflictingEvidence"] = new JsonObject { ["left"] = Arr(left), ["right"] = Arr(right) },
        ["supportingContext"] = Arr(support ?? Array.Empty<string>()),
        ["uncertainEvidence"] = Arr(uncertain ?? Array.Empty<string>()),
        ["elementIds"] = Arr(elements ?? Array.Empty<string>()),
        ["rationale"] = "scripted"
    };

    private static JsonArray Arr(IEnumerable<string> values) => new(values.Select(v => (JsonNode)v).ToArray());

    private static LlmResponse Answer(params (string TaskId, string Status, JsonObject[] Findings)[] tasks) => LlmResponse.Ok(Canonical.SerializeNode(
        new JsonObject
        {
            ["tasks"] = new JsonArray(tasks.Select(t => (JsonNode)new JsonObject
            {
                ["taskId"] = t.TaskId, ["status"] = t.Status, ["findings"] = new JsonArray(t.Findings.Select(f => (JsonNode)f).ToArray())
            }).ToArray())
        }));

    private static async Task<(IReadOnlyList<AnalysisOutcome> Outcomes, ScriptedProvider Provider, EvidenceAnalyzer Analyzer)> Analyze(
        Setup setup, Func<LlmRequest, LlmResponse> script, string packing = PackingModes.None, RetrievalPolicy? retrieval = null,
        AnalyzerOptions? options = null, LlmBudget? budget = null, RefinementOptions? refinement = null)
    {
        var provider = new ScriptedProvider(script);
        var analyzer = new EvidenceAnalyzer(new CallLedger(provider, budget), Lexicon.Default(), options ?? new AnalyzerOptions(),
            setup.Builder, setup.Selection, retrieval, refinement);
        var outcomes = await analyzer.AnalyzeAsync(setup.Tasks, setup.Builder.PackAll(setup.Tasks, packing, 8));
        return (outcomes, provider, analyzer);
    }

    // ------------------------------------------------------------------ payload

    [Fact]
    public void APayload_IsCanonical_SharesFactsOnce_AndStatesWhatItLeavesOut()
    {
        var setup = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped);
        var again = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped);
        Assert.Equal(setup.Tasks.Select(t => t.PayloadHash), again.Tasks.Select(t => t.PayloadHash));

        var pack = Assert.Single(setup.Builder.PackAll(setup.Tasks, PackingModes.FirstFitDecreasing, 64));
        var payload = JsonNode.Parse(pack.PayloadJson)!.AsObject();
        Assert.Equal("analysis/2", payload["protocol"]!.GetValue<string>());
        Assert.Equal(setup.Tasks.Count, payload["tasks"]!.AsArray().Count);

        // A change or an element that several tasks use is serialized once.
        var changes = payload["left"]!.AsArray().Concat(payload["right"]!.AsArray()).Select(c => c!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(changes.Count, changes.Distinct().Count());
        var elements = payload["elements"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(elements.Count, elements.Distinct().Count());
        Assert.True(TokenEstimator.Estimate(pack.PayloadJson) < setup.Tasks.Sum(t => TokenEstimator.Estimate(t.PayloadJson)));

        Assert.NotNull(payload["omitted"]!["elements"]);
        Assert.NotNull(payload["externalReferences"]!["omitted"]);
        // No oracle, case id, family or path can be in a payload: the builder never receives them.
        Assert.DoesNotContain("truth-", pack.PayloadJson);
        Assert.DoesNotContain("combined-4c-4n", pack.PayloadJson);
    }

    [Fact]
    public void ALargeCollection_IsGivenBySizeAndRelevantMembers_NotInFull()
    {
        var b = new CaseBuilder("wide", "TEST", "wide", "self-authored", CaseProvenance.SyntheticControl);
        b.Base.Package("pkg", "Root");
        b.Base.Class("wide", "Wide", "pkg");
        for (var i = 0; i < 40; i++)
        {
            b.Base.Attribute($"a{i:D2}", $"field{i}", "Integer", "wide");
        }

        b.Left.Set("a03", "name", "renamedLeft");
        b.Right.Set("a03", "type", "String");
        var frozen = MergeFreezer.FromHistories(b.Base.Operations, b.Left.Operations, b.Right.Operations);
        var selection = NativeSelector.Select(frozen, SelectionMethods.OperationGuidedTyped);
        var task = Assert.Single(new CompactContextBuilder(frozen, selection).BuildAll());
        var wide = JsonNode.Parse(task.PayloadJson)!["elements"]!.AsArray().Single(e => e!["id"]!.GetValue<string>() == "wide")!;

        var owned = wide["base"]!["properties"]!["ownedAttributes"]!.AsObject();
        Assert.Equal(40, owned["size"]!.GetValue<int>());
        Assert.Equal(new[] { "ref:a03" }, owned["shown"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(39, owned["omitted"]!.GetValue<int>());
        Assert.Equal("UNCHANGED", wide["left"]!.GetValue<string>());

        // The legacy context of the same selection method family renders all forty members.
        var legacy = Assert.Single(new ContextBuilder(frozen, NativeSelector.Select(frozen, SelectionMethods.OperationGuided)).BuildAll());
        Assert.True(task.EstimatedInputTokens < legacy.EstimatedInputTokens);
    }

    [Fact]
    public void PackingIsFirstFitDecreasing_Deterministic_AndNeverExceedsTheLimit()
    {
        // A limit under which every task fits a request of its own, but not all of them one request.
        var sizes = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped).Tasks.Select(t => t.EstimatedInputTokens - 2048).ToList();
        Assert.True(sizes.Count > 1 && sizes.Sum() > sizes.Max() + 10);
        var context = new ContextPolicy { MaxScopedInputTokens = 2048 + sizes.Max() + 10, ReservedTokens = 2048 };
        var setup = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped, context: context);
        var packs = setup.Builder.PackAll(setup.Tasks, PackingModes.FirstFitDecreasing, 8);
        var again = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped, context: context);

        Assert.Equal(packs.Select(p => p.Id), again.Builder.PackAll(again.Tasks, PackingModes.FirstFitDecreasing, 8).Select(p => p.Id));
        Assert.True(packs.Count > 1);
        Assert.All(packs, p => Assert.True(p.EstimatedInputTokens <= setup.Builder.Limit));

        // Every task that fits is in exactly one pack; a task that does not fit is not packed and keeps CONTEXT_LIMIT.
        var ready = setup.Tasks.Where(t => t.Status == ContextStatus.Ready).Select(t => t.CandidateId).OrderBy(x => x).ToList();
        Assert.Equal(ready, packs.SelectMany(p => p.TaskIds).OrderBy(x => x).ToList());
        Assert.Equal(setup.Tasks.Count(t => t.Status == ContextStatus.Ready), setup.Builder.PackAll(setup.Tasks, PackingModes.None, 8).Count);
    }

    // ------------------------------------------------------------------ evidence

    [Fact]
    public async Task ConflictingEvidence_IsKeptApartFromSupportAndDoubt()
    {
        var setup = Prepare("ov4", SelectionMethods.OperationGuidedCompact);
        var task = Assert.Single(setup.Tasks);
        var view = setup.Selection.Bundles!;
        var volts = view.Of(Branch.Left).First();
        var amperes = view.Of(Branch.Left).Skip(1).First();
        var power = view.Of(Branch.Right).First();
        var name = volts.Effects.Single(e => e.Property == "name");
        var powerName = power.Effects.Single(e => e.Property == "name");

        var (outcomes, _, _) = await Analyze(setup, _ => Answer((task.CandidateId, "ANALYZED", new[]
        {
            Finding(new[] { name.Id }, new[] { powerName.Id }, support: new[] { "device", volts.Effects[0].Id }, uncertain: new[] { amperes.Id },
                elements: new[] { "device" }, type: "EQUIVALENT_DOMAIN_KNOWLEDGE")
        })));

        var finding = Assert.Single(Assert.Single(outcomes).Findings);
        Assert.Equal(AnalysisStatus.Analyzed, outcomes[0].Status);
        // Only what was cited as conflicting is evidence — one operation per side, not the bundles.
        Assert.Equal(name.SourceOperationIds, finding.LeftOperationIds);
        Assert.Equal(powerName.SourceOperationIds, finding.RightOperationIds);
        Assert.False(finding.WholeBundleCited);
        Assert.Equal(new[] { "device", volts.Effects[0].Id }, finding.SupportingIds);
        Assert.Equal(new[] { amperes.Id }, finding.UncertainIds);
        Assert.Equal(amperes.SourceOperationIds, finding.UncertainOperationIds);
        Assert.Equal("analysis/2", finding.Protocol);
    }

    [Fact]
    public async Task ACitedBundle_StandsForAllItsEffects_AndIsMarkedAsNotPinpointed()
    {
        var setup = Prepare("ov4", SelectionMethods.OperationGuidedCompact);
        var task = Assert.Single(setup.Tasks);
        var volts = setup.Selection.Bundles!.Of(Branch.Left).First();
        var power = setup.Selection.Bundles!.Of(Branch.Right).First();

        var (outcomes, _, _) = await Analyze(setup, _ => Answer((task.CandidateId, "ANALYZED", new[] { Finding(new[] { volts.Id }, new[] { power.Id }) })));
        var finding = Assert.Single(outcomes[0].Findings);
        Assert.True(finding.WholeBundleCited);
        Assert.Equal(volts.SourceOperationIds, finding.LeftOperationIds);
        Assert.Equal(power.SourceOperationIds, finding.RightOperationIds);
    }

    [Fact]
    public async Task InvalidEvidence_FailsClosed_AndIsNeverNoConflict()
    {
        var setup = Prepare("ov4", SelectionMethods.OperationGuidedCompact);
        var task = Assert.Single(setup.Tasks);
        var left = setup.Selection.Bundles!.Of(Branch.Left).First().Effects[0].Id;
        var right = setup.Selection.Bundles!.Of(Branch.Right).First().Effects[0].Id;
        var options = new AnalyzerOptions(MaxRetries: 0);

        async Task<AnalysisOutcome> One(JsonObject finding) =>
            (await Analyze(setup, _ => Answer((task.CandidateId, "ANALYZED", new[] { finding })), options: options)).Outcomes.Single();

        var invented = await One(Finding(new[] { "LB99.1" }, new[] { right }));
        Assert.Equal(AnalysisStatus.InvalidEvidence, invented.Status);
        Assert.Contains("LB99.1", invented.Detail);

        var wrongBranch = await One(Finding(new[] { right }, new[] { left }));
        Assert.Equal(AnalysisStatus.InvalidEvidence, wrongBranch.Status);
        Assert.Contains("wrong branch", wrongBranch.Detail);

        var oneSided = await One(Finding(new[] { left }, Array.Empty<string>()));
        Assert.Equal(AnalysisStatus.InvalidEvidence, oneSided.Status);

        var unknownSupport = await One(Finding(new[] { left }, new[] { right }, support: new[] { "no-such-element" }));
        Assert.Equal(AnalysisStatus.InvalidEvidence, unknownSupport.Status);

        var unknownType = await One(Finding(new[] { left }, new[] { right }, type: "MADE_UP_CATEGORY"));
        Assert.Equal(AnalysisStatus.InvalidEvidence, unknownType.Status);

        Assert.All(new[] { invented, wrongBranch, oneSided, unknownSupport, unknownType }, o =>
        {
            Assert.False(o.IsNoConflict);
            Assert.Empty(o.Findings);
        });

        var malformed = (await Analyze(setup, _ => LlmResponse.Ok("{ not json"), options: options)).Outcomes.Single();
        Assert.Equal(AnalysisStatus.InvalidResponse, malformed.Status);
        var offSchema = (await Analyze(setup, _ => LlmResponse.Ok("{\"tasks\":[{\"taskId\":\"x\"}]}"), options: options)).Outcomes.Single();
        Assert.Equal(AnalysisStatus.InvalidResponse, offSchema.Status);
    }

    // ------------------------------------------------------------------ packs

    [Fact]
    public async Task OnePack_WithSeveralConflicts_ReturnsSeparateFindings_ValidatedPerTask()
    {
        var setup = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped);
        Assert.True(setup.Tasks.Count >= 3);
        var view = setup.Selection.Bundles!;

        JsonObject FlagAll(JsonNode task) => Finding(
            task["left"]!.AsArray().SelectMany(id => view.Bundle(id!.GetValue<string>())!.Effects.Select(e => e.Id)),
            task["right"]!.AsArray().SelectMany(id => view.Bundle(id!.GetValue<string>())!.Effects.Select(e => e.Id)));

        var (outcomes, provider, _) = await Analyze(setup, request =>
        {
            var tasks = JsonNode.Parse(request.DataMessages[^1])!["tasks"]!.AsArray();
            // The second task cites evidence of the first one: allowed there, not here.
            var foreign = tasks[0]!["left"]!.AsArray()[0]!.GetValue<string>();
            return Answer(tasks.Select((t, i) => (t!["taskId"]!.GetValue<string>(), "ANALYZED",
                tasks.Count > 1 && i == 1
                    ? new[] { Finding(new[] { view.Bundle(foreign)!.Effects[0].Id }, new[] { view.Bundle(t["right"]!.AsArray()[0]!.GetValue<string>())!.Effects[0].Id }) }
                    : new[] { FlagAll(t) })).ToArray());
        }, packing: PackingModes.FirstFitDecreasing, options: new AnalyzerOptions(MaxRetries: 0));

        Assert.Equal(setup.Tasks.Count, outcomes.Count);
        Assert.Single(provider.Requests); // one request for all tasks
        var packed = JsonNode.Parse(provider.Requests[0].DataMessages[^1])!["tasks"]!.AsArray().Select(t => t!["taskId"]!.GetValue<string>()).ToList();
        var failed = outcomes.Single(o => o.CandidateId == packed[1]);
        var foreignLeft = setup.Tasks.Single(t => t.CandidateId == packed[0]).LeftEvidenceIds;
        if (!setup.Tasks.Single(t => t.CandidateId == packed[1]).LeftEvidenceIds.Intersect(foreignLeft).Any())
        {
            Assert.Equal(AnalysisStatus.InvalidEvidence, failed.Status);
        }

        // The other tasks are unaffected by the invalid one.
        Assert.All(outcomes.Where(o => o.CandidateId != packed[1]), o => Assert.Equal(AnalysisStatus.Analyzed, o.Status));
        Assert.True(outcomes.Sum(o => o.Findings.Count) >= 2);
        Assert.All(outcomes, o => Assert.Equal(setup.Builder.PackAll(setup.Tasks, PackingModes.FirstFitDecreasing, 8)[0].Id, o.PackId));
    }

    [Fact]
    public async Task ATaskThePackDoesNotAnswer_IsAskedAgainAlone_AndOtherwiseStaysUnanswered()
    {
        var setup = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped);
        var skipped = setup.Tasks[0].CandidateId;

        // First: the pack omits one task; the retry answers it.
        var (outcomes, provider, _) = await Analyze(setup, request =>
        {
            var tasks = JsonNode.Parse(request.DataMessages[^1])!["tasks"]!.AsArray().Select(t => t!["taskId"]!.GetValue<string>()).ToList();
            return Answer(tasks.Where(id => tasks.Count == 1 || id != skipped).Select(id => (id, "ANALYZED", Array.Empty<JsonObject>())).ToArray());
        }, packing: PackingModes.FirstFitDecreasing);
        Assert.All(outcomes, o => Assert.Equal(AnalysisStatus.Analyzed, o.Status));
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(2, outcomes.Single(o => o.CandidateId == skipped).Attempts);

        // Second: it is never answered. It must not become "no conflict".
        var (unanswered, never, _) = await Analyze(setup, request =>
        {
            var tasks = JsonNode.Parse(request.DataMessages[^1])!["tasks"]!.AsArray().Select(t => t!["taskId"]!.GetValue<string>()).ToList();
            return Answer(tasks.Where(id => id != skipped).Select(id => (id, "ANALYZED", Array.Empty<JsonObject>())).ToArray());
        }, packing: PackingModes.FirstFitDecreasing, options: new AnalyzerOptions(MaxRetries: 2));
        var missing = unanswered.Single(o => o.CandidateId == skipped);
        Assert.Equal(AnalysisStatus.InvalidResponse, missing.Status);
        Assert.False(missing.IsNoConflict);
        Assert.Equal(3, never.Requests.Count); // the pack, then two bounded retries of the one task
    }

    [Fact]
    public async Task OverlappingTasks_ReportingTheSameEvidence_KeepTheFirstReport()
    {
        var setup = Prepare("ov4", SelectionMethods.OperationGuidedCompact);
        var task = Assert.Single(setup.Tasks);
        var left = setup.Selection.Bundles!.Of(Branch.Left).First().Effects[0].Id;
        var right = setup.Selection.Bundles!.Of(Branch.Right).First().Effects[0].Id;
        var (outcomes, _, analyzer) = await Analyze(setup, _ => Answer((task.CandidateId, "ANALYZED",
            new[] { Finding(new[] { left }, new[] { right }), Finding(new[] { left }, new[] { right }) })));

        Assert.Single(outcomes[0].Findings);
        Assert.Equal(1, analyzer.DuplicateFindings);
    }

    [Fact]
    public async Task BudgetExhaustion_IsItsOwnStatus_ForEveryTaskOfThePack()
    {
        var setup = Prepare("combined-4c-4n", SelectionMethods.OperationGuidedTyped);
        var (outcomes, provider, _) = await Analyze(setup, _ => throw new InvalidOperationException("must not be called"),
            packing: PackingModes.FirstFitDecreasing, budget: new LlmBudget(MaxCalls: 0));
        Assert.Empty(provider.Requests);
        Assert.All(outcomes, o => Assert.Equal(AnalysisStatus.BudgetExhausted, o.Status));
    }

    // ------------------------------------------------------------------ retrieval

    private static LlmResponse NeedContext(string taskId, JsonObject request) => LlmResponse.Ok(Canonical.SerializeNode(new JsonObject
    {
        ["tasks"] = new JsonArray(new JsonObject
        {
            ["taskId"] = taskId, ["status"] = "NEED_CONTEXT", ["findings"] = new JsonArray(), ["contextRequest"] = request
        })
    }));

    [Fact]
    public async Task TheRetrievalLoop_ServesPinnedContext_AndTheSameScriptGivesTheSameTranscript()
    {
        var policy = new RetrievalPolicy();
        async Task<(AnalysisOutcome Outcome, ScriptedProvider Provider, ContextTask Final)> Run()
        {
            var setup = Prepare("ov4", SelectionMethods.OperationGuidedAdaptive, policy);
            var task = setup.Tasks[0];
            var bundle = setup.Selection.PresentedIds(setup.Selection.Candidates.Single(c => c.Id == task.CandidateId), Branch.Left)[0];
            // An element the first round cannot have brought: not in the task, not a neighbour of "device".
            var nearDevice = setup.Selection.Graph.Edges.Where(e => e.Source == "device" || e.Target == "device")
                .SelectMany(e => new[] { e.Source, e.Target }).ToHashSet();
            var far = setup.Frozen.Base.AllElements.Keys.OrderBy(k => k, StringComparer.Ordinal)
                .First(k => !task.ElementIds.Contains(k) && !nearDevice.Contains(k));
            var turn = 0;
            var (outcomes, provider, analyzer) = await Analyze(setup, request =>
            {
                var payload = JsonNode.Parse(request.DataMessages[^1])!;
                var id = payload["tasks"]![0]!["taskId"]!.GetValue<string>();
                if (id != task.CandidateId)
                {
                    return Answer((id, "ANALYZED", Array.Empty<JsonObject>()));
                }

                turn++;
                return turn switch
                {
                    1 => NeedContext(id, new JsonObject { ["neighborsOf"] = Arr(new[] { "device" }), ["historyOf"] = Arr(new[] { bundle }) }),
                    2 => NeedContext(id, new JsonObject { ["elements"] = Arr(new[] { far, "no-such-element" }) }),
                    _ => Answer((id, "ANALYZED", Array.Empty<JsonObject>()))
                };
            }, retrieval: policy);
            return (outcomes.Single(o => o.CandidateId == task.CandidateId), provider, analyzer.FinalTasks.Single(t => t.CandidateId == task.CandidateId));
        }

        var (outcome, provider, final) = await Run();
        Assert.Equal(AnalysisStatus.Analyzed, outcome.Status);
        Assert.Equal(3, outcome.Turns);
        Assert.Equal(2, outcome.Retrieval!.Count);
        Assert.True(outcome.Retrieval[0].NewFacts);
        Assert.NotEmpty(outcome.Retrieval[0].Elements);
        Assert.Single(outcome.Retrieval[0].History);
        var requested = Assert.Single(outcome.Retrieval[1].Elements);
        Assert.Equal(new[] { "no-such-element" }, outcome.Retrieval[1].Rejected);

        // The follow-up turns are their own phase, and the final task defines what was retrieved.
        Assert.Contains(provider.Requests, r => r.Purpose == LlmPurposes.Retrieval);
        Assert.Contains(requested, final.ElementIds);
        var last = JsonNode.Parse(provider.Requests.Last(r => r.Purpose == LlmPurposes.Retrieval).DataMessages[^1])!;
        Assert.Equal(2, last["retrieved"]!["rounds"]!.GetValue<int>());
        Assert.Contains("no-such-element", last["retrieved"]!["rejected"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(0, last["retrieval"]!["roundsLeft"]!.GetValue<int>());

        var (second, provider2, _) = await Run();
        Assert.Equal(provider.Requests.Select(r => r.RequestHash), provider2.Requests.Select(r => r.RequestHash));
        Assert.Equal(outcome.Retrieval.Select(r => string.Join(",", r.Elements)), second.Retrieval!.Select(r => string.Join(",", r.Elements)));
    }

    [Theory]
    [InlineData("repeat")]
    [InlineData("nothing-new")]
    [InlineData("endless")]
    public async Task TheRetrievalLoop_IsBounded_AndEndsAsInsufficientContext(string behaviour)
    {
        var policy = new RetrievalPolicy(MaxRounds: 2, MaxTurns: 4);
        var setup = Prepare("ov4", SelectionMethods.OperationGuidedAdaptive, policy);
        var task = setup.Tasks[0];
        var round = 0;
        var (outcomes, provider, _) = await Analyze(setup, request =>
        {
            var id = JsonNode.Parse(request.DataMessages[^1])!["tasks"]![0]!["taskId"]!.GetValue<string>();
            if (id != task.CandidateId)
            {
                return Answer((id, "ANALYZED", Array.Empty<JsonObject>()));
            }

            round++;
            return behaviour switch
            {
                "repeat" => NeedContext(id, new JsonObject { ["neighborsOf"] = Arr(new[] { "device" }) }),
                "nothing-new" => NeedContext(id, new JsonObject { ["elements"] = Arr(new[] { "does-not-exist" }) }),
                _ => NeedContext(id, new JsonObject { ["search"] = $"window {round}", ["neighborsOf"] = Arr(new[] { round == 1 ? "device" : round == 2 ? "motor" : "switch" }) })
            };
        }, retrieval: policy);

        var outcome = outcomes.Single(o => o.CandidateId == task.CandidateId);
        Assert.Equal(AnalysisStatus.InsufficientContext, outcome.Status);
        Assert.False(outcome.IsNoConflict);
        Assert.Empty(outcome.Findings);
        Assert.StartsWith("Retrieval stopped", outcome.Detail);
        Assert.True(provider.Requests.Count(r => JsonNode.Parse(r.DataMessages[^1])!["tasks"]![0]!["taskId"]!.GetValue<string>() == task.CandidateId) <= policy.MaxTurns);
        if (behaviour == "nothing-new")
        {
            Assert.Contains("does-not-exist", outcome.Detail);
        }
    }

    [Fact]
    public async Task OutsideTheAdaptiveArm_NeedContext_IsInsufficientContext_AndNothingIsRetrieved()
    {
        var setup = Prepare("ov4", SelectionMethods.OperationGuidedTyped);
        var (outcomes, provider, _) = await Analyze(setup, request =>
            NeedContext(JsonNode.Parse(request.DataMessages[^1])!["tasks"]![0]!["taskId"]!.GetValue<string>(),
                new JsonObject { ["neighborsOf"] = Arr(new[] { "device" }) }));

        Assert.All(outcomes, o => Assert.Equal(AnalysisStatus.InsufficientContext, o.Status));
        Assert.Equal(setup.Tasks.Count, provider.Requests.Count);
        Assert.DoesNotContain("\"retrieval\"", provider.Requests[0].DataMessages[^1]);
    }

    // ------------------------------------------------------------------ refinement

    [Fact]
    public async Task Refinement_NarrowsOnlyWithinWhatWasCited_AndKeepsTheFirstPass()
    {
        var setup = Prepare("ov4", SelectionMethods.OperationGuidedCompact);
        var task = Assert.Single(setup.Tasks);
        var volts = setup.Selection.Bundles!.Of(Branch.Left).First();
        var power = setup.Selection.Bundles!.Of(Branch.Right).First();
        var refinement = new RefinementOptions(Enabled: true);

        JsonObject Refined(JsonNode payload, IEnumerable<string> left, IEnumerable<string> right, bool narrowed = true) => new()
        {
            ["findingId"] = payload["findingId"]!.GetValue<string>(), ["narrowed"] = narrowed,
            ["conflictingEvidence"] = new JsonObject { ["left"] = Arr(left), ["right"] = Arr(right) },
            ["supportingContext"] = Arr(Array.Empty<string>()), ["uncertainEvidence"] = Arr(Array.Empty<string>())
        };

        async Task<Finding> Run(Func<JsonNode, JsonObject> refine)
        {
            var (outcomes, _, _) = await Analyze(setup, request => request.Purpose == LlmPurposes.Refinement
                ? LlmResponse.Ok(Canonical.SerializeNode(refine(JsonNode.Parse(request.DataMessages[^1])!)))
                : Answer((task.CandidateId, "ANALYZED", new[] { Finding(new[] { volts.Id }, new[] { power.Id }) })), refinement: refinement);
            return Assert.Single(outcomes[0].Findings);
        }

        var narrowed = await Run(p => Refined(p, new[] { volts.Effects[1].Id }, new[] { power.Effects[1].Id }));
        Assert.Equal("NARROWED", narrowed.Refinement!.Status);
        Assert.Equal(volts.Effects[1].SourceOperationIds, narrowed.LeftOperationIds);
        Assert.Equal(volts.SourceOperationIds, narrowed.Refinement.FirstPassLeftOperationIds);
        Assert.False(narrowed.WholeBundleCited);

        // Evidence that was never cited cannot be introduced by a refinement: the finding stays as it was.
        var other = setup.Selection.Bundles!.Of(Branch.Left).Skip(1).First();
        var widened = await Run(p => Refined(p, new[] { other.Effects[0].Id }, new[] { power.Effects[1].Id }));
        Assert.Equal("FAILED", widened.Refinement!.Status);
        Assert.Equal(volts.SourceOperationIds, widened.LeftOperationIds);

        var unchanged = await Run(p => Refined(p, volts.Effects.Select(e => e.Id), power.Effects.Select(e => e.Id), narrowed: false));
        Assert.Equal("UNCHANGED", unchanged.Refinement!.Status);
        Assert.Equal(volts.SourceOperationIds, unchanged.LeftOperationIds);
    }

    // ------------------------------------------------------------------ end to end, mechanics only

    [Theory]
    [MemberData(nameof(V2Arms))]
    public async Task EveryOptimizationArm_RunsEndToEnd_OnTheMock_WithoutMandatoryAbstention(string method)
    {
        foreach (var caseId in new[] { "ov1", "ov4", "combined-4c-4n", "neg-disjoint" })
        {
            var (runtime, trace) = await Lab.Run(caseId, method, decider: MockDecider.AbstainWhenAllowed);
            Assert.Equal(trace.Selection.Candidates.Count, trace.Tasks.Count);
            Assert.Equal(trace.Tasks.Count, trace.Analyses.Count);
            Assert.All(trace.Calls.Where(c => c.Purpose == LlmPurposes.Analysis), c => Assert.Equal(ResearchContracts.AnalysisSchemaV2, c.SchemaName));
            Assert.True(trace.Apply!.Published || trace.Apply.Status == "UP_TO_DATE", $"{caseId} {method}: {trace.Apply.Status}");
            // Mandatory groups are decided LEFT or RIGHT, whatever the arm.
            foreach (var group in trace.Groups.Where(g => g.IsMandatory))
            {
                Assert.Contains(trace.Decisions.Single(d => d.GroupId == group.Id).Decision, new[] { "LEFT", "RIGHT" });
            }

            Assert.Single(runtime.Synchronize().Logical.Values.Distinct());
        }
    }

    public static IEnumerable<object[]> V2Arms() => SelectionMethods.V2.Select(m => new object[] { m });

    [Fact]
    public void AnOptimizationSetting_EntersTheIdentityOfAnOptimizationArmOnly()
    {
        var legacy = new PipelineOptions { Method = SelectionMethods.OperationGuided };
        var changed = legacy with { Optimization = new OptimizationOptions { Packing = PackingModes.None, MaxTasksPerPack = 3 } };
        Assert.Equal(legacy.ConfigHash, changed.ConfigHash);

        var typed = new PipelineOptions { Method = SelectionMethods.OperationGuidedTyped };
        Assert.NotEqual(typed.ConfigHash, (typed with { Optimization = new OptimizationOptions { Packing = PackingModes.None } }).ConfigHash);
        Assert.NotEqual(typed.ConfigHash, (typed with { Optimization = new OptimizationOptions { Hybrid = new HybridPolicy { TopKPerUnit = 2 } } }).ConfigHash);
        // A setting that does not apply to the arm does not change its identity.
        Assert.Equal(typed.ConfigHash, (typed with { Optimization = new OptimizationOptions { Retrieval = new RetrievalPolicy(MaxRounds: 1) } }).ConfigHash);
    }
}

using System.Text.Json.Nodes;
using ModelSync.Core;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Selection;

namespace ModelSync.Tests.Research;

/// <summary>Shared helpers for the research-extension tests.</summary>
internal static class Lab
{
    public static CaseDefinition Case(string id) =>
        SyntheticCaseLibrary.Find(id) ?? throw new InvalidOperationException($"Unknown case {id}.");

    /// <summary>Materializes a case on a fresh native service and runs the pipeline on it.</summary>
    public static async Task<(CaseRuntime Runtime, PipelineTrace Trace)> Run(
        string caseId,
        string method = SelectionMethods.OperationGuided,
        MockAnalyst analyst = MockAnalyst.FlagEveryCandidate,
        MockDecider decider = MockDecider.PreferLeft,
        ILlmProvider? provider = null,
        Func<PipelineOptions, PipelineOptions>? configure = null)
    {
        var definition = Case(caseId);
        var runtime = CaseRuntime.Materialize(definition.Case);
        var options = new PipelineOptions
        {
            Method = method,
            Context = new ContextPolicy { Requirements = definition.Case.Requirements }
        };
        options = configure?.Invoke(options) ?? options;
        var trace = await new ResearchPipeline(provider ?? new MockProvider(analyst, decider))
            .RunAsync(runtime.Service, CaseRuntime.LeftWorkspace, options, ModelSync.Research.Freezing.Provenance.Generated);
        return (runtime, trace);
    }

    public static ModelState LeftModel(CaseRuntime runtime) => runtime.Service.GetModel(CaseRuntime.LeftWorkspace);

    public static bool Alive(ModelState model, string id) => model.GetElement(id) is not null;

    public static string? Single(ModelState model, string id, string property) =>
        model.GetElement(id)?.GetProperty(property)?.SingleValue?.Content;

    public static bool Owns(ModelState model, string owner, string property, string child) =>
        model.GetElement(owner)?.GetProperty(property)?.ContainsSetValue(PropertyValue.Reference(child)) ?? false;

    public static IReadOnlyList<string> List(ModelState model, string id, string property) =>
        model.GetElement(id)?.GetProperty(property)?.ListItems.Select(i => i.Value.Content).ToList() ?? new List<string>();

    /// <summary>The ids of every head, to assert that a blocked run changed nothing.</summary>
    public static string Heads(CaseRuntime runtime) => string.Join("|",
        new[] { ModelService.PublicWorkspaceId, CaseRuntime.LeftWorkspace, CaseRuntime.RightWorkspace }
            .Select(w => runtime.Service.Tree.Head(w).ToString("N")));
}

/// <summary>
/// A provider whose detection answers come from the mock analyst and whose
/// decisions come from a test-supplied function over the decision payload.
/// It records every request so tests can inspect exactly what a model would see.
/// </summary>
internal sealed class HybridProvider : ILlmProvider
{
    private readonly MockProvider _analyst;
    private readonly Func<JsonObject, LlmResponse> _decide;

    public HybridProvider(Func<JsonObject, LlmResponse> decide, MockAnalyst analyst = MockAnalyst.FlagEveryCandidate)
    {
        _decide = decide;
        _analyst = new MockProvider(analyst);
    }

    public string Mode => ProviderModes.Mock;
    public string? Model => null;
    public List<LlmRequest> Requests { get; } = new();

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return request.Purpose is LlmPurposes.Analysis or LlmPurposes.Retrieval or LlmPurposes.Discovery or LlmPurposes.Refinement
            ? _analyst.CompleteAsync(request, cancellationToken)
            : Task.FromResult(_decide(JsonNode.Parse(request.DataMessages[^1])!.AsObject()));
    }

    /// <summary>A well-formed decision for the group in <paramref name="payload"/>.</summary>
    public static JsonObject Decision(JsonObject payload, string decision, string? planId) => new()
    {
        ["groupId"] = payload["groupId"]!.GetValue<string>(),
        ["expectedHeads"] = payload["expectedHeads"]!.DeepClone(),
        ["decision"] = decision,
        ["planId"] = planId,
        ["rationale"] = "scripted"
    };

    public static string PlanId(JsonObject payload, string side) => payload["plans"]!.AsArray()
        .First(p => p!["side"]!.GetValue<string>() == side)!["id"]!.GetValue<string>();

    public static LlmResponse Ok(JsonNode node) => LlmResponse.Ok(Canonical.SerializeNode(node));
}

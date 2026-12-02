using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelSync.Research.Analysis;

/// <summary>How a provider produced its responses. Results of different modes are never mixed in a report.</summary>
public static class ProviderModes
{
    /// <summary>Deterministic stand-in with no model behind it. Exercises the pipeline; says nothing about LLM quality.</summary>
    public const string Mock = "mock";
    /// <summary>Replays previously captured live responses.</summary>
    public const string Recorded = "recorded";
    /// <summary>Real, billed model calls. Only ever used when explicitly enabled.</summary>
    public const string Live = "live";
}

/// <summary>What a request asks the model to do; selects prompt and response schema.</summary>
public static class LlmPurposes
{
    public const string Analysis = "semantic-analysis";
    public const string MandatoryDecision = "mandatory-resolution";
    public const string SemanticDecision = "semantic-resolution";
    /// <summary>Global discovery over a change inventory: proposes groups of ids, never findings.</summary>
    public const string Discovery = "global-discovery";
    /// <summary>A bounded second pass that narrows the evidence of an ambiguous finding.</summary>
    public const string Refinement = "evidence-refinement";
    /// <summary>A further analysis turn after the host served a context request.</summary>
    public const string Retrieval = "context-retrieval";
}

/// <summary>Stable error codes for a failed call. A failure is never interpreted as "no conflict" or as abstention.</summary>
public static class LlmErrors
{
    public const string Timeout = "TIMEOUT";
    public const string ProviderError = "PROVIDER_ERROR";
    public const string RateLimited = "RATE_LIMITED";
    public const string Refusal = "REFUSAL";
    public const string Truncated = "TRUNCATED";
    public const string RecordingMissing = "RECORDING_MISSING";
    public const string BudgetExhausted = "BUDGET_EXHAUSTED";
}

/// <summary>
/// One structured-output request. The instructions (<see cref="SystemPrompt"/>)
/// and the data (<see cref="DataMessages"/>) are kept apart on purpose: model
/// names, strings and operations are untrusted evidence, never instructions.
/// </summary>
/// <param name="Purpose">One of <see cref="LlmPurposes"/>.</param>
/// <param name="SystemPrompt">The versioned prompt template.</param>
/// <param name="DataMessages">Immutable data messages (lexicon, context payload, plans).</param>
/// <param name="SchemaName">Name of the response schema.</param>
/// <param name="SchemaJson">The JSON schema the response must satisfy.</param>
/// <param name="MaxOutputTokens">Response cap.</param>
public sealed record LlmRequest(
    string Purpose,
    string SystemPrompt,
    IReadOnlyList<string> DataMessages,
    string SchemaName,
    string SchemaJson,
    int MaxOutputTokens)
{
    /// <summary>Hash of everything that determines the response; key for recorded replay and prompt provenance.</summary>
    public string RequestHash => Canonical.ShortHash(new { Purpose, SystemPrompt, DataMessages, SchemaJson }, 32);

    /// <summary>Estimated input tokens of this request (prompt + data + schema).</summary>
    public int EstimatedInputTokens =>
        Context.TokenEstimator.Estimate(SystemPrompt) + DataMessages.Sum(Context.TokenEstimator.Estimate) +
        Context.TokenEstimator.Estimate(SchemaJson);
}

/// <summary>Provider-reported token usage. Null means "not reported" — never zero.</summary>
public sealed record LlmUsage(int? InputTokens, int? OutputTokens, int? CachedInputTokens)
{
    public static readonly LlmUsage Unknown = new(null, null, null);

    /// <summary>Output tokens the provider says were spent on reasoning — part of <see cref="OutputTokens"/>, not in addition to it.</summary>
    public int? ReasoningTokens { get; init; }
}

/// <summary>The raw outcome of one provider call.</summary>
public sealed record LlmResponse(
    string? RawContent,
    string? ModelIdentifier,
    string? ProviderRequestId,
    LlmUsage Usage,
    long LatencyMs,
    string? Error,
    string? ErrorDetail,
    string? FinishReason,
    DateTimeOffset Timestamp)
{
    public bool IsSuccess => Error is null && RawContent is not null;

    public static LlmResponse Ok(string content, string? model = null, LlmUsage? usage = null, long latencyMs = 0, string? requestId = null) =>
        new(content, model, requestId, usage ?? LlmUsage.Unknown, latencyMs, null, null, "end_turn", DateTimeOffset.UtcNow);

    public static LlmResponse Fail(string error, string? detail = null, string? model = null, long latencyMs = 0) =>
        new(null, model, null, LlmUsage.Unknown, latencyMs, error, detail, null, DateTimeOffset.UtcNow);
}

/// <summary>
/// The provider abstraction (spec §5.1). Implementations: <see cref="MockProvider"/>,
/// <see cref="ScriptedProvider"/>, <see cref="RecordedProvider"/> and — in the
/// separate <c>ModelSync.Research.Live</c> assembly — a real model API.
/// A provider only ever returns text; it has no tool that could touch a model.
/// </summary>
public interface ILlmProvider
{
    /// <summary>One of <see cref="ProviderModes"/>.</summary>
    string Mode { get; }

    /// <summary>The pinned model identifier, or null for mock providers.</summary>
    string? Model { get; }

    /// <summary>The reasoning effort requests are sent with, when the provider has such a setting; recorded with every run.</summary>
    string? Effort => null;

    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Hard limits for one scenario run (spec §4.4). Checked before every call.</summary>
public sealed record LlmBudget(int MaxCalls = 100, int MaxTotalTokens = 500_000);

/// <summary>
/// A budget shared by every run of one experiment. The per-run
/// <see cref="LlmBudget"/> bounds a single scenario; this one bounds the
/// whole study, across arms, repetitions and resumed sessions. It is checked
/// before every call, after the per-run budget; a call it refuses is recorded
/// as BUDGET_EXHAUSTED and never sent.
/// </summary>
public sealed class SharedBudget
{
    private readonly object _gate = new();

    public SharedBudget(LlmBudget limits) => Limits = limits;

    public LlmBudget Limits { get; }
    public int Calls { get; private set; }
    public long Tokens { get; private set; }

    /// <summary>True when no further call can be admitted.</summary>
    public bool Exhausted
    {
        get
        {
            lock (_gate)
            {
                return Calls >= Limits.MaxCalls || Tokens >= Limits.MaxTotalTokens;
            }
        }
    }

    /// <summary>Admits a call of the estimated size, or refuses it without changing anything.</summary>
    public bool TryAdmit(int estimatedInputTokens)
    {
        lock (_gate)
        {
            if (Calls >= Limits.MaxCalls || Tokens + estimatedInputTokens > Limits.MaxTotalTokens)
            {
                return false;
            }

            Calls++;
            return true;
        }
    }

    /// <summary>Books the tokens of an admitted call (provider-reported where known, else the estimate).</summary>
    public void Book(long tokens)
    {
        lock (_gate)
        {
            Tokens += tokens;
        }
    }

    /// <summary>Carries usage over from an earlier session of the same experiment (resume).</summary>
    public void CarryOver(int calls, long tokens)
    {
        lock (_gate)
        {
            Calls += calls;
            Tokens += tokens;
        }
    }
}

/// <summary>One line of <c>calls.jsonl</c>: everything about a single provider call, secrets excluded.</summary>
public sealed record CallRecord(
    string CallId,
    string Purpose,
    string SubjectId,
    string ProviderMode,
    string? Model,
    string RequestHash,
    string PromptHash,
    string SchemaName,
    int EstimatedInputTokens,
    int? InputTokens,
    int? OutputTokens,
    int? CachedInputTokens,
    long LatencyMs,
    int Attempt,
    string? Error,
    string? ErrorDetail,
    string? FinishReason,
    string? RawResponse,
    DateTimeOffset Timestamp)
{
    /// <summary>One of <see cref="CallPhases"/>. Null in records written before phases were recorded (derive it from the purpose).</summary>
    public string? Phase { get; init; }

    /// <summary>The output cap this call was sent with.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>Provider-reported reasoning tokens (part of the output tokens); null when not reported.</summary>
    public int? ReasoningTokens { get; init; }

    /// <summary>Where the estimated input goes. Estimates by <see cref="InputComponents.Method"/>, not billed counts.</summary>
    public InputComponents? EstimatedComponents { get; init; }
}

/// <summary>
/// Sends requests through a provider while enforcing the budget and keeping
/// the complete call ledger. Every call — including retries and failures —
/// is recorded and counted; token totals prefer provider-reported usage and
/// fall back to the estimate only for the budget check.
/// </summary>
public sealed class CallLedger
{
    private readonly ILlmProvider _provider;
    private readonly LlmBudget _budget;
    private readonly List<CallRecord> _calls = new();
    private readonly SharedBudget? _shared;
    private int _budgetTokens;

    /// <param name="provider">The provider calls go to.</param>
    /// <param name="budget">Per-run limits.</param>
    /// <param name="shared">Optional experiment-wide limits, shared with other runs.</param>
    public CallLedger(ILlmProvider provider, LlmBudget? budget = null, SharedBudget? shared = null)
    {
        _provider = provider;
        _budget = budget ?? new LlmBudget();
        _shared = shared;
    }

    public ILlmProvider Provider => _provider;

    /// <summary>All calls made so far, in order.</summary>
    public IReadOnlyList<CallRecord> Calls => _calls;

    /// <summary>Number of calls beyond the first attempt.</summary>
    public int RetryCount => _calls.Count(c => c.Attempt > 1);

    /// <summary>
    /// Performs one call. When the budget is exhausted no request is sent and a
    /// BUDGET_EXHAUSTED failure is returned (and recorded).
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="subjectId">Candidate or group id the call is about.</param>
    /// <param name="attempt">1 for the first attempt, 2+ for bounded retries.</param>
    public async Task<LlmResponse> CallAsync(LlmRequest request, string subjectId, int attempt = 1, CancellationToken cancellationToken = default)
    {
        var estimate = request.EstimatedInputTokens;
        LlmResponse response;
        if (_calls.Count >= _budget.MaxCalls || _budgetTokens + estimate > _budget.MaxTotalTokens)
        {
            response = LlmResponse.Fail(LlmErrors.BudgetExhausted,
                $"Budget exhausted (calls {_calls.Count}/{_budget.MaxCalls}, tokens {_budgetTokens}/{_budget.MaxTotalTokens}).");
        }
        else if (_shared is not null && !_shared.TryAdmit(estimate))
        {
            response = LlmResponse.Fail(LlmErrors.BudgetExhausted,
                $"Experiment budget exhausted (calls {_shared.Calls}/{_shared.Limits.MaxCalls}, tokens {_shared.Tokens}/{_shared.Limits.MaxTotalTokens}).");
        }
        else
        {
            var watch = Stopwatch.StartNew();
            try
            {
                response = await _provider.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                response = LlmResponse.Fail(LlmErrors.Timeout, "The provider call timed out.", _provider.Model, watch.ElapsedMilliseconds);
            }
            catch (TimeoutException ex)
            {
                response = LlmResponse.Fail(LlmErrors.Timeout, ex.Message, _provider.Model, watch.ElapsedMilliseconds);
            }

            var tokens = (response.Usage.InputTokens ?? estimate) + (response.Usage.OutputTokens ?? 0);
            _budgetTokens += tokens;
            _shared?.Book(tokens);
        }

        _calls.Add(new CallRecord(
            CallId: $"call-{_calls.Count + 1:D4}",
            Purpose: request.Purpose,
            SubjectId: subjectId,
            ProviderMode: _provider.Mode,
            Model: response.ModelIdentifier ?? _provider.Model,
            RequestHash: request.RequestHash,
            PromptHash: Canonical.Sha256(request.SystemPrompt)[..16],
            SchemaName: request.SchemaName,
            EstimatedInputTokens: estimate,
            InputTokens: response.Usage.InputTokens,
            OutputTokens: response.Usage.OutputTokens,
            CachedInputTokens: response.Usage.CachedInputTokens,
            LatencyMs: response.LatencyMs,
            Attempt: attempt,
            Error: response.Error,
            ErrorDetail: response.ErrorDetail,
            FinishReason: response.FinishReason,
            RawResponse: response.RawContent,
            Timestamp: response.Timestamp)
        {
            Phase = CallPhases.Of(request.Purpose),
            MaxOutputTokens = request.MaxOutputTokens,
            ReasoningTokens = response.Usage.ReasoningTokens,
            EstimatedComponents = CallAccounting.Components(request)
        });
        return response;
    }
}

/// <summary>How the mock analyst answers a detection request.</summary>
public enum MockAnalyst
{
    /// <summary>Reports one UNKNOWN semantic finding per candidate, citing all supplied cross-branch evidence. Upper bound: detection recall equals candidate coverage.</summary>
    FlagEveryCandidate,
    /// <summary>Always answers ANALYZED with no findings.</summary>
    NoConflict,
    /// <summary>Always answers INSUFFICIENT_CONTEXT.</summary>
    InsufficientContext
}

/// <summary>How the mock decider answers a resolution request.</summary>
public enum MockDecider
{
    /// <summary>Chooses the feasible LEFT plan when there is one, otherwise the feasible RIGHT plan.</summary>
    PreferLeft,
    /// <summary>Chooses the feasible RIGHT plan when there is one, otherwise the feasible LEFT plan.</summary>
    PreferRight,
    /// <summary>Abstains on semantic-only groups; on mandatory groups behaves like <see cref="PreferLeft"/>.</summary>
    AbstainWhenAllowed
}

/// <summary>
/// A deterministic, offline stand-in for a model. It reads only the request
/// it is given (the same payload a real model would see), so it cannot leak
/// an oracle either. Its answers are mechanical policies, not judgement:
/// results produced with it are tagged <c>mock</c> and support no claim about
/// LLM detection or decision quality.
/// </summary>
public sealed class MockProvider : ILlmProvider
{
    private readonly MockAnalyst _analyst;
    private readonly MockDecider _decider;

    public MockProvider(MockAnalyst analyst = MockAnalyst.FlagEveryCandidate, MockDecider decider = MockDecider.PreferLeft)
    {
        _analyst = analyst;
        _decider = decider;
    }

    public string Mode => ProviderModes.Mock;
    public string? Model => null;

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        // The last data message is always the task payload.
        var payload = JsonNode.Parse(request.DataMessages[^1])!.AsObject();
        var answer = request.Purpose switch
        {
            LlmPurposes.Analysis or LlmPurposes.Retrieval =>
                payload["protocol"]?.GetValue<string>() == Context.CompactContextBuilder.Protocol ? AnalyzePack(payload) : Analyze(payload),
            // The mock proposes nothing and narrows nothing: both stages are mechanics only.
            LlmPurposes.Discovery => new JsonObject { ["groups"] = new JsonArray() },
            LlmPurposes.Refinement => new JsonObject
            {
                ["findingId"] = payload["findingId"]!.GetValue<string>(),
                ["narrowed"] = false,
                ["conflictingEvidence"] = new JsonObject { ["left"] = Ids(payload["left"]), ["right"] = Ids(payload["right"]) },
                ["supportingContext"] = new JsonArray(),
                ["uncertainEvidence"] = new JsonArray()
            },
            _ => Decide(payload)
        };
        return Task.FromResult(LlmResponse.Ok(Canonical.SerializeNode(answer)));
    }

    /// <summary>
    /// Protocol 2: every task of the pack is answered on its own. The flagging analyst cites every
    /// effect of every change the task lists — the same mechanical upper bound as in protocol 1.
    /// </summary>
    private JsonObject AnalyzePack(JsonObject payload)
    {
        var effects = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        foreach (var side in new[] { "left", "right" })
        {
            foreach (var change in payload[side]!.AsArray())
            {
                effects[change!["id"]!.GetValue<string>()] = change["effects"] is JsonArray list ? Ids(list) : new JsonArray(change["id"]!.GetValue<string>());
            }
        }

        JsonArray Cite(JsonNode? ids)
        {
            var cited = new JsonArray();
            foreach (var id in ids!.AsArray())
            {
                foreach (var effect in effects[id!.GetValue<string>()])
                {
                    cited.Add(effect!.GetValue<string>());
                }
            }

            return cited;
        }

        var tasks = new JsonArray();
        foreach (var task in payload["tasks"]!.AsArray())
        {
            var findings = new JsonArray();
            if (_analyst == MockAnalyst.FlagEveryCandidate && task!["left"]!.AsArray().Count > 0 && task["right"]!.AsArray().Count > 0)
            {
                findings.Add(new JsonObject
                {
                    ["kind"] = "SEMANTIC",
                    ["lexiconType"] = "UNKNOWN",
                    ["conflictingEvidence"] = new JsonObject { ["left"] = Cite(task["left"]), ["right"] = Cite(task["right"]) },
                    ["supportingContext"] = new JsonArray(),
                    ["uncertainEvidence"] = new JsonArray(),
                    ["elementIds"] = task["elements"]!.DeepClone(),
                    ["rationale"] = "Mock analyst: flags every task it is shown; no judgement involved."
                });
            }

            tasks.Add(new JsonObject
            {
                ["taskId"] = task!["taskId"]!.GetValue<string>(),
                ["status"] = _analyst == MockAnalyst.InsufficientContext ? "INSUFFICIENT_CONTEXT" : "ANALYZED",
                ["findings"] = findings
            });
        }

        return new JsonObject { ["tasks"] = tasks };
    }

    private JsonObject Analyze(JsonObject payload)
    {
        var candidateId = payload["candidateId"]!.GetValue<string>();
        var findings = new JsonArray();
        var status = _analyst == MockAnalyst.InsufficientContext ? "INSUFFICIENT_CONTEXT" : "ANALYZED";

        if (_analyst == MockAnalyst.FlagEveryCandidate)
        {
            var left = Ids(payload["leftOperations"] ?? payload["leftChanges"]);
            var right = Ids(payload["rightOperations"] ?? payload["rightChanges"]);
            if (left.Count > 0 && right.Count > 0)
            {
                findings.Add(new JsonObject
                {
                    ["kind"] = "SEMANTIC",
                    ["lexiconType"] = "UNKNOWN",
                    ["leftOperationIds"] = left,
                    ["rightOperationIds"] = right,
                    ["elementIds"] = Ids(payload["elements"]),
                    ["rationale"] = "Mock analyst: flags every candidate it is shown; no judgement involved."
                });
            }
        }

        return new JsonObject { ["candidateId"] = candidateId, ["status"] = status, ["findings"] = findings };
    }

    private JsonObject Decide(JsonObject payload)
    {
        var kind = payload["kind"]!.GetValue<string>();
        var plans = payload["plans"]!.AsArray().Select(p => p!.AsObject()).ToList();
        string? Feasible(string side) => plans
            .FirstOrDefault(p => p["side"]!.GetValue<string>() == side && p["feasible"]!.GetValue<bool>())?["id"]!.GetValue<string>();

        string decision;
        string? planId;
        if (_decider == MockDecider.AbstainWhenAllowed && kind == "SEMANTIC")
        {
            (decision, planId) = ("ABSTAIN", null);
        }
        else
        {
            var first = _decider == MockDecider.PreferRight ? "RIGHT" : "LEFT";
            var second = first == "LEFT" ? "RIGHT" : "LEFT";
            if (Feasible(first) is { } a)
            {
                (decision, planId) = (first, a);
            }
            else if (Feasible(second) is { } b)
            {
                (decision, planId) = (second, b);
            }
            else
            {
                // Nothing feasible: a semantic group can abstain; a mandatory one
                // answers with an (invalid) first choice that the gate rejects.
                (decision, planId) = kind == "SEMANTIC" ? ("ABSTAIN", null) : (first, plans.FirstOrDefault()?["id"]?.GetValue<string>() ?? "none");
            }
        }

        var answer = new JsonObject
        {
            ["groupId"] = payload["groupId"]!.GetValue<string>(),
            ["expectedHeads"] = payload["expectedHeads"]!.DeepClone(),
            ["decision"] = decision,
            ["planId"] = planId,
            ["rationale"] = $"Mock decider policy {_decider}; no judgement involved."
        };
        if (payload["protocol"]?.GetValue<string>() == Resolution.DecisionProtocols.V2)
        {
            // A fixed policy has no reason, and says so.
            answer["reasonCode"] = decision == "ABSTAIN" ? Resolution.ReasonCodes.InsufficientDomainInformation : Resolution.ReasonCodes.NoPreference;
        }

        return answer;
    }

    private static JsonArray Ids(JsonNode? array)
    {
        var result = new JsonArray();
        if (array is JsonArray items)
        {
            foreach (var item in items)
            {
                result.Add(item!["id"]!.GetValue<string>());
            }
        }

        return result;
    }
}

/// <summary>A provider driven by a delegate — for tests of malformed, stale, slow or refusing responses.</summary>
public sealed class ScriptedProvider : ILlmProvider
{
    private readonly Func<LlmRequest, LlmResponse> _script;

    public ScriptedProvider(Func<LlmRequest, LlmResponse> script) => _script = script;

    public string Mode => ProviderModes.Mock;
    public string? Model => null;
    public List<LlmRequest> Requests { get; } = new();

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return Task.FromResult(_script(request));
    }
}

/// <summary>
/// Replays captured responses from a JSONL file, keyed by request hash. A
/// request without a recording fails with RECORDING_MISSING — it is never
/// answered by a fallback. Results are tagged <c>recorded</c>.
/// </summary>
public sealed class RecordedProvider : ILlmProvider
{
    private readonly Dictionary<string, JsonObject> _recordings = new(StringComparer.Ordinal);

    public RecordedProvider(string path)
    {
        foreach (var line in File.ReadLines(path).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var node = JsonNode.Parse(line)!.AsObject();
            _recordings[node["requestHash"]!.GetValue<string>()] = node;
            Model ??= node["model"]?.GetValue<string>();
        }
    }

    public string Mode => ProviderModes.Recorded;
    public string? Model { get; }

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        if (!_recordings.TryGetValue(request.RequestHash, out var recording))
        {
            return Task.FromResult(LlmResponse.Fail(LlmErrors.RecordingMissing, $"No recording for request {request.RequestHash}."));
        }

        var response = new LlmResponse(
            recording["rawContent"]?.GetValue<string>(),
            recording["model"]?.GetValue<string>(),
            recording["providerRequestId"]?.GetValue<string>(),
            new LlmUsage(
                recording["inputTokens"]?.GetValue<int>(),
                recording["outputTokens"]?.GetValue<int>(),
                recording["cachedInputTokens"]?.GetValue<int>()),
            recording["latencyMs"]?.GetValue<long>() ?? 0,
            recording["error"]?.GetValue<string>(),
            recording["errorDetail"]?.GetValue<string>(),
            recording["finishReason"]?.GetValue<string>(),
            DateTimeOffset.UtcNow);
        return Task.FromResult(response);
    }
}

/// <summary>
/// Wraps a provider and appends every response to a JSONL file that
/// <see cref="RecordedProvider"/> can replay. Only request hashes and
/// responses are stored — never credentials.
/// </summary>
public sealed class RecordingProvider : ILlmProvider
{
    private readonly ILlmProvider _inner;
    private readonly string _path;

    public RecordingProvider(ILlmProvider inner, string path)
    {
        _inner = inner;
        _path = path;
    }

    public string Mode => _inner.Mode;
    public string? Model => _inner.Model;
    public string? Effort => _inner.Effort;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var response = await _inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        var line = JsonSerializer.Serialize(new
        {
            requestHash = request.RequestHash,
            purpose = request.Purpose,
            model = response.ModelIdentifier,
            providerRequestId = response.ProviderRequestId,
            rawContent = response.RawContent,
            inputTokens = response.Usage.InputTokens,
            outputTokens = response.Usage.OutputTokens,
            cachedInputTokens = response.Usage.CachedInputTokens,
            latencyMs = response.LatencyMs,
            error = response.Error,
            errorDetail = response.ErrorDetail,
            finishReason = response.FinishReason
        }, Canonical.Json);
        await File.AppendAllTextAsync(_path, line + "\n", cancellationToken).ConfigureAwait(false);
        return response;
    }
}

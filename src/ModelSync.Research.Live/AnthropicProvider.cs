using System.Diagnostics;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using ModelSync.Research.Analysis;

namespace ModelSync.Research.Live;

/// <summary>Settings of the live provider. Nothing here is a secret; the API key is read from the environment by the SDK.</summary>
/// <param name="Model">The pinned model identifier. Fixed for a whole experiment and recorded with every call.</param>
/// <param name="Effort">Reasoning effort (low, medium, high, xhigh, max). Set explicitly so runs do not depend on a model default.</param>
/// <param name="TimeoutSeconds">Per-call timeout.</param>
public sealed record AnthropicProviderOptions(
    string Model = "claude-opus-5-5",
    string Effort = "medium",
    int TimeoutSeconds = 120);

/// <summary>
/// How to reach the provider when the environment is not the source: an API key entered by the
/// person running the experiment and, optionally, another endpoint. This is the only object that
/// ever holds the key. It is deliberately not a record: nothing prints, compares or serializes it.
/// </summary>
public sealed class AnthropicConnection
{
    public AnthropicConnection(string? apiKey, string? baseUrl = null)
    {
        ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim();
    }

    internal string? ApiKey { get; }
    public string? BaseUrl { get; }
    public bool HasKey => ApiKey is not null;

    /// <summary>Removes the key from a text that is about to be shown, logged or stored.</summary>
    public string? Redact(string? text) =>
        text is null || ApiKey is null ? text : text.Replace(ApiKey, "[api key removed]", StringComparison.Ordinal);

    public override string ToString() => $"AnthropicConnection(key {(HasKey ? "set" : "not set")}, endpoint {BaseUrl ?? "default"})";
}

/// <summary>
/// The live provider: real, billed calls to the Claude Messages API through
/// the official Anthropic C# SDK, with structured JSON output constrained by
/// the research kit's response schemas.
///
/// Safety and experimental hygiene:
/// <list type="bullet">
/// <item>It can only be constructed with <c>liveApproved: true</c>. Nothing in
/// the test-suite does that. The CLI does it behind <c>--live</c> and a budget, the
/// server only in its live-run service, after a person's confirmation with a budget.</item>
/// <item>The API key comes from <c>ANTHROPIC_API_KEY</c> (or the SDK's other
/// credential sources), or from an <see cref="AnthropicConnection"/> a person
/// supplied at run time; it is never logged or written to a result file, and
/// error texts are passed through <see cref="AnthropicConnection.Redact"/>.</item>
/// <item>The model is pinned and no server-side fallback model is configured:
/// in a controlled comparison a silently substituted model would corrupt the
/// arm. A declined request is reported as REFUSAL — a technical outcome, not
/// "no conflict" and not an abstention.</item>
/// <item>No sampling parameters are sent (current models reject them) and no
/// tools are offered: the model returns text only and cannot touch a model
/// or a file.</item>
/// <item>The provider enforces the schema server-side, and the host still
/// validates every response itself.</item>
/// </list>
/// Provider-reported token usage is passed through unchanged; the SDK's
/// built-in retries are disabled so that every attempt is visible in the
/// call ledger and counted against the budget.
/// </summary>
public sealed class AnthropicProvider : ILlmProvider
{
    private IAnthropicClient _client;
    private readonly AnthropicProviderOptions _options;
    private readonly AnthropicConnection? _connection;

    public AnthropicProvider(AnthropicProviderOptions options, bool liveApproved, AnthropicConnection? connection = null)
    {
        if (!liveApproved)
        {
            throw new InvalidOperationException(
                "Live model calls are disabled. Pass --live (and configure a budget) to enable them explicitly.");
        }

        _options = options;
        _connection = connection;
        _client = new AnthropicClient
        {
            MaxRetries = 0,
            Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds)
        };
        // An explicitly given key replaces the environment's; without one the SDK resolves credentials itself.
        if (connection?.ApiKey is { } key)
        {
            _client = _client.WithOptions(options => options with { ApiKey = key });
        }

        if (connection?.BaseUrl is { } endpoint)
        {
            _client = _client.WithOptions(options => options with { BaseUrl = endpoint });
        }
    }

    /// <summary>
    /// One minimal request (a few tokens) that checks key, endpoint and model identifier. It is a
    /// real, billed call; nothing about a model or a case is sent.
    /// </summary>
    public async Task<LlmResponse> PingAsync(CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var response = await _client.Messages.Create(new MessageCreateParams
            {
                Model = _options.Model,
                MaxTokens = 16,
                Messages = [new UserMessageParam { Content = "Reply with the single word OK." }]
            }, cancellationToken).ConfigureAwait(false);
            var usage = new LlmUsage((int?)response.Usage.InputTokens, (int?)response.Usage.OutputTokens, (int?)response.Usage.CacheReadInputTokens);
            return new LlmResponse("OK", response.Model.Raw(), response.ID, usage, watch.ElapsedMilliseconds, null, null, response.StopReason?.Raw(), DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is AnthropicApiException or HttpRequestException or TaskCanceledException or TimeoutException or AnthropicException)
        {
            return Fail(ex is TaskCanceledException or TimeoutException ? LlmErrors.Timeout : LlmErrors.ProviderError, ex.Message, watch.ElapsedMilliseconds);
        }
    }

    private LlmResponse Fail(string error, string detail, long elapsed) =>
        LlmResponse.Fail(error, _connection?.Redact(detail) ?? detail, _options.Model, elapsed);

    public string Mode => ProviderModes.Live;
    public string? Model => _options.Model;
    // Explicit implementation: the SDK has a type of the same name that this class uses below.
    string? ILlmProvider.Effort => _options.Effort;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            // Instructions travel in the system prompt; everything else is data.
            var data = string.Join("\n\n", request.DataMessages.Select((message, index) =>
                $"<data index=\"{index + 1}\" of=\"{request.DataMessages.Count}\">\n{message}\n</data>"));

            var schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.SchemaJson)
                         ?? throw new InvalidOperationException("The response schema is empty.");

            var response = await _client.Messages.Create(new MessageCreateParams
            {
                Model = _options.Model,
                MaxTokens = request.MaxOutputTokens,
                System = request.SystemPrompt,
                Messages = [new UserMessageParam { Content = data }],
                OutputConfig = new OutputConfig
                {
                    Effort = ParseEffort(_options.Effort),
                    Format = new JsonOutputFormat { Schema = schema }
                }
            }, cancellationToken).ConfigureAwait(false);

            var usage = new LlmUsage(
                (int?)response.Usage.InputTokens,
                (int?)response.Usage.OutputTokens,
                (int?)response.Usage.CacheReadInputTokens);
            var stopReason = response.StopReason?.Raw();
            var model = response.Model.Raw();

            if (stopReason == "refusal")
            {
                return new LlmResponse(null, model, response.ID, usage, watch.ElapsedMilliseconds,
                    LlmErrors.Refusal, response.StopDetails?.Explanation, stopReason, DateTimeOffset.UtcNow);
            }

            if (stopReason == "max_tokens")
            {
                return new LlmResponse(null, model, response.ID, usage, watch.ElapsedMilliseconds,
                    LlmErrors.Truncated, "The response hit the output token cap.", stopReason, DateTimeOffset.UtcNow);
            }

            var text = string.Concat(response.Content.Select(block => block.Value).OfType<TextBlock>().Select(block => block.Text));
            return new LlmResponse(text, model, response.ID, usage, watch.ElapsedMilliseconds, null, null, stopReason, DateTimeOffset.UtcNow);
        }
        catch (AnthropicRateLimitException ex)
        {
            return Fail(LlmErrors.RateLimited, ex.Message, watch.ElapsedMilliseconds);
        }
        catch (AnthropicApiException ex)
        {
            return Fail(LlmErrors.ProviderError, ex.Message, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is TaskCanceledException or TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            return Fail(LlmErrors.Timeout, ex.Message, watch.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return Fail(LlmErrors.ProviderError, ex.Message, watch.ElapsedMilliseconds);
        }
    }

    private static Effort ParseEffort(string effort) => effort.ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "high" => Effort.High,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => Effort.Medium
    };
}

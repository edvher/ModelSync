using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelSync.Research.Analysis;

namespace ModelSync.Research.Live;

/// <summary>Settings of the OpenAI provider. Nothing here is a secret.</summary>
/// <param name="Model">The model identifier — for Azure OpenAI, the name of the deployment.</param>
/// <param name="Effort">Reasoning effort, or null to send none (models without reasoning reject the parameter).</param>
/// <param name="TimeoutSeconds">Per-call timeout.</param>
public sealed record OpenAiProviderOptions(string Model = "gpt-4o", string? Effort = null, int TimeoutSeconds = 120);

/// <summary>
/// Where and how to reach an OpenAI-compatible Chat Completions API, and the key for it. As with
/// <see cref="AnthropicConnection"/> this is the only object holding the key, and it is not a
/// record: nothing prints, compares or serializes it.
/// </summary>
public sealed class OpenAiConnection
{
    public const string DefaultBaseUrl = "https://api.openai.com/v1";
    public const string DefaultAzureApiVersion = "2024-10-21";

    /// <param name="apiKey">The key; falls back to <c>OPENAI_API_KEY</c> (or <c>AZURE_OPENAI_API_KEY</c> for Azure).</param>
    /// <param name="baseUrl">OpenAI: the API root, default <see cref="DefaultBaseUrl"/>. Azure: the resource, e.g. <c>https://name.openai.azure.com</c>.</param>
    /// <param name="azure">Azure OpenAI addresses a deployment and sends the key in an <c>api-key</c> header.</param>
    /// <param name="azureApiVersion">The <c>api-version</c> query value for Azure.</param>
    public OpenAiConnection(string? apiKey, string? baseUrl = null, bool azure = false, string? azureApiVersion = null)
    {
        Azure = azure;
        ApiKey = !string.IsNullOrWhiteSpace(apiKey)
            ? apiKey.Trim()
            : Environment.GetEnvironmentVariable(azure ? "AZURE_OPENAI_API_KEY" : "OPENAI_API_KEY") is { Length: > 0 } fromEnvironment ? fromEnvironment : null;
        BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? (azure ? null : DefaultBaseUrl) : baseUrl.Trim().TrimEnd('/');
        AzureApiVersion = string.IsNullOrWhiteSpace(azureApiVersion) ? DefaultAzureApiVersion : azureApiVersion.Trim();
    }

    internal string? ApiKey { get; }
    public string? BaseUrl { get; }
    public bool Azure { get; }
    public string AzureApiVersion { get; }
    public bool HasKey => ApiKey is not null;

    public string? Redact(string? text) =>
        text is null || ApiKey is null ? text : text.Replace(ApiKey, "[api key removed]", StringComparison.Ordinal);

    public override string ToString() => $"OpenAiConnection({(Azure ? "azure" : "openai")}, key {(HasKey ? "set" : "not set")}, endpoint {BaseUrl ?? "not set"})";
}

/// <summary>
/// Live calls to the OpenAI Chat Completions API, or to an Azure OpenAI deployment, with the
/// response constrained to the research kit's JSON schemas.
///
/// The same hygiene as <see cref="AnthropicProvider"/>: constructed only with
/// <c>liveApproved: true</c>; one request per call and no retry of its own, so every attempt is
/// in the call ledger and counted against the budget; no tools, no sampling parameters; the
/// model identifier the API returns and its token usage are passed through unchanged; error texts
/// are redacted. A refusal and a truncated answer are technical outcomes, not "no conflict".
///
/// The schema is sent as a non-strict <c>json_schema</c> response format: the kit's schemas are
/// used verbatim and are not written for the API's strict subset. The host validates every
/// response against the schema itself, as it does for every provider.
/// </summary>
public sealed partial class OpenAiProvider : ILlmProvider
{
    private readonly OpenAiProviderOptions _options;
    private readonly OpenAiConnection _connection;
    private readonly HttpClient _http;

    /// <param name="handler">Transport override. Tests pass a stub here; nothing else should.</param>
    public OpenAiProvider(OpenAiProviderOptions options, bool liveApproved, OpenAiConnection connection, HttpMessageHandler? handler = null)
    {
        if (!liveApproved)
        {
            throw new InvalidOperationException("Live model calls are disabled. They need an explicit go-ahead and a configured budget.");
        }

        if (connection.Azure && connection.BaseUrl is null)
        {
            throw new InvalidOperationException("Azure OpenAI needs the endpoint of the resource, e.g. https://name.openai.azure.com.");
        }

        _options = options;
        _connection = connection;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
    }

    public string Mode => ProviderModes.Live;
    public string? Model => _options.Model;
    public string? Effort => _options.Effort;

    [GeneratedRegex("[^a-zA-Z0-9_-]")]
    private static partial Regex NotNameCharacter();

    private Uri Endpoint => new(_connection.Azure
        ? $"{_connection.BaseUrl}/openai/deployments/{Uri.EscapeDataString(_options.Model)}/chat/completions?api-version={Uri.EscapeDataString(_connection.AzureApiVersion)}"
        : $"{_connection.BaseUrl}/chat/completions");

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        // Instructions travel in the system message; everything else is data — the same split as for the other provider.
        var data = string.Join("\n\n", request.DataMessages.Select((message, index) =>
            $"<data index=\"{index + 1}\" of=\"{request.DataMessages.Count}\">\n{message}\n</data>"));
        var name = NotNameCharacter().Replace(request.SchemaName, "_");
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = data }),
            ["max_completion_tokens"] = request.MaxOutputTokens,
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = name.Length > 64 ? name[..64] : name,
                    ["strict"] = false,
                    ["schema"] = JsonNode.Parse(request.SchemaJson)
                }
            }
        };
        return SendAsync(body, cancellationToken);
    }

    /// <summary>One minimal request (a few tokens) that checks key, endpoint and model. Real and billed.</summary>
    public Task<LlmResponse> PingAsync(CancellationToken cancellationToken = default) => SendAsync(new JsonObject
    {
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Reply with the single word OK." }),
        ["max_completion_tokens"] = 16
    }, cancellationToken, withEffort: false);

    private async Task<LlmResponse> SendAsync(JsonObject body, CancellationToken cancellationToken, bool withEffort = true)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            if (!_connection.Azure)
            {
                body["model"] = _options.Model; // Azure names the deployment in the address instead
            }

            if (withEffort && !string.IsNullOrWhiteSpace(_options.Effort))
            {
                body["reasoning_effort"] = _options.Effort;
            }

            using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (_connection.Azure)
            {
                message.Headers.Add("api-key", _connection.ApiKey);
            }
            else
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _connection.ApiKey);
            }

            using var response = await _http.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var detail = $"Status {(int)response.StatusCode} {response.StatusCode}: {(text.Length > 600 ? text[..600] : text)}";
                return Fail(response.StatusCode == HttpStatusCode.TooManyRequests ? LlmErrors.RateLimited : LlmErrors.ProviderError, detail, watch.ElapsedMilliseconds);
            }

            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            var model = root.TryGetProperty("model", out var m) ? m.GetString() : null;
            var id = root.TryGetProperty("id", out var i) ? i.GetString() : null;
            var usage = LlmUsage.Unknown;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                usage = new LlmUsage(
                    Number(u, "prompt_tokens"),
                    Number(u, "completion_tokens"),
                    u.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object ? Number(details, "cached_tokens") : null)
                {
                    ReasoningTokens = u.TryGetProperty("completion_tokens_details", out var completion) && completion.ValueKind == JsonValueKind.Object
                        ? Number(completion, "reasoning_tokens") : null
                };
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return new LlmResponse(null, model, id, usage, watch.ElapsedMilliseconds, LlmErrors.ProviderError, "The response has no choice.", null, DateTimeOffset.UtcNow);
            }

            var choice = choices[0];
            var finish = choice.TryGetProperty("finish_reason", out var f) ? f.GetString() : null;
            var answer = choice.TryGetProperty("message", out var msg) ? msg : default;
            var refusal = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("refusal", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            if (!string.IsNullOrEmpty(refusal) || finish == "content_filter")
            {
                return new LlmResponse(null, model, id, usage, watch.ElapsedMilliseconds, LlmErrors.Refusal, refusal ?? "Stopped by the content filter.", finish, DateTimeOffset.UtcNow);
            }

            if (finish == "length")
            {
                return new LlmResponse(null, model, id, usage, watch.ElapsedMilliseconds, LlmErrors.Truncated, "The response hit the output token cap.", finish, DateTimeOffset.UtcNow);
            }

            var content = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            return new LlmResponse(content, model, id, usage, watch.ElapsedMilliseconds, null, null, finish, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is TaskCanceledException or TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            return Fail(LlmErrors.Timeout, ex.Message, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return Fail(LlmErrors.ProviderError, ex.Message, watch.ElapsedMilliseconds);
        }
    }

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private LlmResponse Fail(string error, string detail, long elapsed) =>
        LlmResponse.Fail(error, _connection.Redact(detail) ?? detail, _options.Model, elapsed);
}

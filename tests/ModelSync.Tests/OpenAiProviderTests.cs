using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelSync.Research.Analysis;
using ModelSync.Research.Live;
using ModelSync.Server.Services;
using Xunit;

namespace ModelSync.Tests;

/// <summary>
/// The OpenAI / Azure OpenAI provider against a stub transport: what it sends and how it reads
/// an answer. Nothing here opens a connection.
/// </summary>
public class OpenAiProviderTests
{
    private const string Secret = "sk-test-NOT-A-REAL-KEY-51c0de";

    private sealed class Stub(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly LlmRequest Sample = new("detect", "You analyse.", new[] { "first", "second" }, "conflict analysis/v1",
        """{"type":"object","properties":{"status":{"type":"string"}},"required":["status"]}""", 900);

    private static string Answer(string content = "{\"status\":\"NO_CONFLICT\"}", string finish = "stop", string? refusal = null) =>
        JsonSerializer.Serialize(new
        {
            id = "chatcmpl-1",
            model = "gpt-4o-2024-11-20",
            choices = new[] { new { finish_reason = finish, message = new { role = "assistant", content, refusal } } },
            usage = new { prompt_tokens = 321, completion_tokens = 12, prompt_tokens_details = new { cached_tokens = 100 } }
        });

    [Fact]
    public async Task OpenAi_SendsOneSchemaConstrainedRequest_AndPassesTheAnswerThrough()
    {
        var stub = new Stub(HttpStatusCode.OK, Answer());
        var provider = new OpenAiProvider(new OpenAiProviderOptions("gpt-4o"), liveApproved: true, new OpenAiConnection(Secret), stub);

        var response = await provider.CompleteAsync(Sample);

        Assert.Equal("https://api.openai.com/v1/chat/completions", stub.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer", stub.Request.Headers.Authorization!.Scheme);
        Assert.Equal(Secret, stub.Request.Headers.Authorization.Parameter);
        var sent = JsonDocument.Parse(stub.Body!).RootElement;
        Assert.Equal("gpt-4o", sent.GetProperty("model").GetString());
        Assert.Equal(900, sent.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(sent.TryGetProperty("reasoning_effort", out _)); // none configured, none sent
        Assert.False(sent.TryGetProperty("temperature", out _));
        Assert.False(sent.TryGetProperty("tools", out _));
        var messages = sent.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("You analyse.", messages[0].GetProperty("content").GetString());
        Assert.Contains("<data index=\"2\" of=\"2\">\nsecond", messages[1].GetProperty("content").GetString());
        var format = sent.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.Equal("conflict_analysis_v1", format.GetProperty("json_schema").GetProperty("name").GetString());
        Assert.Equal("object", format.GetProperty("json_schema").GetProperty("schema").GetProperty("type").GetString());

        Assert.Null(response.Error);
        Assert.Equal("{\"status\":\"NO_CONFLICT\"}", response.RawContent);
        Assert.Equal("gpt-4o-2024-11-20", response.ModelIdentifier); // the model the API says it used, not the one asked for
        Assert.Equal(321, response.Usage.InputTokens);
        Assert.Equal(12, response.Usage.OutputTokens);
        Assert.Equal(100, response.Usage.CachedInputTokens);
        Assert.Equal(ProviderModes.Live, provider.Mode);
    }

    [Fact]
    public async Task Azure_AddressesTheDeployment_AndSendsTheKeyInItsOwnHeader()
    {
        var stub = new Stub(HttpStatusCode.OK, Answer());
        var connection = new OpenAiConnection(Secret, "https://example-resource.openai.azure.com/", azure: true, "2024-10-21");
        var provider = new OpenAiProvider(new OpenAiProviderOptions("my-deployment", "low"), liveApproved: true, connection, stub);

        await provider.CompleteAsync(Sample);

        Assert.Equal("https://example-resource.openai.azure.com/openai/deployments/my-deployment/chat/completions?api-version=2024-10-21", stub.Request!.RequestUri!.ToString());
        Assert.Equal(Secret, stub.Request.Headers.GetValues("api-key").Single());
        Assert.Null(stub.Request.Headers.Authorization);
        var sent = JsonDocument.Parse(stub.Body!).RootElement;
        Assert.False(sent.TryGetProperty("model", out _));
        Assert.Equal("low", sent.GetProperty("reasoning_effort").GetString());

        Assert.Throws<InvalidOperationException>(() => new OpenAiProvider(new OpenAiProviderOptions("d"), true, new OpenAiConnection(Secret, null, azure: true)));
    }

    [Fact]
    public async Task ARefusal_ATruncatedAnswer_AndAnErrorStatus_AreFailures_NotAnswers()
    {
        async Task<LlmResponse> Send(HttpStatusCode status, string body) =>
            await new OpenAiProvider(new OpenAiProviderOptions(), true, new OpenAiConnection(Secret), new Stub(status, body)).CompleteAsync(Sample);

        Assert.Equal(LlmErrors.Refusal, (await Send(HttpStatusCode.OK, Answer(refusal: "I cannot help with that."))).Error);
        Assert.Equal(LlmErrors.Refusal, (await Send(HttpStatusCode.OK, Answer(finish: "content_filter"))).Error);
        var truncated = await Send(HttpStatusCode.OK, Answer(finish: "length"));
        Assert.Equal(LlmErrors.Truncated, truncated.Error);
        Assert.Null(truncated.RawContent);
        Assert.Equal(321, truncated.Usage.InputTokens); // a failed call still reports what it used
        Assert.Equal(LlmErrors.RateLimited, (await Send(HttpStatusCode.TooManyRequests, "{}")).Error);
        Assert.Equal(LlmErrors.ProviderError, (await Send(HttpStatusCode.OK, "{\"choices\":[]}")).Error);
        Assert.Equal(LlmErrors.ProviderError, (await Send(HttpStatusCode.OK, "not json")).Error);

        // An error text that repeats the key is shown without it.
        var unauthorized = await Send(HttpStatusCode.Unauthorized, $"{{\"error\":{{\"message\":\"Incorrect API key provided: {Secret}\"}}}}");
        Assert.Equal(LlmErrors.ProviderError, unauthorized.Error);
        Assert.Contains("401", unauthorized.ErrorDetail);
        Assert.DoesNotContain(Secret, unauthorized.ErrorDetail);
    }

    [Fact]
    public async Task TheCheck_SendsNoSchemaAndNoEffort_AndTheProviderNeedsItsGoAhead()
    {
        var stub = new Stub(HttpStatusCode.OK, Answer("OK"));
        var provider = new OpenAiProvider(new OpenAiProviderOptions("gpt-4o", "high"), true, new OpenAiConnection(Secret), stub);

        var response = await provider.PingAsync();

        var sent = JsonDocument.Parse(stub.Body!).RootElement;
        Assert.False(sent.TryGetProperty("response_format", out _));
        Assert.False(sent.TryGetProperty("reasoning_effort", out _));
        Assert.Equal(16, sent.GetProperty("max_completion_tokens").GetInt32());
        Assert.Null(response.Error);
        Assert.DoesNotContain(Secret, new OpenAiConnection(Secret).ToString());
        Assert.Throws<InvalidOperationException>(() => new OpenAiProvider(new OpenAiProviderOptions(), liveApproved: false, new OpenAiConnection(Secret)));
    }

    [Fact]
    public async Task ThePage_SwitchesBetweenApis_AndAKeyDoesNotFollowToAnotherApi()
    {
        var results = Path.Combine(Path.GetTempPath(), "modelsync-live-tests-" + Guid.NewGuid().ToString("N"));
        await using var server = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting(LiveRunService.ResultsVariable, results));
        var client = server.CreateClient();

        async Task<JsonElement> Put(object body)
        {
            var response = await client.PutAsJsonAsync("/api/live/connection", body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            Assert.DoesNotContain(Secret, text);
            return JsonDocument.Parse(text).RootElement;
        }

        var openai = await Put(new { api = "openai", apiKey = Secret, model = "gpt-4o", effort = "" });
        Assert.Equal("openai", openai.GetProperty("api").GetString());
        Assert.Equal("entered", openai.GetProperty("keySource").GetString());
        Assert.Equal("OPENAI_API_KEY", openai.GetProperty("keyVariable").GetString());
        Assert.Equal("", openai.GetProperty("effort").GetString());

        var azure = await Put(new { api = "azure-openai", baseUrl = "https://example-resource.openai.azure.com", model = "my-deployment" });
        Assert.NotEqual("entered", azure.GetProperty("keySource").GetString()); // the OpenAI key is not sent to another service
        Assert.Equal("2024-10-21", azure.GetProperty("apiVersion").GetString());

        var anthropic = await Put(new { api = "anthropic", effort = "" });
        Assert.Equal("medium", anthropic.GetProperty("effort").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/live/connection", new { api = "gemini" })).StatusCode);
    }
}

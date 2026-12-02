using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelSync.Server.Services;
using Xunit;

namespace ModelSync.Tests;

/// <summary>
/// The API behind the frontend's live-run page. No test here sends anything to a model: the
/// guards are tested up to the point where a live run would start, and the run itself — planning,
/// budget, progress, session, resume — with the mock provider through the same endpoints.
/// </summary>
public sealed class LiveRunPageTests : IDisposable
{
    private const string Secret = "sk-test-NOT-A-REAL-KEY-7f3a9c";
    private readonly string _results = Path.Combine(Path.GetTempPath(), "modelsync-live-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_results))
        {
            Directory.Delete(_results, recursive: true);
        }
    }

    private WebApplicationFactory<Program> NewServer() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting(LiveRunService.ResultsVariable, _results));

    private static object Experiment(string id, string provider = "mock", bool? confirm = true, int? experimentCalls = 50) => new
    {
        provider,
        experimentId = id,
        cases = "ov1",
        methods = new[] { "operation-guided", "operations-full" },
        maxCalls = 20,
        maxTokens = 200_000,
        experimentMaxCalls = experimentCalls,
        experimentMaxTokens = 1_000_000,
        confirm
    };

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> response)
    {
        var message = await response;
        var body = await message.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(message.IsSuccessStatusCode, $"{(int)message.StatusCode}: {body}");
        return body;
    }

    private static async Task<string> Refused(Task<HttpResponseMessage> response, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var message = await response;
        Assert.Equal(status, message.StatusCode);
        return (await message.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    private static async Task<JsonElement> WaitUntilFinished(HttpClient client)
    {
        for (var i = 0; i < 600; i++)
        {
            var current = await Ok(client.GetAsync("/api/live/runs/current"));
            if (current.GetProperty("state").GetString() != "RUNNING")
            {
                return current;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The rehearsal did not finish.");
    }

    [Fact]
    public async Task TheKey_IsAccepted_ButNeverComesBack()
    {
        await using var server = NewServer();
        var client = server.CreateClient();

        var saved = await client.PutAsJsonAsync("/api/live/connection", new { apiKey = Secret, model = "some-model-id", effort = "HIGH", timeoutSeconds = 60 });
        var text = await saved.Content.ReadAsStringAsync();
        Assert.True(saved.IsSuccessStatusCode, text);
        Assert.DoesNotContain(Secret, text);

        var connection = await client.GetStringAsync("/api/live/connection");
        Assert.DoesNotContain(Secret, connection);
        var json = JsonDocument.Parse(connection).RootElement;
        Assert.Equal("entered", json.GetProperty("keySource").GetString());
        Assert.Equal("some-model-id", json.GetProperty("model").GetString());
        Assert.Equal("high", json.GetProperty("effort").GetString());

        // Changing another setting keeps the key; forgetting it removes it.
        await Ok(client.PutAsJsonAsync("/api/live/connection", new { model = "other-model" }));
        Assert.Equal("entered", (await Ok(client.GetAsync("/api/live/connection"))).GetProperty("keySource").GetString());
        var forgotten = await Ok(client.DeleteAsync("/api/live/connection/key"));
        Assert.NotEqual("entered", forgotten.GetProperty("keySource").GetString());
        Assert.Equal("other-model", forgotten.GetProperty("model").GetString());

        await Refused(client.PutAsJsonAsync("/api/live/connection", new { effort = "extreme" }));
        await Refused(client.PutAsJsonAsync("/api/live/connection", new { timeoutSeconds = 1 }));
        await Refused(client.PutAsJsonAsync("/api/live/connection", new { baseUrl = "ftp://example.org" }));
        await Refused(client.PostAsJsonAsync("/api/live/connection/test", new { confirm = false }));
    }

    [Fact]
    public async Task ThePage_AnswersOnlyTheLocalMachine_AndNoOtherSite()
    {
        await using var server = NewServer();
        _ = server.CreateClient();

        var remote = await server.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
            context.Request.Method = "GET";
            context.Request.Path = "/api/live/connection";
        });
        Assert.Equal(StatusCodes403, remote.Response.StatusCode);

        var local = await server.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
            context.Request.Method = "GET";
            context.Request.Path = "/api/live/connection";
        });
        Assert.Equal(200, local.Response.StatusCode);

        var client = server.CreateClient();
        using var foreign = new HttpRequestMessage(HttpMethod.Get, "/api/live/sessions");
        foreign.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreign)).StatusCode);
        using var own = new HttpRequestMessage(HttpMethod.Get, "/api/live/sessions");
        own.Headers.Add("Origin", "http://localhost");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(own)).StatusCode);
    }

    private const int StatusCodes403 = 403;

    [Fact]
    public async Task NothingStarts_WithoutBudgets_Confirmation_AndForLiveAKey()
    {
        await using var server = NewServer();
        var client = server.CreateClient();

        Assert.Contains("confirmed", await Refused(client.PostAsJsonAsync("/api/live/runs", Experiment("no-confirm", confirm: false))));
        Assert.Contains("confirmed", await Refused(client.PostAsJsonAsync("/api/live/runs", Experiment("no-confirm", confirm: null))));
        Assert.Contains("experiment budget", await Refused(client.PostAsJsonAsync("/api/live/runs", Experiment("no-budget", experimentCalls: null))));
        Assert.Contains("experiment budget", await Refused(client.PostAsJsonAsync("/api/live/plan", Experiment("no-budget", experimentCalls: 0))));
        await Refused(client.PostAsJsonAsync("/api/live/runs", new { provider = "mock", experimentId = "x", cases = "ov1", experimentMaxCalls = 5, experimentMaxTokens = 5, confirm = true }));
        await Refused(client.PostAsJsonAsync("/api/live/runs", Experiment("bad name!")));
        await Refused(client.PostAsJsonAsync("/api/live/runs", Experiment("x", provider: "recorded")));

        // A live run without a key is refused before anything is created. (Skipped when the test
        // environment itself carries a key: this suite must never be able to start a live run.)
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            Assert.Contains("API key", await Refused(client.PostAsJsonAsync("/api/live/runs", Experiment("live-no-key", provider: "live"))));
            Assert.Contains("API key", await Refused(client.PostAsJsonAsync("/api/live/connection/test", new { confirm = true })));
        }

        Assert.Equal("NONE", (await Ok(client.GetAsync("/api/live/runs/current"))).GetProperty("state").GetString());
        Assert.False(Directory.Exists(_results) && Directory.EnumerateFileSystemEntries(_results).Any());
    }

    [Fact]
    public async Task APlan_SaysWhatARunWouldSendAtMost_AndCallsNothing()
    {
        await using var server = NewServer();
        var client = server.CreateClient();

        var plan = await Ok(client.PostAsJsonAsync("/api/live/plan", Experiment("plan-only", provider: "live", confirm: null)));
        Assert.Equal(1, plan.GetProperty("cases").GetInt32());
        Assert.Equal(3, plan.GetProperty("plannedRuns").GetInt32()); // two arms and the deterministic baseline
        Assert.True(plan.GetProperty("maxCalls").GetInt64() >= plan.GetProperty("minCalls").GetInt64());
        Assert.True(plan.GetProperty("maxTokens").GetInt64() > 0);
        Assert.True(plan.GetProperty("fitsExperimentBudget").GetBoolean());
        Assert.Equal(2, plan.GetProperty("byMethod").GetArrayLength());

        // Output caps and retries are settings of the experiment: they move the upper bound, and bad values are refused.
        object With(int? analysis, int? resolution, int? retries) => new
        {
            provider = "mock", experimentId = "caps", cases = "ov1", methods = new[] { "operation-guided" },
            maxCalls = 20, maxTokens = 200_000, experimentMaxCalls = 500, experimentMaxTokens = 5_000_000,
            analysisMaxOutputTokens = analysis, resolutionMaxOutputTokens = resolution, maxRetries = retries
        };
        var defaults = await Ok(client.PostAsJsonAsync("/api/live/plan", With(null, null, null)));
        var same = await Ok(client.PostAsJsonAsync("/api/live/plan", With(1024, 1024, 1)));
        var raised = await Ok(client.PostAsJsonAsync("/api/live/plan", With(8192, 4096, 1)));
        var noRetry = await Ok(client.PostAsJsonAsync("/api/live/plan", With(null, null, 0)));
        Assert.Equal(defaults.GetProperty("definitionHash").GetString(), same.GetProperty("definitionHash").GetString());
        Assert.NotEqual(defaults.GetProperty("definitionHash").GetString(), raised.GetProperty("definitionHash").GetString());
        Assert.True(raised.GetProperty("maxTokens").GetInt64() > defaults.GetProperty("maxTokens").GetInt64());
        Assert.True(noRetry.GetProperty("maxCalls").GetInt64() < defaults.GetProperty("maxCalls").GetInt64());
        await Refused(client.PostAsJsonAsync("/api/live/plan", With(10, null, null)));
        await Refused(client.PostAsJsonAsync("/api/live/plan", With(null, 1_000_000, null)));
        await Refused(client.PostAsJsonAsync("/api/live/plan", With(null, null, 9)));

        // A body that cannot be read is refused with a reason that names the field, not a bare status.
        var unreadable = await Refused(client.PostAsync("/api/live/plan", new StringContent(
            """{"provider":"mock","experimentId":"x","cases":"ov1","maxCalls":20,"maxTokens":200000,"experimentMaxCalls":5,"experimentMaxTokens":5,"analysisMaxOutputTokens":8.192}""",
            System.Text.Encoding.UTF8, "application/json")));
        Assert.Contains("analysisMaxOutputTokens", unreadable);

        var tight = await Ok(client.PostAsJsonAsync("/api/live/plan", Experiment("plan-only", provider: "live", confirm: null, experimentCalls: 1)));
        Assert.False(tight.GetProperty("fitsExperimentBudget").GetBoolean());
        Assert.False(Directory.Exists(Path.Combine(_results, "plan-only")));
    }

    [Fact]
    public async Task ARehearsal_RunsThroughTheSameFlow_LeavesASession_AndCanBeResumed()
    {
        await using var server = NewServer();
        var client = server.CreateClient();
        await Ok(client.PutAsJsonAsync("/api/live/connection", new { apiKey = Secret }));

        var started = await client.PostAsJsonAsync("/api/live/runs", Experiment("rehearsal-1"));
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var done = await WaitUntilFinished(client);
        Assert.Equal("COMPLETED", done.GetProperty("state").GetString());
        Assert.Equal("mock", done.GetProperty("provider").GetString());
        Assert.Equal(3, done.GetProperty("plannedRuns").GetInt32());
        Assert.Equal(3, done.GetProperty("finishedRuns").GetInt32());
        Assert.True(done.GetProperty("calls").GetInt32() > 0);
        Assert.Equal(50, done.GetProperty("budget").GetProperty("calls").GetInt32());

        // The session is the CLI's: append-only records, the reports, and the settings to repeat it.
        var directory = Path.Combine(_results, "rehearsal-1");
        foreach (var file in new[] { "experiment.json", "runs.jsonl", "calls.jsonl", "journal.jsonl", "summary.json", "manifest.json", "request.json" })
        {
            Assert.True(File.Exists(Path.Combine(directory, file)), file);
        }

        var request = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "request.json"))).RootElement;
        Assert.Equal("mock", request.GetProperty("provider").GetString());
        Assert.False(request.TryGetProperty("confirm", out _));
        Assert.False(request.TryGetProperty("model", out _)); // a rehearsal has no model

        // The key that was entered is in no file of the session.
        Assert.All(Directory.EnumerateFiles(_results, "*", SearchOption.AllDirectories), path => Assert.DoesNotContain(Secret, File.ReadAllText(path)));

        var sessions = await Ok(client.GetAsync("/api/live/sessions"));
        var session = sessions.EnumerateArray().Single();
        Assert.Equal("rehearsal-1", session.GetProperty("name").GetString());
        Assert.Equal(3, session.GetProperty("recordedRuns").GetInt32());
        Assert.False(session.GetProperty("canResume").GetBoolean());

        var detail = await Ok(client.GetAsync("/api/live/sessions/rehearsal-1"));
        Assert.Equal(3, detail.GetProperty("runs").GetArrayLength());
        Assert.Equal("mock", detail.GetProperty("summary").GetProperty("providerMode").GetString());

        // A session is never overwritten: the same name needs a resume, and a resume needs the confirmation again.
        Assert.Contains("rehearsal-1", await Refused(client.PostAsJsonAsync("/api/live/runs", Experiment("rehearsal-1"))));
        Assert.Contains("confirmed", await Refused(client.PostAsJsonAsync("/api/live/sessions/rehearsal-1/resume", new { confirm = false })));
        var lines = File.ReadAllLines(Path.Combine(directory, "runs.jsonl")).Length;

        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/live/sessions/rehearsal-1/resume", new { confirm = true })).StatusCode);
        var resumed = await WaitUntilFinished(client);
        Assert.Equal("COMPLETED", resumed.GetProperty("state").GetString());
        Assert.Equal(3, resumed.GetProperty("resumedRuns").GetInt32());
        Assert.Equal(0, resumed.GetProperty("calls").GetInt32()); // everything was already recorded: nothing is sent again
        Assert.Equal(lines, File.ReadAllLines(Path.Combine(directory, "runs.jsonl")).Length);

        await Refused(client.GetAsync("/api/live/sessions/nope"), HttpStatusCode.NotFound);
        await Refused(client.PostAsJsonAsync("/api/live/sessions/nope/resume", new { confirm = true }), HttpStatusCode.NotFound);
        await Refused(client.PostAsync("/api/live/runs/current/cancel", null));
    }

    [Fact]
    public async Task TheOptimizationArms_AndTheirSettings_AreSelectable_PlannedAndRehearsed()
    {
        await using var server = NewServer();
        var client = server.CreateClient();

        // The page is told what can be chosen, the defaults, and the versions a run is identified by.
        var options = await Ok(client.GetAsync("/api/live/options"));
        Assert.Equal(6, options.GetProperty("methods").GetArrayLength()); // the default arms do not grow
        var arms = options.GetProperty("optimizationMethods").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.Contains("operation-guided-typed", arms);
        Assert.Contains("operation-guided-adaptive", arms);
        var optimization = options.GetProperty("optimization");
        Assert.Equal("change-bundles/1", optimization.GetProperty("versions").GetProperty("bundles").GetString());
        Assert.Equal("analysis/2", optimization.GetProperty("versions").GetProperty("analysisProtocol").GetString());
        Assert.Equal(16, optimization.GetProperty("versions").GetProperty("selectorPolicyHash").GetString()!.Length);
        Assert.Contains("strict", optimization.GetProperty("profileGates").EnumerateArray().Select(x => x.GetString()));

        object Request(string id, string? gate = null, string? packing = null) => new
        {
            provider = "mock", experimentId = id, cases = "optimization-pilot",
            methods = new[] { "operation-guided", "operation-guided-typed", "operation-guided-adaptive" },
            maxCalls = 30, maxTokens = 400_000, experimentMaxCalls = 400, experimentMaxTokens = 5_000_000, confirm = true,
            profileGate = gate, repair = gate is null ? null : "dependency-aware", decisionProtocol = gate is null ? null : "v2",
            lexicon = gate is null ? null : "category-only", packing, retrievalRounds = 1, discoveryInAdaptive = true
        };

        // A plan covers the new stages and calls nothing; a setting changes the experiment's identity.
        var plan = await Ok(client.PostAsJsonAsync("/api/live/plan", Request("opt-plan")));
        Assert.Equal(9, plan.GetProperty("cases").GetInt32());
        var strict = await Ok(client.PostAsJsonAsync("/api/live/plan", Request("opt-plan", gate: "strict")));
        Assert.NotEqual(plan.GetProperty("definitionHash").GetString(), strict.GetProperty("definitionHash").GetString());
        var unpacked = await Ok(client.PostAsJsonAsync("/api/live/plan", Request("opt-plan", packing: "none")));
        Assert.True(unpacked.GetProperty("minCalls").GetInt64() >= plan.GetProperty("minCalls").GetInt64());
        Assert.False(Directory.Exists(Path.Combine(_results, "opt-plan")));

        Assert.Contains("profile gate", await Refused(client.PostAsJsonAsync("/api/live/plan", Request("opt-plan", gate: "lenient"))));
        Assert.Contains("packing", await Refused(client.PostAsJsonAsync("/api/live/plan", Request("opt-plan", packing: "random"))));

        // A rehearsal runs them end to end with the mock; its session shows the phases.
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/live/runs", Request("opt-rehearsal", gate: "strict"))).StatusCode);
        var done = await WaitUntilFinished(client);
        Assert.Equal("COMPLETED", done.GetProperty("state").GetString());
        Assert.Equal(36, done.GetProperty("finishedRuns").GetInt32()); // nine cases × (three arms + the baseline)

        var detail = await Ok(client.GetAsync("/api/live/sessions/opt-rehearsal"));
        var methods = detail.GetProperty("summary").GetProperty("methods").EnumerateArray().ToList();
        var adaptive = methods.Single(m => m.GetProperty("method").GetString() == "operation-guided-adaptive");
        Assert.Contains("DISCOVERY", adaptive.GetProperty("phases").EnumerateArray().Select(p => p.GetProperty("phase").GetString()));
        var legacy = methods.Single(m => m.GetProperty("method").GetString() == "operation-guided");
        Assert.DoesNotContain("DISCOVERY", legacy.GetProperty("phases").EnumerateArray().Select(p => p.GetProperty("phase").GetString()));

        // The settings are stored with the session, so it can be repeated; no run abstained on a mandatory group.
        var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(_results, "opt-rehearsal", "request.json"))).RootElement;
        Assert.Equal("strict", stored.GetProperty("profileGate").GetString());
        Assert.Equal("category-only", stored.GetProperty("lexicon").GetString());
        foreach (var line in File.ReadLines(Path.Combine(_results, "opt-rehearsal", "runs.jsonl")))
        {
            var run = JsonDocument.Parse(line).RootElement;
            if (run.GetProperty("method").GetString() == "deterministic")
            {
                continue; // the native baseline decides by a fixed policy and records no accepted decision
            }

            Assert.Equal(run.GetProperty("mandatoryDetected").GetInt32(), run.GetProperty("mandatoryAccepted").GetInt32());
            Assert.Contains(run.GetProperty("status").GetString(), new[] { "MERGED", "PROFILE_REJECTED" });
        }
    }

    [Fact]
    public async Task TheExperimentBudget_StopsARun_AndTheRestStaysInTheRecords()
    {
        await using var server = NewServer();
        var client = server.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/live/runs", Experiment("tight", experimentCalls: 1))).StatusCode);
        var done = await WaitUntilFinished(client);
        Assert.Equal("COMPLETED", done.GetProperty("state").GetString());
        Assert.Equal(3, done.GetProperty("finishedRuns").GetInt32());
        Assert.True(done.GetProperty("calls").GetInt32() <= 1);

        // Every planned run has a record; the ones the budget did not allow say so.
        var detail = await Ok(client.GetAsync("/api/live/sessions/tight"));
        Assert.Equal(3, detail.GetProperty("recordedRuns").GetInt32());
        Assert.Contains(detail.GetProperty("runs").EnumerateArray(), r => r.GetProperty("execution").GetString() != "COMPLETE");
    }
}

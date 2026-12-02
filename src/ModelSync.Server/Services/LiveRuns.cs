using System.Text.Json;
using System.Text.RegularExpressions;
using ModelSync.Research;
using ModelSync.Research.Analysis;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;
using ModelSync.Research.Live;
using ModelSync.Research.Original;
using ModelSync.Research.Pipeline;
using ModelSync.Research.Resolution;
using ModelSync.Research.Selection;

namespace ModelSync.Server.Services;

/// <summary>Connection settings as the frontend sends them. The key is write-only: no answer ever contains it.</summary>
public sealed record LiveConnectionRequest(string? ApiKey, string? Model, string? Effort, int? TimeoutSeconds, string? BaseUrl, string? Api = null, string? ApiVersion = null);

/// <summary>
/// One experiment as the frontend's form describes it — the same choices the CLI's
/// <c>benchmark run</c> takes as options. Stored with the session (it holds no secret), so a
/// run can be repeated or resumed with exactly these settings.
/// </summary>
public sealed record LiveExperimentRequest
{
    /// <summary>"live" or "mock" (a rehearsal: the same flow, no model, no cost).</summary>
    public string? Provider { get; init; }
    public string? ExperimentId { get; init; }
    public string? Cases { get; init; }
    public IReadOnlyList<string>? Methods { get; init; }
    public int? Repetitions { get; init; }
    public int? Radius { get; init; }
    public int? Seed { get; init; }
    public int? MaxCalls { get; init; }
    public int? MaxTokens { get; init; }
    public int? ExperimentMaxCalls { get; init; }
    public int? ExperimentMaxTokens { get; init; }
    public int? ScopedTokenCap { get; init; }
    public bool? SkipSemanticOnError { get; init; }
    /// <summary>Output cap of a detection call. Reasoning models spend it on reasoning too; too low ends as TRUNCATED.</summary>
    public int? AnalysisMaxOutputTokens { get; init; }
    /// <summary>Output cap of a decision call.</summary>
    public int? ResolutionMaxOutputTokens { get; init; }
    /// <summary>Retries after an unusable answer, for detection and decision calls alike. Every retry is a call against the budget.</summary>
    public int? MaxRetries { get; init; }
    /// <summary>Filled in by the server from the connection when a live run starts; kept for the record.</summary>
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public int? TimeoutSeconds { get; init; }
    /// <summary>Which API the live run talks to (anthropic, openai, azure-openai); filled in by the server like the model.</summary>
    public string? Api { get; init; }
    /// <summary>The person's explicit go-ahead. Never stored as true: every start needs it again.</summary>
    public bool? Confirm { get; init; }

    // ---- Optimization study. Left out = the library's defaults, so the identity of a session
    // ---- started before these settings existed is unchanged.

    /// <summary>report-only (default) or strict.</summary>
    public string? ProfileGate { get; init; }
    /// <summary>none (default) or dependency-aware.</summary>
    public string? Repair { get; init; }
    /// <summary>v1 (default, the first-study decision contract) or v2 (effect summaries and reason codes).</summary>
    public string? DecisionProtocol { get; init; }
    /// <summary>placeholder (default) or category-only.</summary>
    public string? Lexicon { get; init; }
    /// <summary>How the optimization arms put tasks into requests: first-fit-decreasing (default) or none.</summary>
    public string? Packing { get; init; }
    public int? MaxTasksPerPack { get; init; }
    public int? RetrievalRounds { get; init; }
    public int? RetrievalTurns { get; init; }
    public int? RetrievalInputCap { get; init; }
    public bool? DiscoveryInAdaptive { get; init; }
    public bool? RefineEvidence { get; init; }
}

/// <summary>One finished run, as the progress view lists it.</summary>
public sealed record LiveRunLine(string CaseId, string Method, string Execution, string Status, string? ErrorCode, int Calls, int? InputTokens, int? OutputTokens);

/// <summary>
/// Live experiments started from the frontend: the connection (API key, model, endpoint), one
/// running experiment at a time, and the sessions on disk.
///
/// What the CLI enforces is enforced here as well, and a little more, because a browser is an
/// easier place to spend money by accident:
/// <list type="bullet">
/// <item>The API key lives in this process's memory only. It is not written to a file, not
/// logged, not part of any answer, and it is gone when the server stops.</item>
/// <item>A live run needs the per-run budget, the experiment budget and an explicit
/// confirmation with every start. A resume needs the confirmation again.</item>
/// <item>A session is a directory like the CLI's: append-only records, never overwritten;
/// the identity check on resume is the run store's.</item>
/// <item>Mock and live never share a session: the provider is part of the identity.</item>
/// </list>
/// Nothing here contains experiment logic: cases, configuration, planning, running and
/// reporting are the research library's, exactly as the CLI uses them.
/// </summary>
public sealed partial class LiveRunService
{
    public const string ResultsVariable = "MODELSYNC_LIVE_RESULTS";
    public static readonly string[] Efforts = { "low", "medium", "high", "xhigh", "max" };
    public static readonly string[] CaseSelectors =
    {
        "isolated", "controls", "combined", "library", "history", "history-v2", "requirements", "optimization-pilot",
        "original-isolated", "original-combined", "original"
    };

    /// <summary>The nine development cases of <c>research/experiments/optimization-pilot.json</c>.</summary>
    public const string OptimizationPilotCases =
        "ov1,ov3,ov4,v1,combined-2c-2n,combined-4c-4n,neg-benign-shared-owner,hist2-policy-violation,hist2-policy-clean";

    public static readonly string[] Apis = { "anthropic", "openai", "azure-openai" };

    private readonly object _gate = new();
    private LiveRun? _current;

    // The connection. The key is memory only and is never read by an endpoint.
    private string _api = "anthropic";
    private string? _key;
    private string _model = new AnthropicProviderOptions().Model;
    private string _effort = "medium"; // "" = send none (OpenAI models without reasoning reject the parameter)
    private int _timeout = 120;
    private string? _baseUrl;
    private string? _apiVersion;

    /// <summary>
    /// A frozen copy of the connection for one run or one test: how to build the provider, how to
    /// check it, and how to take the key out of a text.
    /// </summary>
    internal sealed record Target(string Api, string Model, string? Effort, int TimeoutSeconds, Func<ILlmProvider> Create, Func<CancellationToken, Task<LlmResponse>> Ping, Func<string?, string?> Redact, bool HasKey);

    private static string KeyVariable(string api) => api switch
    {
        "openai" => "OPENAI_API_KEY",
        "azure-openai" => "AZURE_OPENAI_API_KEY",
        _ => "ANTHROPIC_API_KEY"
    };

    private static readonly Target NoTarget = new("none", "", null, 0, () => new MockProvider(), _ => Task.FromResult(LlmResponse.Fail(LlmErrors.ProviderError, "mock", null, 0)), text => text, false);

    private Target Snapshot(string? model = null, string? effort = null, int? timeout = null)
    {
        var (api, key, baseUrl, apiVersion) = (_api, _key, _baseUrl, _apiVersion);
        var useModel = model ?? _model;
        var useEffort = effort ?? _effort;
        var useTimeout = timeout ?? _timeout;
        var environment = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyVariable(api)));
        if (api == "anthropic")
        {
            var connection = new AnthropicConnection(key, baseUrl);
            var options = new AnthropicProviderOptions(useModel, useEffort.Length == 0 ? "medium" : useEffort, useTimeout);
            return new Target(api, useModel, options.Effort, useTimeout,
                () => new AnthropicProvider(options, liveApproved: true, connection),
                token => new AnthropicProvider(options, liveApproved: true, connection).PingAsync(token),
                connection.Redact, connection.HasKey || environment);
        }
        else
        {
            var connection = new OpenAiConnection(key, baseUrl, azure: api == "azure-openai", apiVersion);
            var options = new OpenAiProviderOptions(useModel, useEffort.Length == 0 ? null : useEffort, useTimeout);
            return new Target(api, useModel, options.Effort, useTimeout,
                () => new OpenAiProvider(options, liveApproved: true, connection),
                token => new OpenAiProvider(options, liveApproved: true, connection).PingAsync(token),
                connection.Redact, connection.HasKey);
        }
    }

    public LiveRunService(IHostApplicationLifetime lifetime, IConfiguration configuration)
    {
        // Configuration includes the environment, so MODELSYNC_LIVE_RESULTS=/some/dir works as it does for the CLI's variables.
        ResultsRoot = Path.GetFullPath(configuration[ResultsVariable] ?? Path.Combine("results", "live"));
        lifetime.ApplicationStopping.Register(() => _current?.Cancellation.Cancel());
    }

    /// <summary>Where sessions are written. <c>results/</c> is ignored by git.</summary>
    public string ResultsRoot { get; }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex SessionName();

    // ---------------------------------------------------------------- connection

    public object Connection()
    {
        lock (_gate)
        {
            var environment = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyVariable(_api)));
            return new
            {
                api = _api,
                apis = Apis,
                keySource = _key is not null ? "entered" : environment ? "environment" : "none",
                keyVariable = KeyVariable(_api),
                model = _model,
                effort = _effort,
                timeoutSeconds = _timeout,
                baseUrl = _baseUrl,
                apiVersion = _apiVersion ?? (_api == "azure-openai" ? OpenAiConnection.DefaultAzureApiVersion : null),
                efforts = Efforts,
                resultsRoot = ResultsRoot,
                originalCasesAvailable = OriginalSource.Locate() is not null
            };
        }
    }

    /// <summary>Updates what was sent; a field left out keeps its value. An empty key string keeps the stored key.</summary>
    public void Configure(LiveConnectionRequest request)
    {
        lock (_gate)
        {
            var api = request.Api?.Trim().ToLowerInvariant() ?? _api;
            if (!Apis.Contains(api))
            {
                throw new ArgumentException($"Unknown API '{request.Api}'. Known: {string.Join(", ", Apis)}.");
            }

            var effort = request.Effort?.Trim().ToLowerInvariant() ?? _effort;
            if (effort.Length > 0 && !Efforts.Contains(effort))
            {
                throw new ArgumentException($"Unknown effort '{request.Effort}'. Known: {string.Join(", ", Efforts)}, or empty to send none.");
            }

            if (effort.Length == 0 && api == "anthropic")
            {
                effort = "medium"; // set explicitly there, so a run does not depend on a model default
            }

            var timeout = request.TimeoutSeconds ?? _timeout;
            if (timeout is < 5 or > 3600)
            {
                throw new ArgumentException("The timeout is between 5 and 3600 seconds.");
            }

            var baseUrl = request.BaseUrl is null ? _baseUrl : request.BaseUrl.Trim();
            if (!string.IsNullOrEmpty(baseUrl) && !(Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"))
            {
                throw new ArgumentException("The endpoint must be an absolute http(s) URL, or empty for the provider's default.");
            }

            // A key belongs to one API: changing the API drops the entered key unless a new one comes with the change.
            if (api != _api)
            {
                _key = null;
            }

            if (!string.IsNullOrWhiteSpace(request.ApiKey))
            {
                _key = request.ApiKey.Trim();
            }

            // A model identifier belongs to its API too: after a switch the old one is not carried over.
            _model = !string.IsNullOrWhiteSpace(request.Model) ? request.Model.Trim() : api != _api ? "" : _model;
            _api = api;
            _effort = effort;
            _timeout = timeout;
            _baseUrl = string.IsNullOrEmpty(baseUrl) ? null : baseUrl;
            _apiVersion = request.ApiVersion is null ? _apiVersion : string.IsNullOrWhiteSpace(request.ApiVersion) ? null : request.ApiVersion.Trim();
        }
    }

    private static void RequireModel(Target target)
    {
        if (string.IsNullOrWhiteSpace(target.Model))
        {
            throw new InvalidOperationException(target.Api == "azure-openai"
                ? "No deployment name: enter the name of your Azure OpenAI deployment in the connection settings."
                : "No model: enter a model identifier in the connection settings.");
        }
    }

    public void ForgetKey()
    {
        lock (_gate)
        {
            _key = null;
        }
    }

    /// <summary>One minimal billed request that checks key, endpoint and model.</summary>
    public async Task<object> TestAsync(CancellationToken cancellationToken)
    {
        Target target;
        lock (_gate)
        {
            target = Snapshot();
            if (!target.HasKey)
            {
                throw new InvalidOperationException($"No API key: enter one, or start the server with {KeyVariable(_api)} set.");
            }

            RequireModel(target);
        }

        var response = await target.Ping(cancellationToken);
        return new
        {
            ok = response.Error is null,
            error = response.Error,
            detail = target.Redact(response.ErrorDetail),
            requestedModel = target.Model,
            returnedModel = response.ModelIdentifier,
            inputTokens = response.Usage.InputTokens,
            outputTokens = response.Usage.OutputTokens,
            latencyMs = response.LatencyMs
        };
    }

    // ---------------------------------------------------------------- experiments

    private static IReadOnlyList<CaseDefinition> SelectCases(string selector, int seed)
    {
        IReadOnlyList<CaseDefinition> Original()
        {
            var source = OriginalSource.Locate() ?? throw new ArgumentException(
                $"The original cases need a local checkout: start the server with {OriginalSource.EnvironmentVariable} set.");
            // A case that cannot be imported is left out and never replaced by a synthetic analogue.
            return OriginalCaseLibrary.ImportAll(source).Where(i => i.Definition is not null).Select(i => i.Definition!).ToList();
        }

        return selector switch
        {
            "original" => Original(),
            "original-isolated" => Original().Where(c => c.Case.Family != "COMBINED").ToList(),
            "original-combined" => Original().Where(c => c.Case.Family == "COMBINED").ToList(),
            "library" => SyntheticCaseLibrary.All(),
            "isolated" => SyntheticCaseLibrary.Isolated(),
            "combined" => SyntheticCaseLibrary.Combined(),
            "controls" => SyntheticCaseLibrary.Controls(),
            "history" => SyntheticCaseLibrary.History(),
            "history-v2" => HistoryCasesV2.All(),
            "requirements" => RequirementCases.All(),
            "optimization-pilot" => OptimizationPilotCases.Split(',').Select(id => SyntheticCaseLibrary.Find(id)!).ToList(),
            "generated" => CaseGenerator.Matrix(seed),
            "all" => SyntheticCaseLibrary.All().Concat(CaseGenerator.Matrix(seed)).ToList(),
            _ when selector.Split(',').All(id => id.Trim().StartsWith("orig-", StringComparison.Ordinal)) =>
                selector.Split(',').Select(id => Original().FirstOrDefault(c => c.Case.Id == id.Trim())
                    ?? throw new ArgumentException($"Unknown or not importable case '{id}'.")).ToList(),
            _ => selector.Split(',').Select(id => SyntheticCaseLibrary.Find(id.Trim()) ?? throw new ArgumentException($"Unknown case '{id}'.")).ToList()
        };
    }

    /// <summary>The experiment a request describes. Budgets are required: nothing here falls back to a default limit.</summary>
    public static (ExperimentConfig Config, IReadOnlyList<CaseDefinition> Cases, string Provider) Build(LiveExperimentRequest request)
    {
        var provider = request.Provider ?? ProviderModes.Live;
        if (provider is not (ProviderModes.Live or ProviderModes.Mock))
        {
            throw new ArgumentException("The provider is 'live' or 'mock'.");
        }

        var id = (request.ExperimentId ?? "").Trim();
        if (!SessionName().IsMatch(id))
        {
            throw new ArgumentException("The experiment name starts with a letter or digit and has up to 64 letters, digits, '.', '_' or '-'.");
        }

        if (request.MaxCalls is not > 0 || request.MaxTokens is not > 0)
        {
            throw new ArgumentException("A run needs an explicit per-run budget: calls and tokens, both above zero.");
        }

        if (request.ExperimentMaxCalls is not > 0 || request.ExperimentMaxTokens is not > 0)
        {
            throw new ArgumentException("A run needs an explicit experiment budget: calls and tokens, both above zero.");
        }

        var methods = request.Methods is { Count: > 0 } ? request.Methods.Select(m => m.Trim()).Distinct(StringComparer.Ordinal).ToList() : SelectionMethods.All.ToList();
        foreach (var method in methods)
        {
            if (!SelectionMethods.Known.Contains(method))
            {
                throw new ArgumentException($"Unknown method '{method}'.");
            }
        }

        // Left out means the library's defaults, so the identity of a session started before these settings existed is unchanged.
        var analysisOutput = request.AnalysisMaxOutputTokens ?? new AnalyzerOptions().MaxOutputTokens;
        var resolutionOutput = request.ResolutionMaxOutputTokens ?? new ReconcilerOptions().MaxOutputTokens;
        var retries = request.MaxRetries ?? new AnalyzerOptions().MaxRetries;
        if (analysisOutput is < 64 or > 200_000 || resolutionOutput is < 64 or > 200_000)
        {
            throw new ArgumentException("The output token caps are between 64 and 200,000.");
        }

        if (retries is < 0 or > 5)
        {
            throw new ArgumentException("Retries are between 0 and 5.");
        }

        // Settings of the optimization study: names only select among the library's own options.
        static T Choice<T>(string? value, string name, params (string Key, T Value)[] choices)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return choices[0].Value;
            }

            foreach (var (key, chosen) in choices)
            {
                if (key == value.Trim())
                {
                    return chosen;
                }
            }

            throw new ArgumentException($"Unknown {name} '{value}' ({string.Join(" | ", choices.Select(c => c.Key))}).");
        }

        var profile = new ProfileOptions(
            Choice(request.ProfileGate, "profile gate", ("report-only", ProfileGate.ReportOnly), ("strict", ProfileGate.Strict)),
            Choice(request.Repair, "repair", ("none", RepairPolicy.None), ("dependency-aware", RepairPolicy.DependencyAware)));
        var decisionProtocol = Choice<string?>(request.DecisionProtocol, "decision protocol", ("v1", null), ("v2", DecisionProtocols.V2));
        var lexicon = Choice<string?>(request.Lexicon, "lexicon", ("placeholder", null), ("category-only", PipelineOptions.CategoryOnlyLexicon));
        var defaults = new OptimizationOptions();
        var optimization = defaults with
        {
            Packing = Choice(request.Packing, "packing", (PackingModes.FirstFitDecreasing, PackingModes.FirstFitDecreasing), (PackingModes.None, PackingModes.None)),
            MaxTasksPerPack = Math.Clamp(request.MaxTasksPerPack ?? defaults.MaxTasksPerPack, 1, 64),
            DiscoveryInAdaptive = request.DiscoveryInAdaptive == true,
            Refinement = defaults.Refinement with { Enabled = request.RefineEvidence == true },
            Retrieval = defaults.Retrieval with
            {
                MaxRounds = Math.Clamp(request.RetrievalRounds ?? defaults.Retrieval.MaxRounds, 0, 8),
                MaxTurns = Math.Clamp(request.RetrievalTurns ?? defaults.Retrieval.MaxTurns, 1, 12),
                MaxCumulativeInputTokens = Math.Clamp(request.RetrievalInputCap ?? defaults.Retrieval.MaxCumulativeInputTokens, 1024, 2_000_000)
            }
        };

        var seed = request.Seed ?? 42;
        var cases = SelectCases(string.IsNullOrWhiteSpace(request.Cases) ? "isolated" : request.Cases.Trim(), seed);
        if (cases.Count == 0)
        {
            throw new ArgumentException("The selection contains no case.");
        }

        var config = new ExperimentConfig
        {
            ExperimentId = id,
            Methods = methods,
            Repetitions = Math.Clamp(request.Repetitions ?? 1, 1, 20),
            Seed = seed,
            Options = new PipelineOptions
            {
                Selection = new SelectionPolicy { Radius = Math.Clamp(request.Radius ?? 1, 0, 4) },
                Budget = new LlmBudget(request.MaxCalls.Value, request.MaxTokens.Value),
                Analyzer = new AnalyzerOptions(analysisOutput, retries),
                Reconciler = new ReconcilerOptions(resolutionOutput, retries, request.SkipSemanticOnError == true
                    ? SemanticFailurePolicy.SkipSemanticOnError
                    : SemanticFailurePolicy.Block) { DecisionProtocol = decisionProtocol },
                Context = new ContextPolicy { MaxScopedInputTokens = request.ScopedTokenCap ?? new ContextPolicy().MaxScopedInputTokens },
                Profile = profile,
                LexiconVariant = lexicon,
                Optimization = optimization
            },
            ExperimentBudget = new LlmBudget(request.ExperimentMaxCalls.Value, request.ExperimentMaxTokens.Value),
            CodeCommit = CodeCommit()
        };
        return (config, cases, provider);
    }

    private static string? CodeCommit()
    {
        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) || File.Exists(Path.Combine(directory.FullName, ".git")))
            {
                return OriginalSource.ReadRevision(directory.FullName);
            }
        }

        return null;
    }

    /// <summary>What the experiment would send at most. No provider is called.</summary>
    public ExperimentPlan Plan(LiveExperimentRequest request)
    {
        var (config, cases, _) = Build(request);
        return ExperimentPlanner.Plan(config, cases);
    }

    /// <summary>Starts a new session, or continues a stored one.</summary>
    public LiveRun Start(LiveExperimentRequest request, bool resume)
    {
        if (request.Confirm != true)
        {
            throw new InvalidOperationException("Not started: the run was not confirmed.");
        }

        lock (_gate)
        {
            if (_current is { Finished: false })
            {
                throw new InvalidOperationException($"'{_current.ExperimentId}' is still running. Wait for it or cancel it first.");
            }

            var (config, cases, providerName) = Build(request);
            Func<ILlmProvider> inner;
            var target = NoTarget;
            if (providerName == ProviderModes.Live)
            {
                // A resumed session keeps the API and model it was started with; the run store refuses a different model anyway.
                if (resume && request.Api is not null && request.Api != _api)
                {
                    throw new InvalidOperationException($"This session was run against '{request.Api}'; the connection is set to '{_api}'. Switch the connection to resume it.");
                }

                target = resume && request.Model is not null ? Snapshot(request.Model, request.Effort ?? "", request.TimeoutSeconds) : Snapshot();
                if (!target.HasKey)
                {
                    throw new InvalidOperationException($"No API key: enter one in the connection settings, or start the server with {KeyVariable(_api)} set.");
                }

                RequireModel(target);
                request = request with { Model = target.Model, Effort = target.Effort, TimeoutSeconds = target.TimeoutSeconds, Api = target.Api };
                inner = target.Create;
            }
            else
            {
                request = request with { Model = null, Effort = null, TimeoutSeconds = null, Api = null };
                inner = () => new MockProvider();
            }

            var directory = Path.Combine(ResultsRoot, config.ExperimentId);
            var probe = inner();
            // Throws when the directory holds a session and this is not a resume, or when the identity differs.
            var store = RunStore.Open(directory, ExperimentIdentity.Of(config, cases, probe.Mode, probe.Model), resume);
            var stored = request with { Confirm = null, Provider = providerName };
            File.WriteAllText(Path.Combine(directory, "request.json"), JsonSerializer.Serialize(stored, RequestJson));

            var run = new LiveRun(config, cases, providerName, probe.Model, directory, store, target.Redact);
            var recording = Path.Combine(directory, "recording.jsonl");
            Func<ILlmProvider> factory = providerName == ProviderModes.Live
                ? () => new CountingProvider(new RecordingProvider(inner(), recording), run)
                : () => new CountingProvider(inner(), run);
            _current = run;
            run.Task = Task.Run(() => run.ExecuteAsync(factory));
            return run;
        }
    }

    public LiveRun? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    // ---------------------------------------------------------------- sessions on disk

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public string SessionDirectory(string name)
    {
        if (!SessionName().IsMatch(name))
        {
            throw new ArgumentException("Not a session name.");
        }

        var directory = Path.Combine(ResultsRoot, name);
        return File.Exists(Path.Combine(directory, "experiment.json"))
            ? directory
            : throw new KeyNotFoundException($"There is no session '{name}'.");
    }

    public LiveExperimentRequest? StoredRequest(string directory)
    {
        var path = Path.Combine(directory, "request.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<LiveExperimentRequest>(File.ReadAllText(path), RequestJson) : null;
    }

    public IEnumerable<object> Sessions()
    {
        if (!Directory.Exists(ResultsRoot))
        {
            yield break;
        }

        foreach (var directory in Directory.GetDirectories(ResultsRoot).OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            if (!File.Exists(Path.Combine(directory, "experiment.json")))
            {
                continue;
            }

            yield return SessionSummary(directory, withRuns: false);
        }
    }

    public object SessionSummary(string directory, bool withRuns)
    {
        var identity = JsonSerializer.Deserialize<ExperimentIdentity>(File.ReadAllText(Path.Combine(directory, "experiment.json")), Canonical.Json)!;
        var runs = RunStore.ReadEffectiveRuns(Path.Combine(directory, "runs.jsonl"));
        var request = StoredRequest(directory);
        var name = Path.GetFileName(directory);
        var running = Current is { Finished: false } current && current.Directory == directory;
        var planned = request is null ? (int?)null : PlannedRuns(request);
        return new
        {
            name,
            identity.ExperimentId,
            provider = identity.ProviderMode,
            identity.Model,
            identity.CodeCommit,
            lastWrite = Directory.GetLastWriteTimeUtc(directory),
            running,
            plannedRuns = planned,
            recordedRuns = runs.Count,
            executions = runs.GroupBy(r => r.Execution).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            merged = runs.Count(r => r.Status == "MERGED"),
            calls = runs.Sum(r => r.CallCount),
            inputTokens = runs.Sum(r => (long)(r.InputTokensTotal ?? 0)),
            outputTokens = runs.Sum(r => (long)(r.OutputTokensTotal ?? 0)),
            request,
            // Complete means every planned run has a record; whether each merged is a result, not a state.
            canResume = !running && request is not null && planned is not null && runs.Count(r => r.Execution != ExecutionStatuses.Interrupted) < planned,
            summary = withRuns && runs.Count > 0 ? ReportWriter.Summarize(identity.ExperimentId, identity.ProviderMode, identity.Model, runs) : null,
            runs = withRuns
                ? runs.Select(r => new LiveRunLine(r.CaseId, r.Method, r.Execution, r.Status, r.ErrorCode, r.CallCount, r.InputTokensTotal, r.OutputTokensTotal)).ToList()
                : null
        };
    }

    private static int? PlannedRuns(LiveExperimentRequest request)
    {
        try
        {
            var (config, cases, _) = Build(request with { Confirm = null });
            return cases.Count * (config.Methods.Count + (config.IncludeDeterministicBaseline ? 1 : 0)) * config.Repetitions;
        }
        catch (ArgumentException)
        {
            return null; // e.g. original cases whose checkout is not available in this server process
        }
    }
}

/// <summary>One experiment in progress (or just finished) with what the progress view shows.</summary>
public sealed class LiveRun : IRunSink
{
    private readonly object _gate = new();
    private readonly RunStore _store;
    private readonly Func<string?, string?> _redact;
    private readonly List<LiveRunLine> _lines = new();
    private readonly IReadOnlyList<CaseDefinition> _cases;

    internal LiveRun(ExperimentConfig config, IReadOnlyList<CaseDefinition> cases, string provider, string? model, string directory, RunStore store, Func<string?, string?> redact)
    {
        Config = config;
        _cases = cases;
        Provider = provider;
        Model = model;
        Directory = directory;
        _store = store;
        _redact = redact;
        PlannedRuns = cases.Count * (config.Methods.Count + (config.IncludeDeterministicBaseline ? 1 : 0)) * config.Repetitions;
        ResumedRuns = store.Completed.Count;
        CarriedCalls = store.CarriedCalls;
        CarriedTokens = store.CarriedTokens;
    }

    public ExperimentConfig Config { get; }
    public string ExperimentId => Config.ExperimentId;
    public string Provider { get; }
    public string? Model { get; }
    public string Directory { get; }
    public int PlannedRuns { get; }
    public int ResumedRuns { get; }
    public int CarriedCalls { get; }
    public long CarriedTokens { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; private set; }
    public CancellationTokenSource Cancellation { get; } = new();
    public Task? Task { get; internal set; }

    /// <summary>RUNNING, COMPLETED, CANCELLED or FAILED (the experiment as a whole could not be run).</summary>
    public string State { get; private set; } = "RUNNING";
    public string? Error { get; private set; }
    public bool Finished => State != "RUNNING";
    public string? ActiveRun { get; private set; }
    public int FinishedRuns { get; private set; }
    public int Calls { get; private set; }
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public int FailedCalls { get; private set; }
    public string? LastCallError { get; private set; }

    internal void Count(LlmResponse response)
    {
        lock (_gate)
        {
            Calls++;
            InputTokens += response.Usage.InputTokens ?? 0;
            OutputTokens += response.Usage.OutputTokens ?? 0;
            if (response.Error is not null)
            {
                FailedCalls++;
                LastCallError = $"{response.Error}: {_redact(response.ErrorDetail)}";
            }
        }
    }

    void IRunSink.Started(string runId)
    {
        _store.Started(runId);
        lock (_gate)
        {
            ActiveRun = runId;
        }
    }

    void IRunSink.Finished(RunRecord record, IReadOnlyList<CallRecord> calls)
    {
        _store.Finished(record, calls);
        lock (_gate)
        {
            FinishedRuns++;
            ActiveRun = null;
            _lines.Add(new LiveRunLine(record.CaseId, record.Method, record.Execution, record.Status, record.ErrorCode, record.CallCount, record.InputTokensTotal, record.OutputTokensTotal));
        }
    }

    internal async Task ExecuteAsync(Func<ILlmProvider> factory)
    {
        try
        {
            var result = await new BenchmarkRunner(factory).RunExperimentAsync(Config, _cases, Cancellation.Token, this, _store.Completed, _store.CarriedCalls, _store.CarriedTokens);
            ReportWriter.Write(Directory, result, writeRecords: false);
            lock (_gate)
            {
                State = Cancellation.IsCancellationRequested ? "CANCELLED" : "COMPLETED";
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                State = "CANCELLED";
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                State = "FAILED";
                Error = _redact(ex.Message);
            }
        }
        finally
        {
            lock (_gate)
            {
                FinishedAt = DateTimeOffset.UtcNow;
                ActiveRun = null;
            }
        }
    }

    public object Snapshot()
    {
        lock (_gate)
        {
            var budget = Config.ExperimentBudget!;
            return new
            {
                experimentId = ExperimentId,
                session = Path.GetFileName(Directory),
                directory = Directory,
                provider = Provider,
                model = Model,
                state = State,
                error = Error,
                startedAt = StartedAt,
                finishedAt = FinishedAt,
                plannedRuns = PlannedRuns,
                resumedRuns = ResumedRuns,
                finishedRuns = FinishedRuns,
                activeRun = ActiveRun,
                calls = Calls,
                carriedCalls = CarriedCalls,
                inputTokens = InputTokens,
                outputTokens = OutputTokens,
                carriedTokens = CarriedTokens,
                failedCalls = FailedCalls,
                lastCallError = LastCallError,
                budget = new { perRunCalls = Config.Options.Budget.MaxCalls, perRunTokens = Config.Options.Budget.MaxTotalTokens, calls = budget.MaxCalls, tokens = budget.MaxTotalTokens },
                executions = _lines.GroupBy(l => l.Execution).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
                recent = _lines.AsEnumerable().Reverse().Take(40).ToList()
            };
        }
    }
}

/// <summary>Counts what really went to the provider, for the progress view. It changes no request and no response.</summary>
internal sealed class CountingProvider(ILlmProvider inner, LiveRun run) : ILlmProvider
{
    public string Mode => inner.Mode;
    public string? Model => inner.Model;
    public string? Effort => inner.Effort;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var response = await inner.CompleteAsync(request, cancellationToken);
        run.Count(response);
        return response;
    }
}

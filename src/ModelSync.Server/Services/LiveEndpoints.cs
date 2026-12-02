using System.Net;
using ModelSync.Research.Analysis;

namespace ModelSync.Server.Services;

public sealed record LiveConfirmRequest(bool? Confirm);

/// <summary>
/// The JSON API of the frontend's live-run page: connection settings, the offline plan, starting,
/// following, cancelling and resuming an experiment, and the stored sessions.
///
/// These endpoints can spend money and hold a credential, and the server has no login. They
/// therefore answer only requests that come from the machine the server runs on, and refuse a
/// request another web page sent (an Origin that is not this server). Everything else — budgets,
/// the confirmation, the append-only session — is <see cref="LiveRunService"/>.
/// </summary>
public static class LiveEndpoints
{
    public static void MapLive(this WebApplication app)
    {
        var live = app.MapGroup("/api/live").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var remote = http.Connection.RemoteIpAddress;
            // No address: an in-process caller (the test host). Otherwise it has to be this machine.
            if (remote is not null && !IPAddress.IsLoopback(remote))
            {
                return Results.Json(new { error = "Live runs can only be configured and started from the machine the server runs on (open the page via localhost)." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var origin = http.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !(Uri.TryCreate(origin, UriKind.Absolute, out var uri) && string.Equals(uri.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
            {
                return Results.Json(new { error = "Refused: the request was sent by another site." }, statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                return await next(context);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ---- connection

        live.MapGet("/connection", (LiveRunService service) => Results.Json(service.Connection()));

        live.MapPut("/connection", (LiveConnectionRequest request, LiveRunService service) =>
        {
            service.Configure(request);
            return Results.Json(service.Connection());
        });

        live.MapDelete("/connection/key", (LiveRunService service) =>
        {
            service.ForgetKey();
            return Results.Json(service.Connection());
        });

        live.MapPost("/connection/test", async (LiveConfirmRequest request, LiveRunService service, CancellationToken cancellationToken) =>
            request.Confirm == true
                ? Results.Json(await service.TestAsync(cancellationToken))
                : Results.BadRequest(new { error = "Not sent: the test is a real, billed request and was not confirmed." }));

        // ---- experiment

        live.MapGet("/options", (LiveRunService service) => Results.Json(new
        {
            methods = ModelSync.Research.Selection.SelectionMethods.All,
            optimizationMethods = ModelSync.Research.Selection.SelectionMethods.V2,
            // What the optimization settings can be, their defaults, and the versions a run is identified by.
            optimization = new
            {
                profileGates = new[] { "report-only", "strict" },
                repairs = new[] { "none", "dependency-aware" },
                decisionProtocols = new[] { "v1", "v2" },
                lexicons = new[] { "placeholder", "category-only" },
                packings = ModelSync.Research.Context.PackingModes.All,
                defaults = new
                {
                    packing = new ModelSync.Research.Pipeline.OptimizationOptions().Packing,
                    maxTasksPerPack = new ModelSync.Research.Pipeline.OptimizationOptions().MaxTasksPerPack,
                    retrievalRounds = new ModelSync.Research.Context.RetrievalPolicy().MaxRounds,
                    retrievalTurns = new ModelSync.Research.Context.RetrievalPolicy().MaxTurns,
                    retrievalInputCap = new ModelSync.Research.Context.RetrievalPolicy().MaxCumulativeInputTokens
                },
                versions = new
                {
                    bundles = ModelSync.Research.Selection.BundleView.Version,
                    analysisProtocol = ModelSync.Research.Context.CompactContextBuilder.Protocol,
                    selector = ModelSync.Research.Selection.HybridPolicy.Version,
                    selectorPolicyHash = new ModelSync.Research.Selection.HybridPolicy().Hash,
                    profile = ModelSync.Research.Resolution.ProfileOptions.ProfileId,
                    decisionProtocol = ModelSync.Research.Resolution.DecisionProtocols.V2,
                    canonicalFindings = ModelSync.Research.Evaluation.FindingCanonicalizer.Version,
                    analysisPromptV2 = ResearchContracts.Hash(ResearchContracts.AnalysisPromptV2),
                    analysisSchemaV2 = ResearchContracts.Hash(ResearchContracts.AnalysisSchemaV2),
                    categoryOnlyLexicon = ResearchContracts.Hash(ResearchContracts.CategoryOnlyLexicon)
                }
            },
            cases = LiveRunService.CaseSelectors,
            providers = new[] { ProviderModes.Live, ProviderModes.Mock }
        }));

        // What the experiment would send at most. Calls nothing.
        live.MapPost("/plan", (LiveExperimentRequest request, LiveRunService service) =>
        {
            var plan = service.Plan(request);
            return Results.Json(new
            {
                plan.ExperimentId, plan.DefinitionHash, plan.Cases, plan.Methods, plan.Repetitions, plan.PlannedRuns, plan.RunsWithCalls,
                plan.MinCalls, plan.MaxCalls, plan.DetectionInputTokens, plan.MaxTokens, plan.PerRunBudget, plan.ExperimentBudget,
                plan.FitsExperimentBudget, runsExceedingPerRunBudget = plan.RunsExceedingPerRunBudget.Count, plan.Basis,
                byMethod = plan.Runs.GroupBy(r => r.Method).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new
                {
                    method = g.Key,
                    runs = g.Count(),
                    readyTasks = g.Sum(r => r.ReadyTasks),
                    contextLimitTasks = g.Sum(r => r.ContextLimitTasks),
                    minCalls = g.Sum(r => r.MinCalls),
                    maxCalls = g.Sum(r => r.MaxCalls),
                    detectionInputTokens = g.Sum(r => r.DetectionInputTokens),
                    maxTokens = g.Sum(r => r.MaxTokens)
                })
            });
        });

        live.MapPost("/runs", (LiveExperimentRequest request, LiveRunService service) =>
            Results.Json(service.Start(request, resume: false).Snapshot(), statusCode: StatusCodes.Status202Accepted));

        live.MapGet("/runs/current", (LiveRunService service) =>
            service.Current is { } run ? Results.Json(run.Snapshot()) : Results.Json(new { state = "NONE" }));

        live.MapPost("/runs/current/cancel", (LiveRunService service) =>
        {
            if (service.Current is not { Finished: false } run)
            {
                return Results.BadRequest(new { error = "Nothing is running." });
            }

            // The run in flight ends as INTERRUPTED and stays in the records; resume continues after it.
            run.Cancellation.Cancel();
            return Results.Json(run.Snapshot());
        });

        // ---- sessions

        live.MapGet("/sessions", (LiveRunService service) => Results.Json(service.Sessions()));

        live.MapGet("/sessions/{name}", (string name, LiveRunService service) =>
            Results.Json(service.SessionSummary(service.SessionDirectory(name), withRuns: true)));

        // Continues a stored session with the settings it was started with. Needs the confirmation again.
        live.MapPost("/sessions/{name}/resume", (string name, LiveConfirmRequest request, LiveRunService service) =>
        {
            var stored = service.StoredRequest(service.SessionDirectory(name))
                ?? throw new InvalidOperationException("This session has no stored settings (it was not started from this page); resume it with the CLI.");
            return Results.Json(service.Start(stored with { Confirm = request.Confirm }, resume: true).Snapshot(), statusCode: StatusCodes.Status202Accepted);
        });
    }
}

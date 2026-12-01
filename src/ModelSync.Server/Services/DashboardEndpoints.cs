using ModelSync.Core;
using ModelSync.Research.Selection;

namespace ModelSync.Server.Services;

/// <summary>
/// The JSON API behind the web frontend's collaboration views: operation
/// tree, workspaces, models, pairwise conflict awareness, and the native
/// update/commit actions. The frontend itself is a static single-page app
/// served from <c>wwwroot</c>; it only ever talks to these endpoints.
/// </summary>
public static class DashboardEndpoints
{
    public static void MapDashboard(this WebApplication app)
    {
        app.MapGet("/health", () => "ModelSync server is running.");

        app.MapGet("/api/workspaces", (ModelService service) =>
            Results.Json(service.Workspaces.OrderBy(w => w, StringComparer.Ordinal)));

        // One row per workspace: how far it is ahead of / behind the public branch.
        app.MapGet("/api/overview", (ModelService service) =>
        {
            var tree = service.Tree;
            var snapshot = tree.Snapshot();
            var workspaces = service.Workspaces.OrderBy(w => w, StringComparer.Ordinal).Select(id =>
            {
                var isPublic = id == ModelService.PublicWorkspaceId;
                var lca = isPublic ? tree.Head(id) : tree.Lca(id, ModelService.PublicWorkspaceId);
                var ahead = isPublic ? 0 : tree.PathBetween(lca, tree.Head(id)).Count;
                var behind = isPublic ? 0 : tree.PathBetween(lca, tree.Head(ModelService.PublicWorkspaceId)).Count;
                return new
                {
                    id,
                    isPublic,
                    head = tree.Head(id).ToString("N"),
                    operations = tree.PathFromRoot(id).Count,
                    ahead,
                    behind,
                    elements = service.Checkout(id).Elements.Count()
                };
            }).ToList();

            var operations = snapshot.Nodes.Values.Where(n => n.Operation.Type != OperationType.Root).ToList();
            return Results.Json(new
            {
                workspaces,
                totalOperations = operations.Count,
                resolutionOperations = operations.Count(n => n.Operation.IsResolution),
                publicOperations = tree.PathFromRoot(ModelService.PublicWorkspaceId).Count
            });
        });

        app.MapGet("/api/tree", (ModelService service) =>
        {
            var snapshot = service.Tree.Snapshot();
            var heads = snapshot.Heads.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
            var nodes = snapshot.Nodes.Values.Select(node => new
            {
                id = node.Id.ToString(),
                parent = node.Parent?.ToString(),
                children = node.Children.Select(c => c.ToString()),
                label = node.Operation.ToString(),
                type = node.Operation.Type.ToString(),
                element = node.Operation.ElementId,
                workspace = node.Operation.WorkspaceId,
                isResolution = node.Operation.IsResolution,
                heads = snapshot.Heads.Where(h => h.Value == node.Id).Select(h => h.Key)
            });

            return Results.Json(new { root = snapshot.RootId.ToString(), heads, nodes });
        });

        app.MapGet("/api/model/{workspaceId}", (string workspaceId, bool? tombstones, ModelService service) =>
        {
            var model = service.Checkout(workspaceId);
            return Results.Json(new { workspace = workspaceId, elements = ModelDto.Elements(model, tombstones == true) });
        });

        app.MapGet("/api/conflicts", (string a, string b, ConflictAwarenessService awareness) =>
            Results.Json(awareness.GetConflicts(a, b).Select(ConflictDto)));

        // Pairwise awareness matrix: who is on a collision course with whom, before anyone merges.
        app.MapGet("/api/awareness", (ModelService service, ConflictAwarenessService awareness) =>
        {
            var ids = service.Workspaces.OrderBy(w => w, StringComparer.Ordinal).ToList();
            var pairs = new List<object>();
            for (var i = 0; i < ids.Count; i++)
            {
                for (var j = i + 1; j < ids.Count; j++)
                {
                    var conflicts = awareness.GetConflicts(ids[i], ids[j]);
                    pairs.Add(new
                    {
                        a = ids[i],
                        b = ids[j],
                        real = conflicts.Count(c => c.Severity == ConflictSeverity.Real),
                        pseudo = conflicts.Count(c => c.Severity == ConflictSeverity.Pseudo),
                        conflicts = conflicts.Select(ConflictDto)
                    });
                }
            }

            return Results.Json(new { workspaces = ids, pairs });
        });

        // Native protocol actions (the same calls a gRPC client makes).
        app.MapPost("/api/workspaces/{workspaceId}/update", (string workspaceId, string? strategy, ModelService service) =>
        {
            try
            {
                var result = service.Update(workspaceId,
                    strategy == "ParentWins" ? ResolutionStrategy.ParentWins : ResolutionStrategy.ChildWins);
                return Results.Json(new
                {
                    upToDate = result.WasUpToDate,
                    pulled = result.PublicOperations.Count,
                    conflicts = result.Conflicts.Count,
                    strategy = strategy == "ParentWins" ? "ParentWins" : "ChildWins",
                    conflictDetails = result.Conflicts.Select(c => EditorEndpoints.ConflictDto(c, "public", workspaceId)),
                    resolutions = result.ResolutionOperations.Select(o => o.ToString())
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/workspaces/{workspaceId}/commit", (string workspaceId, ModelService service) =>
        {
            try
            {
                var result = service.Commit(workspaceId);
                return Results.Json(new { success = result.Success, reason = result.Reason, committed = result.CommittedOperations.Count });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Demo scenarios, seeded through the regular API and only into an empty server.
        app.MapPost("/api/demo/seed", (string? scenario, ModelService service) =>
        {
            var seeded = scenario == "components" ? DemoDataSeeder.Seed(service) : DemoDataSeeder.SeedCarWindow(service);
            return Results.Json(new { seeded, reason = seeded ? null : "The server already has a history; demo data is only seeded into an empty server." });
        });
    }

    private static object ConflictDto(Conflict conflict) => new
    {
        category = conflict.Category.ToString(),
        mergeType = conflict.MergeType.ToString().ToUpperInvariant(),
        severity = conflict.Severity.ToString(),
        policy = conflict.Policy.ToString(),
        requiresResolution = conflict.RequiresResolution,
        key = conflict.ConflictKey,
        parent = conflict.ParentOperation.ToString(),
        child = conflict.ChildOperation.ToString()
    };
}

/// <summary>Shared JSON projection of a materialized model.</summary>
public static class ModelDto
{
    /// <summary>Elements with their properties rendered as text (optionally including tombstoned elements).</summary>
    public static IEnumerable<object> Elements(ModelState model, bool includeTombstones = false) =>
        (includeTombstones ? model.AllElements.Values : model.Elements)
        .OrderBy(e => e.Id, StringComparer.Ordinal)
        .Select(element => new
        {
            id = element.Id,
            type = element.TypeId,
            alive = element.IsAlive,
            properties = element.Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(property => new
                {
                    name = property.Name,
                    cardinality = property.Cardinality.ToString(),
                    text = StateDiff.Render(property)
                })
                .Where(p => p.text is not null)
        });
}

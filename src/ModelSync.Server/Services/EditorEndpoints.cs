using System.Globalization;
using System.Text.RegularExpressions;
using ModelSync.Core;

namespace ModelSync.Server.Services;

/// <summary>One operation as the frontend sends it; turned into a native <see cref="Operation"/>.</summary>
public sealed record OperationRequest(
    string? Type, string? Element, string? ElementType, string? Property, ValueRequest? Value, string? Key, string? Item, string? After);

/// <summary>A typed value: kind is a <see cref="ValueKind"/> name, content its text form.</summary>
public sealed record ValueRequest(string? Kind, string? Content);

public sealed record OperationsRequest(IReadOnlyList<OperationRequest>? Operations);

public sealed record WorkspaceRequest(string? Id);

/// <summary>
/// The JSON API behind the frontend's workspace editor: create, reset and remove workspaces,
/// read a workspace as editable structure, and apply operations to it.
///
/// Every change goes through <see cref="ModelService"/> exactly as a gRPC client's would —
/// one native operation per edit, validated by the service. The endpoints add no merge logic
/// and no second way to change a model; update and commit stay the existing endpoints. The
/// public workspace is read-only here: it changes only through commits.
/// </summary>
public static partial class EditorEndpoints
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,39}$")]
    private static partial Regex WorkspaceName();

    public static void MapEditor(this WebApplication app)
    {
        const string publicId = ModelService.PublicWorkspaceId;

        IResult Guard(Func<IResult> action)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }

        IResult? Unknown(ModelService service, string workspaceId) => service.Tree.HasWorkspace(workspaceId)
            ? null
            : Results.NotFound(new { error = $"There is no workspace '{workspaceId}'." });

        // ---- workspaces: create, reset, remove

        app.MapPost("/api/workspaces", (WorkspaceRequest request, ModelService service) => Guard(() =>
        {
            var id = (request.Id ?? "").Trim();
            if (!WorkspaceName().IsMatch(id) || id == publicId)
            {
                return Results.BadRequest(new
                {
                    error = "A workspace name starts with a letter or digit and has up to 40 letters, digits, '.', '_' or '-'. 'P' is the public workspace."
                });
            }

            if (service.Tree.HasWorkspace(id))
            {
                return Results.Conflict(new { error = $"Workspace '{id}' already exists." });
            }

            service.Checkout(id);
            return Results.Json(new { id }, statusCode: StatusCodes.Status201Created);
        }));

        app.MapDelete("/api/workspaces/{workspaceId}", (string workspaceId, ModelService service) => Guard(() =>
        {
            if (Unknown(service, workspaceId) is { } missing)
            {
                return missing;
            }

            var discarded = service.RemoveWorkspace(workspaceId);
            return Results.Json(new { removed = workspaceId, discarded = discarded.Select(o => o.ToString()) });
        }));

        // Discards the unpublished operations: the workspace starts again at the public head.
        app.MapPost("/api/workspaces/{workspaceId}/reset", (string workspaceId, ModelService service) => Guard(() =>
        {
            if (Unknown(service, workspaceId) is { } missing)
            {
                return missing;
            }

            var discarded = service.RemoveWorkspace(workspaceId);
            service.Checkout(workspaceId);
            return Results.Json(new { reset = workspaceId, discarded = discarded.Select(o => o.ToString()) });
        }));

        // ---- one workspace, as the editor shows it

        app.MapGet("/api/editor/{workspaceId}", (string workspaceId, ModelService service, ConflictAwarenessService awareness) => Guard(() =>
        {
            if (Unknown(service, workspaceId) is { } missing)
            {
                return missing;
            }

            var tree = service.Tree;
            var isPublic = workspaceId == publicId;
            var model = service.Checkout(workspaceId);
            var lca = isPublic ? tree.Head(publicId) : tree.Lca(workspaceId, publicId);
            var unpublished = isPublic ? Array.Empty<Operation>() : tree.PathBetween(lca, tree.Head(workspaceId));
            var incoming = isPublic ? Array.Empty<Operation>() : tree.PathBetween(lca, tree.Head(publicId));
            var pending = isPublic ? Array.Empty<Conflict>() : awareness.GetConflicts(publicId, workspaceId);

            var typeUse = model.Elements.Where(e => e.TypeId is not null)
                .GroupBy(e => e.TypeId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            return Results.Json(new
            {
                workspace = workspaceId,
                isPublic,
                ahead = unpublished.Count,
                behind = incoming.Count,
                elements = model.AllElements.Values.OrderBy(e => e.Id, StringComparer.Ordinal).Select(e => new
                {
                    id = e.Id,
                    type = e.TypeId,
                    alive = e.IsAlive,
                    name = e.GetProperty("name")?.SingleValue?.Content,
                    instances = typeUse.GetValueOrDefault(e.Id),
                    properties = e.Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal).Select(PropertyDto).Where(p => p is not null)
                }),
                unpublished = unpublished.Select(OperationDto),
                incoming = incoming.Select(OperationDto),
                pendingConflicts = pending.Select(c => ConflictDto(c, "public", workspaceId))
            });
        }));

        // ---- edits: one native operation each

        app.MapPost("/api/workspaces/{workspaceId}/operations", (string workspaceId, OperationsRequest request, ModelService service) =>
        {
            if (workspaceId == publicId)
            {
                return Results.BadRequest(new { error = "The public workspace changes only through commits. Edit a private workspace and commit it." });
            }

            if (Unknown(service, workspaceId) is { } missing)
            {
                return missing;
            }

            var applied = new List<string>();
            try
            {
                foreach (var item in request.Operations ?? Array.Empty<OperationRequest>())
                {
                    var operation = ToOperation(item, workspaceId);
                    if (operation.Type == OperationType.CreateElement && service.GetModel(workspaceId).GetElement(operation.ElementId) is not null)
                    {
                        throw new InvalidOperationException($"Element '{operation.ElementId}' already exists in this workspace.");
                    }

                    applied.Add(service.Apply(workspaceId, operation).ToString());
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            {
                // Operations before the failing one are in the branch: an edit is one operation, not a transaction.
                return Results.BadRequest(new { error = ex.Message, applied });
            }

            return Results.Json(new { applied });
        });

        // ---- conflict recipes

        app.MapGet("/api/editor-recipes", () => Results.Json(ConflictRecipes.All.Select(RecipeDto)));

        app.MapPost("/api/editor-recipes/{recipeId}", (string recipeId, string? left, string? right, ModelService service, ConflictAwarenessService awareness) => Guard(() =>
        {
            if (ConflictRecipes.Find(recipeId) is not { } recipe)
            {
                return Results.NotFound(new { error = $"There is no recipe '{recipeId}'." });
            }

            foreach (var workspace in new[] { left, right })
            {
                if (string.IsNullOrWhiteSpace(workspace) || !service.Tree.HasWorkspace(workspace))
                {
                    return Results.BadRequest(new { error = "A recipe needs two existing workspaces (left and right)." });
                }
            }

            var run = ConflictRecipes.Run(service, awareness, recipe, left!, right!);
            return Results.Json(new
            {
                recipe = RecipeDto(recipe),
                element = run.Element,
                left = run.Left,
                right = run.Right,
                steps = run.Steps,
                conflicts = run.Conflicts.Select(c => ConflictDto(c, run.Left, run.Right))
            });
        }));
    }

    private static object RecipeDto(ConflictRecipe recipe) => new
    {
        id = recipe.Id,
        group = recipe.Group,
        title = recipe.Title,
        leftDoes = recipe.LeftDoes,
        rightDoes = recipe.RightDoes,
        expectedCategory = recipe.Expected.Category?.ToString(),
        expectedSeverity = recipe.Expected.Severity?.ToString(),
        note = recipe.Note
    };

    private static object OperationDto(Operation operation) => new
    {
        id = operation.Id.ToString("N")[..8],
        text = operation.ToString(),
        author = operation.WorkspaceId,
        isResolution = operation.IsResolution
    };

    /// <summary>A conflict with the two sides named after the workspaces they belong to.</summary>
    public static object ConflictDto(Conflict conflict, string parentName, string childName) => new
    {
        category = conflict.Category.ToString(),
        mergeType = conflict.MergeType.ToString().ToUpperInvariant(),
        severity = conflict.Severity.ToString(),
        policy = conflict.Policy.ToString(),
        requiresResolution = conflict.RequiresResolution,
        key = conflict.ConflictKey,
        a = parentName,
        b = childName,
        aOperation = conflict.ParentOperation.ToString(),
        bOperation = conflict.ChildOperation.ToString(),
        element = conflict.ChildOperation.ElementId
    };

    private static object ValueDto(PropertyValue value) => new { kind = value.Kind.ToString(), content = value.Content };

    /// <summary>A property in the shape of its current kind; a property that holds nothing is not listed.</summary>
    private static object? PropertyDto(PropertyState property) => property.Cardinality switch
    {
        PropertyCardinality.Single => property.SingleValue is null ? null : new
        {
            name = property.Name,
            kind = "single",
            value = ValueDto(property.SingleValue)
        },
        PropertyCardinality.UnorderedSet => new
        {
            name = property.Name,
            kind = "set",
            values = property.SetValues.OrderBy(v => v.MembershipKey, StringComparer.Ordinal).Select(ValueDto)
        },
        PropertyCardinality.Map => new
        {
            name = property.Name,
            kind = "map",
            entries = property.MapValues.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => new { key = e.Key, value = ValueDto(e.Value) })
        },
        // The whole chain, tombstones included and in chain order: a removed item still anchors inserts.
        PropertyCardinality.List => new
        {
            name = property.Name,
            kind = "list",
            items = property.ListNodes.Select(n => new { item = n.ItemId, value = ValueDto(n.Value), deleted = n.IsDeleted })
        },
        _ => null
    };

    private static Operation ToOperation(OperationRequest request, string workspaceId)
    {
        if (!Enum.TryParse<OperationType>(request.Type, ignoreCase: true, out var type) || type == OperationType.Root)
        {
            throw new ArgumentException($"Unknown operation type '{request.Type}'.");
        }

        var needsValue = type is OperationType.SetProperty or OperationType.AddSetItem or OperationType.RemoveSetItem
            or OperationType.PutMapEntry or OperationType.InsertListItem;
        if (needsValue && request.Value is null)
        {
            throw new ArgumentException($"{type} requires a value.");
        }

        return new Operation
        {
            Id = Guid.NewGuid(),
            Type = type,
            WorkspaceId = workspaceId,
            ElementId = (request.Element ?? "").Trim(),
            ElementTypeId = type == OperationType.CreateElement && !string.IsNullOrWhiteSpace(request.ElementType) ? request.ElementType.Trim() : null,
            PropertyName = string.IsNullOrWhiteSpace(request.Property) ? null : request.Property.Trim(),
            Value = needsValue ? ToValue(request.Value!) : null,
            MapKey = string.IsNullOrWhiteSpace(request.Key) ? null : request.Key.Trim(),
            // A new list item gets a fresh stable id; a given id addresses an existing item (remove, or move by re-insert).
            ItemId = type == OperationType.InsertListItem && string.IsNullOrWhiteSpace(request.Item)
                ? Guid.NewGuid().ToString("N")[..8]
                : string.IsNullOrWhiteSpace(request.Item) ? null : request.Item.Trim(),
            AfterItemId = string.IsNullOrWhiteSpace(request.After) ? null : request.After.Trim()
        };
    }

    private static PropertyValue ToValue(ValueRequest request)
    {
        var content = request.Content ?? "";
        if (!Enum.TryParse<ValueKind>(request.Kind ?? "String", ignoreCase: true, out var kind))
        {
            throw new ArgumentException($"Unknown value kind '{request.Kind}'.");
        }

        return kind switch
        {
            ValueKind.Integer => long.TryParse(content.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole)
                ? PropertyValue.Integer(whole)
                : throw new FormatException($"'{content}' is not a whole number."),
            ValueKind.Double => double.TryParse(content.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? PropertyValue.Double(number)
                : throw new FormatException($"'{content}' is not a number."),
            ValueKind.Boolean => content.Trim().ToLowerInvariant() switch
            {
                "true" => PropertyValue.Boolean(true),
                "false" => PropertyValue.Boolean(false),
                _ => throw new FormatException($"'{content}' is neither true nor false.")
            },
            ValueKind.Reference => string.IsNullOrWhiteSpace(content)
                ? throw new ArgumentException("A reference needs the id of the element it points at.")
                : PropertyValue.Reference(content.Trim()),
            _ => new PropertyValue(kind, content)
        };
    }
}

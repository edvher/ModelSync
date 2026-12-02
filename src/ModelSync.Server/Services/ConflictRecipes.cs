using ModelSync.Core;

namespace ModelSync.Server.Services;

/// <summary>What the native detector is expected to report for a recipe, when one workspace meets the other's edit.</summary>
/// <param name="Category">The conflict category, or <c>null</c> when the edits merge without a native conflict.</param>
/// <param name="Severity">Real or pseudo; <c>null</c> together with <paramref name="Category"/>.</param>
public sealed record RecipeExpectation(ConflictCategory? Category, ConflictSeverity? Severity);

/// <summary>
/// A small, named pair of concurrent edits that leads to one particular kind of conflict —
/// so a conflict can be produced from the frontend with one click and then merged by hand.
/// </summary>
/// <param name="Id">Stable id (URL segment).</param>
/// <param name="Group">Heading the recipe is listed under.</param>
/// <param name="Title">Short name.</param>
/// <param name="LeftDoes">What the left workspace does, in words.</param>
/// <param name="RightDoes">What the right workspace does, in words.</param>
/// <param name="Expected">What the native detector should report. Checked by a test, and shown next to what it really reports.</param>
/// <param name="Note">What to look at when merging.</param>
public sealed record ConflictRecipe(
    string Id, string Group, string Title, string LeftDoes, string RightDoes, RecipeExpectation Expected, string Note,
    Func<string, IEnumerable<Operation>> Base,
    Func<string, IEnumerable<Operation>> Left,
    Func<string, IEnumerable<Operation>> Right);

/// <summary>The outcome of running a recipe.</summary>
public sealed record RecipeRun(ConflictRecipe Recipe, string Element, string Left, string Right, IReadOnlyList<string> Steps, IReadOnlyList<Conflict> Conflicts);

/// <summary>
/// The conflict recipes of the workspace editor.
///
/// A recipe uses nothing but the public workspace API — checkout, apply, update, commit — so
/// what it leaves behind is indistinguishable from two people having typed the same edits.
/// It publishes a fresh base element through a temporary workspace (so that no pending work
/// of the two workspaces is published as a side effect), lets both workspaces pull it, and
/// then applies one edit on each side. Nothing is merged: committing one workspace and
/// updating the other is left to the user, because that is the part worth watching.
/// </summary>
public static class ConflictRecipes
{
    private static Operation Op(OperationType type, string element, string? property = null, PropertyValue? value = null,
        string? key = null, string? item = null, string? after = null, string? elementType = null) => new()
    {
        Id = Guid.NewGuid(),
        Type = type,
        ElementId = element,
        ElementTypeId = elementType,
        PropertyName = property,
        Value = value,
        MapKey = key,
        ItemId = item,
        AfterItemId = after
    };

    private static PropertyValue S(string text) => PropertyValue.String(text);

    private static IEnumerable<Operation> Named(string e, string name) => new[]
    {
        Op(OperationType.CreateElement, e),
        Op(OperationType.SetProperty, e, "name", S(name))
    };

    private static IEnumerable<Operation> WithSteps(string e, params string[] steps)
    {
        yield return Op(OperationType.CreateElement, e);
        yield return Op(OperationType.SetProperty, e, "name", S("Procedure"));
        string? previous = null;
        foreach (var step in steps)
        {
            yield return Op(OperationType.InsertListItem, e, "steps", S(step), item: step, after: previous);
            previous = step;
        }
    }

    private static Operation[] One(Operation operation) => new[] { operation };

    public static readonly IReadOnlyList<ConflictRecipe> All = new ConflictRecipe[]
    {
        new("single-value", "Single value", "Both change the same value",
            "sets name to “TemperatureSensor”", "sets name to “HeatSensor”",
            new(ConflictCategory.SingleValue, ConflictSeverity.Real),
            "A real conflict: the update needs a winner. The loser's operation stays in the history; a resolution operation re-asserts the winner.",
            e => Named(e, "Sensor"),
            e => One(Op(OperationType.SetProperty, e, "name", S("TemperatureSensor"))),
            e => One(Op(OperationType.SetProperty, e, "name", S("HeatSensor")))),

        new("same-value", "Single value", "Both set the same value",
            "sets name to “Thermometer”", "sets name to “Thermometer”",
            new(ConflictCategory.SingleValue, ConflictSeverity.Pseudo),
            "A pseudo conflict: both sides agree, so it is reported for awareness and needs no winner.",
            e => Named(e, "Sensor"),
            e => One(Op(OperationType.SetProperty, e, "name", S("Thermometer"))),
            e => One(Op(OperationType.SetProperty, e, "name", S("Thermometer")))),

        new("independent", "Single value", "Different properties — no conflict",
            "sets name", "sets unit",
            new(null, null),
            "The contrast case: edits to different properties of one element merge without any conflict.",
            e => Named(e, "Sensor"),
            e => One(Op(OperationType.SetProperty, e, "name", S("TemperatureSensor"))),
            e => One(Op(OperationType.SetProperty, e, "unit", S("°C")))),

        new("delete-vs-modify", "Element lifecycle", "Delete against modify",
            "deletes the element", "renames it",
            new(ConflictCategory.ElementExistence, ConflictSeverity.Real),
            "If the delete wins the element stays a tombstone (the rename is kept under it); if the modification wins the delete is inverted into a re-create.",
            e => Named(e, "Valve"),
            e => One(Op(OperationType.DeleteElement, e)),
            e => One(Op(OperationType.SetProperty, e, "name", S("SafetyValve")))),

        new("delete-vs-delete", "Element lifecycle", "Both delete",
            "deletes the element", "deletes the element",
            new(ConflictCategory.ElementExistence, ConflictSeverity.Pseudo),
            "A pseudo conflict: the outcome is the same on both sides.",
            e => Named(e, "Valve"),
            e => One(Op(OperationType.DeleteElement, e)),
            e => One(Op(OperationType.DeleteElement, e))),

        new("set-remove-vs-add", "Set", "Remove against add of one member",
            "removes “draft” from tags", "adds “draft” to tags again",
            new(ConflictCategory.SetMembership, ConflictSeverity.Pseudo),
            "Never a real conflict, but not commutative either: a resolution operation enforces the winner's membership.",
            e => Named(e, "Document").Append(Op(OperationType.AddSetItem, e, "tags", S("draft"))),
            e => One(Op(OperationType.RemoveSetItem, e, "tags", S("draft"))),
            e => One(Op(OperationType.AddSetItem, e, "tags", S("draft")))),

        new("map-put-vs-put", "Map", "Both change the same key",
            "puts hours[mon] = 10–12", "puts hours[mon] = 14–16",
            new(ConflictCategory.MapEntry, ConflictSeverity.Real),
            "A real conflict on one map key; other keys are unaffected.",
            e => Named(e, "Teacher").Append(Op(OperationType.PutMapEntry, e, "hours", S("9–11"), key: "mon")),
            e => One(Op(OperationType.PutMapEntry, e, "hours", S("10–12"), key: "mon")),
            e => One(Op(OperationType.PutMapEntry, e, "hours", S("14–16"), key: "mon"))),

        new("list-same-position", "List", "Both insert at the same position",
            "inserts “check” after “open”", "inserts “log” after “open”",
            new(ConflictCategory.ListOrder, ConflictSeverity.Real),
            "No insert is lost; the winner only decides which of the two comes first.",
            e => WithSteps(e, "open", "close"),
            e => One(Op(OperationType.InsertListItem, e, "steps", S("check"), item: "check", after: "open")),
            e => One(Op(OperationType.InsertListItem, e, "steps", S("log"), item: "log", after: "open"))),

        new("list-move-vs-move", "List", "Both move the same item",
            "moves “open” behind “close”", "moves “open” behind “done”",
            new(ConflictCategory.ListOrder, ConflictSeverity.Real),
            "A move is a re-executed insert of an existing item; two different target positions conflict.",
            e => WithSteps(e, "open", "close", "done"),
            e => One(Op(OperationType.InsertListItem, e, "steps", S("open"), item: "open", after: "close")),
            e => One(Op(OperationType.InsertListItem, e, "steps", S("open"), item: "open", after: "done"))),

        new("list-anchor-deleted", "List", "Insert after an item the other side removed",
            "removes “open”", "inserts “log” after “open”",
            new(ConflictCategory.ListAnchorDeleted, ConflictSeverity.Real),
            "Resolved without a choice: the insert is re-anchored to the closest alive predecessor. For list items, delete wins.",
            e => WithSteps(e, "open", "close"),
            e => One(Op(OperationType.RemoveListItem, e, "steps", item: "open")),
            e => One(Op(OperationType.InsertListItem, e, "steps", S("log"), item: "log", after: "open"))),

        new("list-anchor-moved", "List", "Insert after an item the other side moved",
            "moves “open” behind “close”", "inserts “log” after “open”",
            new(ConflictCategory.ListAnchorMoved, ConflictSeverity.Real),
            "Resolved without a choice: the dependent insert is re-executed so that it still follows its anchor.",
            e => WithSteps(e, "open", "close"),
            e => One(Op(OperationType.InsertListItem, e, "steps", S("open"), item: "open", after: "close")),
            e => One(Op(OperationType.InsertListItem, e, "steps", S("log"), item: "log", after: "open"))),

        new("type-deleted-vs-instance", "Metamodel", "Type deleted, instance created — no native conflict",
            "deletes the type element", "creates an instance of that type",
            new(null, null),
            "The syntactic detector sees no conflict: the merge leaves an instance whose type is a tombstone. This is the kind of interaction the research pipeline looks for.",
            e => Named(e, "SensorType"),
            e => One(Op(OperationType.DeleteElement, e)),
            e => new[]
            {
                Op(OperationType.CreateElement, e + "-instance", elementType: e),
                Op(OperationType.SetProperty, e + "-instance", "name", S("sensor1"))
            })
    };

    public static ConflictRecipe? Find(string id) => All.FirstOrDefault(r => r.Id == id);

    /// <summary>
    /// Runs a recipe on two private workspaces. Refuses when one of them has a conflict with the
    /// public branch that needs a winner: pulling the base element would then merge that conflict
    /// with a default strategy behind the user's back.
    /// </summary>
    public static RecipeRun Run(ModelService service, ConflictAwarenessService awareness, ConflictRecipe recipe, string left, string right)
    {
        const string publicId = ModelService.PublicWorkspaceId;
        if (left == right)
        {
            throw new ArgumentException("A recipe needs two different workspaces.");
        }

        if (left == publicId || right == publicId)
        {
            throw new ArgumentException("A recipe edits two private workspaces; the public workspace changes only through commits.");
        }

        foreach (var workspace in new[] { left, right })
        {
            service.Checkout(workspace);
            if (awareness.GetConflicts(publicId, workspace).Any(c => c.RequiresResolution))
            {
                throw new InvalidOperationException(
                    $"Workspace '{workspace}' has a conflict with the public branch that needs a winner. Update it first, so the recipe does not merge it for you.");
            }
        }

        // A fresh element id that no replica has seen, tombstones included.
        var models = new[] { publicId, left, right }.Select(service.GetModel).ToList();
        var number = 1;
        string element;
        do
        {
            element = $"demo-{number++}";
        }
        while (models.Any(m => m.AllElements.Keys.Any(id => id == element || id.StartsWith(element + "-", StringComparison.Ordinal))));

        var steps = new List<string>();
        void Apply(string workspace, IEnumerable<Operation> operations, string label)
        {
            foreach (var operation in operations)
            {
                var applied = service.Apply(workspace, operation with { WorkspaceId = workspace, Timestamp = DateTimeOffset.UtcNow });
                steps.Add($"{label}: {applied}");
            }
        }

        var setup = $"recipe-setup-{Guid.NewGuid():N}"[..21];
        service.Checkout(setup);
        try
        {
            Apply(setup, recipe.Base(element), "public (base)");
            service.Commit(setup);
        }
        finally
        {
            service.RemoveWorkspace(setup);
        }

        foreach (var workspace in new[] { left, right })
        {
            service.Update(workspace);
            steps.Add($"{workspace}: updated to the public head");
        }

        Apply(left, recipe.Left(element), left);
        Apply(right, recipe.Right(element), right);

        return new RecipeRun(recipe, element, left, right, steps, awareness.GetConflicts(left, right));
    }
}

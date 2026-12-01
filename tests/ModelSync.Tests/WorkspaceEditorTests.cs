using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelSync.Core;
using ModelSync.Server.Services;
using Xunit;

namespace ModelSync.Tests;

/// <summary>
/// The workspace editor's API: everything the frontend page does — creating, resetting and
/// removing workspaces, editing with every operation kind, merging — and the conflict recipes.
/// </summary>
public class WorkspaceEditorTests
{
    private const string P = ModelService.PublicWorkspaceId;

    private static object Value(string content, string kind = "String") => new { kind, content };

    private static Task<HttpResponseMessage> Edit(HttpClient client, string workspace, params object[] operations) =>
        client.PostAsJsonAsync($"/api/workspaces/{workspace}/operations", new { operations });

    private static async Task<JsonElement> Json(Task<HttpResponseMessage> response)
    {
        var message = await response;
        var body = await message.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(message.IsSuccessStatusCode, $"{(int)message.StatusCode}: {body}");
        return body;
    }

    private static JsonElement Element(JsonElement state, string id) =>
        state.GetProperty("elements").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);

    private static JsonElement Property(JsonElement state, string element, string name) =>
        Element(state, element).GetProperty("properties").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);

    public static TheoryData<string> RecipeIds()
    {
        var data = new TheoryData<string>();
        foreach (var recipe in ConflictRecipes.All)
        {
            data.Add(recipe.Id);
        }

        return data;
    }

    [Fact]
    public async Task Workspaces_CanBeCreated_Reset_AndRemoved()
    {
        await using var server = new WebApplicationFactory<Program>();
        var client = server.CreateClient();

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/workspaces", new { id = "alice" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/workspaces", new { id = "alice" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces", new { id = "P" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces", new { id = "has space" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces", new { id = "" })).StatusCode);

        await Json(Edit(client, "alice",
            new { type = "CreateElement", element = "e" },
            new { type = "SetProperty", element = "e", property = "name", value = Value("draft") }));

        // Reset: the unpublished operations are gone, the workspace is still there, at the public head.
        var reset = await Json(client.PostAsync("/api/workspaces/alice/reset", null));
        Assert.Equal(2, reset.GetProperty("discarded").GetArrayLength());
        var state = await Json(client.GetAsync("/api/editor/alice"));
        Assert.Equal(0, state.GetProperty("ahead").GetInt32());
        Assert.Equal(0, state.GetProperty("elements").GetArrayLength());

        var removed = await Json(client.DeleteAsync("/api/workspaces/alice"));
        Assert.Equal("alice", removed.GetProperty("removed").GetString());
        var workspaces = await client.GetFromJsonAsync<string[]>("/api/workspaces");
        Assert.Equal(new[] { P }, workspaces);

        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/api/workspaces/alice")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/editor/alice")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync("/api/workspaces/P")).StatusCode);
    }

    [Fact]
    public async Task EveryOperationKind_CanBeApplied_AndIsReadBackAsStructure()
    {
        await using var server = new WebApplicationFactory<Program>();
        var client = server.CreateClient();
        await client.PostAsJsonAsync("/api/workspaces", new { id = "alice" });

        // A metamodel element and an instance of it: types are ordinary elements.
        await Json(Edit(client, "alice",
            new { type = "CreateElement", element = "Course" },
            new { type = "SetProperty", element = "Course", property = "name", value = Value("Course") },
            new { type = "CreateElement", element = "math", elementType = "Course" },
            new { type = "SetProperty", element = "math", property = "name", value = Value("Mathematics") },
            new { type = "SetProperty", element = "math", property = "credits", value = Value("6", "Integer") },
            new { type = "SetProperty", element = "math", property = "weight", value = Value("1.5", "Double") },
            new { type = "SetProperty", element = "math", property = "open", value = Value("TRUE", "Boolean") },
            new { type = "SetProperty", element = "math", property = "kind", value = Value("Course", "Reference") },
            new { type = "AddSetItem", element = "math", property = "tags", value = Value("core") },
            new { type = "AddSetItem", element = "math", property = "tags", value = Value("year1") },
            new { type = "RemoveSetItem", element = "math", property = "tags", value = Value("year1") },
            new { type = "PutMapEntry", element = "math", property = "hours", key = "mon", value = Value("9-11") },
            new { type = "PutMapEntry", element = "math", property = "hours", key = "tue", value = Value("9-11") },
            new { type = "RemoveMapEntry", element = "math", property = "hours", key = "tue" },
            new { type = "InsertListItem", element = "math", property = "topics", item = "t1", value = Value("algebra") },
            new { type = "InsertListItem", element = "math", property = "topics", item = "t2", after = "t1", value = Value("analysis") },
            new { type = "InsertListItem", element = "math", property = "topics", after = "t2", value = Value("geometry") },
            new { type = "RemoveListItem", element = "math", property = "topics", item = "t2" },
            new { type = "SetProperty", element = "math", property = "room", value = Value("A1") },
            new { type = "UnsetProperty", element = "math", property = "room" }));

        var state = await Json(client.GetAsync("/api/editor/alice"));
        Assert.Equal(20, state.GetProperty("ahead").GetInt32());
        Assert.Equal(1, Element(state, "Course").GetProperty("instances").GetInt32());
        Assert.Equal("Course", Element(state, "math").GetProperty("type").GetString());
        Assert.Equal("Mathematics", Element(state, "math").GetProperty("name").GetString());

        Assert.Equal("Integer", Property(state, "math", "credits").GetProperty("value").GetProperty("kind").GetString());
        Assert.Equal("1.5", Property(state, "math", "weight").GetProperty("value").GetProperty("content").GetString());
        Assert.Equal("true", Property(state, "math", "open").GetProperty("value").GetProperty("content").GetString());
        Assert.Equal("Reference", Property(state, "math", "kind").GetProperty("value").GetProperty("kind").GetString());
        Assert.Equal(new[] { "core" }, Property(state, "math", "tags").GetProperty("values").EnumerateArray().Select(v => v.GetProperty("content").GetString()));
        Assert.Equal(new[] { "mon" }, Property(state, "math", "hours").GetProperty("entries").EnumerateArray().Select(v => v.GetProperty("key").GetString()));

        // The list is the whole chain: the removed item is still there, marked, in its position.
        var topics = Property(state, "math", "topics").GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(new[] { "algebra", "analysis", "geometry" }, topics.Select(t => t.GetProperty("value").GetProperty("content").GetString()));
        Assert.Equal(new[] { false, true, false }, topics.Select(t => t.GetProperty("deleted").GetBoolean()));
        Assert.False(string.IsNullOrEmpty(topics[2].GetProperty("item").GetString()));

        // An unset single value holds nothing and is not listed.
        Assert.DoesNotContain(Element(state, "math").GetProperty("properties").EnumerateArray(), p => p.GetProperty("name").GetString() == "room");

        // Delete is soft: the element stays, as a tombstone, and can be created again.
        await Json(Edit(client, "alice", new { type = "DeleteElement", element = "math" }));
        Assert.False(Element(await Json(client.GetAsync("/api/editor/alice")), "math").GetProperty("alive").GetBoolean());
        await Json(Edit(client, "alice", new { type = "CreateElement", element = "math", elementType = "Course" }));
        var again = await Json(client.GetAsync("/api/editor/alice"));
        Assert.True(Element(again, "math").GetProperty("alive").GetBoolean());
        Assert.Equal("Mathematics", Element(again, "math").GetProperty("name").GetString());
    }

    [Fact]
    public async Task InvalidEdits_AreRefusedWithAReason_AndChangeNothing()
    {
        await using var server = new WebApplicationFactory<Program>();
        var client = server.CreateClient();
        await client.PostAsJsonAsync("/api/workspaces", new { id = "alice" });
        await Json(Edit(client, "alice", new { type = "CreateElement", element = "e" }));

        async Task Refused(string workspace, object operation, HttpStatusCode status = HttpStatusCode.BadRequest)
        {
            var response = await Edit(client, workspace, operation);
            Assert.Equal(status, response.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()));
        }

        await Refused(P, new { type = "CreateElement", element = "x" });
        await Refused("nobody", new { type = "CreateElement", element = "x" }, HttpStatusCode.NotFound);
        await Refused("alice", new { type = "CreateElement", element = "e" });
        await Refused("alice", new { type = "CreateElement", element = " " });
        await Refused("alice", new { type = "Root", element = "e" });
        await Refused("alice", new { type = "Explode", element = "e" });
        await Refused("alice", new { type = "SetProperty", element = "missing", property = "name", value = Value("x") });
        await Refused("alice", new { type = "SetProperty", element = "e", property = "name" });
        await Refused("alice", new { type = "SetProperty", element = "e", value = Value("x") });
        await Refused("alice", new { type = "SetProperty", element = "e", property = "n", value = Value("six", "Integer") });
        await Refused("alice", new { type = "SetProperty", element = "e", property = "n", value = Value("maybe", "Boolean") });
        await Refused("alice", new { type = "SetProperty", element = "e", property = "n", value = Value("", "Reference") });
        await Refused("alice", new { type = "PutMapEntry", element = "e", property = "m", value = Value("x") });
        await Refused("alice", new { type = "InsertListItem", element = "e", property = "l", after = "nowhere", value = Value("x") });
        await Refused("alice", new { type = "RemoveListItem", element = "e", property = "l", item = "nothing" });

        var state = await Json(client.GetAsync("/api/editor/alice"));
        Assert.Equal(1, state.GetProperty("ahead").GetInt32());
        Assert.Equal(0, Element(state, "e").GetProperty("properties").GetArrayLength());

        // A batch stops at the first refused operation and says what was applied before it.
        var partial = await Edit(client, "alice",
            new { type = "SetProperty", element = "e", property = "name", value = Value("ok") },
            new { type = "SetProperty", element = "missing", property = "name", value = Value("x") },
            new { type = "SetProperty", element = "e", property = "never", value = Value("x") });
        Assert.Equal(HttpStatusCode.BadRequest, partial.StatusCode);
        Assert.Equal(1, (await partial.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("applied").GetArrayLength());
        Assert.Equal(2, (await Json(client.GetAsync("/api/editor/alice"))).GetProperty("ahead").GetInt32());
    }

    [Fact]
    public async Task AConflictMadeByHand_IsShownBeforeTheMerge_AndResolvedByTheChosenSide()
    {
        await using var server = new WebApplicationFactory<Program>();
        var client = server.CreateClient();
        await client.PostAsJsonAsync("/api/workspaces", new { id = "alice" });
        await client.PostAsJsonAsync("/api/workspaces", new { id = "bob" });

        await Json(Edit(client, "alice",
            new { type = "CreateElement", element = "e" },
            new { type = "SetProperty", element = "e", property = "name", value = Value("base") }));
        Assert.True((await Json(client.PostAsync("/api/workspaces/alice/commit", null))).GetProperty("success").GetBoolean());
        await Json(client.PostAsync("/api/workspaces/bob/update", null));

        await Json(Edit(client, "alice", new { type = "SetProperty", element = "e", property = "name", value = Value("from-alice") }));
        await Json(Edit(client, "bob", new { type = "SetProperty", element = "e", property = "name", value = Value("from-bob") }));

        // Before anyone merges: the two workspaces are on a collision course.
        var between = await Json(client.GetAsync("/api/conflicts?a=alice&b=bob"));
        Assert.Equal("SingleValue", between.EnumerateArray().Single().GetProperty("category").GetString());

        // Bob publishes first; Alice is now behind and her update would meet the conflict.
        Assert.True((await Json(client.PostAsync("/api/workspaces/bob/commit", null))).GetProperty("success").GetBoolean());
        Assert.False((await Json(client.PostAsync("/api/workspaces/alice/commit", null))).GetProperty("success").GetBoolean());
        var alice = await Json(client.GetAsync("/api/editor/alice"));
        Assert.Equal(1, alice.GetProperty("ahead").GetInt32());
        Assert.Equal(1, alice.GetProperty("behind").GetInt32());
        var pending = alice.GetProperty("pendingConflicts").EnumerateArray().Single();
        Assert.True(pending.GetProperty("requiresResolution").GetBoolean());
        Assert.Equal("public", pending.GetProperty("a").GetString());
        Assert.Contains("from-bob", pending.GetProperty("aOperation").GetString());
        Assert.Contains("from-alice", pending.GetProperty("bOperation").GetString());

        // Public wins: the update says which conflict it met and what it appended.
        var update = await Json(client.PostAsync("/api/workspaces/alice/update?strategy=ParentWins", null));
        Assert.Equal("ParentWins", update.GetProperty("strategy").GetString());
        Assert.Equal("SingleValue", update.GetProperty("conflictDetails").EnumerateArray().Single().GetProperty("category").GetString());
        Assert.Equal(1, update.GetProperty("resolutions").GetArrayLength());

        var merged = await Json(client.GetAsync("/api/editor/alice"));
        Assert.Equal("from-bob", Property(merged, "e", "name").GetProperty("value").GetProperty("content").GetString());
        Assert.Equal(0, merged.GetProperty("behind").GetInt32());
        Assert.Equal(0, merged.GetProperty("pendingConflicts").GetArrayLength());
        Assert.True((await Json(client.PostAsync("/api/workspaces/alice/commit", null))).GetProperty("success").GetBoolean());
    }

    [Theory]
    [MemberData(nameof(RecipeIds))]
    public void ARecipe_ProducesWhatItSaysItProduces(string id)
    {
        var recipe = ConflictRecipes.Find(id)!;
        var service = new ModelService();
        var awareness = new ConflictAwarenessService(service);
        service.Checkout("alice");
        service.Checkout("bob");

        var run = ConflictRecipes.Run(service, awareness, recipe, "alice", "bob");

        // Nothing was merged or published for the two workspaces, and the helper workspace is gone.
        Assert.Equal(new[] { P, "alice", "bob" }, service.Workspaces.OrderBy(w => w, StringComparer.Ordinal));
        Assert.Empty(awareness.GetConflicts(P, "alice"));
        Assert.Empty(awareness.GetConflicts(P, "bob"));
        Assert.NotNull(service.GetModel(P).GetElement(run.Element));

        if (recipe.Expected.Category is null)
        {
            Assert.Empty(run.Conflicts);
        }
        else
        {
            Assert.Contains(run.Conflicts, c => c.Category == recipe.Expected.Category && c.Severity == recipe.Expected.Severity);
            Assert.All(run.Conflicts, c => Assert.Equal(recipe.Expected.Category, c.Category));
        }

        // The merge the user is left to do: bob commits, alice's update meets the same conflicts
        // and afterwards everything converges, whichever side wins.
        foreach (var strategy in new[] { ResolutionStrategy.ChildWins, ResolutionStrategy.ParentWins })
        {
            var fresh = new ModelService();
            var freshAwareness = new ConflictAwarenessService(fresh);
            fresh.Checkout("alice");
            fresh.Checkout("bob");
            ConflictRecipes.Run(fresh, freshAwareness, recipe, "alice", "bob");

            Assert.True(fresh.Commit("bob").Success);
            var update = fresh.Update("alice", strategy);
            Assert.Equal(recipe.Expected.Category is null ? 0 : run.Conflicts.Count, update.Conflicts.Count);
            Assert.True(fresh.Commit("alice").Success);
            fresh.Update("bob");
            ModelAssert.Equivalent(fresh.GetModel(P), fresh.GetModel("alice"));
            ModelAssert.Equivalent(fresh.GetModel(P), fresh.GetModel("bob"));
        }
    }

    [Fact]
    public async Task ARecipe_RunsOnTheChosenWorkspaces_AndNeverMergesAPendingConflictForTheUser()
    {
        await using var server = new WebApplicationFactory<Program>();
        var client = server.CreateClient();
        await client.PostAsJsonAsync("/api/workspaces", new { id = "alice" });
        await client.PostAsJsonAsync("/api/workspaces", new { id = "bob" });

        var catalog = await Json(client.GetAsync("/api/editor-recipes"));
        Assert.Equal(ConflictRecipes.All.Count, catalog.GetArrayLength());

        var first = await Json(client.PostAsync("/api/editor-recipes/single-value?left=alice&right=bob", null));
        Assert.Equal("demo-1", first.GetProperty("element").GetString());
        Assert.Equal("SingleValue", first.GetProperty("conflicts").EnumerateArray().Single().GetProperty("category").GetString());

        // A second recipe gets its own element; pending private work stays private.
        var second = await Json(client.PostAsync("/api/editor-recipes/list-same-position?left=alice&right=bob", null));
        Assert.Equal("demo-2", second.GetProperty("element").GetString());
        Assert.Equal(2, (await Json(client.GetAsync("/api/editor/alice"))).GetProperty("ahead").GetInt32());
        Assert.Equal(new[] { P, "alice", "bob" }, (await client.GetFromJsonAsync<string[]>("/api/workspaces"))!);

        // Once alice has a conflict with the public branch that needs a winner, a recipe refuses to pull for her.
        await Json(client.PostAsync("/api/workspaces/bob/commit", null));
        var refused = await client.PostAsync("/api/editor-recipes/map-put-vs-put?left=alice&right=bob", null);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(2, (await Json(client.GetAsync("/api/editor/alice"))).GetProperty("ahead").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/editor-recipes/nope?left=alice&right=bob", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/editor-recipes/single-value?left=alice&right=alice", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/editor-recipes/single-value?left=alice&right=P", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/editor-recipes/single-value?left=alice&right=ghost", null)).StatusCode);
    }
}

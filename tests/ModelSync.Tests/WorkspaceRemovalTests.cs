using ModelSync.Core;
using Xunit;

namespace ModelSync.Tests;

/// <summary>
/// Removing a private workspace is administration, not a model change: the branch and its
/// unpublished operations go, and nothing a remaining replica replays is altered.
/// </summary>
public class WorkspaceRemovalTests
{
    private const string P = ModelService.PublicWorkspaceId;

    private static ModelService SeededService()
    {
        var service = new ModelService();
        service.Checkout("alice");
        service.Apply("alice", Op.Create("e"));
        service.Apply("alice", Op.Set("e", "name", "base"));
        Assert.True(service.Commit("alice").Success);
        service.Checkout("bob");
        return service;
    }

    [Fact]
    public void Removing_DiscardsTheUnpublishedOperations_AndOnlyThose()
    {
        var service = SeededService();
        var published = service.History(P).Select(o => o.Id).ToList();
        var first = service.Apply("bob", Op.Set("e", "name", "bob-1"));
        var second = service.Apply("bob", Op.Set("e", "unit", "kg"));

        var discarded = service.RemoveWorkspace("bob");

        Assert.Equal(new[] { first.Id, second.Id }, discarded.Select(o => o.Id));
        Assert.DoesNotContain("bob", service.Workspaces);
        Assert.False(service.Tree.Contains(first.Id));
        Assert.False(service.Tree.Contains(second.Id));
        Assert.All(published, id => Assert.True(service.Tree.Contains(id)));
        Assert.Equal(published, service.History(P).Select(o => o.Id));
        Assert.Throws<InvalidOperationException>(() => service.GetModel("bob"));
    }

    [Fact]
    public void Removing_LeavesEveryOtherReplicaExactlyAsItWas()
    {
        var service = SeededService();
        service.Apply("alice", Op.Set("e", "name", "alice-1"));
        service.Apply("bob", Op.Delete("e"));
        var publicBefore = service.GetModel(P).AllElements.Values.Select(e => (e.Id, e.IsAlive, e.GetProperty("name")?.SingleValue?.Content)).ToList();
        var aliceBefore = service.History("alice").Select(o => o.Id).ToList();

        service.RemoveWorkspace("bob");

        Assert.Equal(publicBefore, service.GetModel(P).AllElements.Values.Select(e => (e.Id, e.IsAlive, e.GetProperty("name")?.SingleValue?.Content)));
        Assert.Equal(aliceBefore, service.History("alice").Select(o => o.Id));
        Assert.Equal("alice-1", service.GetModel("alice").GetElement("e")!.GetProperty("name")!.SingleValue!.Content);

        // The remaining workspace still synchronizes, and a fresh replay still equals the public model.
        Assert.True(service.Commit("alice").Success);
        var fresh = new ModelState("fresh");
        fresh.ApplyAll(service.History(P));
        ModelAssert.Equivalent(service.GetModel(P), fresh);
    }

    [Fact]
    public void WhatAWorkspaceCommitted_IsPublicHistory_AndStays()
    {
        var service = SeededService();
        var committed = service.Apply("bob", Op.Set("e", "name", "from-bob"));
        Assert.True(service.Commit("bob").Success);
        var pending = service.Apply("bob", Op.Set("e", "unit", "kg"));

        var discarded = service.RemoveWorkspace("bob");

        Assert.Equal(new[] { pending.Id }, discarded.Select(o => o.Id));
        Assert.True(service.Tree.Contains(committed.Id));
        Assert.Equal("from-bob", service.GetModel(P).GetElement("e")!.GetProperty("name")!.SingleValue!.Content);
    }

    [Fact]
    public void AWorkspaceAnotherBranchWasMergedInto_KeepsTheSharedOperations()
    {
        // bob updated onto alice's commit: the public delta is on bob's path, but it is public history.
        var service = SeededService();
        service.Apply("bob", Op.Set("e", "unit", "kg"));
        service.Apply("alice", Op.Set("e", "name", "alice-2"));
        Assert.True(service.Commit("alice").Success);
        service.Update("bob");
        var publicHistory = service.History(P).Select(o => o.Id).ToList();

        var discarded = service.RemoveWorkspace("bob");

        Assert.Single(discarded);
        Assert.Equal(publicHistory, service.History(P).Select(o => o.Id));
        Assert.All(publicHistory, id => Assert.True(service.Tree.Contains(id)));
    }

    [Fact]
    public void ARemovedWorkspace_CanBeCheckedOutAgain_AtThePublicHead()
    {
        var service = SeededService();
        service.Apply("bob", Op.Delete("e"));
        service.RemoveWorkspace("bob");

        var model = service.Checkout("bob");

        Assert.Equal(service.Tree.Head(P), service.Tree.Head("bob"));
        Assert.Equal("base", model.GetElement("e")!.GetProperty("name")!.SingleValue!.Content);
    }

    [Fact]
    public void ThePublicWorkspace_AndAnUnknownOne_CannotBeRemoved()
    {
        var service = SeededService();
        Assert.Throws<InvalidOperationException>(() => service.RemoveWorkspace(P));
        Assert.Throws<InvalidOperationException>(() => service.RemoveWorkspace("nobody"));
        Assert.Throws<ArgumentException>(() => service.RemoveWorkspace(" "));
        Assert.Contains("bob", service.Workspaces);
    }
}

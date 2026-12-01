namespace ModelSync.Core;

public sealed partial class ModelService
{
    /// <summary>
    /// Removes a private workspace: its branch and its materialized model. Operations it had
    /// not committed are discarded with it; everything it committed is public history and stays.
    ///
    /// This is workspace administration, not a model change: no model of a remaining workspace
    /// is touched, no operation is appended and no history a remaining replica replays is
    /// altered. A later <see cref="Checkout"/> of the same id starts a fresh branch at the
    /// public head. A client that still holds a replica of the removed workspace is stale and
    /// has to check out again.
    /// </summary>
    /// <returns>The discarded (never published) operations, in branch order.</returns>
    public IReadOnlyList<Operation> RemoveWorkspace(string workspaceId)
    {
        ValidateWorkspaceId(workspaceId);
        if (workspaceId == PublicWorkspaceId)
        {
            throw new InvalidOperationException("The public workspace cannot be removed.");
        }

        lock (_gate)
        {
            var discarded = Tree.RemoveBranch(workspaceId);
            _models.Remove(workspaceId);
            return discarded;
        }
    }
}

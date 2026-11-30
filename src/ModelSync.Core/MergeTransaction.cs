namespace ModelSync.Core;

/// <summary>
/// A read-only, consistent view of everything a merge between one private
/// workspace and the public branch depends on, taken under the service lock.
///
/// It is the native half of the research contract's <c>freeze(workspaces)</c>:
/// both heads are pinned, both deltas are the ordered operations since the
/// branching point (LCA), and <see cref="Conflicts"/> is the unmodified output
/// of the native <see cref="ConflictDetector"/> for exactly those deltas.
/// Nothing in here is mutable; taking a snapshot never changes the service.
/// </summary>
/// <param name="WorkspaceId">The private workspace (the "child"/local side).</param>
/// <param name="BranchingPoint">The LCA of the workspace branch and the public branch.</param>
/// <param name="PublicHead">The pinned public head.</param>
/// <param name="WorkspaceHead">The pinned private head.</param>
/// <param name="BaseHistory">Operations from the tree root up to the branching point (replay yields the common base model).</param>
/// <param name="PublicDelta">Public operations after the branching point (the "parent"/remote side).</param>
/// <param name="WorkspaceDelta">Private operations after the branching point.</param>
/// <param name="Conflicts">Native conflicts between the two deltas (parent = public, child = private).</param>
public sealed record FrozenMergeState(
    string WorkspaceId,
    Guid BranchingPoint,
    Guid PublicHead,
    Guid WorkspaceHead,
    IReadOnlyList<Operation> BaseHistory,
    IReadOnlyList<Operation> PublicDelta,
    IReadOnlyList<Operation> WorkspaceDelta,
    IReadOnlyList<Conflict> Conflicts);

/// <summary>Outcome class of <see cref="ModelService.ApplyMergeTransaction"/>.</summary>
public enum MergeTransactionStatus
{
    /// <summary>The transaction was published: the branch was rebased and the resolution operations appended.</summary>
    Applied,

    /// <summary>The same transaction id was published before; nothing was duplicated.</summary>
    AlreadyApplied,

    /// <summary>A pinned head moved since the freeze; nothing was changed.</summary>
    Stale,

    /// <summary>The public branch had no new operations; there was nothing to merge and nothing was changed.</summary>
    UpToDate
}

/// <summary>Result of a decision-driven merge transaction.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Update">The update performed (same shape as <see cref="ModelService.Update"/>), when the transaction was or had been applied.</param>
/// <param name="Reason">Human-readable explanation for non-applied outcomes.</param>
public sealed record MergeTransactionResult(MergeTransactionStatus Status, UpdateResult? Update, string? Reason);

public sealed partial class ModelService
{
    /// <summary>Published transactions by id, so a retried publish is idempotent.</summary>
    private readonly Dictionary<Guid, UpdateResult> _appliedTransactions = new();

    /// <summary>
    /// Takes a consistent, read-only snapshot of the merge between
    /// <paramref name="workspaceId"/> and the public branch. This is the exact
    /// input <see cref="Update"/> would compute — exposed so that external
    /// analysis (candidate selection, plan previews) can run on pinned heads
    /// without touching the tree or any materialized model.
    /// </summary>
    public FrozenMergeState Freeze(string workspaceId)
    {
        ValidateWorkspaceId(workspaceId);
        if (workspaceId == PublicWorkspaceId)
        {
            throw new InvalidOperationException("The public workspace cannot be merged with itself.");
        }

        lock (_gate)
        {
            Checkout(workspaceId);
            var branchingPoint = Tree.Lca(workspaceId, PublicWorkspaceId);
            var publicHead = Tree.Head(PublicWorkspaceId);
            var workspaceHead = Tree.Head(workspaceId);

            var baseHistory = Tree.PathBetween(Tree.RootId, branchingPoint);
            var publicDelta = Tree.PathBetween(branchingPoint, publicHead);
            var workspaceDelta = Tree.PathBetween(branchingPoint, workspaceHead);
            var conflicts = ConflictDetector.Detect(publicDelta, workspaceDelta);

            return new FrozenMergeState(
                workspaceId, branchingPoint, publicHead, workspaceHead,
                baseHistory, publicDelta, workspaceDelta, conflicts);
        }
    }

    /// <summary>
    /// Publishes a decision-driven merge atomically. It performs exactly the
    /// rebase of <see cref="Update"/> (replay the public delta, re-execute the
    /// private delta, re-attach the branch) but appends the caller-supplied
    /// <paramref name="resolutionOperations"/> instead of deriving them from a
    /// single global strategy. This is the extension point that lets a host
    /// resolve every conflict group individually (and add compensation
    /// operations for semantic decisions) while the operation tree, replay and
    /// commit semantics stay untouched.
    ///
    /// Guarantees:
    /// <list type="bullet">
    /// <item>Fail closed: if either head differs from the pinned one the call returns <see cref="MergeTransactionStatus.Stale"/> and changes nothing.</item>
    /// <item>All validation happens before the first mutation, so there are no partial publishes.</item>
    /// <item>Idempotent: publishing the same <paramref name="transactionId"/> twice appends the operations once.</item>
    /// <item>History is only ever extended: original operations of both sides are retained, resolutions are appended.</item>
    /// </list>
    /// The service does not judge whether the supplied operations are a
    /// sensible resolution — that is the host's decision gate. Convergence
    /// does not depend on it: every replica replays the same branch sequence.
    /// </summary>
    /// <param name="workspaceId">The private workspace to merge.</param>
    /// <param name="transactionId">Stable identity of this transaction (used for idempotent retries).</param>
    /// <param name="expectedWorkspaceHead">The private head the transaction was computed against.</param>
    /// <param name="expectedPublicHead">The public head the transaction was computed against.</param>
    /// <param name="resolutionOperations">Resolution/compensation operations, in execution order. Each must be flagged <see cref="Operation.IsResolution"/> and carry a fresh id.</param>
    public MergeTransactionResult ApplyMergeTransaction(
        string workspaceId,
        Guid transactionId,
        Guid expectedWorkspaceHead,
        Guid expectedPublicHead,
        IReadOnlyList<Operation> resolutionOperations)
    {
        ValidateWorkspaceId(workspaceId);
        ArgumentNullException.ThrowIfNull(resolutionOperations);
        if (workspaceId == PublicWorkspaceId)
        {
            throw new InvalidOperationException("The public workspace cannot be merged with itself.");
        }

        if (transactionId == Guid.Empty)
        {
            throw new ArgumentException("Transaction id must not be empty.");
        }

        UpdateResult result;
        lock (_gate)
        {
            if (_appliedTransactions.TryGetValue(transactionId, out var previous))
            {
                return new MergeTransactionResult(MergeTransactionStatus.AlreadyApplied, previous, "Transaction was already published.");
            }

            var model = Checkout(workspaceId);
            var publicHead = Tree.Head(PublicWorkspaceId);
            var childHead = Tree.Head(workspaceId);
            if (publicHead != expectedPublicHead || childHead != expectedWorkspaceHead)
            {
                return new MergeTransactionResult(MergeTransactionStatus.Stale, null,
                    "A pinned head changed since the merge was frozen; refresh and decide again.");
            }

            var branchingPoint = Tree.Lca(workspaceId, PublicWorkspaceId);
            var publicDelta = Tree.PathBetween(branchingPoint, publicHead);
            if (publicDelta.Count == 0)
            {
                return new MergeTransactionResult(MergeTransactionStatus.UpToDate, UpdateResult.UpToDate,
                    "The workspace is already up to date with the public branch.");
            }

            // Validate every supplied operation BEFORE mutating anything.
            var seen = new HashSet<Guid>();
            foreach (var operation in resolutionOperations)
            {
                if (operation.Id == Guid.Empty || operation.Type == OperationType.Root ||
                    string.IsNullOrWhiteSpace(operation.ElementId))
                {
                    throw new ArgumentException($"Invalid resolution operation: {operation}.");
                }

                if (!operation.IsResolution)
                {
                    throw new ArgumentException($"Operation {operation.Id} is not flagged as a resolution.");
                }

                if (!seen.Add(operation.Id) || Tree.Contains(operation.Id))
                {
                    throw new ArgumentException($"Resolution operation id {operation.Id} is not unique.");
                }
            }

            var childDelta = Tree.PathBetween(branchingPoint, childHead);
            var conflicts = ConflictDetector.Detect(publicDelta, childDelta);

            RebaseOntoPublic(workspaceId, model, publicDelta, childDelta, publicHead);

            var appended = new List<Operation>(resolutionOperations.Count);
            foreach (var operation in resolutionOperations)
            {
                var stamped = operation.WorkspaceId == workspaceId ? operation : operation with { WorkspaceId = workspaceId };
                model.Apply(stamped);
                Tree.Append(workspaceId, stamped);
                appended.Add(stamped);
            }

            result = new UpdateResult(false, publicDelta, childDelta, conflicts, appended);
            _appliedTransactions[transactionId] = result;
        }

        // Same canonical notification order as Update.
        var notified = new List<Operation>(result.PublicOperations);
        notified.AddRange(result.ReplayedLocalOperations);
        notified.AddRange(result.ResolutionOperations);
        OperationsApplied?.Invoke(workspaceId, notified);
        WorkspaceSynchronized?.Invoke(workspaceId);
        return new MergeTransactionResult(MergeTransactionStatus.Applied, result, null);
    }

    /// <summary>
    /// The shared rebase step of <see cref="Update"/> and
    /// <see cref="ApplyMergeTransaction"/>. Replays the public changes onto the
    /// private model, then RE-EXECUTES the private delta on top: the
    /// materialized model must equal the branch replay order (public history,
    /// then the private delta) — not the order in which the edits happened to
    /// arrive locally. Afterwards the private branch is re-attached onto the
    /// public head. Must be called under the service lock.
    /// </summary>
    private void RebaseOntoPublic(
        string workspaceId,
        ModelState model,
        IReadOnlyList<Operation> publicDelta,
        IReadOnlyList<Operation> childDelta,
        Guid publicHead)
    {
        model.ApplyAll(publicDelta);
        model.ApplyAll(childDelta);

        if (childDelta.Count > 0)
        {
            Tree.Reattach(childDelta[0].Id, publicHead);
        }
        else
        {
            Tree.SetHead(workspaceId, publicHead);
        }
    }
}

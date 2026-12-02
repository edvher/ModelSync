using ModelSync.Core;

namespace ModelSync.Research.Freezing;

/// <summary>
/// The two sides of a frozen merge. The research contract speaks of LEFT and
/// RIGHT; in ModelSync's star topology they map onto the native roles:
/// LEFT is the private workspace being merged (native "child", local), RIGHT
/// is the public branch (native "parent", remote). A LEFT decision therefore
/// corresponds to <see cref="ResolutionStrategy.ChildWins"/> and a RIGHT
/// decision to <see cref="ResolutionStrategy.ParentWins"/>.
/// </summary>
public enum Branch
{
    Left,
    Right
}

/// <summary>Where an operation record comes from (interchange contract §2.2).</summary>
public static class Provenance
{
    /// <summary>Recorded by the ModelSync server while a user edited.</summary>
    public const string Recorded = "RECORDED";
    /// <summary>Reconstructed from state differences of an external source.</summary>
    public const string Reconstructed = "RECONSTRUCTED";
    /// <summary>Produced by a benchmark generator or a self-authored fixture.</summary>
    public const string Generated = "GENERATED";
    /// <summary>Appended by conflict resolution or compensation.</summary>
    public const string Resolution = "RESOLUTION";
}

/// <summary>
/// A native operation together with its stable, run-independent alias.
/// Aliases (<c>L-0001</c>, <c>R-0001</c>, …) number the operations of each
/// branch in branch order. They — not the random native GUIDs — are what
/// candidates, prompts, findings, oracles and reports refer to, which makes
/// every derived artifact byte-stable across runs.
/// </summary>
/// <param name="Id">Stable alias, unique within the frozen merge.</param>
/// <param name="Branch">Side the operation belongs to.</param>
/// <param name="Sequence">1-based position within the branch delta.</param>
/// <param name="Native">The unmodified native operation (retained for replay).</param>
/// <param name="Provenance">One of the <see cref="Freezing.Provenance"/> constants.</param>
public sealed record OpRecord(string Id, Branch Branch, int Sequence, Operation Native, string Provenance);

/// <summary>How a native conflict participates in decision making.</summary>
public enum NativeDecisionNeed
{
    /// <summary>Pseudo conflict: both orders agree, nothing is generated. Still a selection seed.</summary>
    None,

    /// <summary>
    /// The native resolver produces a strategy-independent repair (list
    /// re-anchoring). It is always generated and never needs a side choice.
    /// </summary>
    Automatic,

    /// <summary>Outcomes contradict: a LEFT or RIGHT choice is required before the merge may be published.</summary>
    Mandatory
}

/// <summary>
/// A native syntactic conflict in research vocabulary. The wrapped
/// <see cref="Conflict"/> is the unmodified detector output; this record only
/// adds stable ids and the left/right aliases.
/// </summary>
public sealed record NativeConflictRecord(
    string Id,
    Conflict Native,
    string LeftOperationId,
    string RightOperationId,
    NativeDecisionNeed Need)
{
    /// <summary>The native type label, e.g. <c>Real/Mmc/SingleValue</c>.</summary>
    public string NativeType => $"{Native.Severity}/{Native.MergeType}/{Native.Category}";

    /// <summary>Elements touched by either conflicting operation.</summary>
    public IReadOnlyList<string> ElementIds => new[] { Native.ChildOperation.ElementId, Native.ParentOperation.ElementId }
        .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();

    /// <summary>Owner-qualified properties touched by either conflicting operation.</summary>
    public IReadOnlyList<string> PropertyIds => new[] { Native.ChildOperation, Native.ParentOperation }
        .Where(op => op.PropertyName is not null).Select(op => $"{op.ElementId}.{op.PropertyName}")
        .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
}

/// <summary>The pinned revisions of a frozen merge (operation ids rendered as 32 hex digits).</summary>
public sealed record MergeHeads(string Base, string Left, string Right);

/// <summary>
/// Implements the contract's <c>freeze(workspaces)</c>: immutable base, left
/// and right snapshots at pinned heads, both ordered operation deltas, and
/// the native conflicts between them.
///
/// The snapshots are rebuilt by replaying history — the same mechanism every
/// ModelSync replica uses — so they are independent copies: reading them (or
/// replaying further operations onto <see cref="ReplayMerged"/> for a plan
/// preview) can never affect the live server models. Tombstones are part of
/// the snapshots (<see cref="ModelState.AllElements"/>), so deleted elements
/// stay available as evidence.
/// </summary>
public sealed class FrozenMerge
{
    private readonly Dictionary<string, OpRecord> _byAlias;
    private readonly Dictionary<Guid, OpRecord> _byNativeId;

    internal FrozenMerge(FrozenMergeState native, string provenance)
    {
        Native = native;
        WorkspaceId = native.WorkspaceId;
        Heads = new MergeHeads(native.BranchingPoint.ToString("N"), native.WorkspaceHead.ToString("N"), native.PublicHead.ToString("N"));

        LeftOps = Number(native.WorkspaceDelta, Branch.Left, provenance);
        RightOps = Number(native.PublicDelta, Branch.Right, provenance);
        _byAlias = LeftOps.Concat(RightOps).ToDictionary(op => op.Id, StringComparer.Ordinal);
        _byNativeId = LeftOps.Concat(RightOps).ToDictionary(op => op.Native.Id);

        Base = Replay("base", native.BaseHistory);
        Left = Replay("left", native.BaseHistory, native.WorkspaceDelta);
        Right = Replay("right", native.BaseHistory, native.PublicDelta);

        NativeConflicts = native.Conflicts.Select(ToRecord)
            .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>The private workspace on the LEFT side.</summary>
    public string WorkspaceId { get; }

    /// <summary>The pinned revisions.</summary>
    public MergeHeads Heads { get; }

    /// <summary>The raw native snapshot this view was built from.</summary>
    public FrozenMergeState Native { get; }

    /// <summary>The common base model (state at the branching point).</summary>
    public ModelState Base { get; }

    /// <summary>The private workspace's model at its pinned head.</summary>
    public ModelState Left { get; }

    /// <summary>The public model at its pinned head.</summary>
    public ModelState Right { get; }

    /// <summary>Ordered private operations since the branching point.</summary>
    public IReadOnlyList<OpRecord> LeftOps { get; }

    /// <summary>Ordered public operations since the branching point.</summary>
    public IReadOnlyList<OpRecord> RightOps { get; }

    /// <summary>Native syntactic conflicts, sorted by id.</summary>
    public IReadOnlyList<NativeConflictRecord> NativeConflicts { get; }

    /// <summary>All operations of both branches (left first).</summary>
    public IEnumerable<OpRecord> AllOps => LeftOps.Concat(RightOps);

    /// <summary>Looks an operation up by its stable alias.</summary>
    public OpRecord? Find(string alias) => _byAlias.GetValueOrDefault(alias);

    /// <summary>Looks an operation up by its native id.</summary>
    public OpRecord? Find(Guid nativeId) => _byNativeId.GetValueOrDefault(nativeId);

    /// <summary>The operations of one side.</summary>
    public IReadOnlyList<OpRecord> Ops(Branch branch) => branch == Branch.Left ? LeftOps : RightOps;

    /// <summary>
    /// A fresh, independent model in the native merge order — base history,
    /// public delta, then the re-executed private delta — optionally skipping
    /// some operations (used for counterfactual replay when a plan compensates
    /// a losing effect). This equals the workspace model right after the
    /// native rebase and before any resolution operation.
    /// </summary>
    public ModelState ReplayMerged(IReadOnlySet<Guid>? excluding = null)
    {
        var model = new ModelState("preview");
        model.ApplyAll(Native.BaseHistory);
        model.ApplyAll(Native.PublicDelta.Where(op => excluding is null || !excluding.Contains(op.Id)));
        model.ApplyAll(Native.WorkspaceDelta.Where(op => excluding is null || !excluding.Contains(op.Id)));
        return model;
    }

    private static List<OpRecord> Number(IReadOnlyList<Operation> delta, Branch branch, string provenance)
    {
        var prefix = branch == Branch.Left ? "L" : "R";
        return delta.Select((op, index) => new OpRecord(
            $"{prefix}-{index + 1:D4}", branch, index + 1, op,
            op.IsResolution ? Provenance.Resolution : provenance)).ToList();
    }

    private static ModelState Replay(string name, params IReadOnlyList<Operation>[] segments)
    {
        var model = new ModelState(name);
        foreach (var segment in segments)
        {
            model.ApplyAll(segment);
        }

        return model;
    }

    private NativeConflictRecord ToRecord(Conflict conflict)
    {
        var left = _byNativeId[conflict.ChildOperation.Id].Id;
        var right = _byNativeId[conflict.ParentOperation.Id].Id;
        var id = "nc-" + Canonical.ShortHash(new[] { conflict.Category.ToString(), conflict.ConflictKey, left, right }, 12);
        return new NativeConflictRecord(id, conflict, left, right, NeedOf(conflict));
    }

    /// <summary>
    /// Classifies a native conflict by what the native resolver does with it.
    /// Non-commutative pairs need a resolution; for list re-anchoring that
    /// resolution is identical for both strategies (automatic), everything
    /// else is a genuine binary choice (mandatory).
    /// </summary>
    internal static NativeDecisionNeed NeedOf(Conflict conflict)
    {
        if (!conflict.RequiresResolution)
        {
            return NativeDecisionNeed.None;
        }

        return conflict.Category is ConflictCategory.ListAnchorDeleted or ConflictCategory.ListAnchorMoved
            ? NativeDecisionNeed.Automatic
            : NativeDecisionNeed.Mandatory;
    }
}

/// <summary>Entry points for freezing a merge.</summary>
public static class MergeFreezer
{
    /// <summary>
    /// Freezes the merge between a private workspace and the public branch of
    /// a running <see cref="ModelService"/>. Read-only.
    /// </summary>
    public static FrozenMerge Freeze(ModelService service, string workspaceId, string provenance = Provenance.Recorded) =>
        new(service.Freeze(workspaceId), provenance);

    /// <summary>
    /// Builds a frozen merge directly from three operation sequences, without
    /// a server. The native detector is still the only source of syntactic
    /// conflicts. Useful for importing external histories and for tests.
    /// </summary>
    public static FrozenMerge FromHistories(
        IReadOnlyList<Operation> baseHistory,
        IReadOnlyList<Operation> leftDelta,
        IReadOnlyList<Operation> rightDelta,
        string workspaceId = "left",
        string provenance = Provenance.Generated)
    {
        static Guid HeadOf(IReadOnlyList<Operation> ops, Guid fallback) => ops.Count > 0 ? ops[^1].Id : fallback;
        var baseHead = HeadOf(baseHistory, Guid.Empty);
        var state = new FrozenMergeState(
            workspaceId, baseHead, HeadOf(rightDelta, baseHead), HeadOf(leftDelta, baseHead),
            baseHistory, rightDelta, leftDelta, ConflictDetector.Detect(rightDelta, leftDelta));
        return new FrozenMerge(state, provenance);
    }
}

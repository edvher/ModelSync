using ModelSync.Core;
using ModelSync.Research.Analysis;
using ModelSync.Research.Freezing;

namespace ModelSync.Research.Resolution;

/// <summary>
/// The host-assigned kind of a decision group. The kind is computed from the
/// native detector's output only — never from an analyst's label — and it
/// alone determines which decisions are admissible.
/// </summary>
public enum GroupKind
{
    /// <summary>Only mandatory native conflicts. LEFT or RIGHT required.</summary>
    Syntactic,
    /// <summary>Mandatory native conflicts coupled with semantic findings. Mandatory status dominates: LEFT or RIGHT required.</summary>
    Mixed,
    /// <summary>Only semantic findings; the edits are natively mergeable. LEFT, RIGHT or ABSTAIN.</summary>
    Semantic
}

/// <summary>
/// A set of jointly coupled decision items (mandatory native conflicts and
/// validated semantic findings) that must receive one consistent side
/// choice. Candidate components are analysis tasks; decision groups are
/// formed afterwards and are usually much smaller.
/// </summary>
/// <param name="Id">Stable id: hash of the member item ids.</param>
/// <param name="Kind">Host-assigned kind.</param>
/// <param name="MandatoryConflicts">Native conflicts that need a side choice.</param>
/// <param name="Findings">Semantic findings in this group.</param>
/// <param name="LeftOperationIds">Left operations whose effects the decision governs (evidence plus dependency closure).</param>
/// <param name="RightOperationIds">Right operations whose effects the decision governs.</param>
public sealed record DecisionGroup(
    string Id,
    GroupKind Kind,
    IReadOnlyList<NativeConflictRecord> MandatoryConflicts,
    IReadOnlyList<Finding> Findings,
    IReadOnlyList<string> LeftOperationIds,
    IReadOnlyList<string> RightOperationIds)
{
    /// <summary>True when ABSTAIN is not admissible.</summary>
    public bool IsMandatory => Kind != GroupKind.Semantic;

    /// <summary>The contract's kind label (SYNTACTIC, MIXED, SEMANTIC).</summary>
    public string KindLabel => Kind.ToString().ToUpperInvariant();
}

/// <summary>
/// Same-branch dependency closure of a set of operations: everything that
/// only makes sense if those operations take effect. If an edit loses, its
/// dependents must lose with it — otherwise retained operations would refer
/// to things that no longer exist.
///
/// An operation depends on the seed set when (transitively) it
/// <list type="bullet">
/// <item>targets an element that a seed operation created,</item>
/// <item>stores a reference to such an element, or</item>
/// <item>inserts a list item anchored on an item a seed operation inserted.</item>
/// </list>
/// The rule is generic — it knows nothing about cases or conflict categories.
/// </summary>
public static class EffectClosure
{
    /// <summary>The seed operations plus their dependents, in branch order.</summary>
    public static IReadOnlyList<OpRecord> Compute(FrozenMerge frozen, Branch branch, IEnumerable<string> seedAliases)
    {
        var ops = frozen.Ops(branch);
        var included = seedAliases.Where(a => frozen.Find(a)?.Branch == branch).ToHashSet(StringComparer.Ordinal);
        if (included.Count == 0)
        {
            return Array.Empty<OpRecord>();
        }

        var changed = true;
        while (changed)
        {
            changed = false;

            // Elements that exist only because of an included create.
            var created = ops.Where(o => included.Contains(o.Id) && o.Native.Type == OperationType.CreateElement &&
                                         frozen.Base.GetElement(o.Native.ElementId) is null)
                .Select(o => o.Native.ElementId).ToHashSet(StringComparer.Ordinal);
            var insertedItems = ops.Where(o => included.Contains(o.Id) && o.Native.Type == OperationType.InsertListItem)
                .Select(o => (o.Native.ElementId, o.Native.PropertyName, o.Native.ItemId)).ToHashSet();

            foreach (var op in ops)
            {
                if (included.Contains(op.Id))
                {
                    continue;
                }

                var native = op.Native;
                var dependsOnCreate = created.Contains(native.ElementId) ||
                                      (native.Value is { Kind: ValueKind.Reference } value && created.Contains(value.Content));
                var dependsOnAnchor = native.Type == OperationType.InsertListItem && native.AfterItemId is not null &&
                                      insertedItems.Contains((native.ElementId, native.PropertyName, native.AfterItemId));
                if (dependsOnCreate || dependsOnAnchor)
                {
                    included.Add(op.Id);
                    changed = true;
                }
            }
        }

        return ops.Where(o => included.Contains(o.Id)).ToList();
    }
}

/// <summary>
/// Implements the contract's <c>group(nativeConflicts, findings, dependencies)</c>.
///
/// Items are coupled — and therefore decided together — when they share an
/// operation (directly or through their dependency closures) or, for native
/// conflicts, when they contend for the same slot or the same list. Coupling
/// is transitive (union-find). Automatic and pseudo native conflicts never
/// create or enlarge a group: they need no decision.
/// </summary>
public static class GroupBuilder
{
    public static IReadOnlyList<DecisionGroup> Build(FrozenMerge frozen, IEnumerable<Finding> findings)
    {
        var mandatory = frozen.NativeConflicts.Where(c => c.Need == NativeDecisionNeed.Mandatory).ToList();

        // Duplicate findings (same evidence and type) are one decision item.
        var uniqueFindings = findings.GroupBy(f => f.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();

        var items = new List<(string Id, NativeConflictRecord? Conflict, Finding? Finding, HashSet<string> Keys)>();
        foreach (var conflict in mandatory)
        {
            var keys = Closure(frozen, new[] { conflict.LeftOperationId }, new[] { conflict.RightOperationId });
            keys.Add("scope|" + ScopeOf(conflict.Native));
            items.Add((conflict.Id, conflict, null, keys));
        }

        foreach (var finding in uniqueFindings)
        {
            items.Add((finding.Id, null, finding, Closure(frozen, finding.LeftOperationIds, finding.RightOperationIds)));
        }

        // Union-find over shared coupling keys.
        var parent = Enumerable.Range(0, items.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        var owner = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            foreach (var key in items[i].Keys)
            {
                if (owner.TryGetValue(key, out var other))
                {
                    parent[Find(i)] = Find(other);
                }
                else
                {
                    owner[key] = i;
                }
            }
        }

        var groups = new List<DecisionGroup>();
        foreach (var component in Enumerable.Range(0, items.Count).GroupBy(Find))
        {
            var members = component.Select(i => items[i]).ToList();
            var conflicts = members.Where(m => m.Conflict is not null).Select(m => m.Conflict!)
                .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
            var groupFindings = members.Where(m => m.Finding is not null).Select(m => m.Finding!)
                .OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
            var operations = members.SelectMany(m => m.Keys).Where(k => !k.StartsWith("scope|", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();

            var kind = conflicts.Count == 0 ? GroupKind.Semantic : groupFindings.Count == 0 ? GroupKind.Syntactic : GroupKind.Mixed;
            groups.Add(new DecisionGroup(
                "g-" + Canonical.ShortHash(members.Select(m => m.Id).OrderBy(id => id, StringComparer.Ordinal).ToList(), 12),
                kind,
                conflicts,
                groupFindings,
                operations.Where(o => frozen.Find(o)?.Branch == Branch.Left).ToList(),
                operations.Where(o => frozen.Find(o)?.Branch == Branch.Right).ToList()));
        }

        return groups.OrderBy(g => g.Id, StringComparer.Ordinal).ToList();
    }

    private static HashSet<string> Closure(FrozenMerge frozen, IEnumerable<string> left, IEnumerable<string> right)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        keys.UnionWith(EffectClosure.Compute(frozen, Branch.Left, left).Select(o => o.Id));
        keys.UnionWith(EffectClosure.Compute(frozen, Branch.Right, right).Select(o => o.Id));
        return keys;
    }

    /// <summary>
    /// The contention scope of a native conflict: the whole list for list
    /// conflicts (competing inserts interact through order), otherwise the
    /// exact conflict key.
    /// </summary>
    private static string ScopeOf(Conflict conflict) => conflict.Category is
        ConflictCategory.ListOrder or ConflictCategory.ListAnchorDeleted or ConflictCategory.ListAnchorMoved
        ? $"list|{conflict.ChildOperation.ElementId}|{conflict.ChildOperation.PropertyName}"
        : conflict.ConflictKey;
}

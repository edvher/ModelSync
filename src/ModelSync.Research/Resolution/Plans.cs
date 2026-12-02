using System.Text;
using ModelSync.Core;
using ModelSync.Research.Freezing;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Resolution;

/// <summary>Side labels of the binary decision protocol.</summary>
public static class Sides
{
    public const string Left = "LEFT";
    public const string Right = "RIGHT";
    public const string Abstain = "ABSTAIN";

    /// <summary>The native strategy a side corresponds to (LEFT = private workspace = child).</summary>
    public static ResolutionStrategy Strategy(string side) =>
        side == Left ? ResolutionStrategy.ChildWins : ResolutionStrategy.ParentWins;

    /// <summary>The branch whose conflicting effects lose when <paramref name="side"/> wins.</summary>
    public static Branch Losing(string side) => side == Left ? Branch.Right : Branch.Left;
}

/// <summary>
/// Canonical state hashes. The logical hash covers what a user can see
/// (alive elements, visible values, list order); the history hash also covers
/// tombstoned elements and list tombstones. Convergence is judged on the
/// logical hash; the history hash is reported separately.
/// </summary>
public static class StateHasher
{
    /// <summary>Hash of the visible model.</summary>
    public static string LogicalHash(ModelState state) => Canonical.Sha256(Render(state, includeTombstones: false));

    /// <summary>Hash of the full replicated state including tombstones.</summary>
    public static string HistoryHash(ModelState state) => Canonical.Sha256(Render(state, includeTombstones: true));

    /// <summary>Deterministic text rendering of a model (also handy for diffs in reports).</summary>
    public static string Render(ModelState state, bool includeTombstones)
    {
        var builder = new StringBuilder();
        var elements = (includeTombstones ? state.AllElements.Values : state.Elements).OrderBy(e => e.Id, StringComparer.Ordinal);
        foreach (var element in elements)
        {
            builder.Append(element.Id).Append(':').Append(element.TypeId).Append(element.IsAlive ? "" : " †").Append('\n');
            foreach (var property in element.Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                var text = StateDiff.Render(property);
                if (includeTombstones)
                {
                    text += " | " + string.Join(",", property.ListNodes.Select(n => $"{n.ItemId}{(n.IsDeleted ? "†" : "")}"));
                }

                if (!string.IsNullOrEmpty(text))
                {
                    builder.Append("  ").Append(property.Name).Append(" = ").Append(text).Append('\n');
                }
            }
        }

        return builder.ToString();
    }
}

/// <summary>Whether a plan can be executed.</summary>
public enum PlanStatus
{
    /// <summary>Previewed successfully; may be chosen.</summary>
    Feasible,
    /// <summary>The preview violates a structural check (e.g. it would introduce a dangling reference) or has nothing to do.</summary>
    Invalid,
    /// <summary>The native engine cannot express the required compensation. Never faked.</summary>
    Unsupported
}

/// <summary>
/// A host-generated, previewed resolution alternative for one decision group
/// and one side. A plan chooses a side for the group's conflicting effects
/// only — every independent change of both branches is preserved.
/// </summary>
/// <param name="Id">Stable, revision-bound id (hash of group, side and pinned heads).</param>
/// <param name="GroupId">The decision group.</param>
/// <param name="Side">LEFT or RIGHT.</param>
/// <param name="Heads">The heads the plan was previewed against.</param>
/// <param name="ChosenOperationIds">The winning side's operations in this group.</param>
/// <param name="RejectedOperationIds">The losing side's operations whose effects are overridden or compensated.</param>
/// <param name="PreservedOperationCount">Number of operations of both branches the plan leaves untouched.</param>
/// <param name="ResolutionOperations">Native operations the plan would append (preview in isolation).</param>
/// <param name="Effects">Human-readable description of each resolution operation.</param>
/// <param name="Status">Feasibility.</param>
/// <param name="StatusDetail">Why a plan is not feasible.</param>
/// <param name="PreviewHash">Logical hash of the merged model with only this plan applied.</param>
public sealed record ResolutionPlan(
    string Id,
    string GroupId,
    string Side,
    MergeHeads Heads,
    IReadOnlyList<string> ChosenOperationIds,
    IReadOnlyList<string> RejectedOperationIds,
    int PreservedOperationCount,
    IReadOnlyList<Operation> ResolutionOperations,
    IReadOnlyList<string> Effects,
    PlanStatus Status,
    string? StatusDetail,
    string PreviewHash)
{
    public bool Feasible => Status == PlanStatus.Feasible;

    /// <summary>Profile-authorized compensations among <see cref="ResolutionOperations"/>, with their reasons.</summary>
    public IReadOnlyList<RepairStep> Repairs { get; init; } = Array.Empty<RepairStep>();

    /// <summary>Merge-introduced profile violations of this plan's preview that concern the group's own elements; null when not evaluated.</summary>
    public IReadOnlyList<string>? ProfileViolations { get; init; }
}

/// <summary>The result of composing side choices into one native transaction preview.</summary>
/// <param name="Operations">Resolution and compensation operations in execution order (ids not yet stamped).</param>
/// <param name="OperationGroups">For each operation, the decision group it belongs to (null for automatic native repairs).</param>
/// <param name="FinalState">The previewed merged model after all operations.</param>
/// <param name="Issues">Structural violations found in the preview.</param>
/// <param name="Unsupported">Compensations the native engine cannot express.</param>
public sealed record Composition(
    IReadOnlyList<Operation> Operations,
    IReadOnlyList<string?> OperationGroups,
    ModelState FinalState,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> Unsupported)
{
    /// <summary>Compensations the dependency-aware repair appended, in order (empty unless the repair policy is on).</summary>
    public IReadOnlyList<RepairStep> Repairs { get; init; } = Array.Empty<RepairStep>();

    /// <summary>Consequences of a decision for which no safe compensation could be justified.</summary>
    public IReadOnlyList<UnrepairedViolation> Unrepaired { get; init; } = Array.Empty<UnrepairedViolation>();

    /// <summary>Profile violations of the preview by origin; null when the profile was not evaluated (legacy options).</summary>
    public ProfileFindings? Profile { get; init; }
}

/// <summary>
/// Deterministic generation of native resolution operations from side
/// choices. This is the only place where resolution operations come from —
/// an analyst can pick a plan id, never supply an operation.
///
/// A composition is previewed on a scratch replay of the frozen merge and
/// consists of two parts:
/// <list type="number">
/// <item><b>Native resolutions.</b> The native conflicts are processed in the
/// detector's order, exactly like <see cref="ModelService.Update"/> does, but
/// the strategy is taken per conflict from its decision group's side
/// (automatic list repairs are always generated). The operations come from
/// the unmodified <see cref="ConflictResolver"/>.</item>
/// <item><b>Compensation</b> for semantic findings. The losing side's cited
/// operations and their dependency closure are the rejected effects. A
/// counterfactual model is replayed without them; for every slot they
/// touched, the difference between the actual and the counterfactual model
/// is expressed as ordinary native operations (set/unset, add/remove,
/// put/remove, delete/create, remove-item/re-link). History is never
/// rewritten — compensation is appended. Slots that a native resolution
/// already decided are left to the native resolver.</item>
/// </list>
/// What cannot be expressed natively (re-adding a removed list item — delete
/// wins for list items) is reported as UNSUPPORTED instead of approximated.
/// </summary>
public static class TransactionComposer
{
    /// <summary>
    /// Composes the given side choices.
    /// </summary>
    /// <param name="frozen">The pinned merge.</param>
    /// <param name="groups">All decision groups.</param>
    /// <param name="sides">Group id → LEFT/RIGHT. Groups without an entry contribute nothing (abstained or undecided).</param>
    /// <param name="includeAutomatic">Whether strategy-independent native repairs are generated.</param>
    public static Composition Compose(
        FrozenMerge frozen,
        IReadOnlyList<DecisionGroup> groups,
        IReadOnlyDictionary<string, string> sides,
        bool includeAutomatic = true,
        ProfileOptions? profile = null,
        Selection.SelectionPolicy? policy = null)
    {
        profile ??= new ProfileOptions();
        policy ??= new Selection.SelectionPolicy();
        var workspace = frozen.WorkspaceId;
        var scratch = frozen.ReplayMerged();
        var operations = new List<Operation>();
        var owners = new List<string?>();
        var issues = new List<string>();
        var unsupported = new List<string>();

        var groupOfConflict = new Dictionary<string, DecisionGroup>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var conflict in group.MandatoryConflicts)
            {
                groupOfConflict[conflict.Id] = group;
            }
        }

        // Records wrap the very Conflict instances of the native snapshot, so identity is the key.
        var recordByConflict = frozen.NativeConflicts.ToDictionary(
            c => c.Native, c => c, (IEqualityComparer<Conflict>)ReferenceEqualityComparer.Instance);

        // 1) Native resolutions, in native detector order.
        foreach (var conflict in frozen.Native.Conflicts)
        {
            var record = recordByConflict[conflict];
            ResolutionStrategy strategy;
            string? owner = null;
            switch (record.Need)
            {
                case NativeDecisionNeed.None:
                    continue;
                case NativeDecisionNeed.Automatic when includeAutomatic:
                    strategy = ResolutionStrategy.ChildWins; // irrelevant: the repair is strategy-independent
                    break;
                case NativeDecisionNeed.Mandatory when groupOfConflict.TryGetValue(record.Id, out var group) &&
                                                      sides.TryGetValue(group.Id, out var side):
                    strategy = Sides.Strategy(side);
                    owner = group.Id;
                    break;
                default:
                    continue;
            }

            foreach (var resolution in ConflictResolver.CreateResolutions(
                         conflict, strategy, scratch, workspace, frozen.Native.PublicDelta, frozen.Native.WorkspaceDelta))
            {
                scratch.Apply(resolution);
                operations.Add(resolution);
                owners.Add(owner);
            }
        }

        var afterNative = StructuralValidator.DanglingReferences(scratch);

        // 2) Compensation for semantic findings of decided groups.
        var rejected = new List<(OpRecord Op, string GroupId)>();
        foreach (var group in groups.Where(g => g.Findings.Count > 0 && sides.ContainsKey(g.Id)))
        {
            var losing = Sides.Losing(sides[group.Id]);
            var seeds = group.Findings.SelectMany(f => losing == Branch.Left ? f.LeftOperationIds : f.RightOperationIds);
            rejected.AddRange(EffectClosure.Compute(frozen, losing, seeds).Select(op => (op, group.Id)));
        }

        if (rejected.Count > 0)
        {
            var excluded = rejected.Select(r => r.Op.Native.Id).ToHashSet();
            var counterfactual = frozen.ReplayMerged(excluded);
            counterfactual.ApplyAll(operations); // the same native resolutions, on the counterfactual

            // Slots a native resolution already decided stay under native authority.
            var protectedSlots = operations.SelectMany(Slot.Of).ToHashSet(StringComparer.Ordinal);
            var done = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (op, groupId) in rejected)
            {
                foreach (var slot in Slot.Of(op.Native))
                {
                    if (protectedSlots.Contains(slot) || !done.Add(slot))
                    {
                        continue;
                    }

                    // Property values of an element that is not visible in the
                    // counterfactual are irrelevant: removing the element is the
                    // whole compensation, its slots need no individual undo.
                    if (slot[0] != 'E' && counterfactual.GetElement(op.Native.ElementId) is null)
                    {
                        continue;
                    }

                    foreach (var compensation in Slot.Diff(slot, op.Native, scratch, counterfactual, workspace, unsupported))
                    {
                        scratch.Apply(compensation);
                        operations.Add(compensation);
                        owners.Add(groupId);
                    }
                }
            }
        }

        // 3) Structural validation of the preview: compensation must not leave
        //    visible references to elements it removed.
        foreach (var dangling in StructuralValidator.DanglingReferences(scratch).Except(afterNative, StringComparer.Ordinal))
        {
            issues.Add($"DANGLING_REFERENCE: {dangling}");
        }

        if (profile.IsLegacy)
        {
            return new Composition(operations, owners, scratch, issues, unsupported);
        }

        // 4) Opt-in: close the plan over what its decisions leave behind, then classify what remains.
        RepairOutcome? repair = null;
        if (profile.Repair == RepairPolicy.DependencyAware)
        {
            var defeated = new Dictionary<Guid, string>();
            foreach (var (op, groupId) in rejected)
            {
                defeated.TryAdd(op.Native.Id, groupId);
            }

            foreach (var group in groups.Where(g => sides.ContainsKey(g.Id)))
            {
                var losing = Sides.Losing(sides[group.Id]);
                foreach (var conflict in group.MandatoryConflicts)
                {
                    var alias = losing == Branch.Left ? conflict.LeftOperationId : conflict.RightOperationId;
                    defeated.TryAdd(frozen.Find(alias)!.Native.Id, group.Id);
                }
            }

            repair = ProfileRepair.Run(frozen, groups, sides, scratch, defeated, policy, workspace, profile.MaxRepairSteps);
            operations.AddRange(repair.Operations);
            owners.AddRange(repair.Groups);
        }

        return new Composition(operations, owners, scratch, issues, unsupported)
        {
            Repairs = repair?.Steps ?? Array.Empty<RepairStep>(),
            Unrepaired = repair?.Unrepaired ?? Array.Empty<UnrepairedViolation>(),
            Profile = ProfileFindings.Of(frozen, scratch, policy)
        };
    }

    /// <summary>
    /// Stamps deterministic ids onto composed operations so that the same
    /// decisions on the same heads always produce the same operations.
    /// </summary>
    public static IReadOnlyList<Operation> Stamp(IReadOnlyList<Operation> operations, string scope) =>
        operations.Select((op, index) => op with { Id = Canonical.DeterministicGuid($"{scope}:{index}"), IsResolution = true }).ToList();
}

/// <summary>
/// The addressable slots of the native model and the generic
/// "make the actual slot equal the counterfactual slot" compensation.
/// </summary>
internal static class Slot
{
    /// <summary>The slots an operation writes.</summary>
    public static IEnumerable<string> Of(Operation op)
    {
        switch (op.Type)
        {
            case OperationType.CreateElement or OperationType.DeleteElement:
                yield return $"E|{op.ElementId}";
                break;
            case OperationType.SetProperty or OperationType.UnsetProperty:
                yield return $"S|{op.ElementId}|{op.PropertyName}";
                break;
            case OperationType.AddSetItem or OperationType.RemoveSetItem:
                yield return $"M|{op.ElementId}|{op.PropertyName}|{op.Value?.MembershipKey}";
                break;
            case OperationType.PutMapEntry or OperationType.RemoveMapEntry:
                yield return $"K|{op.ElementId}|{op.PropertyName}|{op.MapKey}";
                break;
            case OperationType.InsertListItem or OperationType.RemoveListItem:
                yield return $"L|{op.ElementId}|{op.PropertyName}|{op.ItemId}";
                break;
        }
    }

    /// <summary>
    /// Native operations that move one slot of <paramref name="actual"/> to
    /// its value in <paramref name="target"/>. <paramref name="source"/> is an
    /// operation addressing the slot (it supplies element, property and key).
    /// </summary>
    public static IEnumerable<Operation> Diff(
        string slot, Operation source, ModelState actual, ModelState target, string workspace, List<string> unsupported)
    {
        Operation New(OperationType type) => new()
        {
            Id = Guid.NewGuid(),
            Type = type,
            WorkspaceId = workspace,
            ElementId = source.ElementId,
            PropertyName = type is OperationType.CreateElement or OperationType.DeleteElement ? null : source.PropertyName,
            IsResolution = true
        };

        var actualElement = actual.GetElementIncludingDeleted(source.ElementId);
        var targetElement = target.GetElementIncludingDeleted(source.ElementId);

        if (slot[0] == 'E')
        {
            var aliveActual = actualElement is { IsAlive: true };
            var aliveTarget = targetElement is { IsAlive: true };
            if (aliveActual && !aliveTarget)
            {
                yield return New(OperationType.DeleteElement);
            }
            else if (!aliveActual && aliveTarget)
            {
                yield return New(OperationType.CreateElement) with { ElementTypeId = targetElement!.TypeId };
            }

            yield break;
        }

        var a = actualElement?.GetProperty(source.PropertyName!);
        var t = targetElement?.GetProperty(source.PropertyName!);
        switch (slot[0])
        {
            case 'S':
            {
                var av = a?.SingleValue;
                var tv = t?.SingleValue;
                if (av != tv)
                {
                    yield return tv is null ? New(OperationType.UnsetProperty) : New(OperationType.SetProperty) with { Value = tv };
                }

                break;
            }

            case 'M':
            {
                var value = source.Value!;
                var inActual = a?.ContainsSetValue(value) ?? false;
                var inTarget = t?.ContainsSetValue(value) ?? false;
                if (inActual != inTarget)
                {
                    yield return New(inTarget ? OperationType.AddSetItem : OperationType.RemoveSetItem) with { Value = value };
                }

                break;
            }

            case 'K':
            {
                var key = source.MapKey!;
                var av = a?.MapValues.GetValueOrDefault(key);
                var tv = t?.MapValues.GetValueOrDefault(key);
                if (av != tv)
                {
                    yield return tv is null
                        ? New(OperationType.RemoveMapEntry) with { MapKey = key }
                        : New(OperationType.PutMapEntry) with { MapKey = key, Value = tv };
                }

                break;
            }

            case 'L':
            {
                var item = source.ItemId!;
                var an = a?.FindNode(item);
                var tn = t?.FindNode(item);
                var aliveActual = an is { IsDeleted: false };
                var aliveTarget = tn is { IsDeleted: false };
                if (aliveActual && !aliveTarget)
                {
                    yield return New(OperationType.RemoveListItem) with { ItemId = item };
                }
                else if (!aliveActual && aliveTarget)
                {
                    // Delete wins for list items: a removed item cannot be re-added under its identity.
                    unsupported.Add($"Cannot restore removed list item '{item}' of {source.ElementId}.{source.PropertyName}: native list semantics never resurrect an item.");
                }
                else if (aliveActual && aliveTarget)
                {
                    var actualAnchor = a!.FirstAlivePredecessor(item);
                    var targetAnchor = t!.FirstAlivePredecessor(item);
                    if (actualAnchor != targetAnchor)
                    {
                        // Re-executing an insert re-links (moves) the item.
                        yield return New(OperationType.InsertListItem) with { ItemId = item, AfterItemId = targetAnchor, Value = tn!.Value };
                    }
                }

                break;
            }
        }
    }
}

/// <summary>
/// The structural checks the host can actually enforce on a preview. This is
/// not UML or metamodel conformance — only what the domain-agnostic core
/// makes checkable. Unsupported checks are reported as such by the caller.
/// </summary>
public static class StructuralValidator
{
    /// <summary>
    /// Visible references from alive elements to elements that are not alive,
    /// rendered as <c>holder.property → target</c>, sorted. Targets that never
    /// existed as elements (free-form identifiers such as primitive type
    /// names) are ignored.
    /// </summary>
    public static IReadOnlyList<string> DanglingReferences(ModelState state)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var element in state.Elements)
        {
            foreach (var property in element.Properties.Values)
            {
                foreach (var target in StructuralReader.VisibleReferences(property))
                {
                    if (state.GetElementIncludingDeleted(target) is { IsAlive: false })
                    {
                        result.Add($"{element.Id}.{property.Name} → {target}");
                    }
                }
            }
        }

        return result.ToList();
    }
}

/// <summary>
/// Implements the contract's <c>enumeratePlans(group, frozen)</c>: for every
/// decision group one LEFT and one RIGHT plan, each previewed in isolation by
/// <see cref="TransactionComposer"/> and classified as feasible, invalid or
/// unsupported.
/// </summary>
public static class PlanGenerator
{
    /// <summary>Both plans of one group (LEFT first).</summary>
    public static IReadOnlyList<ResolutionPlan> Enumerate(FrozenMerge frozen, IReadOnlyList<DecisionGroup> groups, DecisionGroup group,
        ProfileOptions? profile = null, Selection.SelectionPolicy? policy = null) =>
        new[] { Build(frozen, groups, group, Sides.Left, profile, policy), Build(frozen, groups, group, Sides.Right, profile, policy) };

    /// <summary>All plans of all groups, keyed by group id.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<ResolutionPlan>> EnumerateAll(FrozenMerge frozen, IReadOnlyList<DecisionGroup> groups,
        ProfileOptions? profile = null, Selection.SelectionPolicy? policy = null) =>
        groups.ToDictionary(g => g.Id, g => Enumerate(frozen, groups, g, profile, policy), StringComparer.Ordinal);

    private static ResolutionPlan Build(FrozenMerge frozen, IReadOnlyList<DecisionGroup> groups, DecisionGroup group, string side,
        ProfileOptions? profile, Selection.SelectionPolicy? policy)
    {
        profile ??= new ProfileOptions();
        // The plan id of a legacy plan is unchanged; a plan built under another profile treatment is a different plan.
        var planId = "p-" + Canonical.ShortHash(profile.IsLegacy
            ? new[] { group.Id, side, frozen.Heads.Left, frozen.Heads.Right }
            : new[] { group.Id, side, frozen.Heads.Left, frozen.Heads.Right, profile.Gate.ToString(), profile.Repair.ToString() }, 16);
        var composition = TransactionComposer.Compose(
            frozen, groups, new Dictionary<string, string>(StringComparer.Ordinal) { [group.Id] = side }, includeAutomatic: false, profile, policy);

        var own = composition.Operations.Where((_, i) => composition.OperationGroups[i] == group.Id).ToList();
        var stamped = TransactionComposer.Stamp(own, planId);

        var losing = Sides.Losing(side);
        var rejected = RejectedOperations(frozen, group, losing);
        var chosen = (losing == Branch.Left ? group.RightOperationIds : group.LeftOperationIds).ToList();

        var (status, detail) = (PlanStatus.Feasible, (string?)null);
        if (composition.Unsupported.Count > 0)
        {
            (status, detail) = (PlanStatus.Unsupported, string.Join(" ", composition.Unsupported));
        }
        else if (composition.Issues.Count > 0)
        {
            (status, detail) = (PlanStatus.Invalid, string.Join("; ", composition.Issues));
        }
        else if (group.Kind == GroupKind.Semantic && stamped.Count == 0)
        {
            (status, detail) = (PlanStatus.Invalid, "The losing side has no effect in the merged model that could be compensated.");
        }

        // Profile: a consequence of this decision that cannot be repaired makes the plan invalid, with the reason.
        // Violations that belong to other, still undecided groups are not this plan's business.
        var ownUnrepaired = composition.Unrepaired.Where(u => u.GroupId == group.Id).ToList();
        IReadOnlyList<string>? ownViolations = null;
        if (composition.Profile is not null)
        {
            var scope = ScopeElements(frozen, group, composition.Repairs.Where(r => r.GroupId == group.Id));
            ownViolations = composition.Profile.MergeIntroduced.Where(v => scope.Contains(Validation.StructuralReport.SubjectOf(v))).ToList();
        }

        if (status == PlanStatus.Feasible && ownUnrepaired.Count > 0)
        {
            (status, detail) = (PlanStatus.Invalid, "PROFILE: " + string.Join("; ", ownUnrepaired.Select(u => $"{u.Trigger} — {u.Reason}")));
        }
        else if (status == PlanStatus.Feasible && profile.Gate == ProfileGate.Strict && group.IsMandatory && ownViolations is { Count: > 0 })
        {
            // Only for mandatory groups: a semantic-only plan that leaves a violation is still a valid choice next to ABSTAIN,
            // and the transaction gate has the last word on what may be published.
            (status, detail) = (PlanStatus.Invalid, "PROFILE: " + string.Join("; ", ownViolations));
        }

        return new ResolutionPlan(
            planId, group.Id, side, frozen.Heads, chosen, rejected,
            frozen.LeftOps.Count + frozen.RightOps.Count - rejected.Count,
            stamped, stamped.Select(op => op.ToString()).ToList(),
            status, detail, StateHasher.LogicalHash(composition.FinalState))
        {
            Repairs = composition.Repairs.Where(r => r.GroupId == group.Id).ToList(),
            ProfileViolations = ownViolations
        };
    }

    /// <summary>The elements a group's decision is about: targets and referenced elements of its operations, and what its repairs touched.</summary>
    private static HashSet<string> ScopeElements(FrozenMerge frozen, DecisionGroup group, IEnumerable<RepairStep> repairs)
    {
        var scope = new HashSet<string>(StringComparer.Ordinal);
        foreach (var alias in group.LeftOperationIds.Concat(group.RightOperationIds))
        {
            var native = frozen.Find(alias)!.Native;
            scope.Add(native.ElementId);
            if (native.Value is { Kind: ValueKind.Reference } value)
            {
                scope.Add(value.Content);
            }
        }

        foreach (var conflict in group.MandatoryConflicts)
        {
            scope.UnionWith(conflict.ElementIds);
        }

        scope.UnionWith(repairs.Select(r => r.ElementId));
        return scope;
    }

    /// <summary>The losing side's operations whose effects a plan overrides or compensates.</summary>
    private static List<string> RejectedOperations(FrozenMerge frozen, DecisionGroup group, Branch losing)
    {
        var seeds = group.Findings.SelectMany(f => losing == Branch.Left ? f.LeftOperationIds : f.RightOperationIds)
            .Concat(group.MandatoryConflicts.Select(c => losing == Branch.Left ? c.LeftOperationId : c.RightOperationId));
        return EffectClosure.Compute(frozen, losing, seeds).Select(op => op.Id).ToList();
    }
}

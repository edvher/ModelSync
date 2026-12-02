using ModelSync.Core;
using ModelSync.Research.Freezing;
using ModelSync.Research.Selection;
using ModelSync.Research.Validation;

namespace ModelSync.Research.Resolution;

/// <summary>What happens when a previewed merge violates the declared modeling profile.</summary>
public enum ProfileGate
{
    /// <summary>Violations are reported; nothing is blocked. The behaviour of every arm before this option existed.</summary>
    ReportOnly,
    /// <summary>A transaction whose preview has violations the merge itself introduced is not published.</summary>
    Strict
}

/// <summary>Whether a plan may append profile-authorized compensations for what its decision leaves behind.</summary>
public enum RepairPolicy
{
    /// <summary>No repair: a plan consists of native resolutions and the compensation of cited effects only.</summary>
    None,
    /// <summary>Dependents of a losing effect are closed over with a worklist, see <see cref="ProfileRepair"/>.</summary>
    DependencyAware
}

/// <summary>
/// The profile handling of the resolution stage. The default is the legacy behaviour (report only,
/// no repair); anything else is an opt-in treatment and part of the configuration hash.
/// </summary>
public sealed record ProfileOptions(ProfileGate Gate = ProfileGate.ReportOnly, RepairPolicy Repair = RepairPolicy.None, int MaxRepairSteps = 64)
{
    public const string ProfileId = "uml-class-profile/1";

    public bool IsLegacy => Gate == ProfileGate.ReportOnly && Repair == RepairPolicy.None;

    /// <summary>The strict treatment: repair what a decision leaves behind, and refuse what stays violated.</summary>
    public static ProfileOptions StrictWithRepair { get; } = new(ProfileGate.Strict, RepairPolicy.DependencyAware);
}

/// <summary>One appended compensation and why it was authorized.</summary>
/// <param name="Rule">The repair rule that fired.</param>
/// <param name="Trigger">The violation that started it.</param>
/// <param name="ElementId">The element the compensation acts on.</param>
/// <param name="Operation">The appended native operation, as text.</param>
/// <param name="Reason">Why this is a consequence of the decision and not a new edit.</param>
/// <param name="GroupId">The decision group whose side choice authorizes it.</param>
public sealed record RepairStep(string Rule, string Trigger, string ElementId, string Operation, string Reason, string GroupId);

/// <summary>A violation that follows from a decision but for which no safe compensation could be justified.</summary>
public sealed record UnrepairedViolation(string Trigger, string ElementId, string Reason, string GroupId);

/// <summary>
/// Violations of a previewed merge by origin. Only the last class is the merge's own doing.
/// The comparison is textual (a violation names its element): an element renamed by a branch
/// can therefore be classed as introduced when it was inherited — the strict direction.
/// </summary>
/// <param name="Baseline">Already present in the base model.</param>
/// <param name="BranchInherited">Not in the base, but already present in one branch's own end state.</param>
/// <param name="MergeIntroduced">In neither: it exists only because the two branches were combined.</param>
public sealed record ProfileFindings(IReadOnlyList<string> Baseline, IReadOnlyList<string> BranchInherited, IReadOnlyList<string> MergeIntroduced)
{
    public static ProfileFindings Of(FrozenMerge frozen, ModelState preview, SelectionPolicy policy)
    {
        static HashSet<string> Set(ModelState state, SelectionPolicy p) => UmlProfileValidator.Validate(state, p).Violations.ToHashSet(StringComparer.Ordinal);
        var inBase = Set(frozen.Base, policy);
        var inBranches = Set(frozen.Left, policy);
        inBranches.UnionWith(Set(frozen.Right, policy));
        var final = UmlProfileValidator.Validate(preview, policy).Violations.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();
        return new ProfileFindings(
            final.Where(inBase.Contains).ToList(),
            final.Where(v => !inBase.Contains(v) && inBranches.Contains(v)).ToList(),
            final.Where(v => !inBase.Contains(v) && !inBranches.Contains(v)).ToList());
    }
}

/// <summary>The outcome of a repair pass.</summary>
public sealed record RepairOutcome(
    IReadOnlyList<Operation> Operations, IReadOnlyList<string> Groups, IReadOnlyList<RepairStep> Steps, IReadOnlyList<UnrepairedViolation> Unrepaired);

/// <summary>
/// Closes a composed plan over the dependents of what it rejects, with native operations only.
///
/// A side choice can leave things behind that the chosen outcome no longer supports: an
/// attribute created by the losing branch under a class the winning branch deleted, or an
/// element whose only attachment was compensated. The native resolver does not see these —
/// the core has no containment — and the cited-evidence compensation does not either, because
/// the element's creation was never part of the conflict. This pass derives what follows
/// from the decision, and nothing else:
/// <list type="bullet">
/// <item><b>R1 — created and stranded.</b> An element that did not exist in the base, whose
/// every attachment was defeated by a decision (the attaching operation was rejected, or its
/// owner is gone by a decided delete or an earlier repair), and that nothing alive refers to,
/// is deleted. Its own children follow by the same rule.</item>
/// <item><b>R2 — moved and stranded.</b> An element that existed in the base and was moved to
/// an owner a decision removed is attached to its base owner again, if that owner is alive.
/// It is never deleted: it was there before either branch.</item>
/// <item><b>R3 — reference to a removed element.</b> A reference written during the merge to
/// an element a decision removed is set back to its base value.</item>
/// </list>
/// What is not derived: anything about an element that still has a living owner, a reference
/// that already existed in the base, a removed list item (delete wins natively), or any case
/// in which something alive still needs the stranded element. Those are returned as
/// unrepaired, with the reason — never approximated. Without a decided group that explains a
/// violation, the pass does nothing about it: a repair needs a decision to hang on.
///
/// The operations are appended to the transaction like any resolution operation; the scratch
/// state they are derived on is never published.
/// </summary>
public static class ProfileRepair
{
    private sealed record Attach(string Owner, string Child, OpRecord Op, string Property, bool ChildSide);

    public static RepairOutcome Run(
        FrozenMerge frozen,
        IReadOnlyList<DecisionGroup> groups,
        IReadOnlyDictionary<string, string> sides,
        ModelState scratch,
        IReadOnlyDictionary<Guid, string> rejected,
        SelectionPolicy policy,
        string workspace,
        int maxSteps)
    {
        var operations = new List<Operation>();
        var owners = new List<string>();
        var steps = new List<RepairStep>();
        var unrepaired = new Dictionary<string, UnrepairedViolation>(StringComparer.Ordinal);

        // Elements a decided group removed: the delete side of an existence conflict was chosen.
        var removedBy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in groups.Where(g => sides.ContainsKey(g.Id)).OrderBy(g => g.Id, StringComparer.Ordinal))
        {
            foreach (var conflict in group.MandatoryConflicts.Where(c => c.Native.Category == ConflictCategory.ElementExistence))
            {
                foreach (var id in conflict.ElementIds.Where(id => scratch.GetElementIncludingDeleted(id) is { IsAlive: false }))
                {
                    removedBy.TryAdd(id, group.Id);
                }
            }
        }

        // Elements a rejected create no longer brings into existence (already compensated by the composer).
        foreach (var op in frozen.AllOps.Where(o => o.Native.Type == OperationType.CreateElement && rejected.ContainsKey(o.Native.Id)))
        {
            if (scratch.GetElementIncludingDeleted(op.Native.ElementId) is { IsAlive: false })
            {
                removedBy.TryAdd(op.Native.ElementId, rejected[op.Native.Id]);
            }
        }

        var attaches = frozen.AllOps.Select(op => AttachOf(op, policy)).Where(a => a is not null).Select(a => a!).ToList();
        var createdDuringMerge = frozen.AllOps.Where(o => o.Native.Type == OperationType.CreateElement && frozen.Base.GetElementIncludingDeleted(o.Native.ElementId) is null)
            .Select(o => o.Native.ElementId).ToHashSet(StringComparer.Ordinal);

        void Emit(Operation operation, string group, string rule, string trigger, string element, string reason)
        {
            scratch.Apply(operation);
            operations.Add(operation);
            owners.Add(group);
            steps.Add(new RepairStep(rule, trigger, element, operation.ToString(), reason, group));
        }

        Operation New(OperationType type, string element, string? property = null) => new()
        {
            Id = Guid.NewGuid(),
            Type = type,
            WorkspaceId = workspace,
            ElementId = element,
            PropertyName = property,
            IsResolution = true
        };

        var progress = true;
        while (progress && steps.Count < maxSteps)
        {
            progress = false;
            var alive = scratch.Elements.ToDictionary(e => e.Id, StringComparer.Ordinal);
            var ownersOf = StructuralReader.Owners(scratch, policy);
            bool Owned(string id) => ownersOf.TryGetValue(id, out var set) && set.Any(alive.ContainsKey);

            // ---- R1 / R2: elements left without an owner
            foreach (var element in alive.Values.OrderBy(e => e.Id, StringComparer.Ordinal))
            {
                if (Owned(element.Id) || steps.Count >= maxSteps)
                {
                    continue;
                }

                var own = attaches.Where(a => a.Child == element.Id).ToList();
                if (own.Count == 0)
                {
                    continue; // never attached by either branch: not a consequence of this merge's decisions
                }

                // Every attachment must be defeated by a decision; the first one names the responsible group.
                string? responsible = null;
                var defeated = true;
                foreach (var attach in own.OrderBy(a => a.Op.Id, StringComparer.Ordinal))
                {
                    var by = rejected.TryGetValue(attach.Op.Native.Id, out var rejecting) ? rejecting
                        : removedBy.GetValueOrDefault(attach.Owner);
                    if (by is null)
                    {
                        defeated = false;
                        break;
                    }

                    responsible ??= by;
                }

                if (!defeated || responsible is null)
                {
                    continue;
                }

                var trigger = $"{element.TypeId ?? "?"} {element.Id} has no owner";
                if (createdDuringMerge.Contains(element.Id))
                {
                    var referrers = Referrers(scratch, element.Id).ToList();
                    if (referrers.Count > 0)
                    {
                        unrepaired[element.Id] = new UnrepairedViolation(trigger, element.Id,
                            $"It was created during the merge and its attachment was defeated, but it is still referenced by {string.Join(", ", referrers)}; deleting it would break a surviving effect.",
                            responsible);
                        continue;
                    }

                    unrepaired.Remove(element.Id);
                    Emit(New(OperationType.DeleteElement, element.Id), responsible, "R1-created-and-stranded", trigger, element.Id,
                        "Created during the merge; every attachment was defeated by the decision and nothing alive refers to it.");
                    removedBy[element.Id] = responsible;
                    progress = true;
                    continue;
                }

                // Pre-existing: back to the base owner, never deleted.
                var home = BaseAttachment(frozen.Base, element.Id, policy);
                if (home is null)
                {
                    continue; // it had no owner in the base either: a baseline condition
                }

                var (homeOwner, homeProperty, childSide, cardinality) = home.Value;
                if (!alive.ContainsKey(homeOwner))
                {
                    unrepaired[element.Id] = new UnrepairedViolation(trigger, element.Id,
                        $"It existed before the merge and was moved to an owner the decision removed, but its base owner {homeOwner} is not alive either.", responsible);
                    continue;
                }

                if (!childSide && cardinality != PropertyCardinality.UnorderedSet)
                {
                    unrepaired[element.Id] = new UnrepairedViolation(trigger, element.Id,
                        $"Its base owner holds it in {homeOwner}.{homeProperty}, which is not a set; re-inserting a removed list item is not expressible natively.", responsible);
                    continue;
                }

                unrepaired.Remove(element.Id);
                var back = childSide
                    ? New(OperationType.SetProperty, element.Id, homeProperty) with { Value = PropertyValue.Reference(homeOwner) }
                    : New(OperationType.AddSetItem, homeOwner, homeProperty) with { Value = PropertyValue.Reference(element.Id) };
                Emit(back, responsible, "R2-moved-and-stranded", trigger, element.Id,
                    $"Existed before the merge; the owner it was moved to was removed by the decision, so it returns to its base owner {homeOwner}.");
                progress = true;
            }

            // ---- R3: references written during the merge to an element a decision removed
            foreach (var holder in scratch.Elements.OrderBy(e => e.Id, StringComparer.Ordinal).ToList())
            {
                foreach (var property in holder.Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToList())
                {
                    if (policy.ContainerProperties.Contains(property.Name) || steps.Count >= maxSteps)
                    {
                        continue; // a container listing a removed child is how soft deletion looks; not a reference to repair
                    }

                    foreach (var target in StructuralReader.VisibleReferences(property).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList())
                    {
                        if (!removedBy.TryGetValue(target, out var group) || scratch.GetElementIncludingDeleted(target) is not { IsAlive: false })
                        {
                            continue;
                        }

                        var trigger = $"{holder.Id}.{property.Name} refers to removed element {target}";
                        var key = $"{holder.Id}.{property.Name}->{target}";
                        var baseProperty = frozen.Base.GetElementIncludingDeleted(holder.Id)?.GetProperty(property.Name);
                        var inBase = baseProperty is not null && StructuralReader.VisibleReferences(baseProperty).Contains(target);
                        if (inBase)
                        {
                            continue; // the reference is older than the merge: inherited, not a consequence of the decision
                        }

                        switch (property.Cardinality)
                        {
                            case PropertyCardinality.Single:
                                var baseValue = baseProperty?.SingleValue;
                                Emit(baseValue is null
                                        ? New(OperationType.UnsetProperty, holder.Id, property.Name)
                                        : New(OperationType.SetProperty, holder.Id, property.Name) with { Value = baseValue },
                                    group, "R3-reference-to-removed", trigger, holder.Id,
                                    "The reference was written during the merge; its target was removed by the decision, so the slot returns to its base value.");
                                unrepaired.Remove(key);
                                progress = true;
                                break;
                            case PropertyCardinality.UnorderedSet:
                                Emit(New(OperationType.RemoveSetItem, holder.Id, property.Name) with { Value = PropertyValue.Reference(target) },
                                    group, "R3-reference-to-removed", trigger, holder.Id,
                                    "The reference was added during the merge; its target was removed by the decision.");
                                unrepaired.Remove(key);
                                progress = true;
                                break;
                            default:
                                unrepaired[key] = new UnrepairedViolation(trigger, holder.Id,
                                    $"The reference is held in a {property.Cardinality.ToString().ToLowerInvariant()}; no compensation is derived for it.", group);
                                break;
                        }
                    }
                }
            }
        }

        if (steps.Count >= maxSteps && progress)
        {
            unrepaired["#bound"] = new UnrepairedViolation("repair bound reached", "", $"Stopped after {maxSteps} repair steps.", owners.LastOrDefault() ?? "");
        }

        return new RepairOutcome(operations, owners, steps, unrepaired.OrderBy(u => u.Key, StringComparer.Ordinal).Select(u => u.Value).ToList());
    }

    /// <summary>The attachment an operation makes: a child put under an owner, from either side of the containment vocabulary.</summary>
    private static Attach? AttachOf(OpRecord op, SelectionPolicy policy)
    {
        var native = op.Native;
        if (native.Value is not { Kind: ValueKind.Reference } value || native.PropertyName is null)
        {
            return null;
        }

        var adds = native.Type is OperationType.AddSetItem or OperationType.InsertListItem or OperationType.SetProperty or OperationType.PutMapEntry;
        if (adds && policy.ContainerProperties.Contains(native.PropertyName))
        {
            return new Attach(native.ElementId, value.Content, op, native.PropertyName, false);
        }

        return native.Type == OperationType.SetProperty && policy.OwnerProperties.Contains(native.PropertyName)
            ? new Attach(value.Content, native.ElementId, op, native.PropertyName, true)
            : null;
    }

    /// <summary>Where an element was attached in the base model: owner, property, which side holds it, and the property kind.</summary>
    private static (string Owner, string Property, bool ChildSide, PropertyCardinality Cardinality)? BaseAttachment(ModelState baseState, string child, SelectionPolicy policy)
    {
        foreach (var owner in baseState.Elements.OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            foreach (var property in owner.Properties.Values.Where(p => policy.ContainerProperties.Contains(p.Name)).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (StructuralReader.VisibleReferences(property).Contains(child))
                {
                    return (owner.Id, property.Name, false, property.Cardinality);
                }
            }
        }

        var self = baseState.GetElement(child);
        foreach (var name in policy.OwnerProperties.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (self?.GetProperty(name)?.SingleValue is { Kind: ValueKind.Reference } owner)
            {
                return (owner.Content, name, true, PropertyCardinality.Single);
            }
        }

        return null;
    }

    /// <summary>Alive elements that visibly refer to an element, as <c>holder.property</c>.</summary>
    private static IEnumerable<string> Referrers(ModelState state, string target) =>
        from holder in state.Elements
        where holder.Id != target
        from property in holder.Properties.Values
        where StructuralReader.VisibleReferences(property).Contains(target)
        orderby holder.Id, property.Name
        select $"{holder.Id}.{property.Name}";
}

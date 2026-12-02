using ModelSync.Core;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Validation;

/// <summary>Outcome of one structural check.</summary>
public enum CheckStatus
{
    /// <summary>Evaluated; no violation found.</summary>
    Satisfied,
    /// <summary>Evaluated; at least one violation found.</summary>
    Violated,
    /// <summary>Not evaluated: the profile, the encoding or the available requirements do not define it.</summary>
    NotEvaluated
}

/// <summary>One structural check with its findings.</summary>
/// <param name="Id">Stable check id.</param>
/// <param name="Description">What is checked.</param>
/// <param name="Status">Outcome.</param>
/// <param name="Violations">One line per violation (stable, sorted).</param>
/// <param name="Reason">Why a check was not evaluated.</param>
public sealed record StructuralCheck(string Id, string Description, CheckStatus Status, IReadOnlyList<string> Violations, string? Reason = null);

/// <summary>The checks of one model state.</summary>
public sealed record StructuralReport(IReadOnlyList<StructuralCheck> Checks)
{
    public IEnumerable<string> Violations => Checks.SelectMany(c => c.Violations.Select(v => $"{c.Id}: {v}"));

    /// <summary>
    /// The element a violation line is about. Lines start with the check id and then either
    /// "Kind id 'name' …" (most checks) or "id …" (the cycle checks).
    /// </summary>
    public static string SubjectOf(string violation)
    {
        var text = violation[(violation.IndexOf(": ", StringComparison.Ordinal) + 2)..];
        var words = text.Split(' ', 3);
        return words.Length >= 3 && words[2].StartsWith('\'') ? words[1] : words[0];
    }
}

/// <summary>A final state compared with its baseline: what was already wrong, and what the merge introduced.</summary>
/// <param name="Baseline">Violations already present before the merge (not attributed to it).</param>
/// <param name="Introduced">Violations of the final state that the baseline does not have.</param>
/// <param name="NotEvaluated">Ids of checks that were not evaluated — the report makes no claim about them.</param>
public sealed record StructuralComparison(IReadOnlyList<string> Baseline, IReadOnlyList<string> Introduced, IReadOnlyList<string> NotEvaluated);

/// <summary>
/// Schema-aware structural checks for models in the UML class-model profile
/// used by the original-case adapter and by the built-in cases (elements
/// typed Package / Class / Attribute / Operation / Generalization /
/// Association …, containment in <c>owned*</c> sets).
///
/// This lives outside the native core on purpose. The core has no schema: it
/// replays operations totally and enforces neither containment nor
/// multiplicity, and that must not change to serve an evaluation. The
/// validator is a host-side reader of a final state; it changes nothing and
/// by default blocks nothing. It checks a stated subset — it is not "UML
/// validity", and every check it does not perform is listed as NOT_EVALUATED
/// instead of being silently assumed.
///
/// Only schema-level rules are used: nothing from an oracle, and no
/// requirement text. Intermediate states of a replay may violate the rules;
/// only a final state is judged, against its own baseline.
/// </summary>
public static class UmlProfileValidator
{
    private static readonly string[] ClassifierKinds = { "Class", "Enumeration", "Signal", "AssociationClass", "DataType", "Interface" };
    private static readonly string[] FeatureContainers = { "ownedAttributes", "ownedOperations", "ownedLiterals" };

    public static StructuralReport Validate(ModelState model, SelectionPolicy? policy = null)
    {
        policy ??= new SelectionPolicy();
        var alive = model.Elements.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var owners = StructuralReader.Owners(model, policy)
            .ToDictionary(o => o.Key, o => o.Value.Where(alive.ContainsKey).OrderBy(x => x, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);

        var checks = new List<StructuralCheck>
        {
            Check("containment-single-owner", "An element has at most one owner.",
                alive.Keys.Where(id => owners.GetValueOrDefault(id)?.Count > 1)
                    .Select(id => $"{Describe(alive[id])} is owned by {string.Join(" and ", owners[id])}")),

            Check("containment-acyclic", "Ownership has no cycles.", OwnershipCycles(alive.Keys, owners)),

            Check("containment-owner-present", "Every element except a root package has an owner.",
                alive.Values.Where(e => e.TypeId != "Package" && (owners.GetValueOrDefault(e.Id)?.Count ?? 0) == 0)
                    .Select(e => $"{Describe(e)} has no owner")),

            Check("reference-endpoints", "A reference points at an element that exists and has an admissible kind.", Endpoints(model, alive, policy)),

            Check("generalization-acyclic", "No classifier is its own ancestor.", InheritanceCycles(alive)),

            Check("multiplicity-bounds", "Stated bounds are well-formed and lower does not exceed upper.", Bounds(alive.Values)),

            Check("members-distinguishable", "Features of one classifier have distinct names per kind.", DuplicateMembers(alive, policy)),

            new("association-end-opposites", "Opposite ends agree.", CheckStatus.NotEvaluated, Array.Empty<string>(),
                "Ends are properties of their association in this encoding; there is no separate opposite to compare."),
            new("collection-ordering-uniqueness", "Ordered / unique semantics of multi-valued features.", CheckStatus.NotEvaluated, Array.Empty<string>(),
                "The profile's multi-valued slots are unordered sets natively; no ordered or bag-valued feature is represented."),
            new("inherited-feature-restrictions", "Restrictions on inherited features and operations.", CheckStatus.NotEvaluated, Array.Empty<string>(),
                "Needs authoritative requirements, which the sources do not provide.")
        };

        return new StructuralReport(checks);
    }

    /// <summary>Separates what a final state inherited from its baseline from what was newly introduced.</summary>
    public static StructuralComparison Compare(ModelState baseline, ModelState final, SelectionPolicy? policy = null)
    {
        var before = Validate(baseline, policy).Violations.ToHashSet(StringComparer.Ordinal);
        var after = Validate(final, policy);
        return new StructuralComparison(
            after.Violations.Where(before.Contains).OrderBy(v => v, StringComparer.Ordinal).ToList(),
            after.Violations.Where(v => !before.Contains(v)).OrderBy(v => v, StringComparer.Ordinal).ToList(),
            after.Checks.Where(c => c.Status == CheckStatus.NotEvaluated).Select(c => c.Id).ToList());
    }

    private static StructuralCheck Check(string id, string description, IEnumerable<string> violations)
    {
        var list = violations.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();
        return new StructuralCheck(id, description, list.Count == 0 ? CheckStatus.Satisfied : CheckStatus.Violated, list);
    }

    private static string Describe(ElementState element) =>
        $"{element.TypeId ?? "?"} {element.Id} '{element.GetProperty("name")?.SingleValue?.Content ?? ""}'";

    private static IEnumerable<string> OwnershipCycles(IEnumerable<string> ids, Dictionary<string, List<string>> owners)
    {
        foreach (var id in ids)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { id };
            var frontier = new Queue<string>(owners.GetValueOrDefault(id) ?? new List<string>());
            while (frontier.Count > 0)
            {
                var current = frontier.Dequeue();
                if (current == id)
                {
                    yield return $"{id} owns itself (directly or transitively)";
                    break;
                }

                if (seen.Add(current))
                {
                    foreach (var next in owners.GetValueOrDefault(current) ?? new List<string>())
                    {
                        frontier.Enqueue(next);
                    }
                }
            }
        }
    }

    private static IEnumerable<string> Endpoints(ModelState model, Dictionary<string, ElementState> alive, SelectionPolicy policy)
    {
        foreach (var element in alive.Values)
        {
            foreach (var property in element.Properties.Values)
            {
                foreach (var target in StructuralReader.VisibleReferences(property))
                {
                    if (!alive.TryGetValue(target, out var referenced))
                    {
                        var existed = model.GetElementIncludingDeleted(target) is not null;
                        if (existed && policy.ContainerProperties.Contains(property.Name))
                        {
                            // A container still listing a deleted child is how soft deletion looks natively
                            // when the child was deleted without being detached; it is not a dangling reference.
                            continue;
                        }

                        yield return $"{Describe(element)}.{property.Name} -> {target} ({(existed ? "deleted" : "unknown")})";
                        continue;
                    }

                    // Kind conformance for the reference roles the profile defines.
                    var mustBeClassifier = property.Name is "general" or "superClass" or "source" or "target" or "associationClass" ||
                                           (property.Name == "type" && element.TypeId is "Attribute");
                    if (mustBeClassifier && !ClassifierKinds.Contains(referenced.TypeId))
                    {
                        yield return $"{Describe(element)}.{property.Name} -> {Describe(referenced)} is not a classifier";
                    }
                }
            }
        }
    }

    private static IEnumerable<string> InheritanceCycles(Dictionary<string, ElementState> alive)
    {
        // Both encodings: a superClass reference on the class, and Generalization elements owned by the specific class.
        var parents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string child, string parent)
        {
            if (!parents.TryGetValue(child, out var list))
            {
                parents[child] = list = new List<string>();
            }

            list.Add(parent);
        }

        foreach (var element in alive.Values)
        {
            if (element.GetProperty("superClass")?.SingleValue is { Kind: ValueKind.Reference } super)
            {
                Add(element.Id, super.Content);
            }

            if (element.GetProperty("ownedGeneralizations") is { } owned)
            {
                foreach (var generalization in StructuralReader.VisibleReferences(owned))
                {
                    if (alive.TryGetValue(generalization, out var g) && g.GetProperty("general")?.SingleValue is { Kind: ValueKind.Reference } general)
                    {
                        Add(element.Id, general.Content);
                    }
                }
            }
        }

        foreach (var start in parents.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var frontier = new Queue<string>(parents[start]);
            while (frontier.Count > 0)
            {
                var current = frontier.Dequeue();
                if (current == start)
                {
                    yield return $"{start} inherits from itself";
                    break;
                }

                if (seen.Add(current) && parents.TryGetValue(current, out var next))
                {
                    foreach (var parent in next)
                    {
                        frontier.Enqueue(parent);
                    }
                }
            }
        }
    }

    private static IEnumerable<string> Bounds(IEnumerable<ElementState> elements)
    {
        static int? Parse(string? text) => text switch
        {
            null => null,
            "*" => int.MaxValue,
            _ => int.TryParse(text, out var value) && value >= 0 ? value : -1
        };

        foreach (var element in elements)
        {
            foreach (var (lowerKey, upperKey) in new[] { ("lower", "upper"), ("sourceLower", "sourceUpper"), ("targetLower", "targetUpper") })
            {
                var lower = Parse(element.GetProperty(lowerKey)?.SingleValue?.Content);
                var upper = Parse(element.GetProperty(upperKey)?.SingleValue?.Content);
                if (lower == -1 || upper == -1)
                {
                    yield return $"{Describe(element)} has a malformed bound ({lowerKey}/{upperKey})";
                }
                else if (lower is not null && upper is not null && lower > upper)
                {
                    yield return $"{Describe(element)} has {lowerKey} above {upperKey}";
                }
                else if (upper == 0)
                {
                    yield return $"{Describe(element)} has {upperKey} 0";
                }
            }
        }
    }

    private static IEnumerable<string> DuplicateMembers(Dictionary<string, ElementState> alive, SelectionPolicy policy)
    {
        foreach (var owner in alive.Values)
        {
            foreach (var container in FeatureContainers.Where(policy.ContainerProperties.Contains))
            {
                if (owner.GetProperty(container) is not { } property)
                {
                    continue;
                }

                var names = StructuralReader.VisibleReferences(property)
                    .Where(alive.ContainsKey)
                    .Select(id => alive[id].GetProperty("name")?.SingleValue?.Content)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .GroupBy(n => n!, StringComparer.Ordinal).Where(g => g.Count() > 1);
                foreach (var duplicate in names)
                {
                    yield return $"{Describe(owner)} has {duplicate.Count()} members named '{duplicate.Key}' in {container}";
                }
            }
        }
    }
}

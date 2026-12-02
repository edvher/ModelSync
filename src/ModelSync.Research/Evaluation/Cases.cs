using ModelSync.Core;
using ModelSync.Research.Freezing;
using ModelSync.Research.Selection;

namespace ModelSync.Research.Evaluation;

/// <summary>How a benchmark case came to be. Synthetic and source-derived cases are never aggregated together.</summary>
public static class CaseProvenance
{
    /// <summary>Self-authored analogue of a published scenario family. NOT a reproduction of the original artifact.</summary>
    public const string SyntheticAnalogue = "SYNTHETIC_ANALOGUE";
    /// <summary>Self-authored control or contract case (negatives, locality limits, native acceptance).</summary>
    public const string SyntheticControl = "SYNTHETIC_CONTROL";
    /// <summary>Produced by the seeded scaling generator.</summary>
    public const string Generated = "GENERATED_VARIANT";
    /// <summary>
    /// Reconstructed from a published source artifact (base model + change
    /// reports) through a documented, loss-aware adapter. The inputs are the
    /// source's; the operation history is reconstructed, not recorded.
    /// </summary>
    public const string SourceReconstructed = "SOURCE_RECONSTRUCTED";

    /// <summary>True for labels that denote self-authored material.</summary>
    public static bool IsSynthetic(string provenance) => provenance is SyntheticAnalogue or SyntheticControl or Generated;
}

/// <summary>
/// The input side of a benchmark case: a base history and two concurrent
/// branch histories as native operations, plus requirements both branches
/// were legitimately given. A case carries NO oracle — expected conflicts live
/// in a separate <see cref="CaseOracle"/> that only the scorer receives.
/// </summary>
public sealed record BenchmarkCase(
    string Id,
    string Family,
    string Title,
    string Description,
    string Provenance,
    IReadOnlyList<Operation> BaseOperations,
    IReadOnlyList<Operation> LeftOperations,
    IReadOnlyList<Operation> RightOperations,
    IReadOnlyList<string> Requirements,
    IReadOnlyDictionary<string, string> Factors)
{
    /// <summary>
    /// Executable requirements of the case: shared input like <see cref="Requirements"/> (which
    /// holds their texts too), evaluated by the host. Empty for every case of the first study.
    /// </summary>
    public IReadOnlyList<Resolution.RequirementCheck> Checks { get; init; } = Array.Empty<Resolution.RequirementCheck>();

    /// <summary>
    /// Legacy content hash (v1): 64 bits over one concatenated list of rendered operations. Kept
    /// unchanged so that results recorded before <see cref="ContentHashV2"/> stay comparable.
    /// It does not separate the three histories and does not cover provenance or factors —
    /// use <see cref="ContentHashV2"/> for identity.
    /// </summary>
    public string ContentHash => Canonical.ShortHash(new
    {
        Id,
        ops = BaseOperations.Concat(LeftOperations).Concat(RightOperations).Select(o => $"{o.Id:N}|{o}").ToList(),
        Requirements
    }, 16);

    /// <summary>
    /// Case identity (v2): the full SHA-256 of a canonical, structured serialization — the base,
    /// left and right histories as three distinct arrays of field-wise operations, the
    /// requirements, the provenance label and the factors (which, for a source-derived case,
    /// carry the source revision, the per-file source hashes and the adapter version).
    /// Title and description are presentation and are not part of the identity; the oracle is
    /// hashed separately (<see cref="CaseOracle.Hash"/>) because it is not case input.
    /// </summary>
    public string ContentHashV2
    {
        get
        {
            var content = Canonical.Serialize(new
            {
                schema = "modelsync-case/2",
                id = Id,
                provenance = Provenance,
                @base = BaseOperations.Select(Describe).ToList(),
                left = LeftOperations.Select(Describe).ToList(),
                right = RightOperations.Select(Describe).ToList(),
                requirements = Requirements,
                factors = Factors.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new[] { f.Key, f.Value }).ToList()
            });

            // Executable requirements enter the identity only when a case has any: the hashes of
            // every case of the first study are exactly what they were.
            return Checks.Count == 0
                ? Canonical.Sha256(content)
                : Canonical.Sha256(content + Canonical.Serialize(new { checks = Checks.OrderBy(c => c.Id, StringComparer.Ordinal).ToList() }));
        }
    }

    /// <summary>Field-wise, order-stable rendering of one operation (no workspace, no timestamp).</summary>
    private static object Describe(Operation o) => new
    {
        id = o.Id.ToString("N"),
        type = o.Type.ToString(),
        element = o.ElementId,
        elementType = o.ElementTypeId,
        property = o.PropertyName,
        valueKind = o.Value?.Kind.ToString(),
        value = o.Value?.Content,
        item = o.ItemId,
        after = o.AfterItemId,
        mapKey = o.MapKey
    };
}

/// <summary>An expected conflict instance with the evidence a detection must cite.</summary>
public sealed record OracleConflict(
    string Id,
    string Kind,
    string Type,
    IReadOnlyList<string> Left,
    IReadOnlyList<string> Right,
    IReadOnlyList<string> Elements)
{
    /// <summary>Further sufficient evidence sets for the same conflict (see <see cref="EvidenceItem.Alternatives"/>).</summary>
    public IReadOnlyList<EvidenceAlternative> Alternatives { get; init; } = Array.Empty<EvidenceAlternative>();

    /// <summary>
    /// Where the expectation comes from: <c>PUBLISHED_FAMILY</c> (the scenario family the source
    /// was published for), <c>ARTIFACT_OBSERVED</c> (visible in the source artifact but not
    /// labelled by its authors) or <c>AUTHORED</c> (self-authored case).
    /// </summary>
    public string Origin { get; init; } = "AUTHORED";

    public EvidenceItem ToEvidence() => new(Kind, Type, Left, Right, Elements, Id) { Alternatives = Alternatives };
}

/// <summary>
/// Which side choices are acceptable for an expected conflict and whether the
/// semantic outcome can be verified by an executable assertion. Where no
/// preference can be justified both sides are listed; where nothing can be
/// verified the outcome is reported as UNVERIFIED instead of inventing a winner.
/// </summary>
public sealed record AllowedOutcome(string ConflictId, IReadOnlyList<string> AllowedSides, bool SemanticallyVerifiable, string Note);

/// <summary>An executable check on the final merged model, evaluated only by the harness after all decisions.</summary>
/// <param name="Kind">ELEMENT_ALIVE, ELEMENT_ABSENT, PROPERTY_EQUALS, SINGLE_OWNER or NOT_INHERITS_OPERATION.</param>
/// <param name="Description">What the check stands for.</param>
/// <param name="ElementId">Subject element.</param>
/// <param name="Argument">Property name / operation id, depending on the kind.</param>
/// <param name="Value">Expected value for PROPERTY_EQUALS.</param>
/// <param name="ConflictId">The expected conflict this constraint belongs to (semantic constraints only).</param>
public sealed record OracleAssertion(string Kind, string Description, string ElementId, string? Argument = null, string? Value = null, string? ConflictId = null);

/// <summary>
/// The independent oracle of a case: expected conflicts, acceptable outcomes,
/// postconditions for independent changes and executable semantic
/// constraints. It is authored by hand next to the case, never derived from
/// the detector, the selector or a model, and it never enters a prompt.
/// </summary>
public sealed record CaseOracle(
    IReadOnlyList<OracleConflict> Conflicts,
    IReadOnlyList<AllowedOutcome> AllowedOutcomes,
    IReadOnlyList<OracleAssertion> Preserve,
    IReadOnlyList<OracleAssertion> SemanticConstraints,
    int ExpectedMandatoryGroups)
{
    /// <summary>Full SHA-256 of the oracle. Recorded with every run; never part of the case hash.</summary>
    public string Hash => Canonical.Sha256(Canonical.Serialize(new
    {
        schema = "modelsync-oracle/1",
        conflicts = Conflicts,
        outcomes = AllowedOutcomes,
        preserve = Preserve,
        constraints = SemanticConstraints,
        mandatory = ExpectedMandatoryGroups
    }));
}

/// <summary>A case together with its oracle. Pipelines receive <see cref="Case"/> only.</summary>
public sealed record CaseDefinition(BenchmarkCase Case, CaseOracle Oracle);

/// <summary>
/// Writes native operations for one side of a case and hands back the stable
/// aliases of what it wrote, so oracles can cite evidence without counting
/// operations by hand. Operation ids are derived from case id, side and
/// position — the same case always yields byte-identical histories.
/// </summary>
public sealed class ModelWriter
{
    private readonly string _caseId;
    private readonly string _prefix;
    private readonly List<Operation> _operations = new();

    internal ModelWriter(string caseId, string prefix)
    {
        _caseId = caseId;
        _prefix = prefix;
    }

    /// <summary>Everything written so far, in order.</summary>
    public IReadOnlyList<Operation> Operations => _operations;

    private string Emit(OperationType type, string element, Func<Operation, Operation>? configure = null)
    {
        var index = _operations.Count + 1;
        var operation = new Operation
        {
            Id = Canonical.DeterministicGuid($"{_caseId}|{_prefix}|{index}"),
            Type = type,
            ElementId = element,
            Timestamp = DateTimeOffset.UnixEpoch
        };
        _operations.Add(configure is null ? operation : configure(operation));
        return $"{_prefix}-{index:D4}";
    }

    public string Create(string id, string type) => Emit(OperationType.CreateElement, id, o => o with { ElementTypeId = type });
    public string Delete(string id) => Emit(OperationType.DeleteElement, id);

    public string Set(string id, string property, string value) =>
        Emit(OperationType.SetProperty, id, o => o with { PropertyName = property, Value = PropertyValue.String(value) });

    /// <summary>Clears a single-valued property.</summary>
    public string Unset(string id, string property) =>
        Emit(OperationType.UnsetProperty, id, o => o with { PropertyName = property });

    public string SetRef(string id, string property, string target) =>
        Emit(OperationType.SetProperty, id, o => o with { PropertyName = property, Value = PropertyValue.Reference(target) });

    public string AddRef(string id, string property, string target) =>
        Emit(OperationType.AddSetItem, id, o => o with { PropertyName = property, Value = PropertyValue.Reference(target) });

    public string RemoveRef(string id, string property, string target) =>
        Emit(OperationType.RemoveSetItem, id, o => o with { PropertyName = property, Value = PropertyValue.Reference(target) });

    public string Insert(string id, string property, string itemId, string value, string? after) =>
        Emit(OperationType.InsertListItem, id, o => o with
        {
            PropertyName = property, ItemId = itemId, AfterItemId = after, Value = PropertyValue.String(value)
        });

    // ---- Small class-diagram vocabulary used by the synthetic cases. Containment is
    // ---- stored on the container (ownedElements / ownedAttributes / ownedOperations / ownedLiterals).

    /// <summary>A package (namespace root).</summary>
    public string[] Package(string id, string name) => new[] { Create(id, "Package"), Set(id, "name", name) };

    /// <summary>A class owned by a package, optionally with a superclass. Returns [create, name, (superClass), attach].</summary>
    public string[] Class(string id, string name, string package, string? super = null, string type = "Class")
    {
        var ops = new List<string> { Create(id, type), Set(id, "name", name) };
        if (super is not null)
        {
            ops.Add(SetRef(id, "superClass", super));
        }

        ops.Add(AddRef(package, "ownedElements", id));
        return ops.ToArray();
    }

    /// <summary>An attribute owned by a class. Returns [create, name, type, attach].</summary>
    public string[] Attribute(string id, string name, string type, string owner, bool typeIsReference = false) => new[]
    {
        Create(id, "Attribute"),
        Set(id, "name", name),
        typeIsReference ? SetRef(id, "type", type) : Set(id, "type", type),
        AddRef(owner, "ownedAttributes", id)
    };

    /// <summary>An operation signature owned by a class. Returns [create, name, attach].</summary>
    public string[] Signature(string id, string name, string owner) => new[]
    {
        Create(id, "Operation"), Set(id, "name", name), AddRef(owner, "ownedOperations", id)
    };

    /// <summary>A binary association owned by a package. Returns [create, name, source, target, attach].</summary>
    public string[] Association(string id, string name, string package, string source, string target, string type = "Association") => new[]
    {
        Create(id, type), Set(id, "name", name), SetRef(id, "source", source), SetRef(id, "target", target),
        AddRef(package, "ownedElements", id)
    };
}

/// <summary>Fluent construction of a <see cref="CaseDefinition"/>.</summary>
public sealed class CaseBuilder
{
    private readonly List<OracleConflict> _conflicts = new();
    private readonly List<AllowedOutcome> _outcomes = new();
    private readonly List<OracleAssertion> _preserve = new();
    private readonly List<OracleAssertion> _constraints = new();
    private readonly List<string> _requirements = new();
    private readonly List<Resolution.RequirementCheck> _checks = new();
    private readonly Dictionary<string, string> _factors = new(StringComparer.Ordinal);

    public CaseBuilder(string id, string family, string title, string description, string provenance)
    {
        Id = id;
        Family = family;
        Title = title;
        Description = description;
        Provenance = provenance;
        Base = new ModelWriter(id, "B");
        Left = new ModelWriter(id, "L");
        Right = new ModelWriter(id, "R");
    }

    public string Id { get; }
    public string Family { get; }
    public string Title { get; }
    public string Description { get; }
    public string Provenance { get; }
    public ModelWriter Base { get; }
    public ModelWriter Left { get; }
    public ModelWriter Right { get; }

    /// <summary>Number of native conflicts that are expected to need a side choice.</summary>
    public int ExpectedMandatoryGroups { get; set; }

    /// <summary>A requirement both branches were given (enters prompts; must never state an expected answer).</summary>
    public CaseBuilder Requirement(string text)
    {
        _requirements.Add(text);
        return this;
    }

    /// <summary>Adds an executable requirement; its text is given to every arm like any other requirement.</summary>
    public CaseBuilder Check(Resolution.RequirementCheck check)
    {
        _checks.Add(check);
        _requirements.Add(check.Text);
        return this;
    }

    public CaseBuilder Factor(string name, object value)
    {
        _factors[name] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        return this;
    }

    /// <summary>Declares an expected conflict and its acceptable outcomes.</summary>
    public CaseBuilder Expect(
        string id, string kind, string type, IEnumerable<string> left, IEnumerable<string> right, IEnumerable<string> elements,
        IEnumerable<string>? allowedSides = null, bool verifiable = false, string note = "")
    {
        _conflicts.Add(new OracleConflict(id, kind, type, left.ToList(), right.ToList(), elements.ToList()));
        _outcomes.Add(new AllowedOutcome(id, (allowedSides ?? new[] { "LEFT", "RIGHT" }).ToList(), verifiable, note));
        return this;
    }

    /// <summary>Declares a further sufficient evidence set for the most recently expected conflict.</summary>
    public CaseBuilder OrEvidence(IEnumerable<string> left, IEnumerable<string> right, IEnumerable<string> elements)
    {
        var last = _conflicts[^1];
        _conflicts[^1] = last with
        {
            Alternatives = last.Alternatives.Append(new EvidenceAlternative(left.ToList(), right.ToList(), elements.ToList())).ToList()
        };
        return this;
    }

    /// <summary>Sets the origin label of the most recently expected conflict.</summary>
    public CaseBuilder Origin(string origin)
    {
        _conflicts[^1] = _conflicts[^1] with { Origin = origin };
        return this;
    }

    /// <summary>A postcondition for an independent change that every merge must preserve.</summary>
    public CaseBuilder Preserve(OracleAssertion assertion)
    {
        _preserve.Add(assertion);
        return this;
    }

    /// <summary>An executable semantic constraint of an expected conflict.</summary>
    public CaseBuilder Constraint(OracleAssertion assertion)
    {
        _constraints.Add(assertion);
        return this;
    }

    public CaseDefinition Build() => new(
        new BenchmarkCase(Id, Family, Title, Description, Provenance,
            Base.Operations.ToList(), Left.Operations.ToList(), Right.Operations.ToList(),
            _requirements.ToList(), new Dictionary<string, string>(_factors, StringComparer.Ordinal)) { Checks = _checks.ToList() },
        new CaseOracle(_conflicts.ToList(), _outcomes.ToList(), _preserve.ToList(), _constraints.ToList(), ExpectedMandatoryGroups));
}

/// <summary>
/// A case materialized on a real <see cref="ModelService"/>: the base is
/// committed to the public branch, both sides edit their own private
/// workspace concurrently, and the right side has already committed — so the
/// left workspace now faces exactly the native merge the study is about.
/// </summary>
public sealed class CaseRuntime
{
    public const string SeedWorkspace = "seed";
    public const string LeftWorkspace = "left";
    public const string RightWorkspace = "right";

    private CaseRuntime(ModelService service, BenchmarkCase @case)
    {
        Service = service;
        Case = @case;
    }

    public ModelService Service { get; }
    public BenchmarkCase Case { get; }

    /// <summary>Sets a case up through the regular checkout/apply/commit API.</summary>
    public static CaseRuntime Materialize(BenchmarkCase @case)
    {
        var service = new ModelService();

        service.Checkout(SeedWorkspace);
        foreach (var operation in @case.BaseOperations)
        {
            service.Apply(SeedWorkspace, operation with { WorkspaceId = SeedWorkspace });
        }

        service.Commit(SeedWorkspace);

        // Both sides branch from the same public head and edit concurrently.
        service.Checkout(LeftWorkspace);
        service.Checkout(RightWorkspace);
        foreach (var operation in @case.LeftOperations)
        {
            service.Apply(LeftWorkspace, operation with { WorkspaceId = LeftWorkspace });
        }

        foreach (var operation in @case.RightOperations)
        {
            service.Apply(RightWorkspace, operation with { WorkspaceId = RightWorkspace });
        }

        service.Commit(RightWorkspace);
        return new CaseRuntime(service, @case);
    }

    /// <summary>Freezes the pending merge of the left workspace.</summary>
    public FrozenMerge Freeze() => MergeFreezer.Freeze(Service, LeftWorkspace, Freezing.Provenance.Generated);

    /// <summary>
    /// Finishes the native protocol after the left workspace was merged:
    /// left commits, right updates. Returns the logical and history hashes of
    /// the public, left and right models.
    /// </summary>
    public (IReadOnlyDictionary<string, string> Logical, IReadOnlyDictionary<string, string> History) Synchronize()
    {
        Service.Commit(LeftWorkspace);
        Service.Update(RightWorkspace);
        var workspaces = new[] { ModelService.PublicWorkspaceId, LeftWorkspace, RightWorkspace };
        return (
            workspaces.ToDictionary(w => w, w => Resolution.StateHasher.LogicalHash(Service.GetModel(w)), StringComparer.Ordinal),
            workspaces.ToDictionary(w => w, w => Resolution.StateHasher.HistoryHash(Service.GetModel(w)), StringComparer.Ordinal));
    }
}

/// <summary>Evaluates oracle assertions on a final model. Used by the harness only.</summary>
public static class AssertionEvaluator
{
    public static bool Holds(OracleAssertion assertion, ModelState model, SelectionPolicy policy) =>
        Holds(assertion.Kind, assertion.ElementId, assertion.Argument, assertion.Value, model, policy);

    /// <summary>
    /// Evaluates a check given by its parts. The same check kinds serve two roles that never mix:
    /// an oracle's assertions (read only when scoring) and a case's executable requirements
    /// (shared input, evaluated by the host on previews).
    /// </summary>
    public static bool Holds(string kind, string elementId, string? argument, string? value, ModelState model, SelectionPolicy policy)
    {
        var assertion = new { Kind = kind, ElementId = elementId, Argument = argument, Value = value };
        var element = model.GetElement(assertion.ElementId);
        switch (assertion.Kind)
        {
            case "ELEMENT_ALIVE":
                return element is not null;
            case "ELEMENT_ABSENT":
                return element is null;
            case "PROPERTY_EQUALS":
                return element?.GetProperty(assertion.Argument!)?.SingleValue?.Content == assertion.Value;
            case "SINGLE_OWNER":
            {
                // Containment must be a tree: an alive element has at most one alive owner.
                var owners = StructuralReader.Owners(model, policy).GetValueOrDefault(assertion.ElementId);
                return element is null || (owners?.Count(o => model.GetElement(o) is not null) ?? 0) <= 1;
            }
            case "NOT_INHERITS_OPERATION":
            {
                // Walk the superClass chain: the operation must not be visible on the element.
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var current = element;
                while (current is not null && seen.Add(current.Id))
                {
                    var owned = current.GetProperty("ownedOperations");
                    if (owned is not null && StructuralReader.VisibleReferences(owned).Contains(assertion.Argument))
                    {
                        return false;
                    }

                    var super = current.GetProperty("superClass")?.SingleValue;
                    current = super is { Kind: ValueKind.Reference } ? model.GetElement(super.Content) : null;
                }

                return true;
            }
            case "OWNED_BY":
            {
                // The element is alive and the named owner holds it in the named containment property.
                var owner = model.GetElement(assertion.Argument!);
                var slot = owner?.GetProperty(assertion.Value!);
                return element is not null && slot is not null && StructuralReader.VisibleReferences(slot).Contains(assertion.ElementId);
            }
            case "UNIQUE_CHILD_NAMES":
            {
                // No two alive children in the named containment property carry the same name.
                var slot = element?.GetProperty(assertion.Argument!);
                var names = (slot is null ? Enumerable.Empty<string>() : StructuralReader.VisibleReferences(slot))
                    .Select(model.GetElement).Where(child => child is not null)
                    .Select(child => child!.GetProperty("name")?.SingleValue?.Content).Where(name => name is not null).ToList();
                return names.Count == names.Distinct(StringComparer.Ordinal).Count();
            }
            default:
                throw new InvalidOperationException($"Unknown assertion kind '{assertion.Kind}'.");
        }
    }
}

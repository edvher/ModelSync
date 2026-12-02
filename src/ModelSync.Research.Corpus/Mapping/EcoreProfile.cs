namespace ModelSync.Research.Corpus.Mapping;

/// <summary>
/// Result of assessing one construct on one layer. The order is the order of
/// severity: aggregating several constructs takes the maximum.
/// </summary>
public enum Outcome
{
    /// <summary>The layer does not apply to the construct (e.g. runtime enforcement of a package name).</summary>
    NOT_APPLICABLE = 0,

    /// <summary>The native core provides exactly the declared semantics on this layer.</summary>
    EXACT = 1,

    /// <summary>A native mechanism holds the data but with different semantics; the difference is stated in the reason.</summary>
    APPROXIMATED = 2,

    /// <summary>The native core has no mechanism for it.</summary>
    UNSUPPORTED = 3,

    /// <summary>The construct is invalid or unresolved in the source; nothing can be said about it.</summary>
    ERROR = 4
}

/// <summary>
/// One row of the declared profile: how an Ecore construct fares on the three
/// independent layers. <see cref="Representation"/> — can the declared
/// semantics be held by native elements, properties and collection kinds?
/// <see cref="Enforcement"/> — does the core reject a state or operation that
/// violates it? <see cref="Operations"/> — do the native operations express
/// the edits the construct implies? A construct outside the profile
/// (<see cref="InProfile"/> false) is reported but not counted against the
/// declared-profile verdict of a file.
/// </summary>
public sealed record ConstructRule(
    string Key,
    bool InProfile,
    Outcome Representation,
    Outcome Enforcement,
    Outcome Operations,
    string Reason);

/// <summary>
/// The Ecore profile ModelSync's native representation is evaluated against.
/// It is a constant of the code, fixed before any corpus run, so a result can
/// never be improved by redefining support after the fact. The outcomes are
/// claims about <c>ModelSync.Core</c> as it is: four property kinds
/// (<c>Single</c>, <c>UnorderedSet</c>, <c>List</c>, <c>Map</c>), untyped
/// properties, soft-deleted elements, and no validation of bounds, types,
/// containment or opposites. Where a claim is checkable by execution the
/// instance exercise measures it; the table is not derived from the absence of
/// exceptions.
/// </summary>
public static class EcoreProfile
{
    /// <summary>
    /// Changing any rule requires a new id; results record it. The profile
    /// presupposes valid, fully resolved Ecore: every rule with an ERROR outcome
    /// is in the profile, so an invalid or unresolved construct keeps a file out
    /// of every coverage verdict instead of being ignored as "out of profile".
    /// </summary>
    public const string Id = "modelsync-ecore-structural-profile/1";

    private const Outcome NA = Outcome.NOT_APPLICABLE;
    private const Outcome EX = Outcome.EXACT;
    private const Outcome AP = Outcome.APPROXIMATED;
    private const Outcome UN = Outcome.UNSUPPORTED;
    private const Outcome ER = Outcome.ERROR;

    public static IReadOnlyList<ConstructRule> Rules { get; } = new ConstructRule[]
    {
        // ---- packages and classifiers
        new("package", true, EX, NA, NA, "A namespace element; name, nsURI and nsPrefix are properties, identity is the containment path."),
        new("package.nested", true, EX, NA, NA, "eSubpackages is kept as a containment list on the parent package element."),
        new("root.nonPackage", false, EX, NA, NA, "A root object that is not an EPackage is imported as model data but describes no instantiable language."),
        new("class.concrete", true, EX, NA, EX, "A type element; instances are native elements created with CreateElement and ElementTypeId."),
        new("class.abstract", true, EX, UN, NA, "The flag is metadata. The core does not refuse to create an element typed by an abstract class."),
        new("class.interface", true, EX, UN, NA, "The flag is metadata. The core does not refuse to create an element typed by an interface."),
        new("class.supertypes.single", true, EX, UN, NA, "The supertype list is metadata and inheritance is flattened by the host. The core checks no type conformance."),
        new("class.supertypes.multiple", true, EX, UN, NA, "Multiple inheritance is metadata flattened by the host in EMF order. The core checks no type conformance."),
        new("class.supertypes.cycle", true, ER, NA, NA, "The inheritance graph has a cycle; this is invalid Ecore."),
        new("datatype.custom", true, EX, NA, NA, "The declaration (name, instanceClassName, serializable) is metadata; see type.* for how values are held."),
        new("enum", true, EX, NA, NA, "The enum and its literals are metadata elements."),
        new("enum.literal", true, EX, NA, NA, "Name, value and literal are properties of a metadata element."),

        // ---- structural features
        new("attribute", true, EX, NA, NA, "A property of the owning type element; see collection.*, bounds.* and type.* for its semantics."),
        new("reference.cross", true, EX, UN, EX, "Values are native Reference values. No referential integrity: the target may be missing or soft-deleted, and its type is not checked."),
        new("reference.containment", true, EX, UN, AP, "The containment flag is metadata and the child is referenced from the owner. Single ownership, acyclicity and cascading delete are not enforced; creating or moving a child takes several independent operations."),
        new("reference.opposite", true, EX, UN, AP, "Both ends are independent properties. The host must write both; the core does not keep them consistent and offers no atomic pair."),
        new("reference.keys", true, EX, UN, NA, "eKeys is metadata; key uniqueness is not enforced."),
        new("reference.resolveProxies.false", true, EX, NA, NA, "Metadata only; the native model has no proxies."),
        new("reference.containment.crossResource", false, UN, UN, NA, "A contained object that is an href into another document is not imported; the import is single-resource."),

        // ---- collection semantics of a feature's values (instance level)
        new("collection.single", true, EX, EX, EX, "Native Single: one slot, SetProperty / UnsetProperty; at most one value by construction."),
        new("collection.list", true, EX, EX, EX, "Native List: ordered, duplicates allowed, stable item ids; a move is a re-executed insert."),
        new("collection.set", true, EX, EX, EX, "Native UnorderedSet: membership by value kind and content, AddSetItem is idempotent."),
        new("collection.orderedSet", true, AP, UN, AP, "No native ordered set. Values are held in a native List: the order is kept, uniqueness is not enforced (a duplicate insert is accepted) and concurrent inserts of the same value both survive a merge."),
        new("collection.bag", false, UN, UN, UN, "No native bag. A List would add an order, and order conflicts, that the metamodel excludes; an UnorderedSet would lose multiplicity."),
        new("collection.prohibited", false, UN, UN, NA, "upperBound=0 allows no value. A native property always accepts a value; EcoreValidator rejects the bound as well."),
        new("collection.unspecified", false, UN, UN, NA, "upperBound=-2 (unspecified multiplicity of a feature-map member) has no native counterpart."),
        new("collection.invalid", true, ER, NA, NA, "The bounds are rejected by EcoreValidator (negative lower bound, upper bound below -2, or lower above upper); no collection semantics is defined."),

        // ---- bounds
        new("bounds.lower.required", true, EX, UN, NA, "lowerBound >= 1 is metadata. The core accepts an element whose required feature is unset or under-filled."),
        new("bounds.upper.finite", true, EX, UN, NA, "A finite upperBound > 1 is metadata. The core accepts more values than the bound."),

        // ---- flags and defaults
        new("flag.derived", false, EX, UN, NA, "The flag is metadata. A derived value is computed by generated or hand-written code, which does not exist here; the core would store whatever is written."),
        new("flag.volatile", false, EX, UN, NA, "The flag is metadata. A volatile feature has no storage in EMF; the core would store whatever is written."),
        new("flag.transient", true, EX, UN, NA, "The flag is metadata. Every native operation is part of the persistent history; a value cannot be excluded from it."),
        new("flag.unsettable", true, EX, NA, EX, "Unset and set-to-a-value are distinct native states of a single-valued property."),
        new("flag.unchangeable", true, EX, UN, NA, "The flag is metadata. The core accepts writes to the property."),
        new("flag.id", true, EX, UN, NA, "The flag is metadata. Uniqueness of ID values is not enforced; native element ids are a separate identity."),
        new("feature.defaultValue", true, EX, UN, NA, "The default literal is metadata. An unset native property has no value; the default is not applied by the core."),

        // ---- value types
        new("type.primitive.exact", true, EX, UN, EX, "A native value kind (String, Integer, Double, Boolean) covers the value space. Nothing checks that a written value has that kind or fits the Java range."),
        new("type.primitive.approximated", true, AP, UN, AP, "No native kind (character, big number, date, binary): the value is stored as its string literal."),
        new("type.enum", true, EX, UN, EX, "The literal is stored as a string. Membership in the enum is not checked."),
        new("type.datatype.custom", true, AP, UN, AP, "A user data type bound to a Java class: only an opaque string literal can be stored; the value space is unknown."),
        new("type.datatype.unsupported", false, UN, UN, UN, "A data type without a storable value (EJavaObject, EFeatureMapEntry, list types, runtime handles)."),
        new("type.class", true, EX, UN, EX, "A reference to an element typed by a class of the same document."),
        new("type.class.otherCorpusFile", true, EX, UN, EX, "A reference to an element typed by a class resolved in another file of the corpus."),
        new("type.ecoreMetaClass", false, AP, UN, NA, "Typed by a metaclass of Ecore itself (EObject, EClass, …): values would be arbitrary or metamodel elements; no instance is constructed."),
        new("type.erased", false, AP, UN, AP, "Typed by a type parameter or wildcard; only the erasure (bound or EJavaObject) is used."),
        new("type.none", true, ER, NA, NA, "A structural feature without a type; invalid Ecore."),
        new("type.kindMismatch", true, ER, NA, NA, "An EAttribute typed by an EClass or an EReference typed by a data type; invalid Ecore."),
        new("type.unresolved", true, ER, NA, NA, "The type reference could not be resolved; nothing was substituted for it."),

        // ---- well-formedness (rules of EcoreValidator, as far as they are checked here)
        new("invalid.opposite", true, ER, NA, NA, "eOpposite is not reciprocal: the opposite of the opposite is not this reference. Invalid Ecore; opposite pairs cannot be written consistently."),
        new("invalid.duplicateName", true, ER, NA, NA, "Two classifiers of a package, or two features of a class, share a name. Invalid Ecore; native properties are addressed by name."),
        new("invalid.unnamed", true, ER, NA, NA, "A package, classifier, structural feature or enum literal has no name. Invalid Ecore."),

        // ---- references between metamodel elements, by resolution result
        new("ref.resolved.sameResource", true, EX, NA, NA, "Resolved to an object of the same document."),
        new("ref.resolved.builtin", true, EX, NA, NA, "Resolved to a built-in package (Ecore, XMLType, XML namespace) through a declared URI mapping."),
        new("ref.resolved.corpusFile", true, EX, NA, NA, "Resolved through a relative path to another file of the corpus."),
        new("ref.unresolved.externalNotAvailable", true, ER, NA, NA, "An absolute URI (registered package, platform:/, file:) that no declared mapping covers. Not fetched, not guessed."),
        new("ref.unresolved.missingResource", true, ER, NA, NA, "A relative path to a file that is not part of the corpus."),
        new("ref.unresolved.missingFragment", true, ER, NA, NA, "The target document exists but has no object at the fragment."),
        new("ref.unresolved.unreadableResource", true, ER, NA, NA, "The target file of the corpus could not be loaded."),
        new("ref.unresolved.outsideCorpus", true, ER, NA, NA, "An absolute path, or a relative path that leaves the corpus root."),
        new("ref.unresolved.typeMismatch", true, ER, NA, NA, "The target exists but is not an instance of the feature's type."),
        new("ref.unresolved.ambiguousId", true, ER, NA, NA, "The id is declared more than once in the target document."),
        new("ref.unresolved.malformed", true, ER, NA, NA, "The literal is not a usable URI or fragment."),

        // ---- behaviour, generics, annotations
        new("operation", false, EX, NA, UN, "The signature is imported as model data. EOperation bodies are code and cannot be invoked."),
        new("operation.parameter", false, EX, NA, UN, "Imported as model data as part of an operation signature."),
        new("operation.exceptions", false, EX, NA, UN, "Imported as model data as part of an operation signature."),
        new("generics.typeParameter", false, UN, UN, NA, "No native parametric types; the declaration is kept as model data only."),
        new("generics.typeArguments", false, UN, UN, NA, "Type arguments are kept as model data only; values are typed by the erasure."),
        new("generics.typeParameterUse", false, UN, UN, NA, "A generic type that refers to a type parameter; only its erasure is used."),
        new("generics.wildcard", false, UN, UN, NA, "A wildcard or bounded generic type; only its erasure is used."),
        new("annotation", true, EX, NA, NA, "Source and details are imported as data; no semantics is attached."),
        new("annotation.contents", true, EX, NA, NA, "Objects contained in an annotation are imported as data."),
        new("annotation.constraints", false, EX, UN, NA, "Invariants declared in annotations (Ecore 'constraints', OCL and validation delegates) are data only and are never evaluated.")
    };

    private static readonly Dictionary<string, ConstructRule> ByKey = Rules.ToDictionary(r => r.Key, StringComparer.Ordinal);

    public static ConstructRule Get(string key) =>
        ByKey.TryGetValue(key, out var rule) ? rule : throw new KeyNotFoundException($"Construct '{key}' is not part of profile {Id}.");

    public static Outcome Worst(Outcome a, Outcome b) => a > b ? a : b;
}

namespace ModelSync.Research.Corpus.Ecore;

/// <summary>How a feature of the Ecore metamodel itself holds its value.</summary>
public enum MetaFeatureKind
{
    /// <summary>A data value (string, boolean or int).</summary>
    Attribute,

    /// <summary>A contained child object, serialized as a nested XML element.</summary>
    Containment,

    /// <summary>A non-containment reference, serialized as a URI (attribute tokens or <c>href</c> element).</summary>
    CrossReference
}

/// <summary>The primitive value space of an Ecore meta-attribute.</summary>
public enum MetaValueType
{
    String,
    Boolean,
    Int
}

/// <summary>
/// One feature of an Ecore metaclass (M3). <see cref="Serialized"/> is false for
/// derived, transient or container features: EMF never writes them, and a
/// document that contains one cannot be loaded into an unchangeable feature.
/// </summary>
public sealed record MetaFeature(
    string Name,
    MetaFeatureKind Kind,
    string TypeName,
    bool Many,
    string? DefaultLiteral,
    bool Serialized)
{
    /// <summary>The metaclass that declares the feature.</summary>
    public MetaClass Owner { get; internal set; } = null!;

    public MetaValueType ValueType => TypeName switch
    {
        "Boolean" => MetaValueType.Boolean,
        "Int" => MetaValueType.Int,
        _ => MetaValueType.String
    };
}

/// <summary>A metaclass of Ecore (EClass, EReference, …) with its inherited features in EMF order.</summary>
public sealed class MetaClass
{
    private readonly Dictionary<string, MetaFeature> _byName = new(StringComparer.Ordinal);
    private readonly HashSet<string> _allSuperNames = new(StringComparer.Ordinal);

    internal MetaClass(string name, bool isAbstract)
    {
        Name = name;
        IsAbstract = isAbstract;
    }

    public string Name { get; }
    public bool IsAbstract { get; }
    public List<MetaClass> SuperTypes { get; } = new();
    public List<MetaFeature> DeclaredFeatures { get; } = new();

    /// <summary>Inherited features first (depth-first in supertype order), then declared ones — EMF's <c>eAllStructuralFeatures</c> order.</summary>
    public List<MetaFeature> AllFeatures { get; } = new();

    /// <summary>The serialized containment features in <c>eContents</c> order; fragment paths count siblings in this order.</summary>
    public List<MetaFeature> Containments { get; } = new();

    public MetaFeature? FindFeature(string name) => _byName.GetValueOrDefault(name);

    /// <summary>True when this metaclass is, or inherits from, the named metaclass. Everything conforms to EObject.</summary>
    public bool IsSubtypeOf(string metaClassName) =>
        metaClassName == "EObject" || Name == metaClassName || _allSuperNames.Contains(metaClassName);

    internal void Seal()
    {
        if (AllFeatures.Count > 0 || _allSuperNames.Count > 0)
        {
            return;
        }

        foreach (var super in SuperTypes)
        {
            super.Seal();
            _allSuperNames.Add(super.Name);
            _allSuperNames.UnionWith(super._allSuperNames);
            foreach (var feature in super.AllFeatures)
            {
                if (_byName.TryAdd(feature.Name, feature))
                {
                    AllFeatures.Add(feature);
                }
            }
        }

        foreach (var feature in DeclaredFeatures)
        {
            if (_byName.TryAdd(feature.Name, feature))
            {
                AllFeatures.Add(feature);
            }
        }

        Containments.AddRange(AllFeatures.Where(f => f is { Kind: MetaFeatureKind.Containment, Serialized: true }));
    }

    public override string ToString() => Name;
}

/// <summary>
/// The Ecore metamodel (M3) as data. EMF is a Java library and is not available
/// to this .NET code base, so the reader cannot delegate to it; instead it is
/// driven by this hand-written description of Ecore's own classes, features,
/// feature order, defaults and derived features, taken from the Ecore
/// specification (<c>Ecore.ecore</c>, nsURI <see cref="NsUri"/>). Keeping it as a
/// table — rather than scattering names through the parser — is what makes the
/// reader "standards-aware": an XML element is only ever interpreted as the
/// feature of the metaclass of its parent, and an unknown feature is an error.
/// </summary>
public static class EcoreMetamodel
{
    public const string NsUri = "http://www.eclipse.org/emf/2002/Ecore";

    // Line format:  class <Name> [abstract] [: Super, Super]
    //               <kind> <name> <Type> [*] [=<default>] [derived]
    // kind: a = attribute, c = containment reference, r = cross reference.
    // "derived" marks features EMF does not serialize (derived, transient, or the container end).
    private const string Definition = """
        class EObject
        class EModelElement abstract
          c eAnnotations EAnnotation *
        class ENamedElement abstract : EModelElement
          a name String
        class EFactory : EModelElement
          r ePackage EPackage derived
        class EAnnotation : EModelElement
          a source String
          c details EStringToStringMapEntry *
          r eModelElement EModelElement derived
          c contents EObject *
          r references EObject *
        class EStringToStringMapEntry
          a key String
          a value String
        class EPackage : ENamedElement
          a nsURI String
          a nsPrefix String
          r eFactoryInstance EFactory derived
          c eClassifiers EClassifier *
          c eSubpackages EPackage *
          r eSuperPackage EPackage derived
        class EClassifier abstract : ENamedElement
          a instanceClassName String
          a instanceClass String derived
          a defaultValue String derived
          a instanceTypeName String
          r ePackage EPackage derived
          c eTypeParameters ETypeParameter *
        class EClass : EClassifier
          a abstract Boolean =false
          a interface Boolean =false
          r eSuperTypes EClass *
          c eOperations EOperation *
          r eAllAttributes EAttribute * derived
          r eAllReferences EReference * derived
          r eReferences EReference * derived
          r eAttributes EAttribute * derived
          r eAllContainments EReference * derived
          r eAllOperations EOperation * derived
          r eAllStructuralFeatures EStructuralFeature * derived
          r eAllSuperTypes EClass * derived
          r eIDAttribute EAttribute derived
          c eStructuralFeatures EStructuralFeature *
          c eGenericSuperTypes EGenericType *
          r eAllGenericSuperTypes EGenericType * derived
        class EDataType : EClassifier
          a serializable Boolean =true
        class EEnum : EDataType
          c eLiterals EEnumLiteral *
        class EEnumLiteral : ENamedElement
          a value Int =0
          a instance String derived
          a literal String
          r eEnum EEnum derived
        class ETypedElement abstract : ENamedElement
          a ordered Boolean =true
          a unique Boolean =true
          a lowerBound Int =0
          a upperBound Int =1
          a many Boolean derived
          a required Boolean derived
          r eType EClassifier
          c eGenericType EGenericType
        class EStructuralFeature abstract : ETypedElement
          a changeable Boolean =true
          a volatile Boolean =false
          a transient Boolean =false
          a defaultValueLiteral String
          a defaultValue String derived
          a unsettable Boolean =false
          a derived Boolean =false
          r eContainingClass EClass derived
        class EAttribute : EStructuralFeature
          a iD Boolean =false
          r eAttributeType EDataType derived
        class EReference : EStructuralFeature
          a containment Boolean =false
          a container Boolean derived
          a resolveProxies Boolean =true
          r eOpposite EReference
          r eReferenceType EClass derived
          r eKeys EAttribute *
        class EOperation : ETypedElement
          r eContainingClass EClass derived
          c eTypeParameters ETypeParameter *
          c eParameters EParameter *
          r eExceptions EClassifier *
          c eGenericExceptions EGenericType *
        class EParameter : ETypedElement
          r eOperation EOperation derived
        class EGenericType
          c eUpperBound EGenericType
          c eTypeArguments EGenericType *
          r eRawType EClassifier derived
          c eLowerBound EGenericType
          r eTypeParameter ETypeParameter
          r eClassifier EClassifier
        class ETypeParameter : ENamedElement
          c eBounds EGenericType *
        """;

    /// <summary>Ecore's built-in data types (the <c>EDataType</c> instances of the Ecore package).</summary>
    public static readonly IReadOnlyList<string> DataTypeNames = new[]
    {
        "EBigDecimal", "EBigInteger", "EBoolean", "EBooleanObject", "EByte", "EByteArray", "EByteObject",
        "EChar", "ECharacterObject", "EDate", "EDiagnosticChain", "EDouble", "EDoubleObject", "EEList",
        "EEnumerator", "EFeatureMap", "EFeatureMapEntry", "EFloat", "EFloatObject", "EInt", "EIntegerObject",
        "EJavaClass", "EJavaObject", "ELong", "ELongObject", "EMap", "EResource", "EResourceSet", "EShort",
        "EShortObject", "EString", "ETreeIterator", "EInvocationTargetException"
    };

    public static IReadOnlyDictionary<string, MetaClass> Classes { get; } = Build();

    public static MetaClass Class(string name) => Classes[name];

    private static IReadOnlyDictionary<string, MetaClass> Build()
    {
        var classes = new Dictionary<string, MetaClass>(StringComparer.Ordinal);
        var supers = new Dictionary<string, string[]>(StringComparer.Ordinal);
        MetaClass? current = null;

        foreach (var raw in Definition.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] == "class")
            {
                var colon = Array.IndexOf(parts, ":");
                var isAbstract = parts.Take(colon < 0 ? parts.Length : colon).Contains("abstract");
                current = new MetaClass(parts[1], isAbstract);
                classes.Add(current.Name, current);
                supers[current.Name] = colon < 0
                    ? Array.Empty<string>()
                    : string.Join(' ', parts.Skip(colon + 1)).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                continue;
            }

            var kind = parts[0] switch
            {
                "a" => MetaFeatureKind.Attribute,
                "c" => MetaFeatureKind.Containment,
                _ => MetaFeatureKind.CrossReference
            };
            // Modifiers follow the type; a feature may itself be called "derived" or "abstract".
            var modifiers = parts.Skip(3).ToArray();
            var feature = new MetaFeature(
                parts[1],
                kind,
                parts[2],
                modifiers.Contains("*"),
                modifiers.FirstOrDefault(p => p.StartsWith('='))?[1..],
                !modifiers.Contains("derived"))
            {
                Owner = current!
            };
            current!.DeclaredFeatures.Add(feature);
        }

        foreach (var (name, superNames) in supers)
        {
            classes[name].SuperTypes.AddRange(superNames.Select(s => classes[s]));
        }

        foreach (var metaClass in classes.Values)
        {
            metaClass.Seal();
        }

        return classes;
    }
}

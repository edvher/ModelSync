using ModelSync.Core;

namespace ModelSync.Research.Corpus.Ecore;

/// <summary>
/// The collection semantics an Ecore typed element declares through
/// <c>(lowerBound, upperBound, ordered, unique)</c>. This is the metamodel's
/// declaration, not a native kind: <see cref="OrderedSet"/> and <see cref="Bag"/>
/// have no native counterpart in ModelSync.
/// </summary>
public enum CollectionSemantics
{
    /// <summary>upperBound = 1.</summary>
    Single,

    /// <summary>Many, ordered, not unique.</summary>
    List,

    /// <summary>Many, not ordered, unique.</summary>
    Set,

    /// <summary>Many, ordered and unique — the Ecore default for every multi-valued feature.</summary>
    OrderedSet,

    /// <summary>Many, neither ordered nor unique.</summary>
    Bag,

    /// <summary>upperBound = 0: no value is allowed. EcoreValidator rejects it; EMF loads it as single-valued.</summary>
    Prohibited,

    /// <summary>upperBound = -2 (<c>ETypedElement.UNSPECIFIED_MULTIPLICITY</c>), used for feature-map members.</summary>
    Unspecified,

    /// <summary>lowerBound &lt; 0, upperBound &lt; -2, or lowerBound &gt; upperBound.</summary>
    Invalid
}

/// <summary>How the value type of a structural feature relates to native value kinds.</summary>
public enum ValueTypeClass
{
    /// <summary>A data type whose value space a native <see cref="ValueKind"/> covers.</summary>
    PrimitiveExact,

    /// <summary>A data type with a defined literal form that is stored as a string (dates, big numbers, binary).</summary>
    PrimitiveApproximated,

    /// <summary>An EEnum; the literal is stored as a string.</summary>
    Enum,

    /// <summary>A user data type bound to an arbitrary Java class; only an opaque literal can be stored.</summary>
    CustomDataType,

    /// <summary>A data type without a storable value (EJavaObject, feature maps, list types).</summary>
    UnsupportedDataType,

    /// <summary>An EClass of the corpus: the value is a reference to an element.</summary>
    Class,

    /// <summary>A metaclass of the built-in Ecore package (EObject, EClass, …).</summary>
    EcoreMetaClass,

    /// <summary>Typed by a type parameter or a wildcard; only the erasure is known.</summary>
    ErasedGeneric,

    /// <summary>No type at all (invalid for a structural feature).</summary>
    None,

    /// <summary>The type reference could not be resolved.</summary>
    Unresolved,

    /// <summary>An EAttribute typed by an EClass or an EReference typed by a data type.</summary>
    KindMismatch
}

/// <summary>How the type of a typed element was obtained.</summary>
public enum TypeSource
{
    None,
    EType,
    GenericClassifier,
    ErasedTypeParameter,
    ErasedWildcard,
    Unresolved
}

/// <summary>The effective (erased) type of a typed element.</summary>
public sealed record EffectiveType(TypeSource Source, EcoreObject? Classifier, EcoreReference? Reference, bool HasTypeArguments);

/// <summary>The classification of a feature's value type together with the native kind used for it.</summary>
public sealed record ValueTypeInfo(ValueTypeClass Class, ValueKind? NativeKind, EcoreObject? Classifier, string TypeLabel);

/// <summary>The transitive supertypes and the inherited features of one EClass, in EMF order.</summary>
public sealed class ClassClosure
{
    public List<EcoreObject> AllSuperTypes { get; } = new();

    /// <summary>Inherited features first, then the class's own (<c>eAllStructuralFeatures</c>).</summary>
    public List<EcoreObject> AllFeatures { get; } = new();

    /// <summary>A supertype reference in the closure is unresolved, so the feature set is incomplete.</summary>
    public bool HasUnresolvedSuperType { get; set; }

    /// <summary>The inheritance graph contains a cycle (invalid Ecore).</summary>
    public bool HasCycle { get; set; }
}

/// <summary>
/// Typed reading of the reflective <see cref="EcoreObject"/> graph: Ecore's
/// derivation rules (eType from eGenericType, eSuperTypes from
/// eGenericSuperTypes, inherited features) and the classification of a
/// feature's declared semantics.
/// </summary>
public static class EcoreSemantics
{
    /// <summary>
    /// Classifies a multiplicity declaration. A feature with upperBound 1 is not
    /// a collection whatever its ordered/unique flags say; bounds that
    /// EcoreValidator rejects are reported as such instead of being mapped.
    /// </summary>
    public static CollectionSemantics Classify(int lowerBound, int upperBound, bool ordered, bool unique)
    {
        if (lowerBound < 0 || upperBound < -2 || (upperBound >= 0 && lowerBound > upperBound))
        {
            return CollectionSemantics.Invalid;
        }

        return upperBound switch
        {
            0 => CollectionSemantics.Prohibited,
            -2 => CollectionSemantics.Unspecified,
            1 => CollectionSemantics.Single,
            _ => (ordered, unique) switch
            {
                (true, true) => CollectionSemantics.OrderedSet,
                (true, false) => CollectionSemantics.List,
                (false, true) => CollectionSemantics.Set,
                (false, false) => CollectionSemantics.Bag
            }
        };
    }

    public static CollectionSemantics Classify(EcoreObject typedElement) => Classify(
        typedElement.GetInt("lowerBound"),
        typedElement.GetInt("upperBound"),
        typedElement.GetBool("ordered"),
        typedElement.GetBool("unique"));

    /// <summary>
    /// The native collection kind used to hold values of a feature. OrderedSet
    /// maps to <see cref="PropertyCardinality.List"/> as an <b>approximation</b>
    /// (order kept, uniqueness not enforced); Bag and the invalid cases map to
    /// nothing. The mapping never claims more than the core does.
    /// </summary>
    public static PropertyCardinality? NativeKind(CollectionSemantics semantics) => semantics switch
    {
        CollectionSemantics.Single => PropertyCardinality.Single,
        CollectionSemantics.List => PropertyCardinality.List,
        CollectionSemantics.Set => PropertyCardinality.UnorderedSet,
        CollectionSemantics.OrderedSet => PropertyCardinality.List,
        _ => null
    };

    /// <summary>
    /// The effective type of a typed element: <c>eType</c> when present,
    /// otherwise the erasure of <c>eGenericType</c> (its classifier; for a type
    /// parameter its first bound or EJavaObject; EJavaObject for a wildcard).
    /// </summary>
    public static EffectiveType TypeOf(EcoreObject typedElement)
    {
        var direct = typedElement.ReferencesOf("eType").LastOrDefault();
        var generic = typedElement.Children("eGenericType").FirstOrDefault();
        var hasArguments = generic is not null && generic.Children("eTypeArguments").Count > 0;
        if (direct is not null)
        {
            return direct.Target is { } target
                ? new EffectiveType(TypeSource.EType, target, direct, hasArguments)
                : new EffectiveType(TypeSource.Unresolved, null, direct, hasArguments);
        }

        return generic is null ? new EffectiveType(TypeSource.None, null, null, false) : Erase(generic, hasArguments, 0);
    }

    private static EffectiveType Erase(EcoreObject generic, bool hasArguments, int depth)
    {
        var classifier = generic.ReferencesOf("eClassifier").LastOrDefault();
        if (classifier is not null)
        {
            return classifier.Target is { } target
                ? new EffectiveType(TypeSource.GenericClassifier, target, classifier, hasArguments)
                : new EffectiveType(TypeSource.Unresolved, null, classifier, hasArguments);
        }

        var parameter = generic.ReferencesOf("eTypeParameter").LastOrDefault();
        if (parameter is not null)
        {
            if (parameter.Target is not { } typeParameter)
            {
                return new EffectiveType(TypeSource.Unresolved, null, parameter, hasArguments);
            }

            var bound = typeParameter.Children("eBounds").FirstOrDefault();
            if (bound is not null && depth < 16)
            {
                var erased = Erase(bound, hasArguments, depth + 1);
                if (erased.Source == TypeSource.Unresolved)
                {
                    return erased;
                }

                if (erased.Classifier is not null)
                {
                    return new EffectiveType(TypeSource.ErasedTypeParameter, erased.Classifier, parameter, hasArguments);
                }
            }

            return new EffectiveType(TypeSource.ErasedTypeParameter, EcoreBuiltins.EcoreClassifier("EJavaObject"), parameter, hasArguments);
        }

        return new EffectiveType(TypeSource.ErasedWildcard, EcoreBuiltins.EcoreClassifier("EJavaObject"), null, hasArguments);
    }

    /// <summary>
    /// The supertype references of an EClass in order: <c>eSuperTypes</c>, then
    /// the classifiers of <c>eGenericSuperTypes</c> not already listed. EMF keeps
    /// the two in sync; documents contain one or the other.
    /// </summary>
    public static IReadOnlyList<EcoreReference> SuperTypeReferences(EcoreObject eClass)
    {
        var result = eClass.ReferencesOf("eSuperTypes").ToList();
        foreach (var generic in eClass.Children("eGenericSuperTypes"))
        {
            var reference = generic.ReferencesOf("eClassifier").LastOrDefault();
            if (reference is not null && (reference.Target is null || result.All(r => r.Target != reference.Target)))
            {
                result.Add(reference);
            }
        }

        return result;
    }

    /// <summary>Computes the inheritance closure, resolving other corpus resources on demand.</summary>
    public static ClassClosure Closure(EcoreObject eClass, EcoreResourceSet resources, CancellationToken cancellation = default)
    {
        var closure = new ClassClosure();
        var visited = new HashSet<EcoreObject>();
        var onPath = new HashSet<EcoreObject>();
        var seenFeatures = new HashSet<EcoreObject>();

        void Visit(EcoreObject current, bool isRoot)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!onPath.Add(current))
            {
                closure.HasCycle = true;
                return;
            }

            if (!visited.Add(current))
            {
                onPath.Remove(current);
                return;
            }

            if (!current.Resource.IsResolved)
            {
                resources.Resolve(current.Resource, cancellation);
            }

            foreach (var reference in SuperTypeReferences(current))
            {
                if (reference.Target is { } super)
                {
                    Visit(super, false);
                }
                else
                {
                    closure.HasUnresolvedSuperType = true;
                }
            }

            if (!isRoot)
            {
                closure.AllSuperTypes.Add(current);
            }

            foreach (var feature in current.Children("eStructuralFeatures"))
            {
                if (seenFeatures.Add(feature))
                {
                    closure.AllFeatures.Add(feature);
                }
            }

            onPath.Remove(current);
        }

        Visit(eClass, true);
        return closure;
    }

    /// <summary>Classifies the value type of a structural feature (EAttribute or EReference).</summary>
    public static ValueTypeInfo ValueType(EcoreObject feature)
    {
        var type = TypeOf(feature);
        if (type.Source == TypeSource.None)
        {
            return new ValueTypeInfo(ValueTypeClass.None, null, null, "<none>");
        }

        if (type.Source == TypeSource.Unresolved || type.Classifier is null)
        {
            return new ValueTypeInfo(ValueTypeClass.Unresolved, null, null, type.Reference?.Literal ?? "<unresolved>");
        }

        var classifier = type.Classifier;
        var label = (classifier.Resource.IsBuiltin ? classifier.Resource.Roots[0].Name + ":" : string.Empty) + (classifier.Name ?? "<unnamed>");
        var isAttribute = feature.Class.Name == "EAttribute";

        if (type.Source is TypeSource.ErasedTypeParameter or TypeSource.ErasedWildcard)
        {
            // The erasure (a bound, or EJavaObject) is not the declared type; it is reported, never used as if it were.
            return new ValueTypeInfo(ValueTypeClass.ErasedGeneric, null, classifier, "erasure:" + label);
        }

        if (classifier.Class.Name == "EClass")
        {
            if (isAttribute)
            {
                return new ValueTypeInfo(ValueTypeClass.KindMismatch, null, classifier, label);
            }

            return classifier.Resource == EcoreBuiltins.Ecore
                ? new ValueTypeInfo(ValueTypeClass.EcoreMetaClass, ValueKind.Reference, classifier, label)
                : new ValueTypeInfo(ValueTypeClass.Class, ValueKind.Reference, classifier, label);
        }

        if (!isAttribute)
        {
            return new ValueTypeInfo(ValueTypeClass.KindMismatch, null, classifier, label);
        }

        if (classifier.Class.Name == "EEnum")
        {
            return new ValueTypeInfo(ValueTypeClass.Enum, ValueKind.String, classifier, label);
        }

        var (valueClass, kind) = classifier.Resource.IsBuiltin
            ? BuiltinDataType(classifier)
            : JavaDataType(classifier.GetString("instanceClassName") ?? classifier.GetString("instanceTypeName"));
        return new ValueTypeInfo(valueClass, kind, classifier, label);
    }

    private static (ValueTypeClass, ValueKind?) BuiltinDataType(EcoreObject dataType)
    {
        var name = dataType.Name ?? string.Empty;
        if (dataType.Resource == EcoreBuiltins.Ecore)
        {
            return name switch
            {
                "EString" => (ValueTypeClass.PrimitiveExact, ValueKind.String),
                "EBoolean" or "EBooleanObject" => (ValueTypeClass.PrimitiveExact, ValueKind.Boolean),
                "EInt" or "EIntegerObject" or "ELong" or "ELongObject" or "EShort" or "EShortObject" or "EByte" or "EByteObject"
                    => (ValueTypeClass.PrimitiveExact, ValueKind.Integer),
                "EDouble" or "EDoubleObject" or "EFloat" or "EFloatObject" => (ValueTypeClass.PrimitiveExact, ValueKind.Double),
                "EChar" or "ECharacterObject" or "EBigInteger" or "EBigDecimal" or "EDate" or "EByteArray"
                    => (ValueTypeClass.PrimitiveApproximated, ValueKind.String),
                _ => (ValueTypeClass.UnsupportedDataType, null)
            };
        }

        if (dataType.Resource == EcoreBuiltins.XmlType)
        {
            return name switch
            {
                "String" or "NormalizedString" or "Token" or "Name" or "NCName" or "NMTOKEN" or "Language" or "AnyURI"
                    or "ID" or "IDREF" or "ENTITY" => (ValueTypeClass.PrimitiveExact, ValueKind.String),
                "Boolean" or "BooleanObject" => (ValueTypeClass.PrimitiveExact, ValueKind.Boolean),
                "Int" or "IntObject" or "Long" or "LongObject" or "Short" or "ShortObject" or "Byte" or "ByteObject"
                    or "UnsignedByte" or "UnsignedByteObject" or "UnsignedShort" or "UnsignedShortObject"
                    or "UnsignedInt" or "UnsignedIntObject" => (ValueTypeClass.PrimitiveExact, ValueKind.Integer),
                "Double" or "DoubleObject" or "Float" or "FloatObject" => (ValueTypeClass.PrimitiveExact, ValueKind.Double),
                "Integer" or "NonNegativeInteger" or "PositiveInteger" or "NegativeInteger" or "NonPositiveInteger"
                    or "UnsignedLong" or "Decimal" or "Date" or "DateTime" or "Time" or "Duration" or "GDay" or "GMonth"
                    or "GMonthDay" or "GYear" or "GYearMonth" or "Base64Binary" or "HexBinary" or "QName" or "NOTATION"
                    => (ValueTypeClass.PrimitiveApproximated, ValueKind.String),
                _ => (ValueTypeClass.UnsupportedDataType, null)
            };
        }

        // XML namespace package: LangType is a union of language codes and the empty string.
        return name is "LangType" or "SpaceTypeObject"
            ? (ValueTypeClass.PrimitiveApproximated, ValueKind.String)
            : (ValueTypeClass.UnsupportedDataType, null);
    }

    /// <summary>A user-defined EDataType is defined by its Java class; only well-known ones have a native kind.</summary>
    private static (ValueTypeClass, ValueKind?) JavaDataType(string? instanceClassName) => instanceClassName switch
    {
        "java.lang.String" => (ValueTypeClass.PrimitiveExact, ValueKind.String),
        "boolean" or "java.lang.Boolean" => (ValueTypeClass.PrimitiveExact, ValueKind.Boolean),
        "int" or "java.lang.Integer" or "long" or "java.lang.Long" or "short" or "java.lang.Short" or "byte" or "java.lang.Byte"
            => (ValueTypeClass.PrimitiveExact, ValueKind.Integer),
        "double" or "java.lang.Double" or "float" or "java.lang.Float" => (ValueTypeClass.PrimitiveExact, ValueKind.Double),
        "char" or "java.lang.Character" or "java.math.BigInteger" or "java.math.BigDecimal" or "java.util.Date"
            => (ValueTypeClass.PrimitiveApproximated, ValueKind.String),
        _ => (ValueTypeClass.CustomDataType, ValueKind.String)
    };
}

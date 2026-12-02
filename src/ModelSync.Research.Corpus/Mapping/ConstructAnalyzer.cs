using ModelSync.Core;
using ModelSync.Research.Corpus.Ecore;

namespace ModelSync.Research.Corpus.Mapping;

/// <summary>
/// The assessment of one structural feature: where it is, what it declares,
/// which native kind holds its values, and the worst outcome per layer over
/// the constructs it uses.
/// </summary>
public sealed record FeatureAssessment(
    string Location,
    string ElementId,
    string Kind,
    int LowerBound,
    int UpperBound,
    bool Ordered,
    bool Unique,
    CollectionSemantics Semantics,
    PropertyCardinality? NativeKind,
    ValueTypeClass ValueTypeClass,
    string TypeLabel,
    bool Containment,
    bool HasOpposite,
    IReadOnlyList<string> Constructs,
    Outcome Representation,
    Outcome Enforcement,
    Outcome Operations);

/// <summary>The construct occurrences of one document and the per-feature assessments.</summary>
public sealed class ConstructAnalysis
{
    /// <summary>Occurrences per construct key, sorted for deterministic output.</summary>
    public SortedDictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

    public List<FeatureAssessment> Features { get; } = new();

    public int ReferencesTotal { get; set; }
    public int ReferencesResolvedLocal { get; set; }
    public int ReferencesResolvedBuiltin { get; set; }
    public int ReferencesResolvedCorpus { get; set; }
    public int ReferencesUnresolved { get; set; }

    /// <summary>Containment references declared unique=false: EMF treats containment lists as unique regardless.</summary>
    public int ContainmentDeclaredNonUnique { get; set; }

    public bool HasOutOfProfile => Counts.Keys.Any(k => !EcoreProfile.Get(k).InProfile);

    public Outcome Worst(Func<ConstructRule, Outcome> layer, bool inProfileOnly)
    {
        var worst = Outcome.NOT_APPLICABLE;
        foreach (var key in Counts.Keys)
        {
            var rule = EcoreProfile.Get(key);
            if (!inProfileOnly || rule.InProfile)
            {
                worst = EcoreProfile.Worst(worst, layer(rule));
            }
        }

        return worst;
    }

    internal void Add(string key, int count = 1)
    {
        EcoreProfile.Get(key); // fail fast on a key the profile does not declare
        Counts[key] = Counts.GetValueOrDefault(key) + count;
    }
}

/// <summary>
/// Walks a resolved Ecore document and records which constructs of
/// <see cref="EcoreProfile"/> occur. It only observes; the outcome of a
/// construct is whatever the profile declares for it.
/// </summary>
public static class ConstructAnalyzer
{
    public static ConstructAnalysis Analyze(EcoreResource resource, EcoreResourceSet resources, CancellationToken cancellation = default)
    {
        var analysis = new ConstructAnalysis();
        foreach (var root in resource.Roots)
        {
            if (root.Class.Name != "EPackage")
            {
                analysis.Add("root.nonPackage");
            }
        }

        foreach (var obj in resource.AllObjects)
        {
            cancellation.ThrowIfCancellationRequested();
            CountReferences(analysis, obj);
            var inAnnotation = IsInsideAnnotation(obj);
            if (inAnnotation && obj.Class.Name != "EAnnotation" && obj.Class.Name != "EStringToStringMapEntry")
            {
                if (obj.Container!.Class.Name == "EAnnotation")
                {
                    analysis.Add("annotation.contents");
                }

                continue; // content of an annotation is data, not part of the described language
            }

            switch (obj.Class.Name)
            {
                case "EPackage":
                    analysis.Add("package");
                    if (obj.Container?.Class.Name == "EPackage")
                    {
                        analysis.Add("package.nested");
                    }

                    CountNames(analysis, obj, obj.Children("eClassifiers"));
                    CountUnnamed(analysis, obj);
                    break;

                case "EClass":
                    AnalyzeClass(analysis, obj, resources, cancellation);
                    break;

                case "EDataType":
                    analysis.Add("datatype.custom");
                    CountUnnamed(analysis, obj);
                    break;

                case "EEnum":
                    analysis.Add("enum");
                    CountUnnamed(analysis, obj);
                    break;

                case "EEnumLiteral":
                    analysis.Add("enum.literal");
                    CountUnnamed(analysis, obj);
                    break;

                case "EAttribute" or "EReference":
                    if (obj.Container?.Class.Name == "EClass")
                    {
                        analysis.Features.Add(AssessFeature(analysis, obj));
                    }

                    break;

                case "EOperation":
                    analysis.Add("operation");
                    if (obj.ReferencesOf("eExceptions").Any() || obj.Children("eGenericExceptions").Count > 0)
                    {
                        analysis.Add("operation.exceptions");
                    }

                    break;

                case "EParameter":
                    analysis.Add("operation.parameter");
                    break;

                case "ETypeParameter":
                    analysis.Add("generics.typeParameter");
                    break;

                case "EGenericType":
                    if (obj.Children("eTypeArguments").Count > 0)
                    {
                        analysis.Add("generics.typeArguments");
                    }

                    if (obj.ReferencesOf("eTypeParameter").Any())
                    {
                        analysis.Add("generics.typeParameterUse");
                    }
                    else if (!obj.ReferencesOf("eClassifier").Any() ||
                             obj.Children("eUpperBound").Count > 0 || obj.Children("eLowerBound").Count > 0)
                    {
                        analysis.Add("generics.wildcard");
                    }

                    break;

                case "EAnnotation":
                    analysis.Add("annotation");
                    if (DeclaresConstraints(obj))
                    {
                        analysis.Add("annotation.constraints");
                    }

                    break;
            }
        }

        return analysis;
    }

    /// <summary>EcoreValidator's unique-name rules for the classifiers of a package and the features of a class.</summary>
    private static void CountNames(ConstructAnalysis analysis, EcoreObject owner, IReadOnlyList<EcoreObject> named)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in named)
        {
            if (!string.IsNullOrEmpty(element.Name) && !seen.Add(element.Name))
            {
                analysis.Add("invalid.duplicateName");
            }
        }
    }

    private static void CountUnnamed(ConstructAnalysis analysis, EcoreObject element)
    {
        if (string.IsNullOrEmpty(element.Name))
        {
            analysis.Add("invalid.unnamed");
        }
    }

    private static bool IsInsideAnnotation(EcoreObject obj)
    {
        for (var current = obj.Container; current is not null; current = current.Container)
        {
            if (current.Class.Name == "EAnnotation")
            {
                return true;
            }
        }

        return false;
    }

    private static bool DeclaresConstraints(EcoreObject annotation)
    {
        var source = annotation.GetString("source") ?? string.Empty;
        if (source.Contains("OCL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return source == EcoreMetamodel.NsUri && annotation.Children("details").Any(d =>
            d.GetString("key") is "constraints" or "validationDelegates" or "invocationDelegates" or "settingDelegates");
    }

    private static void CountReferences(ConstructAnalysis analysis, EcoreObject obj)
    {
        foreach (var reference in obj.References)
        {
            analysis.ReferencesTotal++;
            var resolution = reference.Resolution;
            if (resolution is { IsResolved: true })
            {
                switch (resolution.Scope)
                {
                    case ReferenceScope.SameResource:
                        analysis.ReferencesResolvedLocal++;
                        analysis.Add("ref.resolved.sameResource");
                        break;
                    case ReferenceScope.CorpusFile:
                        analysis.ReferencesResolvedCorpus++;
                        analysis.Add("ref.resolved.corpusFile");
                        break;
                    default:
                        analysis.ReferencesResolvedBuiltin++;
                        analysis.Add("ref.resolved.builtin");
                        break;
                }
            }
            else
            {
                analysis.ReferencesUnresolved++;
                analysis.Add(UnresolvedKey(resolution?.Status ?? ReferenceStatus.Malformed));
            }

            if (reference.Feature.Kind == MetaFeatureKind.Containment)
            {
                analysis.Add("reference.containment.crossResource");
            }
        }
    }

    public static string UnresolvedKey(ReferenceStatus status) => status switch
    {
        ReferenceStatus.ExternalNotAvailable => "ref.unresolved.externalNotAvailable",
        ReferenceStatus.MissingResource => "ref.unresolved.missingResource",
        ReferenceStatus.MissingFragment => "ref.unresolved.missingFragment",
        ReferenceStatus.UnreadableResource => "ref.unresolved.unreadableResource",
        ReferenceStatus.OutsideCorpus => "ref.unresolved.outsideCorpus",
        ReferenceStatus.TypeMismatch => "ref.unresolved.typeMismatch",
        ReferenceStatus.AmbiguousId => "ref.unresolved.ambiguousId",
        _ => "ref.unresolved.malformed"
    };

    private static void AnalyzeClass(ConstructAnalysis analysis, EcoreObject eClass, EcoreResourceSet resources, CancellationToken cancellation)
    {
        var isAbstract = eClass.GetBool("abstract");
        var isInterface = eClass.GetBool("interface");
        if (isAbstract)
        {
            analysis.Add("class.abstract");
        }

        if (isInterface)
        {
            analysis.Add("class.interface");
        }

        if (!isAbstract && !isInterface)
        {
            analysis.Add("class.concrete");
        }

        CountUnnamed(analysis, eClass);
        CountNames(analysis, eClass, eClass.Children("eStructuralFeatures"));
        var supers = EcoreSemantics.SuperTypeReferences(eClass).Count;
        if (supers == 1)
        {
            analysis.Add("class.supertypes.single");
        }
        else if (supers > 1)
        {
            analysis.Add("class.supertypes.multiple");
        }

        if (supers > 0 && EcoreSemantics.Closure(eClass, resources, cancellation).HasCycle)
        {
            analysis.Add("class.supertypes.cycle");
        }
    }

    private static FeatureAssessment AssessFeature(ConstructAnalysis analysis, EcoreObject feature)
    {
        var keys = new List<string>();
        var isReference = feature.Class.Name == "EReference";
        var containment = isReference && feature.GetBool("containment");
        var hasOpposite = isReference && feature.ReferencesOf("eOpposite").Any();

        keys.Add(isReference ? containment ? "reference.containment" : "reference.cross" : "attribute");
        if (string.IsNullOrEmpty(feature.Name))
        {
            keys.Add("invalid.unnamed");
        }

        if (hasOpposite)
        {
            keys.Add("reference.opposite");

            // EcoreValidator: the opposite of the opposite must be this reference. Only checked when resolved;
            // an unresolved opposite is already counted as an unresolved reference.
            var opposite = feature.ReferencesOf("eOpposite").Last().Target;
            if (opposite is not null && opposite.ReferencesOf("eOpposite").LastOrDefault() is not { } back)
            {
                keys.Add("invalid.opposite");
            }
            else if (opposite is not null && opposite.ReferencesOf("eOpposite").Last().Resolution is { IsResolved: true } resolved &&
                     resolved.Target != feature)
            {
                keys.Add("invalid.opposite");
            }
        }

        if (isReference && feature.ReferencesOf("eKeys").Any())
        {
            keys.Add("reference.keys");
        }

        if (isReference && feature.IsSet("resolveProxies") && !feature.GetBool("resolveProxies"))
        {
            keys.Add("reference.resolveProxies.false");
        }

        var lower = feature.GetInt("lowerBound");
        var upper = feature.GetInt("upperBound");
        var ordered = feature.GetBool("ordered");
        var unique = feature.GetBool("unique");
        var semantics = EcoreSemantics.Classify(lower, upper, ordered, unique);
        keys.Add(semantics switch
        {
            CollectionSemantics.Single => "collection.single",
            CollectionSemantics.List => "collection.list",
            CollectionSemantics.Set => "collection.set",
            CollectionSemantics.OrderedSet => "collection.orderedSet",
            CollectionSemantics.Bag => "collection.bag",
            CollectionSemantics.Prohibited => "collection.prohibited",
            CollectionSemantics.Unspecified => "collection.unspecified",
            _ => "collection.invalid"
        });

        if (containment && !unique && semantics is CollectionSemantics.List or CollectionSemantics.Bag)
        {
            analysis.ContainmentDeclaredNonUnique++;
        }

        if (semantics != CollectionSemantics.Invalid)
        {
            if (lower >= 1)
            {
                keys.Add("bounds.lower.required");
            }

            if (upper > 1)
            {
                keys.Add("bounds.upper.finite");
            }
        }

        AddFlag(keys, feature, "derived", true, "flag.derived");
        AddFlag(keys, feature, "volatile", true, "flag.volatile");
        AddFlag(keys, feature, "transient", true, "flag.transient");
        AddFlag(keys, feature, "unsettable", true, "flag.unsettable");
        AddFlag(keys, feature, "changeable", false, "flag.unchangeable");
        if (!isReference)
        {
            AddFlag(keys, feature, "iD", true, "flag.id");
        }

        if (feature.IsSet("defaultValueLiteral"))
        {
            keys.Add("feature.defaultValue");
        }

        var type = EcoreSemantics.TypeOf(feature);
        var valueType = EcoreSemantics.ValueType(feature);
        if (type.Source is TypeSource.ErasedTypeParameter or TypeSource.ErasedWildcard)
        {
            keys.Add("type.erased");
        }
        else
        {
            keys.Add(valueType.Class switch
            {
                ValueTypeClass.PrimitiveExact => "type.primitive.exact",
                ValueTypeClass.PrimitiveApproximated => "type.primitive.approximated",
                ValueTypeClass.Enum => "type.enum",
                ValueTypeClass.CustomDataType => "type.datatype.custom",
                ValueTypeClass.UnsupportedDataType => "type.datatype.unsupported",
                ValueTypeClass.Class => valueType.Classifier!.Resource == feature.Resource ? "type.class" : "type.class.otherCorpusFile",
                ValueTypeClass.EcoreMetaClass => "type.ecoreMetaClass",
                ValueTypeClass.ErasedGeneric => "type.erased",
                ValueTypeClass.None => "type.none",
                ValueTypeClass.KindMismatch => "type.kindMismatch",
                _ => "type.unresolved"
            });
        }

        Outcome representation = Outcome.NOT_APPLICABLE, enforcement = Outcome.NOT_APPLICABLE, operations = Outcome.NOT_APPLICABLE;
        foreach (var key in keys)
        {
            analysis.Add(key);
            var rule = EcoreProfile.Get(key);
            representation = EcoreProfile.Worst(representation, rule.Representation);
            enforcement = EcoreProfile.Worst(enforcement, rule.Enforcement);
            operations = EcoreProfile.Worst(operations, rule.Operations);
        }

        return new FeatureAssessment(
            feature.QualifiedName,
            feature.Path,
            feature.Class.Name,
            lower,
            upper,
            ordered,
            unique,
            semantics,
            EcoreSemantics.NativeKind(semantics),
            valueType.Class,
            valueType.TypeLabel,
            containment,
            hasOpposite,
            keys,
            representation,
            enforcement,
            operations);
    }

    private static void AddFlag(List<string> keys, EcoreObject feature, string attribute, bool when, string key)
    {
        if (feature.GetBool(attribute) == when)
        {
            keys.Add(key);
        }
    }
}

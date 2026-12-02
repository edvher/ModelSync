namespace ModelSync.Research.Corpus.Ecore;

/// <summary>
/// The packages every EMF runtime ships and that Ecore documents reference by
/// well-known URI: Ecore itself, XMLType and the XML namespace package. They
/// are built in code — nothing is read from disk or fetched — so a reference
/// such as <c>http://www.eclipse.org/emf/2002/Ecore#//EString</c> resolves to a
/// real object instead of a placeholder.
///
/// Limits, stated so they are not mistaken for full copies: the Ecore package
/// is generated from <see cref="EcoreMetamodel"/> (classes, features, feature
/// kind, multiplicity "many", derived flag — not every bound or annotation of
/// the real <c>Ecore.ecore</c>); XMLType and XMLNamespace list their
/// classifiers by name only. A fragment that goes deeper than what is modelled
/// is reported as a missing fragment, never guessed.
/// </summary>
public static class EcoreBuiltins
{
    public const string XmlTypeNsUri = "http://www.eclipse.org/emf/2003/XMLType";
    public const string XmlNamespaceNsUri = "http://www.w3.org/XML/1998/namespace";

    private static readonly string[] XmlTypeDataTypes =
    {
        "AnySimpleType", "AnyURI", "Base64Binary", "Boolean", "BooleanObject", "Byte", "ByteObject", "Date",
        "DateTime", "Decimal", "Double", "DoubleObject", "Duration", "ENTITIES", "ENTITIESBase", "ENTITY",
        "Float", "FloatObject", "GDay", "GMonth", "GMonthDay", "GYear", "GYearMonth", "HexBinary", "ID",
        "IDREF", "IDREFS", "IDREFSBase", "Int", "Integer", "IntObject", "Language", "Long", "LongObject",
        "Name", "NCName", "NegativeInteger", "NMTOKEN", "NMTOKENS", "NMTOKENSBase", "NonNegativeInteger",
        "NonPositiveInteger", "NormalizedString", "NOTATION", "PositiveInteger", "QName", "Short",
        "ShortObject", "String", "Time", "Token", "UnsignedByte", "UnsignedByteObject", "UnsignedInt",
        "UnsignedIntObject", "UnsignedLong", "UnsignedShort", "UnsignedShortObject"
    };

    private static readonly string[] XmlTypeClasses = { "AnyType", "ProcessingInstruction", "SimpleAnyType", "XMLTypeDocumentRoot" };

    public static EcoreResource Ecore { get; } = BuildEcore();
    public static EcoreResource XmlType { get; } = BuildXmlType();
    public static EcoreResource XmlNamespace { get; } = BuildXmlNamespace();

    /// <summary>
    /// The stable URI mappings of the declared profile: the namespace URI and the
    /// <c>platform:/plugin</c> / <c>platform:/resource</c> locations of the model
    /// files inside the <c>org.eclipse.emf.ecore</c> bundle. No other absolute
    /// URI is mapped.
    /// </summary>
    public static (EcoreResource Resource, ReferenceScope Scope)? Lookup(string baseUri)
    {
        switch (baseUri)
        {
            case EcoreMetamodel.NsUri:
            case "platform:/plugin/org.eclipse.emf.ecore/model/Ecore.ecore":
            case "platform:/resource/org.eclipse.emf.ecore/model/Ecore.ecore":
                return (Ecore, ReferenceScope.BuiltinEcore);
            case XmlTypeNsUri:
            case "platform:/plugin/org.eclipse.emf.ecore/model/XMLType.ecore":
            case "platform:/resource/org.eclipse.emf.ecore/model/XMLType.ecore":
                return (XmlType, ReferenceScope.BuiltinXmlType);
            case XmlNamespaceNsUri:
            case "platform:/plugin/org.eclipse.emf.ecore/model/XMLNamespace.ecore":
            case "platform:/resource/org.eclipse.emf.ecore/model/XMLNamespace.ecore":
                return (XmlNamespace, ReferenceScope.BuiltinXmlNamespace);
            default:
                return null;
        }
    }

    /// <summary>The built-in Ecore data type with the given name (e.g. <c>EJavaObject</c>, the erasure of an unbounded type parameter).</summary>
    public static EcoreObject EcoreClassifier(string name) =>
        Ecore.Roots[0].Children("eClassifiers").First(c => c.Name == name);

    private static EcoreObject NewPackage(EcoreResource resource, string name, string nsUri, string nsPrefix)
    {
        var package = new EcoreObject(EcoreMetamodel.Class("EPackage"), resource, 0, 0);
        package.SetAttribute("name", name);
        package.SetAttribute("nsURI", nsUri);
        package.SetAttribute("nsPrefix", nsPrefix);
        resource.AddRoot(package);
        resource.XmlWellFormed = true;
        return package;
    }

    private static EcoreObject AddClassifier(EcoreObject package, string metaClass, string name)
    {
        var classifier = new EcoreObject(EcoreMetamodel.Class(metaClass), package.Resource, 0, 0);
        classifier.SetAttribute("name", name);
        package.AddChild(package.Class.FindFeature("eClassifiers")!, classifier);
        return classifier;
    }

    private static void Link(EcoreObject owner, string feature, EcoreObject target)
    {
        var reference = new EcoreReference(owner, owner.Class.FindFeature(feature)!, "#" + target.Path, null, false, 0)
        {
            Resolution = new ReferenceResolution(ReferenceStatus.Resolved, ReferenceScope.SameResource, target, owner.Resource.Id, "built-in")
        };
        owner.References.Add(reference);
    }

    private static EcoreResource BuildEcore()
    {
        var resource = new EcoreResource(EcoreMetamodel.NsUri, isBuiltin: true);
        var package = NewPackage(resource, "ecore", EcoreMetamodel.NsUri, "ecore");
        var byName = new Dictionary<string, EcoreObject>(StringComparer.Ordinal);

        foreach (var metaClass in EcoreMetamodel.Classes.Values)
        {
            var eClass = AddClassifier(package, "EClass", metaClass.Name);
            if (metaClass.IsAbstract)
            {
                eClass.SetAttribute("abstract", "true");
            }

            byName[metaClass.Name] = eClass;
        }

        foreach (var name in EcoreMetamodel.DataTypeNames)
        {
            byName[name] = AddClassifier(package, "EDataType", name);
        }

        foreach (var metaClass in EcoreMetamodel.Classes.Values)
        {
            var eClass = byName[metaClass.Name];
            foreach (var super in metaClass.SuperTypes)
            {
                Link(eClass, "eSuperTypes", byName[super.Name]);
            }

            foreach (var feature in metaClass.DeclaredFeatures)
            {
                var isAttribute = feature.Kind == MetaFeatureKind.Attribute;
                var eFeature = new EcoreObject(EcoreMetamodel.Class(isAttribute ? "EAttribute" : "EReference"), resource, 0, 0);
                eFeature.SetAttribute("name", feature.Name);
                if (feature.Many)
                {
                    eFeature.SetAttribute("upperBound", "-1");
                }

                if (feature.Kind == MetaFeatureKind.Containment)
                {
                    eFeature.SetAttribute("containment", "true");
                }

                if (!feature.Serialized)
                {
                    eFeature.SetAttribute("derived", "true");
                    eFeature.SetAttribute("transient", "true");
                    eFeature.SetAttribute("volatile", "true");
                    eFeature.SetAttribute("changeable", "false");
                }

                if (feature.DefaultLiteral is not null)
                {
                    eFeature.SetAttribute("defaultValueLiteral", feature.DefaultLiteral);
                }

                eClass.AddChild(eClass.Class.FindFeature("eStructuralFeatures")!, eFeature);
                var typeName = isAttribute
                    ? feature.ValueType switch
                    {
                        MetaValueType.Boolean => "EBoolean",
                        MetaValueType.Int => "EInt",
                        _ => "EString"
                    }
                    : feature.TypeName;
                Link(eFeature, "eType", byName[typeName]);
            }
        }

        resource.IsResolved = true;
        return resource;
    }

    private static EcoreResource BuildXmlType()
    {
        var resource = new EcoreResource(XmlTypeNsUri, isBuiltin: true);
        var package = NewPackage(resource, "type", XmlTypeNsUri, "ecore.xml.type");
        foreach (var name in XmlTypeClasses)
        {
            AddClassifier(package, "EClass", name);
        }

        foreach (var name in XmlTypeDataTypes)
        {
            AddClassifier(package, "EDataType", name);
        }

        resource.IsResolved = true;
        return resource;
    }

    private static EcoreResource BuildXmlNamespace()
    {
        var resource = new EcoreResource(XmlNamespaceNsUri, isBuiltin: true);
        var package = NewPackage(resource, "namespace", XmlNamespaceNsUri, "xml");
        AddClassifier(package, "EClass", "XMLNamespaceDocumentRoot");
        AddClassifier(package, "EDataType", "LangType");
        AddClassifier(package, "EEnum", "LangTypeNull");
        var space = AddClassifier(package, "EEnum", "SpaceType");
        foreach (var literal in new[] { "default", "preserve" })
        {
            var eLiteral = new EcoreObject(EcoreMetamodel.Class("EEnumLiteral"), resource, 0, 0);
            eLiteral.SetAttribute("name", literal);
            space.AddChild(space.Class.FindFeature("eLiterals")!, eLiteral);
        }

        AddClassifier(package, "EDataType", "SpaceTypeObject");
        resource.IsResolved = true;
        return resource;
    }
}

using ModelSync.Research.Corpus.Ecore;
using Xunit;

namespace ModelSync.Tests.Corpus;

/// <summary>
/// The C# Ecore reader: Ecore defaults, structure, fragment and URI resolution,
/// and the errors it must report instead of repairing or guessing.
/// </summary>
public class EcoreReaderTests
{
    [Fact]
    public void AbsentAttributes_TakeTheEcoreDefaults_AndStayDistinguishableFromExplicitOnes()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Package($"""
            <eClassifiers xsi:type="ecore:EClass" name="A">
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="implicit" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="explicit" ordered="true" unique="true" lowerBound="0" upperBound="1" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EReference" name="ref" eType="#//A"/>
            </eClassifiers>
            """));

        Assert.False(resource.HasErrors);
        var implicitFeature = Fixtures.Feature(resource, "A", "implicit");
        Assert.True(implicitFeature.GetBool("ordered"));
        Assert.True(implicitFeature.GetBool("unique"));
        Assert.Equal(0, implicitFeature.GetInt("lowerBound"));
        Assert.Equal(1, implicitFeature.GetInt("upperBound"));
        Assert.True(implicitFeature.GetBool("changeable"));
        Assert.False(implicitFeature.GetBool("derived"));
        Assert.False(implicitFeature.GetBool("transient"));
        Assert.False(implicitFeature.GetBool("volatile"));
        Assert.False(implicitFeature.GetBool("unsettable"));
        Assert.False(implicitFeature.GetBool("iD"));
        Assert.False(implicitFeature.IsSet("ordered"));
        Assert.False(implicitFeature.IsSet("upperBound"));

        var explicitFeature = Fixtures.Feature(resource, "A", "explicit");
        Assert.True(explicitFeature.IsSet("ordered"));
        Assert.True(explicitFeature.IsSet("upperBound"));

        var reference = Fixtures.Feature(resource, "A", "ref");
        Assert.False(reference.GetBool("containment"));
        Assert.True(reference.GetBool("resolveProxies"));
        Assert.False(Fixtures.Classifier(resource, "A").GetBool("abstract"));
        Assert.False(Fixtures.Classifier(resource, "A").GetBool("interface"));
    }

    [Fact]
    public void Library_LoadsNestedPackages_Inheritance_Enum_DataType_AndResolvesEveryReference()
    {
        var (resource, set) = Fixtures.Load(Fixtures.Library);

        Assert.True(resource.XmlWellFormed);
        Assert.Empty(resource.Diagnostics);
        Assert.All(resource.AllReferences, r => Assert.True(r.Resolution!.IsResolved, r.Literal));

        var root = Assert.Single(resource.Roots);
        var people = Assert.Single(root.Children("eSubpackages"));
        Assert.Equal("people", people.Name);
        Assert.Equal("Member", Assert.Single(people.Children("eClassifiers")).Name);

        var book = Fixtures.Classifier(resource, "Book");
        var supers = EcoreSemantics.SuperTypeReferences(book).Select(r => r.Target!.Name).ToList();
        Assert.Equal(new[] { "Named", "Lendable" }, supers);
        Assert.True(Fixtures.Classifier(resource, "Named").GetBool("abstract"));
        Assert.True(Fixtures.Classifier(resource, "Lendable").GetBool("interface"));

        // Inherited features come first, in supertype order (EMF's eAllStructuralFeatures).
        var closure = EcoreSemantics.Closure(book, set);
        Assert.Equal("name", closure.AllFeatures[0].Name);
        Assert.Contains(closure.AllFeatures, f => f.Name == "library");
        Assert.False(closure.HasCycle);
        Assert.False(closure.HasUnresolvedSuperType);

        var genre = Fixtures.Classifier(resource, "Genre");
        Assert.Equal("EEnum", genre.Class.Name);
        var literals = genre.Children("eLiterals");
        Assert.Equal(new[] { "FICTION", "SCIENCE" }, literals.Select(l => l.Name));
        Assert.Equal(0, literals[0].GetInt("value"));
        Assert.Equal(1, literals[1].GetInt("value"));
        Assert.Equal("science", literals[1].GetString("literal"));

        Assert.Equal("org.example.Isbn", Fixtures.Classifier(resource, "Isbn").GetString("instanceClassName"));
        Assert.Equal("100", Fixtures.Feature(resource, "Book", "pages").GetString("defaultValueLiteral"));

        // Opposites point at each other; a nested-package fragment resolves through the subpackage.
        var books = Fixtures.Feature(resource, "Library", "books");
        var library = Fixtures.Feature(resource, "Book", "library");
        Assert.Same(library, books.ReferencesOf("eOpposite").Single().Target);
        Assert.Same(books, library.ReferencesOf("eOpposite").Single().Target);
        Assert.Same(Fixtures.Classifier(resource, "Member"), Fixtures.Feature(resource, "Book", "authors").ReferencesOf("eType").Single().Target);
    }

    [Fact]
    public void BuiltinDataTypes_ResolveToRealObjects_ThroughNamespaceUriAndPlatformAlias()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="A">
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="s" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EString"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="t" eType="ecore:EDataType platform:/plugin/org.eclipse.emf.ecore/model/Ecore.ecore#//EInt"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="x" eType="ecore:EDataType http://www.eclipse.org/emf/2003/XMLType#//Boolean"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="h">
                <eType xsi:type="ecore:EDataType" href="http://www.eclipse.org/emf/2002/Ecore#//EDouble"/>
              </eStructuralFeatures>
              <eStructuralFeatures xsi:type="ecore:EReference" name="any" eType="ecore:EClass http://www.eclipse.org/emf/2002/Ecore#//EObject"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="nope" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//ENoSuchType"/>
            </eClassifiers>
            """));

        ReferenceResolution Type(string feature) => Fixtures.Feature(resource, "A", feature).ReferencesOf("eType").Single().Resolution!;

        Assert.Equal(ReferenceScope.BuiltinEcore, Type("s").Scope);
        Assert.Equal("EString", Type("s").Target!.Name);
        Assert.Equal(ReferenceScope.BuiltinEcore, Type("t").Scope);
        Assert.Equal("EInt", Type("t").Target!.Name);
        Assert.Equal(ReferenceScope.BuiltinXmlType, Type("x").Scope);
        Assert.Equal("EDouble", Type("h").Target!.Name);
        Assert.Equal("EClass", Type("any").Target!.Class.Name);

        // An unknown name in a built-in package is a missing fragment, not a silently created data type.
        Assert.Equal(ReferenceStatus.MissingFragment, Type("nope").Status);
        Assert.Null(Type("nope").Target);
    }

    [Fact]
    public void FragmentForms_NamePath_RootIndex_BarePath_XmiId_AndDuplicateNameIndex_AllResolveLikeEmf()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <xmi:XMI xmi:version="2.0" xmlns:xmi="http://www.omg.org/XMI" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:ecore="http://www.eclipse.org/emf/2002/Ecore">
              <ecore:EPackage name="first" nsURI="urn:first" nsPrefix="first">
                <eClassifiers xsi:type="ecore:EClass" name="A" xmi:id="_idA">
                  <eStructuralFeatures xsi:type="ecore:EReference" name="byName" eType="#//A"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="byIndex" eType="#/1/B"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="bare" eType="//A"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="bareIndex" eType="/1/B"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="byId" eType="#_idB"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="byBareId" eType="_idA"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="second" eType="#/1/Dup.1"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="feature" eType="#//A" eOpposite="#//A/feature"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="positional" eType="#/1/@eClassifiers.0"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="outOfRange" eType="#/7/B"/>
                </eClassifiers>
              </ecore:EPackage>
              <ecore:EPackage name="second" nsURI="urn:second" nsPrefix="second">
                <eClassifiers xsi:type="ecore:EClass" name="B" xmi:id="_idB"/>
                <eClassifiers xsi:type="ecore:EClass" name="Dup" abstract="true"/>
                <eClassifiers xsi:type="ecore:EClass" name="Dup"/>
              </ecore:EPackage>
            </xmi:XMI>
            """;
        var (resource, _) = Fixtures.Load(xml);

        Assert.True(resource.HasXmiRoot);
        Assert.Equal(2, resource.Roots.Count);
        Assert.False(resource.HasErrors);

        EcoreObject? Target(string feature) => Fixtures.Feature(resource, "A", feature).ReferencesOf("eType").Single().Target;
        var a = Fixtures.Classifier(resource, "A");
        var b = Fixtures.Classifier(resource, "B");
        Assert.Same(a, Target("byName"));
        Assert.Same(b, Target("byIndex"));
        Assert.Same(a, Target("bare"));
        Assert.Same(b, Target("bareIndex"));
        Assert.Same(b, Target("byId"));
        Assert.Same(a, Target("byBareId"));
        Assert.Same(b, Target("positional"));

        // "Dup.1" is the second classifier named Dup (EMF's index suffix), i.e. the concrete one.
        Assert.False(Target("second")!.GetBool("abstract"));

        var self = Fixtures.Feature(resource, "A", "feature");
        Assert.Same(self, self.ReferencesOf("eOpposite").Single().Target);

        var outOfRange = Fixtures.Feature(resource, "A", "outOfRange").ReferencesOf("eType").Single().Resolution!;
        Assert.Equal(ReferenceStatus.MissingFragment, outOfRange.Status);
    }

    [Fact]
    public void CrossFileReferences_ResolveOnlyInsideTheCorpus_AndEverythingElseIsRecordedUnresolved()
    {
        var types = Fixtures.Package("<eClassifiers xsi:type=\"ecore:EClass\" name=\"Point\"/>", "types");
        var (resource, _) = Fixtures.Load(
            Fixtures.Package("""
                <eClassifiers xsi:type="ecore:EClass" name="A" eSuperTypes="../shared/types.ecore#//Point">
                  <eStructuralFeatures xsi:type="ecore:EReference" name="ok" eType="ecore:EClass ../shared/types.ecore#//Point"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="missingFile" eType="ecore:EClass nowhere.ecore#//Point"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="missingFragment" eType="ecore:EClass ../shared/types.ecore#//Line"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="outside" eType="ecore:EClass ../../../../../etc/passwd.ecore#//Point"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="absolute" eType="ecore:EClass /abs/types.ecore#//Point"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="registry" eType="ecore:EClass http://www.eclipse.org/uml2/5.0.0/UML#//Class"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="plugin" eType="ecore:EClass platform:/plugin/org.eclipse.uml2.uml/model/UML.ecore#//Class"/>
                  <eStructuralFeatures xsi:type="ecore:EReference" name="fileUri" eType="ecore:EClass file:///home/someone/types.ecore#//Point"/>
                </eClassifiers>
                """),
            "repo/data/a/model.ecore",
            ("repo/data/shared/types.ecore", types));

        ReferenceResolution Type(string feature) => Fixtures.Feature(resource, "A", feature).ReferencesOf("eType").Single().Resolution!;

        Assert.True(Type("ok").IsResolved);
        Assert.Equal(ReferenceScope.CorpusFile, Type("ok").Scope);
        Assert.Equal("repo/data/shared/types.ecore", Type("ok").TargetResourceId);
        Assert.Equal("Point", Type("ok").Target!.Name);
        Assert.True(Fixtures.Classifier(resource, "A").ReferencesOf("eSuperTypes").Single().Resolution!.IsResolved);

        Assert.Equal(ReferenceStatus.MissingResource, Type("missingFile").Status);
        Assert.Equal(ReferenceStatus.MissingFragment, Type("missingFragment").Status);
        Assert.Equal(ReferenceStatus.OutsideCorpus, Type("outside").Status);
        Assert.Equal(ReferenceStatus.OutsideCorpus, Type("absolute").Status);
        Assert.Equal(ReferenceStatus.ExternalNotAvailable, Type("registry").Status);
        Assert.Equal(ReferenceStatus.ExternalNotAvailable, Type("plugin").Status);
        Assert.Equal(ReferenceStatus.ExternalNotAvailable, Type("fileUri").Status);

        // None of the unresolved references got a target.
        Assert.All(new[] { "missingFile", "missingFragment", "outside", "absolute", "registry", "plugin", "fileUri" },
            f => Assert.Null(Fixtures.Feature(resource, "A", f).ReferencesOf("eType").Single().Target));
    }

    [Fact]
    public void WrongTargetKind_AndDuplicateIds_AreNotResolved()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="A" eSuperTypes="#//D">
              <eStructuralFeatures xsi:type="ecore:EReference" name="twice" eType="#_dup"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EDataType" name="D" instanceClassName="java.lang.Object"/>
            <eClassifiers xsi:type="ecore:EClass" name="X" xmi:id="_dup"/>
            <eClassifiers xsi:type="ecore:EClass" name="Y" xmi:id="_dup"/>
            """));

        // eSuperTypes must point at an EClass; a data type is a type mismatch (EMF: ClassCastException).
        Assert.Equal(ReferenceStatus.TypeMismatch, Fixtures.Classifier(resource, "A").ReferencesOf("eSuperTypes").Single().Resolution!.Status);
        Assert.Equal(ReferenceStatus.AmbiguousId, Fixtures.Feature(resource, "A", "twice").ReferencesOf("eType").Single().Resolution!.Status);
    }

    [Fact]
    public void Operations_Parameters_Exceptions_Generics_AndAnnotations_AreLoadedAsEcoreObjects()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Package($"""
            <eClassifiers xsi:type="ecore:EClass" name="Box">
              <eTypeParameters name="T"/>
              <eAnnotations source="http://www.eclipse.org/emf/2002/Ecore">
                <details key="constraints" value="nonEmpty"/>
              </eAnnotations>
              <eOperations name="put" eType="{Fixtures.EInt}" eExceptions="#//Failure">
                <eParameters name="item" lowerBound="1">
                  <eGenericType eTypeParameter="#//Box/T"/>
                </eParameters>
              </eOperations>
              <eStructuralFeatures xsi:type="ecore:EReference" name="content" upperBound="-1" containment="true">
                <eGenericType eTypeParameter="#//Box/T"/>
              </eStructuralFeatures>
              <eStructuralFeatures xsi:type="ecore:EReference" name="boxes" upperBound="-1">
                <eGenericType eClassifier="#//Box">
                  <eTypeArguments eClassifier="#//Failure"/>
                </eGenericType>
              </eStructuralFeatures>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EDataType" name="Failure" instanceClassName="java.lang.Exception"/>
            """));

        Assert.False(resource.HasErrors, string.Join("; ", resource.Diagnostics.Select(d => d.Message)));
        var box = Fixtures.Classifier(resource, "Box");
        var typeParameter = Assert.Single(box.Children("eTypeParameters"));
        var operation = Assert.Single(box.Children("eOperations"));
        Assert.Equal("put", operation.Name);
        Assert.Equal("Failure", operation.ReferencesOf("eExceptions").Single().Target!.Name);
        var parameter = Assert.Single(operation.Children("eParameters"));
        Assert.Same(typeParameter, parameter.Children("eGenericType").Single().ReferencesOf("eTypeParameter").Single().Target);
        Assert.Equal("nonEmpty", box.Children("eAnnotations").Single().Children("details").Single().GetString("value"));

        // A feature typed by a type parameter is typed by its erasure; one typed by Box<Failure> by Box.
        var content = EcoreSemantics.TypeOf(Fixtures.Feature(resource, "Box", "content"));
        Assert.Equal(TypeSource.ErasedTypeParameter, content.Source);
        Assert.Equal("EJavaObject", content.Classifier!.Name);
        var boxes = EcoreSemantics.TypeOf(Fixtures.Feature(resource, "Box", "boxes"));
        Assert.Equal(TypeSource.GenericClassifier, boxes.Source);
        Assert.True(boxes.HasTypeArguments);
        Assert.Same(box, boxes.Classifier);
    }

    [Fact]
    public void MalformedXml_FailsTheXmlStage_AndLoadsNothing()
    {
        var (resource, _) = Fixtures.Load("<?xml version=\"1.0\"?><ecore:EPackage xmlns:ecore=\"http://www.eclipse.org/emf/2002/Ecore\" name=\"x\"><eClassifiers></ecore:EPackage>");

        Assert.False(resource.XmlWellFormed);
        Assert.Equal("XmlException", resource.XmlErrorType);
        Assert.Empty(resource.Roots);
    }

    [Fact]
    public void UndeclaredNamespacePrefix_IsAnXmlError_NotSomethingToRepair()
    {
        // The shape of the one corpus file a third-party parser rejected: xsi:type without xmlns:xsi.
        var xml = TempCorpus.StandardFiles()["repo-ecore-all/data/carol/broken/unbound.ecore"];
        var (ok, errorType, error) = EcoreXmiReader.CheckWellFormed(Fixtures.Bytes(xml));

        Assert.False(ok);
        Assert.Equal("XmlException", errorType);
        Assert.Contains("xsi", error);
    }

    [Fact]
    public void Doctype_AndExternalEntities_AreRejected_WithoutResolvingAnything()
    {
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE x [ <!ENTITY secret SYSTEM "file:///etc/hostname"> ]>
            <ecore:EPackage xmlns:ecore="http://www.eclipse.org/emf/2002/Ecore" name="&secret;"/>
            """;
        var (ok, errorType, _) = EcoreXmiReader.CheckWellFormed(Fixtures.Bytes(xml));

        Assert.False(ok);
        Assert.Equal("XmlException:DTD_PROHIBITED", errorType);
        Assert.Equal(System.Xml.DtdProcessing.Prohibit, EcoreXmiReader.SafeSettings().DtdProcessing);
    }

    [Fact]
    public void WellFormedXml_ThatIsNotValidEcore_PassesTheXmlStageAndFailsTheEcoreStage()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="A" colour="red" abstract="maybe">
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="a" upperBound="many" many="true"/>
              <eStructuralFeatures name="untyped"/>
              <eWidgets name="w"/>
              <eStructuralFeatures xsi:type="ecore:EWidget" name="w"/>
              <eStructuralFeatures xsi:type="ecore:EEnum" name="e"/>
            </eClassifiers>
            """));

        Assert.True(resource.XmlWellFormed);
        Assert.True(resource.HasErrors);
        var codes = resource.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).ToList();
        Assert.Contains("UNKNOWN_FEATURE", codes);   // colour, eWidgets
        Assert.Contains("ILLEGAL_VALUE", codes);     // abstract="maybe", upperBound="many"
        Assert.Contains("DERIVED_FEATURE", codes);   // many="true"
        Assert.Contains("ABSTRACT_TYPE", codes);     // eStructuralFeatures without xsi:type
        Assert.Contains("UNKNOWN_TYPE", codes);      // ecore:EWidget
        Assert.Contains("TYPE_MISMATCH", codes);     // an EEnum inside eStructuralFeatures
        Assert.All(resource.Diagnostics, d => Assert.True(d.Line > 0));
    }

    [Fact]
    public void FeaturesNamedLikeModifiers_AreOrdinaryAttributes()
    {
        // Regression: EStructuralFeature.derived and EClass.abstract are real, serialized attributes.
        Assert.True(EcoreMetamodel.Class("EReference").FindFeature("derived")!.Serialized);
        Assert.True(EcoreMetamodel.Class("EClass").FindFeature("abstract")!.Serialized);
        Assert.False(EcoreMetamodel.Class("EClass").FindFeature("eAllAttributes")!.Serialized);
        Assert.False(EcoreMetamodel.Class("ETypedElement").FindFeature("many")!.Serialized);

        var (resource, _) = Fixtures.Load(Fixtures.Library);
        Assert.True(Fixtures.Feature(resource, "Book", "title2").GetBool("derived"));
    }

    [Fact]
    public void ANonEcoreDocument_IsReportedAsSuch()
    {
        var (resource, _) = Fixtures.Load("<?xml version=\"1.0\"?><uml:Model xmlns:uml=\"http://www.eclipse.org/uml2/5.0.0/UML\" name=\"m\"/>");

        Assert.True(resource.XmlWellFormed);
        Assert.Empty(resource.Roots);
        Assert.Contains(resource.Diagnostics, d => d.Code == "UNKNOWN_PACKAGE");
    }

    [Fact]
    public void RelativePaths_AreNormalizedInsideTheCorpusIdSpace()
    {
        Assert.Equal("r/d/a/b.ecore", EcoreResourceSet.ResolveRelative("r/d/a/model.ecore", "b.ecore"));
        Assert.Equal("r/d/x/b.ecore", EcoreResourceSet.ResolveRelative("r/d/a/model.ecore", "../x/b.ecore"));
        Assert.Equal("r/d/a/my file.ecore", EcoreResourceSet.ResolveRelative("r/d/a/model.ecore", "./my%20file.ecore"));
        Assert.Null(EcoreResourceSet.ResolveRelative("r/model.ecore", "../../b.ecore"));
    }
}

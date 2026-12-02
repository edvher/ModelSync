using ModelSync.Core;
using ModelSync.Research.Corpus.Ecore;
using ModelSync.Research.Corpus.Mapping;
using Xunit;

namespace ModelSync.Tests.Corpus;

/// <summary>
/// The mapping of Ecore declarations onto the native representation: the
/// collection classification, the declared profile, the metamodel-as-model
/// import and its independent fidelity check.
/// </summary>
public class EcoreMappingTests
{
    [Theory]
    // lower, upper, ordered, unique → declared semantics, native kind (null = none)
    [InlineData(0, 1, true, true, CollectionSemantics.Single, PropertyCardinality.Single)]
    [InlineData(1, 1, false, false, CollectionSemantics.Single, PropertyCardinality.Single)]
    [InlineData(0, -1, true, true, CollectionSemantics.OrderedSet, PropertyCardinality.List)]
    [InlineData(0, -1, true, false, CollectionSemantics.List, PropertyCardinality.List)]
    [InlineData(0, -1, false, true, CollectionSemantics.Set, PropertyCardinality.UnorderedSet)]
    [InlineData(2, 5, false, true, CollectionSemantics.Set, PropertyCardinality.UnorderedSet)]
    [InlineData(0, -1, false, false, CollectionSemantics.Bag, null)]
    [InlineData(0, 0, true, true, CollectionSemantics.Prohibited, null)]
    [InlineData(0, -2, true, true, CollectionSemantics.Unspecified, null)]
    [InlineData(-1, 1, true, true, CollectionSemantics.Invalid, null)]
    [InlineData(3, 2, true, true, CollectionSemantics.Invalid, null)]
    [InlineData(1, 0, true, true, CollectionSemantics.Invalid, null)]
    [InlineData(0, -3, true, true, CollectionSemantics.Invalid, null)]
    public void Multiplicity_IsClassifiedFromBoundsOrderedAndUnique(
        int lower, int upper, bool ordered, bool unique, CollectionSemantics expected, PropertyCardinality? nativeKind)
    {
        var semantics = EcoreSemantics.Classify(lower, upper, ordered, unique);

        Assert.Equal(expected, semantics);
        Assert.Equal(nativeKind, EcoreSemantics.NativeKind(semantics));
    }

    [Fact]
    public void Profile_NeverCallsANonNativeCollectionExact()
    {
        // Native kinds: exact on all three layers.
        foreach (var key in new[] { "collection.single", "collection.list", "collection.set" })
        {
            var rule = EcoreProfile.Get(key);
            Assert.Equal((Outcome.EXACT, Outcome.EXACT, Outcome.EXACT), (rule.Representation, rule.Enforcement, rule.Operations));
            Assert.True(rule.InProfile);
        }

        // An ordered set is held in a List: approximated, and its uniqueness is not enforced.
        var orderedSet = EcoreProfile.Get("collection.orderedSet");
        Assert.Equal(Outcome.APPROXIMATED, orderedSet.Representation);
        Assert.Equal(Outcome.UNSUPPORTED, orderedSet.Enforcement);
        Assert.Equal(Outcome.APPROXIMATED, orderedSet.Operations);

        // A bag has no native counterpart at all.
        var bag = EcoreProfile.Get("collection.bag");
        Assert.Equal((Outcome.UNSUPPORTED, Outcome.UNSUPPORTED, Outcome.UNSUPPORTED), (bag.Representation, bag.Enforcement, bag.Operations));
        Assert.False(bag.InProfile);

        // The core has exactly these four kinds; if that changes, the profile must be revisited.
        Assert.Equal(new[] { "Single", "UnorderedSet", "List", "Map" }, Enum.GetNames<PropertyCardinality>());
    }

    [Fact]
    public void Profile_SeparatesRepresentationFromEnforcement()
    {
        // Exact as metadata, but nothing in the core enforces it.
        foreach (var key in new[]
                 {
                     "bounds.lower.required", "bounds.upper.finite", "reference.containment", "reference.opposite",
                     "class.abstract", "type.primitive.exact", "type.class", "flag.id", "feature.defaultValue"
                 })
        {
            var rule = EcoreProfile.Get(key);
            Assert.Equal(Outcome.EXACT, rule.Representation);
            Assert.Equal(Outcome.UNSUPPORTED, rule.Enforcement);
        }

        Assert.All(EcoreProfile.Rules, r => Assert.False(string.IsNullOrWhiteSpace(r.Reason)));
        Assert.Equal(EcoreProfile.Rules.Count, EcoreProfile.Rules.Select(r => r.Key).Distinct().Count());
        Assert.Throws<KeyNotFoundException>(() => EcoreProfile.Get("collection.somethingNew"));
    }

    [Fact]
    public void Analysis_ClassifiesEveryFeatureOfTheLibrary_OnThreeLayers()
    {
        var (resource, set) = Fixtures.Load(Fixtures.Library);
        var analysis = ConstructAnalyzer.Analyze(resource, set);

        FeatureAssessment Feature(string location) => analysis.Features.Single(f => f.Location == location);

        var books = Feature("p/Library/books");
        Assert.Equal(CollectionSemantics.OrderedSet, books.Semantics);
        Assert.Equal(PropertyCardinality.List, books.NativeKind);
        Assert.Equal(Outcome.APPROXIMATED, books.Representation);
        Assert.Equal(Outcome.UNSUPPORTED, books.Enforcement);
        Assert.Contains("reference.containment", books.Constructs);
        Assert.Contains("reference.opposite", books.Constructs);

        Assert.Equal(CollectionSemantics.Set, Feature("p/Library/members").Semantics);
        Assert.Equal(PropertyCardinality.UnorderedSet, Feature("p/Library/members").NativeKind);
        Assert.Equal(CollectionSemantics.List, Feature("p/Library/openingHours").Semantics);
        Assert.Equal(Outcome.EXACT, Feature("p/Library/openingHours").Representation);

        var bag = Feature("p/Library/visitorsPerDay");
        Assert.Equal(CollectionSemantics.Bag, bag.Semantics);
        Assert.Null(bag.NativeKind);
        Assert.Equal(Outcome.UNSUPPORTED, bag.Representation);

        // Exact representation, enforcement unsupported: a required single-valued string.
        var name = Feature("p/Named/name");
        Assert.Equal(CollectionSemantics.Single, name.Semantics);
        Assert.Equal(Outcome.EXACT, name.Representation);
        Assert.Equal(Outcome.UNSUPPORTED, name.Enforcement);
        Assert.Contains("bounds.lower.required", name.Constructs);

        var authors = Feature("p/Book/authors");
        Assert.Equal((1, 3), (authors.LowerBound, authors.UpperBound));
        Assert.Contains("bounds.upper.finite", authors.Constructs);

        Assert.Equal(ValueTypeClass.Enum, Feature("p/Book/genre").ValueTypeClass);
        Assert.Equal(ValueTypeClass.CustomDataType, Feature("p/Book/isbn").ValueTypeClass);
        Assert.Equal(Outcome.APPROXIMATED, Feature("p/Book/isbn").Representation);
        Assert.Contains("flag.id", Feature("p/Book/isbn").Constructs);
        Assert.Contains("flag.derived", Feature("p/Book/title2").Constructs);
        Assert.Contains("feature.defaultValue", Feature("p/Book/pages").Constructs);

        Assert.Equal(2, analysis.Counts["package"]);
        Assert.Equal(1, analysis.Counts["package.nested"]);
        Assert.Equal(2, analysis.Counts["class.abstract"]);   // Named, and Lendable (abstract and interface)
        Assert.Equal(1, analysis.Counts["class.interface"]);
        Assert.Equal(1, analysis.Counts["class.supertypes.multiple"]);
        Assert.Equal(1, analysis.Counts["enum"]);
        Assert.Equal(2, analysis.Counts["enum.literal"]);
        Assert.Equal(1, analysis.Counts["datatype.custom"]);
        Assert.Equal(0, analysis.ReferencesUnresolved);
        Assert.True(analysis.HasOutOfProfile); // the bag and the derived feature
        Assert.Equal(Outcome.UNSUPPORTED, analysis.Worst(r => r.Representation, inProfileOnly: false));
        Assert.Equal(Outcome.APPROXIMATED, analysis.Worst(r => r.Representation, inProfileOnly: true));
    }

    [Fact]
    public void Analysis_ReportsProhibitedInvalidUnspecifiedBounds_AndInvalidTypes()
    {
        var (resource, set) = Fixtures.Load(Fixtures.Package($"""
            <eClassifiers xsi:type="ecore:EClass" name="A">
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="prohibited" upperBound="0" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="inverted" lowerBound="5" upperBound="2" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="negative" lowerBound="-1" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="unspecified" upperBound="-2" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="untyped"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="classTyped" eType="#//A"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="object" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EJavaObject"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="date" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EDate"/>
            </eClassifiers>
            """));
        Assert.False(resource.HasErrors);
        var analysis = ConstructAnalyzer.Analyze(resource, set);
        FeatureAssessment Feature(string name) => analysis.Features.Single(f => f.Location == "p/A/" + name);

        Assert.Equal(CollectionSemantics.Prohibited, Feature("prohibited").Semantics);
        Assert.Equal(Outcome.UNSUPPORTED, Feature("prohibited").Representation);
        Assert.Equal(CollectionSemantics.Invalid, Feature("inverted").Semantics);
        Assert.Equal(Outcome.ERROR, Feature("inverted").Representation);
        Assert.Equal(CollectionSemantics.Invalid, Feature("negative").Semantics);
        Assert.Equal(CollectionSemantics.Unspecified, Feature("unspecified").Semantics);
        Assert.Equal(ValueTypeClass.None, Feature("untyped").ValueTypeClass);
        Assert.Equal(ValueTypeClass.KindMismatch, Feature("classTyped").ValueTypeClass);
        Assert.Equal(ValueTypeClass.UnsupportedDataType, Feature("object").ValueTypeClass);
        Assert.Equal(ValueTypeClass.PrimitiveApproximated, Feature("date").ValueTypeClass);
        Assert.Equal(Outcome.APPROXIMATED, Feature("date").Representation);
    }

    [Fact]
    public void InvalidEcore_NonReciprocalOpposites_DuplicateAndMissingNames_CountAgainstTheProfile()
    {
        var (resource, set) = Fixtures.Load(Fixtures.Package($"""
            <eClassifiers xsi:type="ecore:EClass" name="A">
              <eStructuralFeatures xsi:type="ecore:EReference" name="toB" eType="#//B" eOpposite="#//B/toA"/>
              <eStructuralFeatures xsi:type="ecore:EReference" name="other" eType="#//B"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="twice" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="twice" eType="{Fixtures.EInt}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" eType="{Fixtures.EInt}"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="B">
              <eStructuralFeatures xsi:type="ecore:EReference" name="toA" eType="#//A" eOpposite="#//A/other"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="B"/>
            <eClassifiers xsi:type="ecore:EClass"/>
            """));
        Assert.False(resource.HasErrors); // all of this loads; it is invalid, not unreadable
        var analysis = ConstructAnalyzer.Analyze(resource, set);

        Assert.Equal(2, analysis.Counts["invalid.opposite"]);       // A.toB → B.toA → A.other, and A.other has no opposite
        Assert.Equal(2, analysis.Counts["invalid.duplicateName"]);  // feature 'twice', classifier 'B'
        Assert.Equal(2, analysis.Counts["invalid.unnamed"]);        // one feature, one class
        Assert.True(EcoreProfile.Get("invalid.opposite").InProfile);
        Assert.Equal(Outcome.ERROR, analysis.Worst(r => r.Representation, inProfileOnly: true));
    }

    [Fact]
    public void UnsupportedGenerics_AreListedAsOutOfProfile_AndTypedByErasure()
    {
        var (resource, set) = Fixtures.Load(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="Box">
              <eTypeParameters name="T"/>
              <eStructuralFeatures xsi:type="ecore:EReference" name="content" containment="true">
                <eGenericType eTypeParameter="#//Box/T"/>
              </eStructuralFeatures>
              <eStructuralFeatures xsi:type="ecore:EReference" name="nested">
                <eGenericType eClassifier="#//Box">
                  <eTypeArguments/>
                </eGenericType>
              </eStructuralFeatures>
            </eClassifiers>
            """));
        var analysis = ConstructAnalyzer.Analyze(resource, set);

        Assert.Equal(1, analysis.Counts["generics.typeParameter"]);
        Assert.Equal(1, analysis.Counts["generics.typeParameterUse"]);
        Assert.Equal(1, analysis.Counts["generics.typeArguments"]);
        Assert.Equal(1, analysis.Counts["generics.wildcard"]);
        Assert.Equal(1, analysis.Counts["type.erased"]);
        Assert.Equal(Outcome.UNSUPPORTED, EcoreProfile.Get("generics.typeParameter").Representation);
        Assert.False(EcoreProfile.Get("generics.typeArguments").InProfile);
        Assert.Equal(Outcome.UNSUPPORTED, analysis.Worst(r => r.Representation, inProfileOnly: false));

        // Judged on the profile alone the file is exact: generics are listed, not counted.
        Assert.Equal(Outcome.EXACT, analysis.Worst(r => r.Representation, inProfileOnly: true));
    }

    [Fact]
    public void Import_StoresTheMetamodelAsNativeElements_AndReplaysToTheSameState()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Library);
        var (service, _) = Fixtures.Import(resource);
        var model = service.GetModel("import");

        var book = Fixtures.Classifier(resource, "Book");
        var element = model.GetElement(book.Path)!;
        Assert.Equal("ecore:EClass", element.TypeId);
        Assert.Equal("Book", element.GetProperty("name")!.SingleValue!.Content);

        // Supertypes and features are native Lists of references, in document order.
        var supers = element.GetProperty("eSuperTypes")!;
        Assert.Equal(PropertyCardinality.List, supers.Cardinality);
        Assert.Equal(
            new[] { Fixtures.Classifier(resource, "Named").Path, Fixtures.Classifier(resource, "Lendable").Path },
            supers.ListItems.Select(i => i.Value.Content));
        Assert.All(supers.ListItems, i => Assert.Equal(ValueKind.Reference, i.Value.Kind));
        Assert.Equal(8, element.GetProperty("eStructuralFeatures")!.ListItems.Count);

        // Only attributes present in the document are set: 'abstract' is absent on Book, explicit on Named.
        Assert.Null(element.GetProperty("abstract"));
        Assert.Equal("true", model.GetElement(Fixtures.Classifier(resource, "Named").Path)!.GetProperty("abstract")!.SingleValue!.Content);

        // Bounds and flags are stored as typed metadata — representation, not enforcement.
        var authors = model.GetElement(Fixtures.Feature(resource, "Book", "authors").Path)!;
        Assert.Equal(new PropertyValue(ValueKind.Integer, "3"), authors.GetProperty("upperBound")!.SingleValue);
        Assert.Equal("ecore:EReference", authors.TypeId);

        // A built-in data type is a stub element that says where it came from.
        var nameType = model.GetElement(Fixtures.Feature(resource, "Named", "name").Path)!.GetProperty("eType")!.SingleValue!;
        Assert.Equal(ValueKind.Reference, nameType.Kind);
        var stub = model.GetElement(nameType.Content)!;
        Assert.Equal(MetamodelImporter.ExternalTypeId, stub.TypeId);
        Assert.Equal("EString", stub.GetProperty("name")!.SingleValue!.Content);
        Assert.Equal("builtin", stub.GetProperty("scope")!.SingleValue!.Content);

        var replay = new ModelState("replay");
        replay.ApplyAll(service.History("import"));
        Assert.Equal(NativeStateDump.Dump(model), NativeStateDump.Dump(replay));
    }

    [Fact]
    public void Import_IsDeterministic_OperationIdsIncluded()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Library);
        var first = MetamodelImporter.BuildOperations(resource, new OperationFactory(resource.Id, "w"));
        var second = MetamodelImporter.BuildOperations(resource, new OperationFactory(resource.Id, "w"));

        Assert.Equal(first.Select(o => o.Id), second.Select(o => o.Id));
        Assert.Equal(first.Select(o => o.ToString()), second.Select(o => o.ToString()));
        Assert.Equal(first.Count, first.Select(o => o.Id).Distinct().Count());
    }

    [Fact]
    public void UnresolvedReferences_AreStoredAsLiterals_NeverAsReferencesOrPlaceholders()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="A" eSuperTypes="#//Missing #//B missing.ecore#//C">
              <eStructuralFeatures xsi:type="ecore:EReference" name="r" eType="ecore:EClass http://example.org/other#//X"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="B"/>
            """));
        var (service, _) = Fixtures.Import(resource);
        var model = service.GetModel("import");

        var a = model.GetElement(Fixtures.Classifier(resource, "A").Path)!;
        Assert.Equal(new[] { Fixtures.Classifier(resource, "B").Path }, a.GetProperty("eSuperTypes")!.ListItems.Select(i => i.Value.Content));
        var unresolved = a.GetProperty("eSuperTypes" + MetamodelImporter.UnresolvedSuffix)!.ListItems.Select(i => i.Value).ToList();
        Assert.Equal(new[] { "MissingFragment #//Missing", "MissingResource missing.ecore#//C" }, unresolved.Select(v => v.Content));
        Assert.All(unresolved, v => Assert.Equal(ValueKind.String, v.Kind));

        var r = model.GetElement(Fixtures.Feature(resource, "A", "r").Path)!;
        Assert.Null(r.GetProperty("eType"));
        Assert.Equal("ExternalNotAvailable http://example.org/other#//X", r.GetProperty("eType" + MetamodelImporter.UnresolvedSuffix)!.ListItems.Single().Value.Content);

        // No element was invented for the missing targets.
        Assert.DoesNotContain(model.AllElements.Keys, id => id.Contains("Missing") || id.Contains("example.org/other"));

        // The fidelity check accepts this: unresolved on both sides, with the same literals.
        var report = FidelityChecker.Compare(model, FidelityChecker.Scan(Fixtures.Bytes(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="A" eSuperTypes="#//Missing #//B missing.ecore#//C">
              <eStructuralFeatures xsi:type="ecore:EReference" name="r" eType="ecore:EClass http://example.org/other#//X"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="B"/>
            """))));
        Assert.True(report.Passed, string.Join("; ", report.Mismatches));
    }

    [Fact]
    public void FidelityCheck_PassesOnAFaithfulImport_AndCountsWhatItCompared()
    {
        var (resource, _) = Fixtures.Load(Fixtures.Library);
        var (service, _) = Fixtures.Import(resource);

        var report = FidelityChecker.Compare(service.GetModel("import"), FidelityChecker.Scan(Fixtures.Bytes(Fixtures.Library)));

        Assert.True(report.Passed, string.Join("; ", report.Mismatches));
        Assert.Equal(resource.AllObjects.Count(), report.ObjectsCompared);
        Assert.True(report.AttributesCompared > 100);
        Assert.Equal(resource.AllReferences.Count(), report.ReferencesCompared);
        Assert.Equal(report.ReferencesCompared, report.ReferenceTargetsConfirmed);
        Assert.Equal(0, report.ReferenceTargetsNotCheckable);
    }

    [Theory]
    [InlineData("upperBound")]
    [InlineData("containment")]
    [InlineData("name")]
    [InlineData("eType")]
    [InlineData("order")]
    [InlineData("extraChild")]
    public void FidelityCheck_DetectsANativeModelThatDeviatesFromTheSource(string tamper)
    {
        var (resource, _) = Fixtures.Load(Fixtures.Library);
        var (service, factory) = Fixtures.Import(resource);
        var books = Fixtures.Feature(resource, "Library", "books").Path;
        var library = Fixtures.Classifier(resource, "Library").Path;

        // Deviate the native model from the source with an ordinary native operation.
        switch (tamper)
        {
            case "upperBound":
                service.Apply("import", factory.Set(books, "upperBound", PropertyValue.Integer(7)));
                break;
            case "containment":
                service.Apply("import", factory.Unset(books, "containment"));
                break;
            case "name":
                service.Apply("import", factory.Set(library, "name", PropertyValue.String("Bibliothek")));
                break;
            case "eType":
                service.Apply("import", factory.Set(books, "eType", PropertyValue.Reference(Fixtures.Classifier(resource, "Member").Path)));
                break;
            case "order":
                // Move the first feature of Library behind the second one (a re-executed insert).
                var items = service.GetModel("import").GetElement(library)!.GetProperty("eStructuralFeatures")!.ListItems;
                service.Apply("import", factory.Insert(library, "eStructuralFeatures", items[0].ItemId, items[0].Value, items[1].ItemId));
                break;
            case "extraChild":
                service.Apply("import", factory.Create("/extra", "ecore:EAttribute"));
                service.Apply("import", factory.Insert(library, "eStructuralFeatures", "/extra", PropertyValue.Reference("/extra"), null));
                break;
        }

        var report = FidelityChecker.Compare(service.GetModel("import"), FidelityChecker.Scan(Fixtures.Bytes(Fixtures.Library)));

        Assert.False(report.Passed);
        Assert.NotEmpty(report.Mismatches);
    }

    [Fact]
    public void FidelityCheck_ReportsTargetsItCannotNameIndependently()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <ecore:EPackage xmi:version="2.0" xmlns:xmi="http://www.omg.org/XMI" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:ecore="http://www.eclipse.org/emf/2002/Ecore" name="p" nsURI="urn:p" nsPrefix="p">
              <eClassifiers xsi:type="ecore:EClass" name="A" xmi:id="_a">
                <eStructuralFeatures xsi:type="ecore:EReference" name="positional" eType="#//@eClassifiers.0"/>
                <eStructuralFeatures xsi:type="ecore:EReference" name="byId" eType="#_a"/>
              </eClassifiers>
            </ecore:EPackage>
            """;
        var (resource, _) = Fixtures.Load(xml);
        Assert.All(resource.AllReferences, r => Assert.True(r.Resolution!.IsResolved));
        var (service, _) = Fixtures.Import(resource);

        var report = FidelityChecker.Compare(service.GetModel("import"), FidelityChecker.Scan(Fixtures.Bytes(xml)));

        Assert.True(report.Passed, string.Join("; ", report.Mismatches));
        Assert.Equal(1, report.ReferenceTargetsNotCheckable); // the positional fragment
        Assert.Equal(1, report.ReferenceTargetsConfirmed);    // the id, through the scan's own id index
    }
}

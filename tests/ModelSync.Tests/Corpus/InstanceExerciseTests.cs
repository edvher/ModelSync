using ModelSync.Core;
using ModelSync.Research.Corpus.Mapping;
using Xunit;

namespace ModelSync.Tests.Corpus;

/// <summary>
/// The instance-level exercise: conforming instances are built and edited
/// through the real <see cref="ModelService"/>, and the outcomes for metamodels
/// that cannot be instantiated are kept apart from native failures.
/// </summary>
public class InstanceExerciseTests
{
    [Fact]
    public void Library_InstancesAreBuilt_EveryNativeCollectionKindIsEdited_AndReplayAgrees()
    {
        var result = Fixtures.Exercise(Fixtures.Library);

        Assert.Equal(ExerciseStatus.PASS, result.Construction);
        Assert.Equal(ExerciseStatus.PASS, result.EditReplay);
        Assert.Equal(5, result.ClassesTotal);
        Assert.Equal(3, result.ClassesConcrete);      // Library, Book, Member
        Assert.Equal(3, result.ClassesConstructed);
        Assert.Equal(0, result.ClassesFailed);
        Assert.True(result.InstancesCreated >= 3);

        Assert.True(result.FeaturesExercised > 0);
        Assert.Equal(result.FeaturesExercised, result.FeaturesPassed);
        Assert.Equal(0, result.FeaturesFailed);
        Assert.True(result.ReplayEqual);
        Assert.True(result.CommitCheckoutEqual);
        Assert.True(result.OperationsApplied > 100);
        Assert.Equal(3, result.LifecycleChecks);

        // The bag is unsupported, the derived feature is not applicable, the container end is written via its opposite.
        Assert.Equal(1, result.FeatureReasons["BAG"]);
        Assert.Equal(1, result.FeaturesUnsupported);
        Assert.Equal(1, result.FeatureReasons["DERIVED_OR_VOLATILE"]);
        Assert.Equal(1, result.FeatureReasons["CONTAINER_END_WRITTEN_VIA_OPPOSITE"]);
    }

    [Fact]
    public void TheCoreDoesNotEnforceTheMetamodel_AndTheExerciseMeasuresIt()
    {
        var result = Fixtures.Exercise(Fixtures.Library);

        // Book.keywords is ordered + unique: the native List takes the duplicate.
        Assert.True(result.OrderedSetDuplicatesProbed >= 1);
        Assert.Equal(result.OrderedSetDuplicatesProbed, result.OrderedSetDuplicatesAccepted);

        // Named.name is required: unsetting it is accepted. Named and Lendable are abstract: creating one is accepted.
        Assert.True(result.RequiredUnsetAccepted >= 3);
        Assert.Equal(2, result.AbstractInstantiationsAccepted);

        // What the service does validate: edits of a deleted element, second removal of a list item.
        Assert.True(result.InvalidOperationsRejected >= 3);
    }

    [Fact]
    public void TheExercise_IsDeterministicForASeed_AndTheSeedChangesTheValues()
    {
        var first = Fixtures.Exercise(Fixtures.Library, seed: 42);
        var again = Fixtures.Exercise(Fixtures.Library, seed: 42);
        var other = Fixtures.Exercise(Fixtures.Library, seed: 7);

        Assert.Equal(first.StateDigest, again.StateDigest);
        Assert.Equal(first.OperationsApplied, again.OperationsApplied);
        Assert.NotEqual(first.StateDigest, other.StateDigest);
        Assert.Equal(ExerciseStatus.PASS, other.EditReplay);
    }

    [Fact]
    public void AllFourCollectionKinds_SetListOrderedSetAreExercised_BagIsUnsupported()
    {
        var result = Fixtures.Exercise(Fixtures.Package($"""
            <eClassifiers xsi:type="ecore:EClass" name="A">
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="orderedSet" upperBound="-1" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="list" unique="false" upperBound="-1" eType="{Fixtures.EString}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="set" ordered="false" upperBound="-1" eType="{Fixtures.EInt}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="bag" ordered="false" unique="false" upperBound="-1" eType="{Fixtures.EInt}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="single" eType="{Fixtures.EInt}"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="bounded" unique="false" upperBound="2" eType="{Fixtures.EString}"/>
            </eClassifiers>
            """));

        Assert.Equal(ExerciseStatus.PASS, result.Construction);
        Assert.Equal(ExerciseStatus.PASS, result.EditReplay);
        Assert.Equal(5, result.FeaturesExercised);
        Assert.Equal(5, result.FeaturesPassed);
        Assert.Equal(1, result.FeaturesUnsupported);
        Assert.Equal(1, result.FeatureReasons["BAG"]);
        Assert.Equal(1, result.OrderedSetDuplicatesProbed);
        Assert.Equal(1, result.OrderedSetDuplicatesAccepted);
        Assert.Equal(1, result.UpperBoundExceededAccepted); // 'bounded' holds three items at one point
    }

    [Fact]
    public void AbstractOnlyMetamodel_IsNotApplicable_NotAPass()
    {
        var result = Fixtures.Exercise(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="A" abstract="true"/>
            <eClassifiers xsi:type="ecore:EClass" name="I" interface="true" abstract="true"/>
            """));

        Assert.Equal(ExerciseStatus.NOT_APPLICABLE, result.Construction);
        Assert.Equal(ExerciseStatus.NOT_APPLICABLE, result.EditReplay);
        Assert.Equal(0, result.ClassesConcrete);
        Assert.Equal(2, result.AbstractInstantiationsAccepted);
    }

    [Fact]
    public void MandatoryRecursiveContainment_IsNotFeasible_WhileABoundedRecursionIs()
    {
        var result = Fixtures.Exercise(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="Endless">
              <eStructuralFeatures xsi:type="ecore:EReference" name="next" lowerBound="1" eType="#//Endless" containment="true"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="Expr" abstract="true"/>
            <eClassifiers xsi:type="ecore:EClass" name="Add" eSuperTypes="#//Expr">
              <eStructuralFeatures xsi:type="ecore:EReference" name="operands" lowerBound="2" upperBound="2" eType="#//Expr" containment="true"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="Literal" eSuperTypes="#//Expr"/>
            """));

        Assert.Equal(ExerciseStatus.PARTIAL, result.Construction);
        Assert.Equal(3, result.ClassesConcrete);
        Assert.Equal(2, result.ClassesConstructed);            // Add (with two Literals) and Literal
        Assert.Equal(1, result.ClassesNotFeasible);
        Assert.Equal(1, result.ClassReasons["MANDATORY_RECURSIVE_CONTAINMENT"]);
        Assert.Equal(0, result.ClassesBuilderGaveUp);
        Assert.Equal(ExerciseStatus.PASS, result.EditReplay);
    }

    [Fact]
    public void ATreeWhoseEveryNodeNeedsAParent_HasNoFiniteInstance()
    {
        var result = Fixtures.Exercise(Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="Tree">
              <eStructuralFeatures xsi:type="ecore:EReference" name="children" upperBound="-1" eType="#//Tree" containment="true" eOpposite="#//Tree/parent"/>
              <eStructuralFeatures xsi:type="ecore:EReference" name="parent" lowerBound="1" eType="#//Tree" eOpposite="#//Tree/children"/>
            </eClassifiers>
            """));

        Assert.Equal(ExerciseStatus.NOT_FEASIBLE, result.Construction);
        Assert.Equal(1, result.ClassReasons["MANDATORY_CONTAINER_CHAIN_UNBOUNDED"]);
        Assert.Equal(ExerciseStatus.NOT_ATTEMPTED, result.EditReplay);
    }

    [Fact]
    public void UnavailableExternalTypes_MakeAClassNotFeasible_AndOptionalFeaturesAreSkippedWithTheReason()
    {
        var result = Fixtures.Exercise(Fixtures.Package($"""
            <eClassifiers xsi:type="ecore:EClass" name="NeedsExternal">
              <eStructuralFeatures xsi:type="ecore:EReference" name="owner" lowerBound="1" eType="ecore:EClass http://www.eclipse.org/uml2/5.0.0/UML#//Class"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="MayUseExternal">
              <eStructuralFeatures xsi:type="ecore:EReference" name="maybe" eType="ecore:EClass http://www.eclipse.org/uml2/5.0.0/UML#//Class"/>
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="label" eType="{Fixtures.EString}"/>
            </eClassifiers>
            <eClassifiers xsi:type="ecore:EClass" name="ExtendsExternal" eSuperTypes="http://www.eclipse.org/uml2/5.0.0/UML#//Class"/>
            """));

        Assert.Equal(ExerciseStatus.PARTIAL, result.Construction);
        Assert.Equal(1, result.ClassesConstructed);
        Assert.Equal(2, result.ClassesNotFeasible);
        Assert.Equal(1, result.ClassReasons["UNAVAILABLE_EXTERNAL_TYPE"]);
        Assert.Equal(1, result.ClassReasons["UNRESOLVED_SUPERTYPE"]);
        Assert.Equal(1, result.FeatureReasons["UNAVAILABLE_EXTERNAL_TYPE"]);
        Assert.Equal(1, result.FeaturesNotFeasible);
        Assert.Equal(1, result.FeaturesPassed);
        Assert.Equal(ExerciseStatus.PASS, result.EditReplay);
    }

    [Fact]
    public void RequiredBagFeature_MakesTheClassUnsupported_NotInfeasible()
    {
        var result = Fixtures.Exercise(Fixtures.Package($"""
            <eClassifiers xsi:type="ecore:EClass" name="A">
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="samples" ordered="false" unique="false" lowerBound="1" upperBound="-1" eType="{Fixtures.EInt}"/>
            </eClassifiers>
            """));

        Assert.Equal(ExerciseStatus.UNSUPPORTED, result.Construction);
        Assert.Equal(1, result.ClassesUnsupported);
        Assert.Equal(0, result.ClassesNotFeasible);
        Assert.Equal(1, result.ClassReasons["REQUIRED_BAG_FEATURE"]);
    }

    [Fact]
    public void ContainmentAndOpposites_AreWrittenAsTwoIndependentOperations_AndValidatedByTheHost()
    {
        var (resource, set) = Fixtures.Load(Fixtures.Library);
        var (service, factory) = Fixtures.Import(resource);
        var result = new InstanceExerciser(service, "import", resource, set, factory, 42, CancellationToken.None).Run();
        Assert.Equal(ExerciseStatus.PASS, result.Construction);

        // Find a constructed Book and check both ends of the containment pair in the native model.
        var model = service.GetModel(ModelService.PublicWorkspaceId);
        var bookType = Fixtures.Classifier(resource, "Book").Path;
        var libraryType = Fixtures.Classifier(resource, "Library").Path;
        var book = model.Elements.First(e => e.TypeId == bookType && e.GetProperty("library")?.SingleValue is not null);
        var owner = model.GetElement(book.GetProperty("library")!.SingleValue!.Content)!;
        Assert.Equal(libraryType, owner.TypeId);
        Assert.Contains(owner.GetProperty("books")!.ListItems, i => i.Value.Content == book.Id);

        // The required attribute and the required reference were filled by the builder.
        Assert.NotNull(book.GetProperty("name")!.SingleValue);
        Assert.InRange(book.GetProperty("authors")!.ListItems.Count, 1, 3);

        // The core itself would have accepted the book without its owner: nothing here is enforced natively.
        Assert.Equal(Outcome.UNSUPPORTED, EcoreProfile.Get("reference.opposite").Enforcement);
    }

    [Fact]
    public void ReferencesIntoAnotherCorpusFile_AreUsableAsTypes()
    {
        var shared = Fixtures.Package("""
            <eClassifiers xsi:type="ecore:EClass" name="Point">
              <eStructuralFeatures xsi:type="ecore:EAttribute" name="x" lowerBound="1" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EInt"/>
            </eClassifiers>
            """, "shared");
        var result = Fixtures.Exercise(
            Fixtures.Package("""
                <eClassifiers xsi:type="ecore:EClass" name="Shape" eSuperTypes="../shared/types.ecore#//Point">
                  <eStructuralFeatures xsi:type="ecore:EReference" name="origin" lowerBound="1" containment="true" eType="ecore:EClass ../shared/types.ecore#//Point"/>
                </eClassifiers>
                """),
            42,
            ("repo/data/shared/types.ecore", shared));

        Assert.Equal(ExerciseStatus.PASS, result.Construction);
        Assert.Equal(1, result.ClassesConstructed);
        Assert.Equal(2, result.FeaturesExercised); // inherited 'x' and own 'origin'
        Assert.Equal(2, result.FeaturesPassed);
        Assert.Equal(ExerciseStatus.PASS, result.EditReplay);
    }

    [Fact]
    public void ACancelledRun_IsATimeout_NotAResult()
    {
        var (resource, set) = Fixtures.Load(Fixtures.Library);
        var (service, factory) = Fixtures.Import(resource);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = new InstanceExerciser(service, "import", resource, set, factory, 42, cancelled.Token).Run();

        Assert.Equal(ExerciseStatus.TIMEOUT, result.Construction);
        Assert.Equal(ExerciseStatus.NOT_ATTEMPTED, result.EditReplay);
        Assert.Equal(0, result.ClassesConstructed);
    }
}

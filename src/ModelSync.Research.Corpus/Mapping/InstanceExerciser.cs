using System.Globalization;
using ModelSync.Core;
using ModelSync.Research.Corpus.Ecore;

namespace ModelSync.Research.Corpus.Mapping;

/// <summary>
/// Outcome of the instance-level stages. The values are kept apart on purpose:
/// a metamodel for which no instance <i>can</i> exist (<see cref="NOT_FEASIBLE"/>),
/// one that needs a native mechanism the core lacks (<see cref="UNSUPPORTED"/>),
/// one that was never tried (<see cref="NOT_ATTEMPTED"/>) and one where the core
/// misbehaved (<see cref="FAILED"/>) are four different findings.
/// </summary>
public enum ExerciseStatus
{
    NOT_ATTEMPTED,
    NOT_APPLICABLE,
    NOT_FEASIBLE,
    UNSUPPORTED,
    TIMEOUT,

    /// <summary>A native operation was rejected or produced a state other than the expected one, or a replay diverged.</summary>
    FAILED,

    /// <summary>Some classes passed and some did not; the counts say which.</summary>
    PARTIAL,
    PASS
}

/// <summary>Counts and statuses of the instance construction and edit/replay stages of one document.</summary>
public sealed class ExerciseResult
{
    public ExerciseStatus Construction { get; set; } = ExerciseStatus.NOT_ATTEMPTED;
    public string ConstructionDetail { get; set; } = string.Empty;
    public ExerciseStatus EditReplay { get; set; } = ExerciseStatus.NOT_ATTEMPTED;
    public string EditReplayDetail { get; set; } = string.Empty;

    public int ClassesTotal { get; set; }
    public int ClassesConcrete { get; set; }
    public int ClassesConstructed { get; set; }
    public int ClassesNotFeasible { get; set; }

    /// <summary>
    /// The part of <see cref="ClassesNotFeasible"/> where the deterministic builder gave up
    /// (reason codes <c>BUILDER_*</c>) without a proof that no instance exists.
    /// </summary>
    public int ClassesBuilderGaveUp { get; set; }
    public int ClassesUnsupported { get; set; }
    public int ClassesFailed { get; set; }
    public int ClassesNotAttempted { get; set; }

    /// <summary>Why classes were not constructed, by reason code.</summary>
    public SortedDictionary<string, int> ClassReasons { get; } = new(StringComparer.Ordinal);

    public int InstancesCreated { get; set; }
    public int FeaturesExercised { get; set; }
    public int FeaturesPassed { get; set; }
    public int FeaturesFailed { get; set; }
    public int FeaturesNotFeasible { get; set; }
    public int FeaturesUnsupported { get; set; }
    public int FeaturesSkipped { get; set; }

    /// <summary>Why features were not exercised, by reason code.</summary>
    public SortedDictionary<string, int> FeatureReasons { get; } = new(StringComparer.Ordinal);

    public long OperationsApplied { get; set; }
    public int LifecycleChecks { get; set; }
    public double ConstructionMs { get; set; }
    public double EditReplayMs { get; set; }

    // Measured evidence that the core does not enforce what the metamodel declares.
    public int OrderedSetDuplicatesAccepted { get; set; }
    public int OrderedSetDuplicatesProbed { get; set; }
    public int UpperBoundExceededAccepted { get; set; }
    public int RequiredUnsetAccepted { get; set; }
    public int AbstractInstantiationsAccepted { get; set; }
    public int InvalidOperationsRejected { get; set; }

    public bool? ReplayEqual { get; set; }
    public bool? CommitCheckoutEqual { get; set; }
    public string? StateDigest { get; set; }

    internal void ClassReason(string code)
    {
        ClassReasons[code] = ClassReasons.GetValueOrDefault(code) + 1;
        if (code.StartsWith("BUILDER_", StringComparison.Ordinal))
        {
            ClassesBuilderGaveUp++;
        }
    }

    internal void FeatureReason(string code) => FeatureReasons[code] = FeatureReasons.GetValueOrDefault(code) + 1;
}

/// <summary>
/// Layer (b): what the features of an imported metamodel mean at runtime on
/// the native core. For every concrete class it builds a small instance that
/// satisfies the metamodel's lower bounds, types, containment and opposites
/// (checked by a host-side validator, because the core validates none of
/// these), then edits every changeable feature through native operations —
/// set/unset, set add/remove, list insert, move (a re-executed insert) and
/// remove, references with their opposite end, element delete and resurrect —
/// comparing the model with the expected state after every step. Finally the
/// workspace history is replayed into a fresh <see cref="ModelState"/> and the
/// workspace is committed and checked out again; all three states must agree.
///
/// Everything goes through <see cref="ModelService.Apply"/>, i.e. the same
/// validation a user operation gets. The exercise is deterministic for a
/// given seed. It shows that representative instances can be built and edited;
/// it is not a proof for all instances of a metamodel.
/// </summary>
public sealed class InstanceExerciser
{
    private const int MaxLowerBound = 16;
    private const int MaxInstancesPerAttempt = 400;
    private const long MaxOperations = 2_000_000;
    private const int MaxUniverse = 20_000;
    private const int Infinite = int.MaxValue;

    private readonly ModelService _service;
    private readonly string _workspace;
    private readonly EcoreResource _resource;
    private readonly EcoreResourceSet _resources;
    private readonly OperationFactory _ops;
    private readonly CancellationToken _cancellation;
    private readonly int _seed;
    private readonly ExerciseResult _result = new();

    private readonly Dictionary<EcoreObject, ClassInfo> _classes = new();
    private readonly Dictionary<EcoreObject, FeatureInfo> _features = new();
    private readonly Dictionary<EcoreObject, List<ClassInfo>> _subtypes = new();
    private readonly Dictionary<string, ClassInfo> _instanceClass = new(StringComparer.Ordinal);
    private List<ClassInfo> _primaryConcrete = new();
    private long _counter;
    private long _operations;
    private Attempt? _attempt;

    public InstanceExerciser(
        ModelService service, string workspace, EcoreResource resource, EcoreResourceSet resources,
        OperationFactory ops, int seed, CancellationToken cancellation)
    {
        _service = service;
        _workspace = workspace;
        _resource = resource;
        _resources = resources;
        _ops = ops;
        _seed = seed;
        _cancellation = cancellation;
    }

    private sealed class ClassInfo
    {
        public required EcoreObject Class { get; init; }
        public required string TypeId { get; init; }
        public bool Concrete { get; init; }
        public bool Primary { get; init; }
        public List<FeatureInfo> Features { get; } = new();
        public HashSet<EcoreObject> SuperTypes { get; } = new();

        /// <summary>A reason that rules the class out before any search (code, unsupported?).</summary>
        public (string Code, bool Unsupported)? StaticProblem { get; set; }

        public int Depth { get; set; } = Infinite;
        public int ContainerDepth { get; set; } = Infinite;
        public bool Alive { get; set; }
        public string? RemovedReason { get; set; }
    }

    private sealed class FeatureInfo
    {
        public required EcoreObject Feature { get; init; }
        public required string Name { get; init; }
        public bool IsReference { get; init; }
        public bool Containment { get; init; }
        public int Lower { get; init; }
        public int Upper { get; init; }
        public CollectionSemantics Semantics { get; init; }
        public PropertyCardinality? Kind { get; init; }
        public required ValueTypeInfo Type { get; init; }
        public bool Storable { get; init; }
        public bool Changeable { get; init; }
        public FeatureInfo? Opposite { get; set; }
        public List<ClassInfo> Candidates { get; set; } = new();
        public bool IsContainerEnd => Opposite is { Containment: true };
        public bool Required => Lower >= 1 && Storable;
        public bool Unique => Semantics is CollectionSemantics.Set or CollectionSemantics.OrderedSet;
    }

    /// <summary>The instances of one top-level construction; self-contained so a failed attempt can be discarded.</summary>
    private sealed class Attempt
    {
        public List<(string Id, ClassInfo Class)> Instances { get; } = new();
        public Queue<(string Id, FeatureInfo Feature)> Deferred { get; } = new();
        public Dictionary<string, string> Owner { get; } = new(StringComparer.Ordinal);
    }

    private sealed class NotFeasibleException : Exception
    {
        public NotFeasibleException(string code) : base(code) => Code = code;
        public string Code { get; }
    }

    private sealed class BudgetException : Exception
    {
    }

    /// <summary>
    /// Runs both stages. Never throws for a metamodel problem. When the
    /// cancellation token fires, the stage that was running is reported as
    /// TIMEOUT and whatever was measured until then is kept.
    /// </summary>
    public ExerciseResult Run()
    {
        var roots = new List<(string Id, ClassInfo Class)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            RunConstruction(roots);
        }
        catch (OperationCanceledException)
        {
            _result.Construction = ExerciseStatus.TIMEOUT;
            _result.ConstructionDetail = "per-file time budget exhausted during instance construction";
            _result.ConstructionMs = Math.Round(clock.Elapsed.TotalMilliseconds, 3);
            _result.OperationsApplied = _operations;
            return _result;
        }

        _result.ConstructionMs = Math.Round(clock.Elapsed.TotalMilliseconds, 3);
        _result.OperationsApplied = _operations;
        if (roots.Count == 0)
        {
            if (_result.EditReplay == ExerciseStatus.NOT_ATTEMPTED)
            {
                _result.EditReplayDetail = "no instance was constructed";
            }

            return _result;
        }

        clock.Restart();
        try
        {
            try
            {
                foreach (var (id, info) in roots)
                {
                    EditInstance(id, info);
                }
            }
            catch (BudgetException)
            {
                _result.EditReplayDetail = "operation budget exhausted; remaining features not attempted";
            }

            VerifyReplay();
            _result.EditReplay = _result.FeaturesFailed > 0 || _result.ReplayEqual != true || _result.CommitCheckoutEqual != true
                ? ExerciseStatus.FAILED
                : ExerciseStatus.PASS;
        }
        catch (OperationCanceledException)
        {
            _result.EditReplay = ExerciseStatus.TIMEOUT;
            _result.EditReplayDetail = "per-file time budget exhausted during native edit/replay";
        }

        _result.EditReplayMs = Math.Round(clock.Elapsed.TotalMilliseconds, 3);
        _result.OperationsApplied = _operations;
        return _result;
    }

    private void RunConstruction(List<(string Id, ClassInfo Class)> roots)
    {
        try
        {
            BuildUniverse();
            _result.ClassesTotal = _classes.Values.Count(c => c.Primary);
            _result.ClassesConcrete = _primaryConcrete.Count;
            if (_primaryConcrete.Count == 0)
            {
                _result.Construction = ExerciseStatus.NOT_APPLICABLE;
                _result.ConstructionDetail = _result.ClassesTotal == 0 ? "no EClass" : "no concrete EClass";
                _result.EditReplay = ExerciseStatus.NOT_APPLICABLE;
                _result.EditReplayDetail = _result.ConstructionDetail;
                ProbeAbstractClasses();
                return;
            }

            AnalyzeFeasibility();
            ConstructAll(roots);
            ProbeAbstractClasses();
        }
        catch (BudgetException)
        {
            _result.ConstructionDetail = "operation budget exhausted";
        }

        SummarizeConstruction();
    }

    // ------------------------------------------------------------------ universe

    private void BuildUniverse()
    {
        var queue = new Queue<ClassInfo>();
        foreach (var eClass in _resource.AllObjects.Where(o => o.Class.Name == "EClass" && !InsideAnnotation(o)))
        {
            queue.Enqueue(GetClass(eClass));
        }

        // Discover classes reachable through feature types (possibly in other corpus files).
        while (queue.Count > 0)
        {
            _cancellation.ThrowIfCancellationRequested();
            var info = queue.Dequeue();
            foreach (var feature in info.Features)
            {
                if (feature.Type.Class == ValueTypeClass.Class && !_classes.ContainsKey(feature.Type.Classifier!) && _classes.Count < MaxUniverse)
                {
                    queue.Enqueue(GetClass(feature.Type.Classifier!));
                }
            }
        }

        // Every known class — of this document or reached in another corpus file — is a subtype of itself and of its supertypes.
        foreach (var info in _classes.Values)
        {
            Subtypes(info.Class).Add(info);
            foreach (var super in info.SuperTypes)
            {
                Subtypes(super).Add(info);
            }
        }

        _primaryConcrete = _classes.Values.Where(c => c is { Primary: true, Concrete: true }).OrderBy(c => c.TypeId, StringComparer.Ordinal).ToList();

        foreach (var feature in _features.Values)
        {
            if (feature.IsReference && feature.Feature.ReferencesOf("eOpposite").LastOrDefault()?.Target is { } opposite)
            {
                feature.Opposite = _features.GetValueOrDefault(opposite);
            }

            if (!feature.IsReference)
            {
                continue;
            }

            if (feature.Type.Class == ValueTypeClass.Class)
            {
                feature.Candidates = Subtypes(feature.Type.Classifier!).Where(c => c.Concrete)
                    .OrderBy(c => c.TypeId, StringComparer.Ordinal).ToList();
            }
            else if (feature.Type is { Class: ValueTypeClass.EcoreMetaClass, Classifier.Name: "EObject" })
            {
                feature.Candidates = _primaryConcrete;
            }
        }
    }

    private static bool InsideAnnotation(EcoreObject obj)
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

    private List<ClassInfo> Subtypes(EcoreObject eClass)
    {
        if (!_subtypes.TryGetValue(eClass, out var list))
        {
            list = new List<ClassInfo>();
            _subtypes[eClass] = list;
        }

        return list;
    }

    private ClassInfo GetClass(EcoreObject eClass)
    {
        if (_classes.TryGetValue(eClass, out var existing))
        {
            return existing;
        }

        var closure = EcoreSemantics.Closure(eClass, _resources, _cancellation);
        var info = new ClassInfo
        {
            Class = eClass,
            TypeId = MetamodelImporter.ElementId(eClass, _resource),
            Concrete = !eClass.GetBool("abstract") && !eClass.GetBool("interface"),
            Primary = eClass.Resource == _resource
        };
        _classes[eClass] = info;
        info.SuperTypes.UnionWith(closure.AllSuperTypes);

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feature in closure.AllFeatures)
        {
            var featureInfo = GetFeature(feature);
            info.Features.Add(featureInfo);
            if (string.IsNullOrWhiteSpace(featureInfo.Name))
            {
                info.StaticProblem ??= ("UNNAMED_FEATURE", false);
            }
            else if (!names.Add(featureInfo.Name))
            {
                info.StaticProblem ??= ("DUPLICATE_FEATURE_NAME", false);
            }
        }

        if (closure.HasUnresolvedSuperType)
        {
            info.StaticProblem ??= ("UNRESOLVED_SUPERTYPE", false);
        }

        if (closure.HasCycle)
        {
            info.StaticProblem ??= ("INHERITANCE_CYCLE", false);
        }

        return info;
    }

    private FeatureInfo GetFeature(EcoreObject feature)
    {
        if (_features.TryGetValue(feature, out var existing))
        {
            return existing;
        }

        if (!feature.Resource.IsResolved)
        {
            _resources.Resolve(feature.Resource, _cancellation);
        }

        var semantics = EcoreSemantics.Classify(feature);
        var isReference = feature.Class.Name == "EReference";
        var info = new FeatureInfo
        {
            Feature = feature,
            Name = feature.Name ?? string.Empty,
            IsReference = isReference,
            Containment = isReference && feature.GetBool("containment"),
            Lower = feature.GetInt("lowerBound"),
            Upper = feature.GetInt("upperBound"),
            Semantics = semantics,
            Kind = EcoreSemantics.NativeKind(semantics),
            Type = EcoreSemantics.ValueType(feature),
            Storable = !feature.GetBool("derived") && !feature.GetBool("volatile"),
            Changeable = feature.GetBool("changeable")
        };
        _features[feature] = info;
        return info;
    }

    // ------------------------------------------------------------------ feasibility

    /// <summary>
    /// Decides which classes have a finite conforming instance. First the
    /// least fixed point over mandatory containment (a class whose required
    /// children can never bottom out has no finite instance); then classes whose
    /// required non-containment references have no constructible target are
    /// removed, and the first step is repeated until nothing changes.
    /// </summary>
    private void AnalyzeFeasibility()
    {
        foreach (var info in _classes.Values)
        {
            info.Alive = info.Concrete;
            if (info.StaticProblem is null)
            {
                info.StaticProblem = StaticProblem(info);
            }

            if (info.StaticProblem is not null)
            {
                info.Alive = false;
            }
        }

        var changed = true;
        while (changed)
        {
            _cancellation.ThrowIfCancellationRequested();
            ComputeDepths();
            changed = false;
            foreach (var info in _classes.Values.Where(c => c.Alive))
            {
                if (info.Depth == Infinite)
                {
                    info.Alive = false;
                    info.RemovedReason = "MANDATORY_RECURSIVE_CONTAINMENT";
                    changed = true;
                    continue;
                }

                if (info.ContainerDepth == Infinite)
                {
                    info.Alive = false;
                    info.RemovedReason = "MANDATORY_CONTAINER_CHAIN_UNBOUNDED";
                    changed = true;
                    continue;
                }

                foreach (var feature in info.Features.Where(f => f is { Required: true, IsReference: true, Containment: false }))
                {
                    if (!feature.Candidates.Any(c => c.Alive))
                    {
                        info.Alive = false;
                        info.RemovedReason = "NO_CONSTRUCTIBLE_REFERENCE_TARGET";
                        changed = true;
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Two least fixed points over the classes still considered constructible:
    /// <c>Depth</c> — how deep mandatory containment must nest before it bottoms
    /// out; <c>ContainerDepth</c> — how many owners a mandatory container
    /// reference demands before one needs no owner itself. Either being infinite
    /// means no finite conforming instance exists (e.g. a Tree whose every node
    /// requires a parent).
    /// </summary>
    private void ComputeDepths()
    {
        foreach (var info in _classes.Values)
        {
            info.Depth = Infinite;
            info.ContainerDepth = Infinite;
        }

        var containerChanged = true;
        while (containerChanged)
        {
            containerChanged = false;
            foreach (var info in _classes.Values.Where(c => c.Alive))
            {
                var depth = 0;
                foreach (var feature in info.Features.Where(f => f is { Required: true, IsContainerEnd: true }))
                {
                    var best = Infinite;
                    foreach (var candidate in feature.Candidates)
                    {
                        if (candidate.Alive && candidate.ContainerDepth < best)
                        {
                            best = candidate.ContainerDepth;
                        }
                    }

                    depth = best == Infinite ? Infinite : Math.Max(depth, best + 1);
                    if (depth == Infinite)
                    {
                        break;
                    }
                }

                if (depth < info.ContainerDepth)
                {
                    info.ContainerDepth = depth;
                    containerChanged = true;
                }
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var info in _classes.Values.Where(c => c.Alive))
            {
                var depth = 1;
                foreach (var feature in info.Features.Where(f => f is { Required: true, Containment: true }))
                {
                    var best = Infinite;
                    foreach (var candidate in feature.Candidates)
                    {
                        if (candidate.Alive && candidate.Depth < best)
                        {
                            best = candidate.Depth;
                        }
                    }

                    depth = best == Infinite ? Infinite : Math.Max(depth, best + 1);
                    if (depth == Infinite)
                    {
                        break;
                    }
                }

                if (depth < info.Depth)
                {
                    info.Depth = depth;
                    changed = true;
                }
            }
        }
    }

    private static (string Code, bool Unsupported)? StaticProblem(ClassInfo info)
    {
        var containerEnds = 0;
        foreach (var feature in info.Features.Where(f => f.Required))
        {
            switch (feature.Semantics)
            {
                case CollectionSemantics.Bag:
                    return ("REQUIRED_BAG_FEATURE", true);
                case CollectionSemantics.Unspecified:
                    return ("REQUIRED_UNSPECIFIED_MULTIPLICITY", true);
                case CollectionSemantics.Invalid or CollectionSemantics.Prohibited:
                    return ("UNSATISFIABLE_BOUNDS", false);
            }

            if (feature.Lower > MaxLowerBound)
            {
                return ("LOWER_BOUND_ABOVE_EXERCISE_LIMIT", false);
            }

            switch (feature.Type.Class)
            {
                case ValueTypeClass.Unresolved:
                    return ("UNAVAILABLE_EXTERNAL_TYPE", false);
                case ValueTypeClass.None or ValueTypeClass.KindMismatch:
                    return ("INVALID_FEATURE_TYPE", false);
                case ValueTypeClass.UnsupportedDataType:
                    return ("REQUIRED_UNSUPPORTED_DATATYPE", true);
                case ValueTypeClass.ErasedGeneric:
                    return ("REQUIRED_ERASED_GENERIC_TYPE", true);
                case ValueTypeClass.EcoreMetaClass when feature.Type.Classifier?.Name != "EObject":
                    return ("REQUIRED_ECORE_METACLASS_TARGET", false);
                case ValueTypeClass.Enum when DistinctValues(feature) < (feature.Unique ? feature.Lower : 1):
                    return ("ENUM_WITHOUT_ENOUGH_LITERALS", false);
            }

            if (!feature.IsReference && feature.Unique && feature.Type.NativeKind == ValueKind.Boolean && feature.Lower > 2)
            {
                return ("UNSATISFIABLE_UNIQUE_BOOLEAN", false);
            }

            if (feature.IsReference && feature.Candidates.Count == 0)
            {
                return ("NO_CONCRETE_TARGET_CLASS", false);
            }

            if (feature.IsContainerEnd && ++containerEnds > 1)
            {
                return ("TWO_MANDATORY_CONTAINERS", false);
            }

            if (feature.Opposite is { } opposite && opposite.Opposite != feature)
            {
                // The pair cannot be written consistently when the opposite does not point back.
                return ("NON_RECIPROCAL_OPPOSITE", false);
            }
        }

        return null;
    }

    private static int DistinctValues(FeatureInfo feature) =>
        feature.Type.Class == ValueTypeClass.Enum ? feature.Type.Classifier!.Children("eLiterals").Count(l => l.Name is not null) : int.MaxValue;

    // ------------------------------------------------------------------ construction

    private void ConstructAll(List<(string Id, ClassInfo Class)> roots)
    {
        foreach (var info in _primaryConcrete)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (!info.Alive)
            {
                var (code, unsupported) = info.StaticProblem ?? (info.RemovedReason ?? "NOT_FEASIBLE", false);
                _result.ClassReason(code);
                if (unsupported)
                {
                    _result.ClassesUnsupported++;
                }
                else
                {
                    _result.ClassesNotFeasible++;
                }

                continue;
            }

            _attempt = new Attempt();
            try
            {
                var id = Build(info, null);
                ResolveDeferred();
                var violation = FirstViolation(_attempt);
                if (violation is not null)
                {
                    Discard(_attempt);
                    _result.ClassesNotFeasible++;
                    _result.ClassReason("BUILDER_NONCONFORMING:" + violation);
                    continue;
                }

                _result.ClassesConstructed++;
                _result.InstancesCreated += _attempt.Instances.Count;
                roots.Add((id, info));
            }
            catch (NotFeasibleException ex)
            {
                Discard(_attempt);
                _result.ClassesNotFeasible++;
                _result.ClassReason(ex.Code);
            }
            catch (InvalidOperationException ex)
            {
                // The core rejected an operation the builder considered valid.
                _result.ClassesFailed++;
                _result.ClassReason("NATIVE_OPERATION_REJECTED");
                _result.ConstructionDetail = Clip(ex.Message);
            }
        }

        _attempt = null;
    }

    private void SummarizeConstruction()
    {
        _result.ClassesNotAttempted = _result.ClassesConcrete - _result.ClassesConstructed - _result.ClassesNotFeasible
                                      - _result.ClassesUnsupported - _result.ClassesFailed;
        _result.OperationsApplied = _operations;
        if (_result.ClassesFailed > 0)
        {
            _result.Construction = ExerciseStatus.FAILED;
        }
        else if (_result.ClassesConstructed == _result.ClassesConcrete)
        {
            _result.Construction = ExerciseStatus.PASS;
        }
        else if (_result.ClassesConstructed > 0)
        {
            _result.Construction = ExerciseStatus.PARTIAL;
        }
        else if (_result.ClassesNotAttempted == _result.ClassesConcrete)
        {
            _result.Construction = ExerciseStatus.NOT_ATTEMPTED;
        }
        else
        {
            _result.Construction = _result.ClassesNotFeasible == 0 && _result.ClassesUnsupported > 0
                ? ExerciseStatus.UNSUPPORTED
                : ExerciseStatus.NOT_FEASIBLE;
        }

        if (_result.ConstructionDetail.Length == 0)
        {
            _result.ConstructionDetail =
                $"{_result.ClassesConstructed}/{_result.ClassesConcrete} concrete classes constructed";
        }
    }

    private string Build(ClassInfo info, (FeatureInfo Feature, string Other)? preSatisfied)
    {
        var attempt = _attempt!;
        if (attempt.Instances.Count >= MaxInstancesPerAttempt)
        {
            throw new NotFeasibleException("BUILDER_BUDGET");
        }

        var id = "m1:" + (_counter++).ToString(CultureInfo.InvariantCulture);
        Apply(_ops.Create(id, info.TypeId));
        attempt.Instances.Add((id, info));
        _instanceClass[id] = info;

        foreach (var feature in info.Features.Where(f => f.Required))
        {
            var need = feature.Lower - (preSatisfied is { } pre && pre.Feature == feature ? 1 : 0);
            if (need <= 0)
            {
                continue;
            }

            if (!feature.IsReference)
            {
                for (var i = 0; i < need; i++)
                {
                    AddValue(id, feature, AttributeValue(feature, i) ?? throw new NotFeasibleException("NO_ATTRIBUTE_VALUE"));
                }
            }
            else if (feature.Containment)
            {
                for (var i = 0; i < need; i++)
                {
                    var childClass = Cheapest(feature) ?? throw new NotFeasibleException("NO_CONSTRUCTIBLE_CHILD");
                    var child = Build(childClass, feature.Opposite is null ? null : (feature.Opposite, id));
                    Link(id, feature, child);
                }
            }
            else
            {
                attempt.Deferred.Enqueue((id, feature));
            }
        }

        return id;
    }

    private ClassInfo? Cheapest(FeatureInfo feature)
    {
        ClassInfo? best = null;
        var count = feature.Candidates.Count;
        for (var i = 0; i < count; i++)
        {
            // The seed rotates the starting point so ties are broken differently per seed, deterministically.
            var candidate = feature.Candidates[(i + (_seed & 0x7fffffff)) % count];
            if (candidate.Alive && (best is null || candidate.Depth < best.Depth))
            {
                best = candidate;
            }
        }

        return best;
    }

    private static ClassInfo? ShortestOwnerChain(FeatureInfo feature)
    {
        ClassInfo? best = null;
        foreach (var candidate in feature.Candidates)
        {
            if (candidate.Alive && (best is null || candidate.ContainerDepth < best.ContainerDepth))
            {
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>Satisfies the required non-containment references collected while building, reusing instances of the attempt where the metamodel allows.</summary>
    private void ResolveDeferred()
    {
        var attempt = _attempt!;
        while (attempt.Deferred.Count > 0)
        {
            _cancellation.ThrowIfCancellationRequested();
            var (id, feature) = attempt.Deferred.Dequeue();
            var guard = 0;
            while (Values(id, feature).Count < feature.Lower)
            {
                if (++guard > MaxLowerBound + 1)
                {
                    throw new NotFeasibleException("BUILDER_BUDGET");
                }

                if (feature.IsContainerEnd)
                {
                    if (attempt.Owner.ContainsKey(id))
                    {
                        throw new NotFeasibleException("TWO_MANDATORY_CONTAINERS");
                    }

                    var ownerClass = ShortestOwnerChain(feature) ?? throw new NotFeasibleException("NO_CONSTRUCTIBLE_REFERENCE_TARGET");
                    var owner = Build(ownerClass, (feature.Opposite!, id));
                    Link(owner, feature.Opposite!, id);
                    continue;
                }

                var current = Values(id, feature);
                var target = FindReusable(id, feature, current);
                if (target is null)
                {
                    var targetClass = Cheapest(feature) ?? throw new NotFeasibleException("NO_CONSTRUCTIBLE_REFERENCE_TARGET");
                    target = Build(targetClass, feature.Opposite is null ? null : (feature.Opposite, id));
                }

                Link(id, feature, target);
            }
        }
    }

    /// <summary>Type conformance of an instance to a reference feature: the class is the feature's type or inherits from it.</summary>
    private static bool Conforms(ClassInfo instanceClass, FeatureInfo feature)
    {
        if (feature.Type.Class == ValueTypeClass.EcoreMetaClass)
        {
            return feature.Type.Classifier?.Name == "EObject";
        }

        var type = feature.Type.Classifier;
        return type is not null && (instanceClass.Class == type || instanceClass.SuperTypes.Contains(type));
    }

    private string? FindReusable(string id, FeatureInfo feature, List<PropertyValue> current)
    {
        string? self = null;
        foreach (var (candidateId, candidateClass) in _attempt!.Instances)
        {
            if (!Conforms(candidateClass, feature) || current.Any(v => v.Content == candidateId))
            {
                continue;
            }

            if (feature.Opposite is { } opposite)
            {
                // Only reuse a partner whose opposite end still has room, so no existing pair is broken.
                if (candidateId == id || !opposite.Storable || opposite.Kind is null)
                {
                    continue;
                }

                var taken = Values(candidateId, opposite).Count;
                var room = opposite.Kind == PropertyCardinality.Single ? taken == 0 : opposite.Upper < 0 || taken < opposite.Upper;
                if (!room)
                {
                    continue;
                }
            }

            if (candidateId == id)
            {
                self = candidateId;
                continue;
            }

            return candidateId;
        }

        return self;
    }

    private void Discard(Attempt attempt)
    {
        foreach (var (id, _) in attempt.Instances)
        {
            Apply(_ops.Delete(id));
            _instanceClass.Remove(id);
        }
    }

    /// <summary>The core accepts an element typed by an abstract class; this measures it instead of assuming it.</summary>
    private void ProbeAbstractClasses()
    {
        foreach (var info in _classes.Values.Where(c => c is { Primary: true, Concrete: false }).OrderBy(c => c.TypeId, StringComparer.Ordinal).Take(8))
        {
            var id = "m1:abstract:" + (_counter++).ToString(CultureInfo.InvariantCulture);
            try
            {
                Apply(_ops.Create(id, info.TypeId));
                if (Model.GetElement(id) is not null)
                {
                    _result.AbstractInstantiationsAccepted++;
                }

                Apply(_ops.Delete(id));
            }
            catch (InvalidOperationException)
            {
                _result.InvalidOperationsRejected++;
            }
        }
    }

    // ------------------------------------------------------------------ native access

    private ModelState Model => _service.GetModel(_workspace);

    private void Apply(Operation operation)
    {
        _cancellation.ThrowIfCancellationRequested();
        if (++_operations > MaxOperations)
        {
            throw new BudgetException();
        }

        _service.Apply(_workspace, operation);
    }

    private List<PropertyValue> Values(string id, FeatureInfo feature)
    {
        var property = Model.GetElement(id)?.GetProperty(feature.Name);
        if (property is null)
        {
            return new List<PropertyValue>();
        }

        return feature.Kind switch
        {
            PropertyCardinality.Single => property.SingleValue is { } value ? new List<PropertyValue> { value } : new List<PropertyValue>(),
            PropertyCardinality.List => property.ListItems.Select(i => i.Value).ToList(),
            PropertyCardinality.UnorderedSet => property.SetValues.OrderBy(v => v.MembershipKey, StringComparer.Ordinal).ToList(),
            _ => new List<PropertyValue>()
        };
    }

    private string NewItemId() => "i" + (_counter++).ToString(CultureInfo.InvariantCulture);

    /// <summary>Appends a value to a feature with the native operation its collection kind calls for.</summary>
    private string? AddValue(string id, FeatureInfo feature, PropertyValue value, string? afterItemId = null, bool atTail = true)
    {
        switch (feature.Kind)
        {
            case PropertyCardinality.Single:
                Apply(_ops.Set(id, feature.Name, value));
                return null;
            case PropertyCardinality.UnorderedSet:
                Apply(_ops.Add(id, feature.Name, value));
                return null;
            case PropertyCardinality.List:
            {
                var anchor = atTail ? Model.GetElement(id)?.GetProperty(feature.Name)?.LastAliveItemId() : afterItemId;
                var itemId = NewItemId();
                Apply(_ops.Insert(id, feature.Name, itemId, value, anchor));
                return itemId;
            }

            default:
                throw new NotFeasibleException("NO_NATIVE_COLLECTION_KIND");
        }
    }

    private void RemoveValue(string id, FeatureInfo feature, PropertyValue value)
    {
        switch (feature.Kind)
        {
            case PropertyCardinality.Single:
                Apply(_ops.Unset(id, feature.Name));
                break;
            case PropertyCardinality.UnorderedSet:
                Apply(_ops.Remove(id, feature.Name, value));
                break;
            case PropertyCardinality.List:
            {
                var item = Model.GetElement(id)?.GetProperty(feature.Name)?.ListItems.FirstOrDefault(i => i.Value == value);
                if (item is not null)
                {
                    Apply(_ops.RemoveItem(id, feature.Name, item.ItemId));
                }

                break;
            }
        }
    }

    /// <summary>
    /// Writes a reference and, because the core does not maintain opposites,
    /// the opposite end as a second, independent operation.
    /// </summary>
    private void Link(string source, FeatureInfo feature, string target)
    {
        AddValue(source, feature, PropertyValue.Reference(target));
        if (feature.Containment)
        {
            _attempt?.Owner.TryAdd(target, source);
        }

        if (feature.Opposite is { Storable: true, Kind: not null } opposite)
        {
            AddValue(target, opposite, PropertyValue.Reference(source));
            if (opposite.Containment)
            {
                _attempt?.Owner.TryAdd(source, target);
            }
        }
    }

    private void Unlink(string source, FeatureInfo feature, string target)
    {
        RemoveValue(source, feature, PropertyValue.Reference(target));
        if (feature.Opposite is { Storable: true, Kind: not null } opposite)
        {
            RemoveValue(target, opposite, PropertyValue.Reference(source));
        }
    }

    /// <summary>The n-th deterministic value of an attribute's type, or null when the type has no storable value.</summary>
    private PropertyValue? AttributeValue(FeatureInfo feature, int n)
    {
        var k = n + (_seed & 0xff);
        if (feature.Type.Class == ValueTypeClass.Enum)
        {
            var literals = feature.Type.Classifier!.Children("eLiterals").Where(l => l.Name is not null).ToList();
            return literals.Count == 0 ? null : PropertyValue.String(literals[k % literals.Count].Name!);
        }

        return feature.Type.NativeKind switch
        {
            ValueKind.String => PropertyValue.String((feature.Type.Class == ValueTypeClass.PrimitiveExact ? "s" : "v") + k.ToString(CultureInfo.InvariantCulture)),
            ValueKind.Integer => PropertyValue.Integer(k),
            ValueKind.Double => PropertyValue.Double(k + 0.5),
            ValueKind.Boolean => PropertyValue.Boolean(k % 2 == 0),
            _ => null
        };
    }

    // ------------------------------------------------------------------ host-side conformance

    /// <summary>
    /// Validates the instances of an attempt against the metamodel: bounds,
    /// uniqueness, value kinds, reference target types, single ownership and
    /// opposite symmetry. This is the host's check — the core has none — and it
    /// reads the native state, not the builder's bookkeeping.
    /// </summary>
    private string? FirstViolation(Attempt attempt)
    {
        var owners = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, info) in attempt.Instances)
        {
            var element = Model.GetElement(id);
            if (element is null || element.TypeId != info.TypeId)
            {
                return "ELEMENT_OR_TYPE";
            }

            foreach (var feature in info.Features)
            {
                if (!feature.Storable || feature.Kind is null)
                {
                    continue;
                }

                var values = Values(id, feature);
                if (values.Count < feature.Lower || (feature.Upper >= 0 && values.Count > feature.Upper))
                {
                    return "BOUNDS";
                }

                if (feature.Unique && values.Select(v => v.MembershipKey).Distinct(StringComparer.Ordinal).Count() != values.Count)
                {
                    return "UNIQUENESS";
                }

                foreach (var value in values)
                {
                    if (!feature.IsReference)
                    {
                        if (value.Kind != feature.Type.NativeKind)
                        {
                            return "VALUE_KIND";
                        }

                        continue;
                    }

                    if (value.Kind != ValueKind.Reference || Model.GetElement(value.Content) is null ||
                        !_instanceClass.TryGetValue(value.Content, out var targetClass) || !Conforms(targetClass, feature))
                    {
                        return "REFERENCE_TARGET";
                    }

                    if (feature.Containment && (owners[value.Content] = owners.GetValueOrDefault(value.Content) + 1) > 1)
                    {
                        return "SINGLE_OWNERSHIP";
                    }

                    if (feature.Opposite is { Storable: true, Kind: not null } opposite &&
                        !Values(value.Content, opposite).Any(v => v.Content == id))
                    {
                        return "OPPOSITE";
                    }
                }
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ edits

    private void EditInstance(string id, ClassInfo info)
    {
        Lifecycle(info);
        foreach (var feature in info.Features)
        {
            _cancellation.ThrowIfCancellationRequested();
            var skip = SkipReason(feature);
            if (skip is { } reason)
            {
                _result.FeatureReason(reason.Code);
                switch (reason.Status)
                {
                    case ExerciseStatus.UNSUPPORTED:
                        _result.FeaturesUnsupported++;
                        break;
                    case ExerciseStatus.NOT_FEASIBLE:
                        _result.FeaturesNotFeasible++;
                        break;
                    default:
                        _result.FeaturesSkipped++;
                        break;
                }

                continue;
            }

            _attempt = new Attempt();
            try
            {
                var passed = feature.Kind switch
                {
                    PropertyCardinality.Single => EditSingle(id, feature),
                    PropertyCardinality.UnorderedSet => EditSet(id, feature),
                    _ => EditList(id, feature)
                };
                _result.FeaturesExercised++;
                if (passed)
                {
                    _result.FeaturesPassed++;
                }
                else
                {
                    _result.FeaturesFailed++;
                    _result.FeatureReason("STATE_MISMATCH");
                    if (_result.EditReplayDetail.Length == 0)
                    {
                        _result.EditReplayDetail = $"state mismatch on {feature.Feature.QualifiedName}";
                    }
                }
            }
            catch (NotFeasibleException ex)
            {
                _result.FeaturesNotFeasible++;
                _result.FeatureReason(ex.Code);
            }
            catch (InvalidOperationException ex)
            {
                _result.FeaturesExercised++;
                _result.FeaturesFailed++;
                _result.FeatureReason("NATIVE_OPERATION_REJECTED");
                if (_result.EditReplayDetail.Length == 0)
                {
                    _result.EditReplayDetail = Clip($"{feature.Feature.QualifiedName}: {ex.Message}");
                }
            }
        }

        _attempt = null;
    }

    private static (string Code, ExerciseStatus Status)? SkipReason(FeatureInfo feature)
    {
        if (!feature.Storable)
        {
            return ("DERIVED_OR_VOLATILE", ExerciseStatus.NOT_APPLICABLE);
        }

        if (!feature.Changeable)
        {
            return ("UNCHANGEABLE", ExerciseStatus.NOT_APPLICABLE);
        }

        if (feature.Kind is null)
        {
            return feature.Semantics switch
            {
                CollectionSemantics.Bag => ("BAG", ExerciseStatus.UNSUPPORTED),
                CollectionSemantics.Unspecified => ("UNSPECIFIED_MULTIPLICITY", ExerciseStatus.UNSUPPORTED),
                CollectionSemantics.Prohibited => ("PROHIBITED", ExerciseStatus.UNSUPPORTED),
                _ => ("INVALID_BOUNDS", ExerciseStatus.NOT_FEASIBLE)
            };
        }

        if (feature.IsContainerEnd)
        {
            return ("CONTAINER_END_WRITTEN_VIA_OPPOSITE", ExerciseStatus.NOT_APPLICABLE);
        }

        switch (feature.Type.Class)
        {
            case ValueTypeClass.Unresolved:
                return ("UNAVAILABLE_EXTERNAL_TYPE", ExerciseStatus.NOT_FEASIBLE);
            case ValueTypeClass.None or ValueTypeClass.KindMismatch:
                return ("INVALID_FEATURE_TYPE", ExerciseStatus.NOT_FEASIBLE);
            case ValueTypeClass.UnsupportedDataType:
                return ("UNSUPPORTED_DATATYPE", ExerciseStatus.UNSUPPORTED);
            case ValueTypeClass.ErasedGeneric:
                return ("ERASED_GENERIC_TYPE", ExerciseStatus.UNSUPPORTED);
            case ValueTypeClass.EcoreMetaClass when feature.Type.Classifier?.Name != "EObject":
                return ("ECORE_METACLASS_TARGET", ExerciseStatus.NOT_FEASIBLE);
        }

        if (feature.IsReference && !feature.Candidates.Any(c => c.Alive))
        {
            return ("NO_CONSTRUCTIBLE_TARGET", ExerciseStatus.NOT_FEASIBLE);
        }

        if (feature.Type.Class == ValueTypeClass.Enum && DistinctValues(feature) == 0)
        {
            return ("ENUM_WITHOUT_LITERALS", ExerciseStatus.NOT_FEASIBLE);
        }

        return null;
    }

    /// <summary>A fresh value for an edit: an attribute literal, or a newly built conforming target instance.</summary>
    private PropertyValue NewValue(string owner, FeatureInfo feature, int n)
    {
        if (!feature.IsReference)
        {
            return AttributeValue(feature, n + 100) ?? throw new NotFeasibleException("NO_ATTRIBUTE_VALUE");
        }

        var targetClass = Cheapest(feature) ?? throw new NotFeasibleException("NO_CONSTRUCTIBLE_TARGET");
        var target = Build(targetClass, feature.Opposite is null ? null : (feature.Opposite, owner));
        ResolveDeferred();
        return PropertyValue.Reference(target);
    }

    private void Write(string id, FeatureInfo feature, PropertyValue value)
    {
        if (feature.IsReference)
        {
            Link(id, feature, value.Content);
        }
        else
        {
            AddValue(id, feature, value);
        }
    }

    private void Erase(string id, FeatureInfo feature, PropertyValue value)
    {
        if (feature.IsReference)
        {
            Unlink(id, feature, value.Content);
        }
        else
        {
            RemoveValue(id, feature, value);
        }
    }

    private bool OppositeHolds(string id, FeatureInfo feature, PropertyValue value, bool expected)
    {
        if (!feature.IsReference || feature.Opposite is not { Storable: true, Kind: not null } opposite)
        {
            return true;
        }

        return Values(value.Content, opposite).Any(v => v.Content == id) == expected;
    }

    private bool EditSingle(string id, FeatureInfo feature)
    {
        var original = Values(id, feature).FirstOrDefault();
        var first = NewValue(id, feature, 0);
        var second = NewValue(id, feature, 1);
        var ok = true;

        if (original is not null)
        {
            Erase(id, feature, original);
            ok &= Values(id, feature).Count == 0 && OppositeHolds(id, feature, original, false);
            if (feature.Lower >= 1)
            {
                _result.RequiredUnsetAccepted++;
            }
        }

        Write(id, feature, first);
        ok &= Values(id, feature).SequenceEqual(new[] { first }) && OppositeHolds(id, feature, first, true);

        // Replacing a value: for a reference the host first removes the old pair, then writes the new one.
        if (feature.IsReference)
        {
            Unlink(id, feature, first.Content);
        }

        Write(id, feature, second);
        ok &= Values(id, feature).SequenceEqual(new[] { second }) && OppositeHolds(id, feature, first, false) && OppositeHolds(id, feature, second, true);

        Erase(id, feature, second);
        var property = Model.GetElement(id)?.GetProperty(feature.Name);
        ok &= property is { Cardinality: PropertyCardinality.Single, SingleValue: null } && OppositeHolds(id, feature, second, false);

        if (original is not null)
        {
            Write(id, feature, original);
            ok &= Values(id, feature).SequenceEqual(new[] { original }) && OppositeHolds(id, feature, original, true);
        }

        return ok;
    }

    private bool EditSet(string id, FeatureInfo feature)
    {
        var before = Values(id, feature).Select(v => v.MembershipKey).ToList();
        var first = NewValue(id, feature, 0);
        var second = NewValue(id, feature, 1);
        if (before.Contains(first.MembershipKey) || before.Contains(second.MembershipKey) || first == second)
        {
            // A two-valued type (boolean, small enum) may leave no fresh member to add.
            throw new NotFeasibleException("NO_FRESH_SET_MEMBER");
        }

        var ok = true;
        Write(id, feature, first);
        Write(id, feature, second);
        ok &= SetEquals(id, feature, before.Append(first.MembershipKey).Append(second.MembershipKey));
        NoteUpperBound(feature, before.Count + 2);

        // AddSetItem is idempotent: adding a member again changes nothing.
        AddValue(id, feature, first);
        ok &= SetEquals(id, feature, before.Append(first.MembershipKey).Append(second.MembershipKey));

        Erase(id, feature, first);
        ok &= SetEquals(id, feature, before.Append(second.MembershipKey)) && OppositeHolds(id, feature, first, false);
        Erase(id, feature, second);
        ok &= SetEquals(id, feature, before);
        return ok;
    }

    private bool SetEquals(string id, FeatureInfo feature, IEnumerable<string> expected) =>
        Values(id, feature).Select(v => v.MembershipKey).OrderBy(k => k, StringComparer.Ordinal)
            .SequenceEqual(expected.OrderBy(k => k, StringComparer.Ordinal));

    private bool EditList(string id, FeatureInfo feature)
    {
        List<(string ItemId, PropertyValue Value)> Items() =>
            Model.GetElement(id)?.GetProperty(feature.Name)?.ListItems.Select(i => (i.ItemId, i.Value)).ToList()
            ?? new List<(string, PropertyValue)>();

        var before = Items();
        var first = NewValue(id, feature, 0);
        var second = NewValue(id, feature, 1);
        if (feature.Unique && (first == second || before.Any(b => b.Value == first || b.Value == second)))
        {
            throw new NotFeasibleException("NO_FRESH_UNIQUE_VALUE");
        }

        var ok = true;
        var expected = new List<(string ItemId, PropertyValue Value)>(before);

        // Insert at the tail.
        var tail = expected.Count > 0 ? expected[^1].ItemId : null;
        var a = NewItemId();
        Apply(_ops.Insert(id, feature.Name, a, first, tail));
        WriteOppositeOnly(id, feature, first);
        expected.Add((a, first));
        ok &= Items().SequenceEqual(expected);

        // Insert at the head.
        var b = NewItemId();
        Apply(_ops.Insert(id, feature.Name, b, second, null));
        WriteOppositeOnly(id, feature, second);
        expected.Insert(0, (b, second));
        ok &= Items().SequenceEqual(expected) && OppositeHolds(id, feature, second, true);
        if (feature.IsReference && (feature.Containment || feature.Opposite is not null))
        {
            NoteUpperBound(feature, expected.Count); // no duplicate probe follows for these
        }

        // A duplicate value. For a List (ordered, non-unique) this is declared behaviour; for an OrderedSet
        // held in a native List it is the probe that shows uniqueness is not enforced.
        string? c = null;
        if (!feature.IsReference || (!feature.Containment && feature.Opposite is null))
        {
            c = NewItemId();
            var accepted = true;
            try
            {
                Apply(_ops.Insert(id, feature.Name, c, first, b));
            }
            catch (InvalidOperationException)
            {
                accepted = false;
                c = null;
            }

            if (accepted)
            {
                expected.Insert(1, (c!, first));
                ok &= Items().SequenceEqual(expected);
                NoteUpperBound(feature, expected.Count);
            }

            if (feature.Semantics == CollectionSemantics.OrderedSet)
            {
                _result.OrderedSetDuplicatesProbed++;
                _result.OrderedSetDuplicatesAccepted += accepted ? 1 : 0;
            }
        }

        // Move: re-execute the insert of an existing item with a new anchor (here: to the head).
        Apply(_ops.Insert(id, feature.Name, a, first, null));
        expected.RemoveAll(e => e.ItemId == a);
        expected.Insert(0, (a, first));
        ok &= Items().SequenceEqual(expected);

        // Remove everything this script added, in a different order than it was added.
        if (c is not null)
        {
            Apply(_ops.RemoveItem(id, feature.Name, c));
            expected.RemoveAll(e => e.ItemId == c);
            ok &= Items().SequenceEqual(expected);
        }

        Apply(_ops.RemoveItem(id, feature.Name, b));
        EraseOppositeOnly(id, feature, second);
        expected.RemoveAll(e => e.ItemId == b);
        Apply(_ops.RemoveItem(id, feature.Name, a));
        EraseOppositeOnly(id, feature, first);
        expected.RemoveAll(e => e.ItemId == a);
        ok &= Items().SequenceEqual(expected) && Items().SequenceEqual(before) && OppositeHolds(id, feature, first, false);

        // A removed item is gone for good: the service must reject a second removal.
        try
        {
            _service.Apply(_workspace, _ops.RemoveItem(id, feature.Name, a));
            ok = false;
        }
        catch (InvalidOperationException)
        {
            _result.InvalidOperationsRejected++;
        }

        return ok;
    }

    private void WriteOppositeOnly(string id, FeatureInfo feature, PropertyValue value)
    {
        if (!feature.IsReference)
        {
            return;
        }

        if (feature.Containment)
        {
            _attempt?.Owner.TryAdd(value.Content, id);
        }

        if (feature.Opposite is { Storable: true, Kind: not null } opposite)
        {
            // The freshly built target may already hold the back reference when the opposite is required.
            if (!Values(value.Content, opposite).Any(v => v.Content == id))
            {
                AddValue(value.Content, opposite, PropertyValue.Reference(id));
            }
        }
    }

    private void EraseOppositeOnly(string id, FeatureInfo feature, PropertyValue value)
    {
        if (feature.IsReference && feature.Opposite is { Storable: true, Kind: not null } opposite)
        {
            RemoveValue(value.Content, opposite, PropertyValue.Reference(id));
        }
    }

    private void NoteUpperBound(FeatureInfo feature, int count)
    {
        if (feature.Upper > 1 && count > feature.Upper)
        {
            _result.UpperBoundExceededAccepted++;
        }
    }

    /// <summary>Create, delete, reject-on-deleted, resurrect: the element life cycle of the native core.</summary>
    private void Lifecycle(ClassInfo info)
    {
        var id = "m1:tmp:" + (_counter++).ToString(CultureInfo.InvariantCulture);
        Apply(_ops.Create(id, info.TypeId));
        Apply(_ops.Set(id, "modelsync.probe", PropertyValue.String("kept")));
        Apply(_ops.Delete(id));
        var deleted = Model.GetElement(id) is null;
        var rejected = false;
        try
        {
            _service.Apply(_workspace, _ops.Set(id, "modelsync.probe", PropertyValue.String("after-delete")));
        }
        catch (InvalidOperationException)
        {
            rejected = true;
            _result.InvalidOperationsRejected++;
        }

        Apply(_ops.Create(id, info.TypeId));
        var resurrected = Model.GetElement(id)?.GetProperty("modelsync.probe")?.SingleValue?.Content == "kept";
        Apply(_ops.Delete(id));
        _result.LifecycleChecks++;
        if (!(deleted && rejected && resurrected))
        {
            _result.FeaturesFailed++;
            _result.FeatureReason("LIFECYCLE_MISMATCH");
        }
    }

    // ------------------------------------------------------------------ replay

    /// <summary>
    /// The model is the replay of its branch: an independent replay of the
    /// workspace history, the public model after commit, and a second workspace
    /// checked out afterwards must all equal the live model, tombstones included.
    /// </summary>
    private void VerifyReplay()
    {
        var live = NativeStateDump.Dump(Model);
        var replay = new ModelState("replay");
        replay.ApplyAll(_service.History(_workspace));
        _result.ReplayEqual = NativeStateDump.Dump(replay) == live;

        var commit = _service.Commit(_workspace);
        var observer = _service.Checkout(_workspace + "-observer");
        _result.CommitCheckoutEqual = commit.Success &&
                                      NativeStateDump.Dump(_service.GetModel(ModelService.PublicWorkspaceId)) == live &&
                                      NativeStateDump.Dump(observer) == live;
        _result.StateDigest = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(live)));
        if (_result.EditReplayDetail.Length == 0)
        {
            _result.EditReplayDetail =
                $"{_result.FeaturesPassed}/{_result.FeaturesExercised} exercised features passed; replay {(_result.ReplayEqual == true ? "equal" : "DIVERGED")}";
        }
    }

    private static string Clip(string value) => value.Length <= 160 ? value : value[..160] + "…";
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ModelSync.Core;
using ModelSync.Research.Corpus.Ecore;

namespace ModelSync.Research.Corpus.Mapping;

/// <summary>
/// Produces deterministic native operations. Operation ids are hashes of a
/// scope and a running number, never random, and timestamps are fixed, so the
/// same input always yields the same history.
/// </summary>
public sealed class OperationFactory
{
    private static readonly DateTimeOffset Epoch = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _scope;
    private readonly string _workspace;
    private long _sequence;

    public OperationFactory(string scope, string workspace)
    {
        _scope = scope;
        _workspace = workspace;
    }

    public long Count => _sequence;

    private Operation New(OperationType type, string elementId) => new()
    {
        Id = NextId(),
        Type = type,
        WorkspaceId = _workspace,
        ElementId = elementId,
        Timestamp = Epoch
    };

    private Guid NextId()
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(_scope + "\n" + (_sequence++).ToString(CultureInfo.InvariantCulture)));
        return new Guid(hash.AsSpan(0, 16));
    }

    public Operation Create(string elementId, string? typeId) => New(OperationType.CreateElement, elementId) with { ElementTypeId = typeId };

    public Operation Delete(string elementId) => New(OperationType.DeleteElement, elementId);

    public Operation Set(string elementId, string property, PropertyValue value) =>
        New(OperationType.SetProperty, elementId) with { PropertyName = property, Value = value };

    public Operation Unset(string elementId, string property) =>
        New(OperationType.UnsetProperty, elementId) with { PropertyName = property };

    public Operation Add(string elementId, string property, PropertyValue value) =>
        New(OperationType.AddSetItem, elementId) with { PropertyName = property, Value = value };

    public Operation Remove(string elementId, string property, PropertyValue value) =>
        New(OperationType.RemoveSetItem, elementId) with { PropertyName = property, Value = value };

    public Operation Insert(string elementId, string property, string itemId, PropertyValue value, string? afterItemId) =>
        New(OperationType.InsertListItem, elementId) with { PropertyName = property, ItemId = itemId, Value = value, AfterItemId = afterItemId };

    public Operation RemoveItem(string elementId, string property, string itemId) =>
        New(OperationType.RemoveListItem, elementId) with { PropertyName = property, ItemId = itemId };
}

/// <summary>
/// Layer (a): the Ecore graph itself as a native model ("metamodel as model").
/// Every Ecore object becomes a native element typed by an element that stands
/// for its Ecore metaclass; every attribute present in the document becomes a
/// single-valued property; contained children and resolved references become
/// native <c>Reference</c> values (single, or items of a native List in
/// document order).
///
/// This layer says that an Ecore metamodel can be <i>stored and edited as
/// data</i>. It says nothing about the runtime semantics of the language the
/// metamodel describes — that is layer (b), <see cref="InstanceExerciser"/> —
/// and it does not make the native List an ordered set: Ecore's own lists
/// (eClassifiers, eStructuralFeatures, eSuperTypes) are ordered and unique,
/// and the native List only keeps their order.
///
/// Unresolved references are never turned into Reference values. Their literal
/// is stored as a string under <c>&lt;feature&gt;!unresolved</c>, so a consumer of the
/// native model can tell "points to X" from "could not be resolved".
/// </summary>
public static class MetamodelImporter
{
    public const string TypePrefix = "ecore:";
    public const string ResourceElementId = "resource:";
    public const string ResourceTypeId = "modelsync:EcoreResource";
    public const string ExternalTypeId = "modelsync:ExternalElement";
    public const string UnresolvedSuffix = "!unresolved";

    /// <summary>The native element id of an Ecore object as seen from the document being imported.</summary>
    public static string ElementId(EcoreObject obj, EcoreResource importing)
    {
        if (obj.Resource == importing)
        {
            return obj.Path;
        }

        return (obj.Resource.IsBuiltin ? "builtin:" : "corpus:") + obj.Resource.Id + "#" + obj.Path;
    }

    /// <summary>Builds the import history of one resolved document.</summary>
    public static List<Operation> BuildOperations(EcoreResource resource, OperationFactory ops, CancellationToken cancellation = default)
    {
        var result = new List<Operation>();
        var objects = resource.AllObjects.ToList();

        // Type elements: one per Ecore metaclass in use, plus the two host types.
        result.Add(ops.Create(ResourceTypeId, null));
        result.Add(ops.Create(ExternalTypeId, null));
        foreach (var metaClass in objects.Select(o => o.Class.Name).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            result.Add(ops.Create(TypePrefix + metaClass, TypePrefix + "EClass"));
        }

        // Stubs for resolved targets outside this document (built-in packages, other corpus files).
        var external = new SortedDictionary<string, EcoreObject>(StringComparer.Ordinal);
        foreach (var reference in objects.SelectMany(o => o.References))
        {
            if (reference.Target is { } target && target.Resource != resource)
            {
                external.TryAdd(ElementId(target, resource), target);
            }
        }

        foreach (var (id, target) in external)
        {
            result.Add(ops.Create(id, ExternalTypeId));
            result.Add(ops.Set(id, "resource", PropertyValue.String(target.Resource.Id)));
            result.Add(ops.Set(id, "path", PropertyValue.String(target.Path)));
            result.Add(ops.Set(id, "metaclass", PropertyValue.String(target.Class.Name)));
            result.Add(ops.Set(id, "scope", PropertyValue.String(target.Resource.IsBuiltin ? "builtin" : "corpus")));
            if (target.Name is { } name)
            {
                result.Add(ops.Set(id, "name", PropertyValue.String(name)));
            }
        }

        // Elements first, so every reference below points at an existing element.
        result.Add(ops.Create(ResourceElementId, ResourceTypeId));
        result.Add(ops.Set(ResourceElementId, "id", PropertyValue.String(resource.Id)));
        foreach (var obj in objects)
        {
            result.Add(ops.Create(obj.Path, TypePrefix + obj.Class.Name));
        }

        string? previousRoot = null;
        foreach (var root in resource.Roots)
        {
            result.Add(ops.Insert(ResourceElementId, "contents", root.Path, PropertyValue.Reference(root.Path), previousRoot));
            previousRoot = root.Path;
        }

        foreach (var obj in objects)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var feature in obj.Class.AllFeatures)
            {
                if (!feature.Serialized)
                {
                    continue;
                }

                switch (feature.Kind)
                {
                    case MetaFeatureKind.Attribute:
                        if (obj.ExplicitAttributes.TryGetValue(feature.Name, out var literal))
                        {
                            result.Add(ops.Set(obj.Path, feature.Name, AttributeValue(feature, literal)));
                        }

                        break;

                    case MetaFeatureKind.Containment:
                        EmitTargets(result, ops, obj, feature, obj.Children(feature.Name).Select(c => c.Path).ToList());
                        EmitUnresolved(result, ops, obj, feature, resource);
                        break;

                    default:
                        EmitTargets(
                            result, ops, obj, feature,
                            obj.ReferencesOf(feature.Name).Where(r => r.Target is not null).Select(r => ElementId(r.Target!, resource)).ToList());
                        EmitUnresolved(result, ops, obj, feature, resource);
                        break;
                }
            }
        }

        return result;
    }

    private static PropertyValue AttributeValue(MetaFeature feature, string literal) => feature.ValueType switch
    {
        MetaValueType.Boolean => PropertyValue.Boolean(literal == "true"),
        MetaValueType.Int => PropertyValue.Integer(long.Parse(literal, CultureInfo.InvariantCulture)),
        _ => PropertyValue.String(literal)
    };

    private static void EmitTargets(List<Operation> result, OperationFactory ops, EcoreObject obj, MetaFeature feature, List<string> targetIds)
    {
        if (targetIds.Count == 0)
        {
            return;
        }

        if (!feature.Many)
        {
            // EMF semantics for repeated values of a single-valued reference: the last one applies.
            result.Add(ops.Set(obj.Path, feature.Name, PropertyValue.Reference(targetIds[^1])));
            return;
        }

        string? previous = null;
        for (var i = 0; i < targetIds.Count; i++)
        {
            var itemId = feature.Kind == MetaFeatureKind.Containment
                ? targetIds[i]
                : feature.Name + "#" + i.ToString(CultureInfo.InvariantCulture);
            result.Add(ops.Insert(obj.Path, feature.Name, itemId, PropertyValue.Reference(targetIds[i]), previous));
            previous = itemId;
        }
    }

    private static void EmitUnresolved(List<Operation> result, OperationFactory ops, EcoreObject obj, MetaFeature feature, EcoreResource resource)
    {
        string? previous = null;
        var index = 0;
        foreach (var reference in obj.ReferencesOf(feature.Name))
        {
            // A containment proxy (href child) is kept out of the containment list even when its target resolves:
            // the object is not part of this document.
            var isContainmentProxy = feature.Kind == MetaFeatureKind.Containment;
            if (reference.Target is not null && !isContainmentProxy)
            {
                continue;
            }

            var status = reference.Resolution?.Status ?? ReferenceStatus.Malformed;
            var text = (isContainmentProxy && reference.Target is not null ? "ContainmentProxy" : status.ToString()) + " " + reference.Literal;
            var itemId = "u#" + (index++).ToString(CultureInfo.InvariantCulture);
            result.Add(ops.Insert(obj.Path, feature.Name + UnresolvedSuffix, itemId, PropertyValue.String(text), previous));
            previous = itemId;
        }
    }
}

/// <summary>
/// A canonical text form of a native model: every element (tombstones
/// included), its type, and every property with its kind and content in a
/// fixed order. Two states are equal exactly when their dumps are equal, which
/// is how a live model is compared with an independent replay of its history.
/// </summary>
public static class NativeStateDump
{
    public static string Dump(ModelState state)
    {
        var builder = new StringBuilder();
        foreach (var (id, element) in state.AllElements.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            builder.Append(element.IsAlive ? "E " : "X ").Append(id).Append(" : ").Append(element.TypeId ?? "-").Append('\n');
            foreach (var (name, property) in element.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                builder.Append("  ").Append(name).Append(' ').Append(property.Cardinality).Append(' ');
                builder.Append("single=").Append(property.SingleValue?.MembershipKey ?? "-");
                builder.Append(" set=[").AppendJoin('|', property.SetValues.Select(v => v.MembershipKey).OrderBy(k => k, StringComparer.Ordinal)).Append(']');
                builder.Append(" map=[").AppendJoin('|', property.MapValues.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => m.Key + "=" + m.Value.MembershipKey)).Append(']');
                builder.Append(" list=[").AppendJoin('|', property.ListNodes.Select(n => (n.IsDeleted ? "x" : string.Empty) + n.ItemId + "=" + n.Value.MembershipKey)).Append("]\n");
            }
        }

        return builder.ToString();
    }

    /// <summary>A short digest of <see cref="Dump"/>, recorded in results instead of the dump itself.</summary>
    public static string Digest(ModelState state) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Dump(state))));
}

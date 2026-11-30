using System.Globalization;

namespace ModelSync.Research.Corpus.Ecore;

/// <summary>Severity of a reader diagnostic. An <see cref="Error"/> means EMF's default load would fail.</summary>
public enum DiagnosticSeverity
{
    Warning,
    Error
}

/// <summary>A located finding of the reader. Codes are stable identifiers used in the error log.</summary>
public sealed record EcoreDiagnostic(DiagnosticSeverity Severity, string Code, string Message, int Line, int Column);

/// <summary>Where a reference points, independent of whether it could be resolved.</summary>
public enum ReferenceScope
{
    SameResource,
    BuiltinEcore,
    BuiltinXmlType,
    BuiltinXmlNamespace,

    /// <summary>A relative URI that names another file of the corpus.</summary>
    CorpusFile,

    /// <summary>Anything else: a registered-package nsURI, a platform:/ URI, an absolute path. Never fetched.</summary>
    External
}

/// <summary>Outcome of resolving one reference. Only <see cref="Resolved"/> yields a target.</summary>
public enum ReferenceStatus
{
    Resolved,

    /// <summary>The resource was found but has no object at the fragment.</summary>
    MissingFragment,

    /// <summary>A relative URI whose file is not part of the corpus.</summary>
    MissingResource,

    /// <summary>The referenced corpus file is not well-formed XML or has no Ecore content.</summary>
    UnreadableResource,

    /// <summary>A relative URI that leaves the corpus root, or an absolute path.</summary>
    OutsideCorpus,

    /// <summary>A URI with a scheme that no built-in mapping covers; resolving it would need a registry or the network.</summary>
    ExternalNotAvailable,

    /// <summary>The target exists but is not an instance of the feature's type (e.g. eSuperTypes → EDataType).</summary>
    TypeMismatch,

    /// <summary>The id is declared more than once in the target resource.</summary>
    AmbiguousId,

    /// <summary>The literal is not a usable URI or fragment.</summary>
    Malformed
}

/// <summary>The result of resolving a reference; immutable once computed.</summary>
public sealed record ReferenceResolution(
    ReferenceStatus Status,
    ReferenceScope Scope,
    EcoreObject? Target,
    string? TargetResourceId,
    string Detail)
{
    public bool IsResolved => Status == ReferenceStatus.Resolved && Target is not null;
}

/// <summary>
/// One reference value as written in the document: the feature, the literal
/// URI or fragment, and the optional type prefix (<c>ecore:EDataType …</c>).
/// The literal is kept verbatim so an unresolved reference can be reported
/// exactly as it was found.
/// </summary>
public sealed class EcoreReference
{
    public EcoreReference(EcoreObject owner, MetaFeature feature, string literal, string? typeHint, bool fromElement, int line)
    {
        Owner = owner;
        Feature = feature;
        Literal = literal;
        TypeHint = typeHint;
        FromElement = fromElement;
        Line = line;
    }

    public EcoreObject Owner { get; }
    public MetaFeature Feature { get; }
    public string Literal { get; }
    public string? TypeHint { get; }

    /// <summary>True for the <c>&lt;feature href="…"/&gt;</c> form, false for an attribute token.</summary>
    public bool FromElement { get; }

    public int Line { get; }

    /// <summary>Null until the owning resource has been resolved.</summary>
    public ReferenceResolution? Resolution { get; internal set; }

    public EcoreObject? Target => Resolution is { IsResolved: true } ? Resolution.Target : null;
}

/// <summary>
/// A loaded Ecore object, held reflectively against <see cref="EcoreMetamodel"/>.
/// Only attributes that are present in the document are stored, so "unset" and
/// "explicitly set to the default" stay distinguishable; the typed getters
/// apply the Ecore default when the attribute is absent.
/// </summary>
public sealed class EcoreObject
{
    private readonly Dictionary<string, string> _attributes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<EcoreObject>> _children = new(StringComparer.Ordinal);
    private string? _path;

    internal EcoreObject(MetaClass metaClass, EcoreResource resource, int line, int column)
    {
        Class = metaClass;
        Resource = resource;
        Line = line;
        Column = column;
    }

    public MetaClass Class { get; }
    public EcoreResource Resource { get; }
    public EcoreObject? Container { get; internal set; }
    public MetaFeature? ContainingFeature { get; internal set; }

    /// <summary>Index within the containing feature (or among the resource roots).</summary>
    public int Index { get; internal set; }

    public string? XmiId { get; internal set; }
    public int Line { get; }
    public int Column { get; }

    /// <summary>Attributes present in the document, by feature name, as validated literals.</summary>
    public IReadOnlyDictionary<string, string> ExplicitAttributes => _attributes;

    /// <summary>All reference values of this object in document order (cross references and containment proxies).</summary>
    public List<EcoreReference> References { get; } = new();

    public bool Is(string metaClassName) => Class.IsSubtypeOf(metaClassName);

    public string? Name => GetString("name");

    public bool IsSet(string feature) => _attributes.ContainsKey(feature);

    public string? GetString(string feature) =>
        _attributes.TryGetValue(feature, out var value) ? value : Class.FindFeature(feature)?.DefaultLiteral;

    public bool GetBool(string feature) =>
        string.Equals(GetString(feature), "true", StringComparison.OrdinalIgnoreCase);

    public int GetInt(string feature) =>
        int.TryParse(GetString(feature), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : 0;

    public IReadOnlyList<EcoreObject> Children(string feature) =>
        _children.TryGetValue(feature, out var list) ? list : Array.Empty<EcoreObject>();

    /// <summary>Contained objects in EMF <c>eContents</c> order (containment features in metaclass order).</summary>
    public IEnumerable<EcoreObject> Contents
    {
        get
        {
            foreach (var feature in Class.Containments)
            {
                if (_children.TryGetValue(feature.Name, out var list))
                {
                    foreach (var child in list)
                    {
                        yield return child;
                    }
                }
            }
        }
    }

    /// <summary>This object and everything it contains, depth-first in document-independent <c>eContents</c> order.</summary>
    public IEnumerable<EcoreObject> SelfAndDescendants()
    {
        var stack = new Stack<EcoreObject>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            foreach (var child in current.Contents.Reverse())
            {
                stack.Push(child);
            }
        }
    }

    public IEnumerable<EcoreReference> ReferencesOf(string feature) => References.Where(r => r.Feature.Name == feature);

    /// <summary>
    /// A positional containment path (<c>/0/@eClassifiers.3/@eStructuralFeatures.1</c>).
    /// Unlike EMF's name-based fragment it is unique even when names are missing
    /// or duplicated, which is why it serves as the native element id.
    /// </summary>
    public string Path
    {
        get
        {
            if (_path is not null)
            {
                return _path;
            }

            _path = Container is null
                ? "/" + Index.ToString(CultureInfo.InvariantCulture)
                : ContainingFeature!.Many
                    ? $"{Container.Path}/@{ContainingFeature.Name}.{Index.ToString(CultureInfo.InvariantCulture)}"
                    : $"{Container.Path}/@{ContainingFeature.Name}";
            return _path;
        }
    }

    /// <summary>A readable name path (<c>pkg/Class/feature</c>) for diagnostics; not unique.</summary>
    public string QualifiedName
    {
        get
        {
            var own = Is("ENamedElement") ? Name ?? "<unnamed>" : Class.Name;
            return Container is null ? own : Container.QualifiedName + "/" + own;
        }
    }

    internal void SetAttribute(string feature, string value) => _attributes[feature] = value;

    internal void AddChild(MetaFeature feature, EcoreObject child)
    {
        if (!_children.TryGetValue(feature.Name, out var list))
        {
            list = new List<EcoreObject>();
            _children[feature.Name] = list;
        }

        child.Container = this;
        child.ContainingFeature = feature;
        child.Index = list.Count;
        list.Add(child);
    }

    public override string ToString() => $"{Class.Name} {QualifiedName}";
}

/// <summary>
/// One document: its root objects, its id index and the diagnostics of loading
/// it. A resource is identified by its corpus-relative path; built-in packages
/// use their namespace URI.
/// </summary>
public sealed class EcoreResource
{
    private readonly Dictionary<string, EcoreObject> _byId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _duplicateIds = new(StringComparer.Ordinal);

    public EcoreResource(string id, bool isBuiltin = false)
    {
        Id = id;
        IsBuiltin = isBuiltin;
    }

    public string Id { get; }
    public bool IsBuiltin { get; }

    /// <summary>False when the document is not well-formed XML (or could not be read at all).</summary>
    public bool XmlWellFormed { get; internal set; }

    /// <summary>Exception type and message of the XML failure, if any.</summary>
    public string? XmlErrorType { get; internal set; }
    public string? XmlError { get; internal set; }

    /// <summary>True when the document element is <c>xmi:XMI</c>; fragment root indexes then address its children.</summary>
    public bool HasXmiRoot { get; internal set; }

    public List<EcoreObject> Roots { get; } = new();
    public List<EcoreDiagnostic> Diagnostics { get; } = new();

    /// <summary>Set once every reference of the resource carries a resolution.</summary>
    public bool IsResolved { get; internal set; }

    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public IEnumerable<EcoreObject> AllObjects => Roots.SelectMany(r => r.SelfAndDescendants());

    public IEnumerable<EcoreReference> AllReferences => AllObjects.SelectMany(o => o.References);

    public EcoreObject? FindById(string id) => _byId.GetValueOrDefault(id);

    public bool IsDuplicateId(string id) => _duplicateIds.Contains(id);

    internal void AddRoot(EcoreObject root)
    {
        root.Index = Roots.Count;
        Roots.Add(root);
    }

    internal void RegisterId(string id, EcoreObject target)
    {
        if (!_byId.TryAdd(id, target))
        {
            _duplicateIds.Add(id);
        }
    }

    internal void Error(string code, string message, int line = 0, int column = 0) =>
        Diagnostics.Add(new EcoreDiagnostic(DiagnosticSeverity.Error, code, message, line, column));

    internal void Warn(string code, string message, int line = 0, int column = 0) =>
        Diagnostics.Add(new EcoreDiagnostic(DiagnosticSeverity.Warning, code, message, line, column));
}

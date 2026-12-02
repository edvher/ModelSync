using System.Collections.Concurrent;
using System.Globalization;

namespace ModelSync.Research.Corpus.Ecore;

/// <summary>
/// The set of documents one corpus consists of, with lazy loading and reference
/// resolution. It plays the role of EMF's <c>ResourceSet</c> under one hard
/// restriction: a URI is only ever resolved to (1) the same document, (2) a
/// built-in package (<see cref="EcoreBuiltins"/>) or (3) another file of the
/// corpus addressed by a relative path. Everything else is recorded as
/// unresolved with its reason. There is no package registry, no workspace
/// mapping and no network access, because any of them would require guessing
/// which artifact the author meant.
///
/// Thread-safe: documents are parsed once (<see cref="Lazy{T}"/>), and a
/// resource is resolved under its own lock. Resolving a resource only parses
/// other resources, it never resolves them, so the locks cannot form a cycle.
/// </summary>
public sealed class EcoreResourceSet
{
    private readonly Func<string, byte[]?> _read;
    private readonly ConcurrentDictionary<string, Lazy<EcoreResource>> _resources = new(StringComparer.Ordinal);

    /// <param name="read">Returns the bytes of the corpus file with the given id, or null when no such file exists.</param>
    public EcoreResourceSet(Func<string, byte[]?> read)
    {
        _read = read;
    }

    public int LoadedCount => _resources.Count;

    /// <summary>Loads (once) the corpus file with this id; null when the corpus has no such file.</summary>
    public EcoreResource? Load(string id)
    {
        var lazy = _resources.GetOrAdd(id, key => new Lazy<EcoreResource>(() =>
        {
            var bytes = _read(key);
            return bytes is null ? null! : EcoreXmiReader.Load(key, bytes);
        }));
        return lazy.Value;
    }

    /// <summary>Registers an already loaded resource (used when the caller parsed it under its own time budget).</summary>
    public EcoreResource Adopt(EcoreResource resource) =>
        _resources.GetOrAdd(resource.Id, _ => new Lazy<EcoreResource>(() => resource)).Value;

    /// <summary>Resolves every reference of the resource. Idempotent.</summary>
    public void Resolve(EcoreResource resource, CancellationToken cancellation = default)
    {
        if (resource.IsResolved)
        {
            return;
        }

        lock (resource)
        {
            if (resource.IsResolved)
            {
                return;
            }

            foreach (var reference in resource.AllReferences)
            {
                cancellation.ThrowIfCancellationRequested();
                reference.Resolution = ResolveReference(resource, reference);
            }

            resource.IsResolved = true;
        }
    }

    private ReferenceResolution ResolveReference(EcoreResource resource, EcoreReference reference)
    {
        var literal = reference.Literal;
        var hash = literal.IndexOf('#');
        string baseUri, fragment;
        if (hash < 0)
        {
            if (reference.FromElement)
            {
                return new ReferenceResolution(ReferenceStatus.Malformed, Classify(literal), null, null, "href without a fragment");
            }

            baseUri = string.Empty;
            fragment = literal;
        }
        else
        {
            baseUri = literal[..hash];
            fragment = literal[(hash + 1)..];
        }

        EcoreResource target;
        ReferenceScope scope;
        if (baseUri.Length == 0)
        {
            target = resource;
            scope = ReferenceScope.SameResource;
        }
        else if (EcoreBuiltins.Lookup(baseUri) is { } builtin)
        {
            (target, scope) = builtin;
        }
        else if (HasScheme(baseUri))
        {
            return new ReferenceResolution(ReferenceStatus.ExternalNotAvailable, ReferenceScope.External, null, null, ExternalKind(baseUri));
        }
        else if (baseUri[0] is '/' or '\\')
        {
            return new ReferenceResolution(ReferenceStatus.OutsideCorpus, ReferenceScope.External, null, null, "absolute path");
        }
        else
        {
            var path = ResolveRelative(resource.Id, baseUri);
            if (path is null)
            {
                return new ReferenceResolution(ReferenceStatus.OutsideCorpus, ReferenceScope.CorpusFile, null, null, "relative path leaves the corpus root");
            }

            var loaded = Load(path);
            if (loaded is null)
            {
                return new ReferenceResolution(ReferenceStatus.MissingResource, ReferenceScope.CorpusFile, null, path, "file is not part of the corpus");
            }

            if (!loaded.XmlWellFormed || loaded.Roots.Count == 0)
            {
                return new ReferenceResolution(ReferenceStatus.UnreadableResource, ReferenceScope.CorpusFile, null, path, "referenced file could not be loaded");
            }

            target = loaded;
            scope = ReferenceScope.CorpusFile;
        }

        if (fragment.Length == 0)
        {
            return new ReferenceResolution(ReferenceStatus.Malformed, scope, null, target.Id, "empty fragment");
        }

        EcoreObject? found;
        if (fragment[0] == '/')
        {
            found = ResolvePath(target, fragment);
        }
        else
        {
            if (target.IsDuplicateId(fragment))
            {
                return new ReferenceResolution(ReferenceStatus.AmbiguousId, scope, null, target.Id, "id is declared more than once");
            }

            found = target.FindById(fragment);
        }

        if (found is null)
        {
            var detail = target.IsBuiltin ? "not in the built-in package table" : "no object at this fragment";
            return new ReferenceResolution(ReferenceStatus.MissingFragment, scope, null, target.Id, detail);
        }

        if (!found.Class.IsSubtypeOf(reference.Feature.TypeName))
        {
            return new ReferenceResolution(
                ReferenceStatus.TypeMismatch, scope, null, target.Id,
                $"target is a {found.Class.Name}, feature expects {reference.Feature.TypeName}");
        }

        return new ReferenceResolution(ReferenceStatus.Resolved, scope, found, target.Id, string.Empty);
    }

    private static ReferenceScope Classify(string literal) =>
        EcoreBuiltins.Lookup(literal) is { } builtin ? builtin.Scope
        : HasScheme(literal) || literal.StartsWith('/') ? ReferenceScope.External
        : ReferenceScope.CorpusFile;

    /// <summary>A URI scheme of two or more characters; a single letter is a Windows drive, i.e. an absolute path.</summary>
    private static bool HasScheme(string uri)
    {
        var colon = uri.IndexOf(':');
        if (colon < 1)
        {
            return false;
        }

        for (var i = 0; i < colon; i++)
        {
            var c = uri[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static string ExternalKind(string baseUri)
    {
        if (baseUri.StartsWith("platform:/plugin/", StringComparison.Ordinal))
        {
            return "platform:/plugin (needs an Eclipse installation)";
        }

        if (baseUri.StartsWith("platform:/resource/", StringComparison.Ordinal))
        {
            return "platform:/resource (needs the author's workspace)";
        }

        if (baseUri.StartsWith("http:", StringComparison.Ordinal) || baseUri.StartsWith("https:", StringComparison.Ordinal))
        {
            return "http(s) URI (package registry or network; not fetched)";
        }

        if (baseUri.StartsWith("file:", StringComparison.Ordinal) || baseUri.IndexOf(':') == 1)
        {
            return "absolute file URI";
        }

        return "other URI scheme";
    }

    /// <summary>
    /// Resolves a relative URI against the directory of the referencing file,
    /// inside the corpus id space. Returns null when it would climb above the root.
    /// </summary>
    public static string? ResolveRelative(string fromId, string relative)
    {
        var query = relative.IndexOf('?');
        if (query >= 0)
        {
            relative = relative[..query];
        }

        var segments = new List<string>(fromId.Split('/'));
        segments.RemoveAt(segments.Count - 1);
        foreach (var raw in relative.Split('/'))
        {
            var segment = Uri.UnescapeDataString(raw);
            switch (segment)
            {
                case "" or ".":
                    break;
                case "..":
                    if (segments.Count == 0)
                    {
                        return null;
                    }

                    segments.RemoveAt(segments.Count - 1);
                    break;
                default:
                    segments.Add(segment);
                    break;
            }
        }

        return string.Join('/', segments);
    }

    /// <summary>
    /// EMF fragment paths: <c>/</c> or <c>//…</c> start at root 0, <c>/N/…</c> at
    /// root N; every further segment is looked up in the current object.
    /// </summary>
    public static EcoreObject? ResolvePath(EcoreResource resource, string fragment)
    {
        var segments = fragment.Split('/');
        // segments[0] is the empty string before the leading '/'.
        var rootSegment = segments.Length > 1 ? segments[1] : string.Empty;
        var rootIndex = 0;
        if (rootSegment.Length != 0 &&
            !int.TryParse(rootSegment, NumberStyles.None, CultureInfo.InvariantCulture, out rootIndex))
        {
            return null;
        }

        if (rootIndex >= resource.Roots.Count)
        {
            return null;
        }

        var current = resource.Roots[rootIndex];
        for (var i = 2; i < segments.Length && current is not null; i++)
        {
            current = Segment(current, segments[i]);
        }

        return current;
    }

    /// <summary>
    /// One fragment segment, as <c>EModelElementImpl.eObjectForURIFragmentSegment</c>
    /// defines it: <c>name</c> or <c>name.N</c> (the N-th contained named element
    /// with that name), <c>%source%</c> for an annotation, or the generic
    /// <c>@feature.index</c> form.
    /// </summary>
    private static EcoreObject? Segment(EcoreObject container, string segment)
    {
        if (segment.Length == 0)
        {
            return null;
        }

        if (segment[0] == '@')
        {
            var dot = segment.LastIndexOf('.');
            if (dot > 0 && char.IsAsciiDigit(segment[^1]) &&
                int.TryParse(segment[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var position))
            {
                var list = container.Children(segment[1..dot]);
                return position < list.Count ? list[position] : null;
            }

            var single = container.Children(segment[1..]);
            return single.Count == 1 ? single[0] : null;
        }

        if (segment[0] == '%')
        {
            var close = segment.LastIndexOf('%');
            var hasCount = close < segment.Length - 1 && segment[close + 1] == '.';
            if (close > 0 && (close == segment.Length - 1 || hasCount))
            {
                var encoded = segment[1..close];
                var source = encoded == "%" ? null : Uri.UnescapeDataString(encoded);
                var skip = 0;
                if (hasCount && !int.TryParse(segment[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out skip))
                {
                    return null;
                }

                foreach (var child in container.Contents)
                {
                    if (child.Class.Name == "EAnnotation" && child.GetString("source") == source && skip-- == 0)
                    {
                        return child;
                    }
                }

                return null;
            }
        }

        var name = segment;
        var count = 0;
        var lastDot = segment.LastIndexOf('.');
        if (lastDot >= 0 &&
            int.TryParse(segment[(lastDot + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
        {
            name = segment[..lastDot];
            count = parsed;
        }

        name = Uri.UnescapeDataString(name);
        foreach (var child in container.Contents)
        {
            if (child.Is("ENamedElement") && child.Name == name && count-- == 0)
            {
                return child;
            }
        }

        return null;
    }
}

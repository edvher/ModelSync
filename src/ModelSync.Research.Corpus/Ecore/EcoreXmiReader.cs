using System.Globalization;
using System.Xml;

namespace ModelSync.Research.Corpus.Ecore;

/// <summary>
/// Loads an Ecore XMI document into <see cref="EcoreObject"/>s by interpreting
/// every element and attribute as a feature of the Ecore metaclass of its
/// parent (<see cref="EcoreMetamodel"/>) — the way EMF's XMI handler does —
/// rather than dumping XML nodes.
///
/// What is modelled on EMF's load semantics:
/// the document element is an Ecore object or <c>xmi:XMI</c> holding several
/// roots; the type of a child comes from <c>xsi:type</c>/<c>xmi:type</c> or the
/// feature type; an abstract feature type needs an explicit type; unknown
/// features, unknown types, illegal literals and values for derived features
/// are load <b>errors</b> (EMF's default load fails on them); references are
/// whitespace-separated tokens where a token without '#' but with ':' is the
/// type prefix of the next token, or <c>href</c> child elements.
///
/// What it deliberately does not do: it never repairs a document, never
/// resolves DTDs or external entities, and never touches the network.
/// EMF itself was not available to cross-check these rules; they follow the
/// published behaviour of <c>XMLHandler</c> and are stated as such in the docs.
/// </summary>
public static class EcoreXmiReader
{
    public const string XsiNs = "http://www.w3.org/2001/XMLSchema-instance";
    private const int MaxDepth = 256;

    /// <summary>
    /// Parser settings for untrusted input: a DOCTYPE is rejected outright, so no
    /// entity can be declared or expanded, and no resolver exists that could open
    /// a file or a URL.
    /// </summary>
    public static XmlReaderSettings SafeSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = false,
        CloseInput = true,
        MaxCharactersFromEntities = 1024,
        MaxCharactersInDocument = 256L * 1024 * 1024
    };

    public static bool IsXmiNamespace(string ns) =>
        ns == "http://www.omg.org/XMI" ||
        ns.StartsWith("http://schema.omg.org/spec/XMI", StringComparison.Ordinal) ||
        ns.StartsWith("http://www.omg.org/spec/XMI", StringComparison.Ordinal);

    /// <summary>
    /// Reads the whole document once without building anything. This is the
    /// XML-only stage: it says whether the bytes are well-formed, namespace-valid
    /// XML and nothing about Ecore.
    /// </summary>
    public static (bool Ok, string? ErrorType, string? Error) CheckWellFormed(byte[] bytes, CancellationToken cancellation = default)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), SafeSettings());
            var nodes = 0;
            while (reader.Read())
            {
                if ((++nodes & 0xFFF) == 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                }
            }

            return (true, null, null);
        }
        catch (XmlException ex)
        {
            return (false, ex.Message.Contains("DTD", StringComparison.Ordinal) ? "XmlException:DTD_PROHIBITED" : "XmlException", ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.Text.DecoderFallbackException)
        {
            // Unsupported or broken character encoding.
            return (false, ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>Loads a document. Never throws for bad content: failures are recorded on the resource.</summary>
    public static EcoreResource Load(string id, byte[] bytes, CancellationToken cancellation = default)
    {
        var resource = new EcoreResource(id);
        var (ok, errorType, error) = CheckWellFormed(bytes, cancellation);
        resource.XmlWellFormed = ok;
        resource.XmlErrorType = errorType;
        resource.XmlError = error;
        if (!ok)
        {
            return resource;
        }

        using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), SafeSettings());
        new Loader(reader, resource, cancellation).LoadDocument();
        return resource;
    }

    private sealed class Loader
    {
        private readonly XmlReader _reader;
        private readonly IXmlLineInfo? _lines;
        private readonly EcoreResource _resource;
        private readonly CancellationToken _cancellation;
        private int _depth;

        public Loader(XmlReader reader, EcoreResource resource, CancellationToken cancellation)
        {
            _reader = reader;
            _lines = reader as IXmlLineInfo;
            _resource = resource;
            _cancellation = cancellation;
        }

        private int Line => _lines?.LineNumber ?? 0;
        private int Column => _lines?.LinePosition ?? 0;

        public void LoadDocument()
        {
            _reader.MoveToContent();
            if (_reader.NodeType != XmlNodeType.Element)
            {
                _resource.Error("NO_ROOT_ELEMENT", "The document has no root element.");
                return;
            }

            if (_reader.LocalName == "XMI" && IsXmiNamespace(_reader.NamespaceURI))
            {
                _resource.HasXmiRoot = true;
                ForEachChild(LoadRoot);
            }
            else
            {
                LoadRoot();
            }

            if (_resource.Roots.Count == 0 && !_resource.HasErrors)
            {
                _resource.Error("NO_ECORE_CONTENT", "The document contains no Ecore object.");
            }
        }

        /// <summary>Reader on a start element that must name a concrete Ecore metaclass.</summary>
        private void LoadRoot()
        {
            var ns = _reader.NamespaceURI;
            var local = _reader.LocalName;
            if (ns != EcoreMetamodel.NsUri)
            {
                if (IsXmiNamespace(ns))
                {
                    _resource.Warn("XMI_EXTENSION_SKIPPED", $"XMI element '{_reader.Name}' is not model content and was skipped.", Line, Column);
                }
                else
                {
                    _resource.Error("UNKNOWN_PACKAGE", $"Root element '{_reader.Name}': package with URI '{ns}' is not Ecore.", Line, Column);
                }

                _reader.Skip();
                return;
            }

            if (!EcoreMetamodel.Classes.TryGetValue(local, out var metaClass) || metaClass.IsAbstract)
            {
                _resource.Error("UNKNOWN_TYPE", $"Root element '{_reader.Name}' does not name a concrete Ecore class.", Line, Column);
                _reader.Skip();
                return;
            }

            var root = new EcoreObject(metaClass, _resource, Line, Column);
            _resource.AddRoot(root);
            LoadObjectBody(root);
        }

        /// <summary>Reader on the start element of <paramref name="obj"/>; consumes the whole element.</summary>
        private void LoadObjectBody(EcoreObject obj)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (++_depth > MaxDepth)
            {
                _resource.Error("NESTING_TOO_DEEP", $"Element nesting exceeds {MaxDepth}.", Line, Column);
                _reader.Skip();
                _depth--;
                return;
            }

            ReadAttributes(obj);
            ForEachChild(() => LoadChild(obj));
            _depth--;
        }

        private void ReadAttributes(EcoreObject obj)
        {
            if (!_reader.HasAttributes)
            {
                return;
            }

            for (var i = 0; i < _reader.AttributeCount; i++)
            {
                _reader.MoveToAttribute(i);
                var ns = _reader.NamespaceURI;
                var local = _reader.LocalName;
                var value = _reader.Value;

                if (_reader.Prefix == "xmlns" || (_reader.Prefix.Length == 0 && local == "xmlns"))
                {
                    continue;
                }

                if (ns == XsiNs)
                {
                    continue; // xsi:type was consumed by the caller; schemaLocation and nil carry no model content.
                }

                if (IsXmiNamespace(ns))
                {
                    if (local == "id")
                    {
                        obj.XmiId = value;
                        _resource.RegisterId(value, obj);
                    }

                    continue; // xmi:version, xmi:type, xmi:uuid, …
                }

                if (ns.Length != 0 && ns != EcoreMetamodel.NsUri)
                {
                    _resource.Error("UNKNOWN_FEATURE", $"Attribute '{_reader.Name}' of {obj.Class.Name} is in a foreign namespace.", Line, Column);
                    continue;
                }

                var feature = obj.Class.FindFeature(local);
                if (feature is null)
                {
                    _resource.Error("UNKNOWN_FEATURE", $"Feature '{local}' not found in {obj.Class.Name}.", Line, Column);
                    continue;
                }

                if (!feature.Serialized)
                {
                    _resource.Error("DERIVED_FEATURE", $"Feature '{local}' of {obj.Class.Name} is derived or unchangeable and cannot be loaded.", Line, Column);
                    continue;
                }

                if (feature.Kind == MetaFeatureKind.Attribute)
                {
                    SetAttribute(obj, feature, value);
                }
                else
                {
                    AddReferenceTokens(obj, feature, value);
                }
            }

            _reader.MoveToElement();
        }

        private void SetAttribute(EcoreObject obj, MetaFeature feature, string value)
        {
            switch (feature.ValueType)
            {
                case MetaValueType.Boolean:
                    if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        obj.SetAttribute(feature.Name, "true");
                    }
                    else if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        obj.SetAttribute(feature.Name, "false");
                    }
                    else
                    {
                        _resource.Error("ILLEGAL_VALUE", $"Value '{Clip(value)}' is not legal for boolean feature '{feature.Name}'.", Line, Column);
                    }

                    break;

                case MetaValueType.Int:
                    if (int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                    {
                        obj.SetAttribute(feature.Name, number.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        _resource.Error("ILLEGAL_VALUE", $"Value '{Clip(value)}' is not legal for int feature '{feature.Name}'.", Line, Column);
                    }

                    break;

                default:
                    obj.SetAttribute(feature.Name, value);
                    break;
            }
        }

        /// <summary>
        /// EMF's IDREF tokenisation: a token without '#' that contains ':' is the
        /// qualified type of the next token (<c>ecore:EDataType http://…#//EString</c>).
        /// </summary>
        private void AddReferenceTokens(EcoreObject obj, MetaFeature feature, string value)
        {
            string? typeHint = null;
            var count = 0;
            foreach (var token in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.IndexOf('#') < 0 && token.Contains(':'))
                {
                    typeHint = token;
                    continue;
                }

                obj.References.Add(new EcoreReference(obj, feature, token, typeHint, fromElement: false, Line));
                typeHint = null;
                count++;
            }

            if (typeHint is not null)
            {
                _resource.Warn("DANGLING_TYPE_PREFIX", $"Type prefix '{Clip(typeHint)}' in '{feature.Name}' is not followed by a reference.", Line, Column);
            }

            if (!feature.Many && count > 1)
            {
                _resource.Warn("MULTIPLE_VALUES_FOR_SINGLE_REFERENCE", $"Single-valued reference '{feature.Name}' has {count} values; the last one applies.", Line, Column);
            }
        }

        /// <summary>Reader on a child start element of <paramref name="parent"/>; consumes it.</summary>
        private void LoadChild(EcoreObject parent)
        {
            var ns = _reader.NamespaceURI;
            var local = _reader.LocalName;
            int line = Line, column = Column;

            if (ns.Length != 0 && ns != EcoreMetamodel.NsUri)
            {
                if (IsXmiNamespace(ns))
                {
                    _resource.Warn("XMI_EXTENSION_SKIPPED", $"XMI element '{_reader.Name}' is not model content and was skipped.", line, column);
                }
                else
                {
                    _resource.Error("UNKNOWN_FEATURE", $"Element '{_reader.Name}' under {parent.Class.Name} is in a foreign namespace.", line, column);
                }

                _reader.Skip();
                return;
            }

            var feature = parent.Class.FindFeature(local);
            if (feature is null)
            {
                _resource.Error("UNKNOWN_FEATURE", $"Feature '{local}' not found in {parent.Class.Name}.", line, column);
                _reader.Skip();
                return;
            }

            if (!feature.Serialized)
            {
                _resource.Error("DERIVED_FEATURE", $"Feature '{local}' of {parent.Class.Name} is derived or unchangeable and cannot be loaded.", line, column);
                _reader.Skip();
                return;
            }

            if (feature.Kind == MetaFeatureKind.Attribute)
            {
                var text = ReadSimpleContent(local);
                if (text is not null)
                {
                    SetAttribute(parent, feature, text);
                }

                return;
            }

            var href = _reader.GetAttribute("href");
            var typeName = TypeAttribute();

            if (feature.Kind == MetaFeatureKind.CrossReference)
            {
                if (href is null)
                {
                    _resource.Error("REFERENCE_WITHOUT_HREF", $"Element '{local}' is a non-containment reference and needs an href.", line, column);
                }
                else
                {
                    parent.References.Add(new EcoreReference(parent, feature, href, typeName, fromElement: true, line));
                }

                _reader.Skip();
                return;
            }

            // Containment.
            if (href is not null)
            {
                // A cross-resource containment proxy: the child lives in another document.
                parent.References.Add(new EcoreReference(parent, feature, href, typeName, fromElement: true, line));
                _resource.Warn("CONTAINMENT_PROXY", $"Contained '{local}' is an href into another resource.", line, column);
                _reader.Skip();
                return;
            }

            var metaClass = ResolveChildType(feature, typeName, line, column);
            if (metaClass is null)
            {
                _reader.Skip();
                return;
            }

            if (!feature.Many && parent.Children(feature.Name).Count > 0)
            {
                _resource.Error("MULTIPLICITY", $"Single-valued containment '{local}' occurs more than once.", line, column);
                _reader.Skip();
                return;
            }

            var child = new EcoreObject(metaClass, _resource, line, column);
            parent.AddChild(feature, child);
            LoadObjectBody(child);
        }

        private MetaClass? ResolveChildType(MetaFeature feature, string? typeName, int line, int column)
        {
            var featureType = EcoreMetamodel.Class(feature.TypeName);
            if (typeName is null)
            {
                if (featureType.IsAbstract || featureType.Name == "EObject")
                {
                    _resource.Error("ABSTRACT_TYPE", $"'{feature.Name}' has the abstract type {featureType.Name}; an xsi:type is required.", line, column);
                    return null;
                }

                return featureType;
            }

            var colon = typeName.IndexOf(':');
            var prefix = colon < 0 ? string.Empty : typeName[..colon];
            var local = colon < 0 ? typeName : typeName[(colon + 1)..];
            var ns = _reader.LookupNamespace(prefix);
            if (ns is null && prefix.Length != 0)
            {
                _resource.Error("UNBOUND_TYPE_PREFIX", $"Type '{Clip(typeName)}' uses an undeclared namespace prefix.", line, column);
                return null;
            }

            if ((ns ?? string.Empty) != EcoreMetamodel.NsUri)
            {
                _resource.Error("UNKNOWN_PACKAGE", $"Type '{Clip(typeName)}': package with URI '{ns}' is not Ecore.", line, column);
                return null;
            }

            if (!EcoreMetamodel.Classes.TryGetValue(local, out var metaClass) || metaClass.IsAbstract)
            {
                _resource.Error("UNKNOWN_TYPE", $"Type '{Clip(typeName)}' does not name a concrete Ecore class.", line, column);
                return null;
            }

            if (!metaClass.IsSubtypeOf(featureType.Name))
            {
                _resource.Error("TYPE_MISMATCH", $"A {metaClass.Name} cannot be contained in '{feature.Name}' (expects {featureType.Name}).", line, column);
                return null;
            }

            return metaClass;
        }

        /// <summary>The value of <c>xsi:type</c> or, failing that, <c>xmi:type</c>.</summary>
        private string? TypeAttribute()
        {
            var type = _reader.GetAttribute("type", XsiNs);
            if (type is not null || !_reader.HasAttributes)
            {
                return type;
            }

            for (var i = 0; i < _reader.AttributeCount; i++)
            {
                _reader.MoveToAttribute(i);
                if (_reader.LocalName == "type" && IsXmiNamespace(_reader.NamespaceURI))
                {
                    type = _reader.Value;
                    break;
                }
            }

            _reader.MoveToElement();
            return type;
        }

        /// <summary>Text content of an attribute written as an element; null (with an error) when it has element content.</summary>
        private string? ReadSimpleContent(string name)
        {
            int line = Line, column = Column;
            var text = new System.Text.StringBuilder();
            var valid = true;
            ForEachChild(
                () =>
                {
                    valid = false;
                    _reader.Skip();
                },
                value => text.Append(value));
            if (!valid)
            {
                _resource.Error("ILLEGAL_VALUE", $"Attribute element '{name}' has element content.", line, column);
                return null;
            }

            return text.ToString();
        }

        /// <summary>
        /// Reader on a start element. Calls <paramref name="onElement"/> for each
        /// child element (which must consume it) and leaves the reader after the
        /// matching end element.
        /// </summary>
        private void ForEachChild(Action onElement, Action<string>? onText = null)
        {
            if (_reader.IsEmptyElement)
            {
                _reader.Read();
                return;
            }

            _reader.Read();
            while (true)
            {
                switch (_reader.NodeType)
                {
                    case XmlNodeType.Element:
                        onElement();
                        break;
                    case XmlNodeType.EndElement:
                        _reader.Read();
                        return;
                    case XmlNodeType.None:
                        return;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        if (onText is null)
                        {
                            _resource.Warn("UNEXPECTED_TEXT", "Character data between elements was ignored.", Line, Column);
                        }
                        else
                        {
                            onText(_reader.Value);
                        }

                        _reader.Read();
                        break;
                    default:
                        if (onText is not null && _reader.NodeType is XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                        {
                            onText(_reader.Value);
                        }

                        _reader.Read();
                        break;
                }
            }
        }

        private static string Clip(string value) => value.Length <= 80 ? value : value[..80] + "…";
    }
}

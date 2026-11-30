using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelSync.Research.Context;
using ModelSync.Research.Evaluation;

namespace ModelSync.Research.Original;

/// <summary>The configuration of the original method, read from the pinned notebook — not copied into this repository.</summary>
/// <param name="ModelAttributesToRemove">Attributes the upstream model cleaning removes.</param>
/// <param name="DiffAttributesToRemove">Attributes the upstream change-report cleaning removes (not from <c>property</c> elements).</param>
/// <param name="Model">The model snapshot the publication used.</param>
/// <param name="Temperature">Sampling temperature as written in the notebook.</param>
/// <param name="TopP">Nucleus parameter as written in the notebook.</param>
/// <param name="PrimedInstructions">System instructions with the lexicon.</param>
/// <param name="PlainInstructions">System instructions without the lexicon.</param>
/// <param name="UserPromptTemplate">The user prompt of the case series, with <c>{c}</c>, <c>{diff1}</c>, <c>{diff2}</c> placeholders.</param>
/// <param name="ResponseSchemaJson">The upstream response schema, verbatim.</param>
public sealed record ReferenceOriginalConfig(
    IReadOnlyList<string> ModelAttributesToRemove,
    IReadOnlyList<string> DiffAttributesToRemove,
    string Model,
    string Temperature,
    string TopP,
    string PrimedInstructions,
    string PlainInstructions,
    string UserPromptTemplate,
    string ResponseSchemaJson);

/// <summary>The prompt the original method builds for one case.</summary>
public sealed record ReferencePrompt(
    string CaseDirectory,
    string Variant,
    string SystemPrompt,
    string UserPrompt,
    string SystemPromptSha256,
    string UserPromptSha256,
    int ModelCharacters,
    int DiffACharacters,
    int DiffBCharacters,
    int EstimatedInputTokens);

/// <summary>A resolution option of a published response, mapped to the publication's option vocabulary.</summary>
/// <param name="Option">KA (keep diff_a), KB (keep diff_b), KA,B (keep both), C (custom / consult) or OTHER.</param>
/// <param name="Action">The option text as published.</param>
public sealed record SuggestedOption(string Option, string Action);

/// <summary>One conflict of a published response.</summary>
public sealed record PublishedConflict(
    string? Group, string? Origin, string? Concern, IReadOnlyList<string> RawElementIds, IReadOnlyList<string> ElementGuids,
    IReadOnlyList<SuggestedOption> Options);

/// <summary>A published response file, parsed. These are reference outputs of the publication — never labels, never model input.</summary>
public sealed record PublishedResponse(string Path, string Variant, string Sha256, IReadOnlyList<PublishedConflict> Conflicts);

/// <summary>Element-level comparison of a published response with a case's oracle.</summary>
/// <param name="Expected">Expected conflicts of the case.</param>
/// <param name="Reported">Conflicts the response reports.</param>
/// <param name="Matched">Maximum one-to-one matching under the element-level rule.</param>
/// <param name="MissedIds">Expected conflicts without a match.</param>
public sealed record ElementLevelScore(int Expected, int Reported, int Matched, IReadOnlyList<string> MissedIds);

/// <summary>
/// The <c>reference-original</c> arm: the published method's own input
/// preparation and prompt, reproduced from the pinned source, next to — never
/// instead of — the controlled arms.
///
/// What is reproduced: the upstream model cleaning and change-report
/// cleaning (both intentionally lossy: diagrams, most properties and several
/// attributes are removed), the instructions, the lexicon rendering and the
/// user prompt of the case series. What is not reproduced: the model. The
/// publication used a dated GPT-4o snapshot through an assistants API; a run
/// of this arm on any other model reproduces the input and the protocol, not
/// the published result. Without a real provider this arm is NOT_RUN — a mock
/// answer would mean nothing.
///
/// The port follows the upstream helper scripts step by step, including the
/// places where their behaviour is an accident of the libraries they use
/// (namespace prefixes rewritten to <c>ns0</c>, empty elements written with a
/// space before <c>/&gt;</c>). Where an input would need behaviour that is not
/// reproduced here (backslash escapes in the model file, control characters
/// in attribute values) the port refuses rather than approximating.
/// </summary>
public static partial class ReferenceOriginal
{
    public const string Method = "reference-original";

    /// <summary>Version of this port of the upstream preprocessing.</summary>
    public const string AdapterVersion = "reference-original-v1";

    /// <summary>Upstream files this arm reads (besides the case inputs).</summary>
    public static readonly IReadOnlyList<string> SourceFiles = new[]
    {
        "lexicon/lexicon.json", "response_schema.json", "llm_conflict_detection.ipynb",
        "lib/llm_model_processing.py", "lib/llm_diff_report_gen.py", "lib/llm_request.py"
    };

    // ---------------------------------------------------------------- configuration

    public static ReferenceOriginalConfig LoadConfig(OriginalSource source)
    {
        var notebook = JsonNode.Parse(File.ReadAllText(Path.Combine(source.Root, "llm_conflict_detection.ipynb")))!;
        var code = string.Join("\n", notebook["cells"]!.AsArray()
            .Where(c => c!["cell_type"]!.GetValue<string>() == "code")
            .Select(c => string.Concat(c!["source"]!.AsArray().Select(l => l!.GetValue<string>()))));

        var lexicon = PythonJson.Dumps(JsonNode.Parse(File.ReadAllText(Path.Combine(source.Root, "lexicon", "lexicon.json"))));
        var baseInstr = StringLiteral(code, "base_instr");
        var lexiconInstr = StringLiteral(code, "lexicon_instr").Replace("{lexicon_json}", lexicon, StringComparison.Ordinal);
        var specifying = StringLiteral(code, "specifying_instr");
        var final = StringLiteral(code, "final_instr");

        var template = SeriesPromptPattern().Match(code);
        if (!template.Success)
        {
            throw new InvalidDataException("The case-series user prompt was not found in the notebook.");
        }

        return new ReferenceOriginalConfig(
            ListLiteral(code, "attributes_to_remove"),
            ListLiteral(code, "diff_report_attr_to_remove"),
            QuotedAssignment(code, "openai_model_ver"),
            NumberArgument(code, "temperature"),
            NumberArgument(code, "top_p"),
            string.Join("\n", baseInstr, lexiconInstr, specifying, final),
            string.Join("\n", baseInstr, specifying, final),
            template.Groups[1].Value,
            File.ReadAllText(Path.Combine(source.Root, "response_schema.json")));
    }

    private static string StringLiteral(string code, string name)
    {
        var match = Regex.Match(code, $@"^{Regex.Escape(name)}\s*=\s*f?""((?:[^""\\]|\\.)*)""\s*$", RegexOptions.Multiline);
        if (!match.Success)
        {
            throw new InvalidDataException($"'{name}' was not found in the notebook.");
        }

        var value = match.Groups[1].Value;
        if (value.Contains('\\'))
        {
            throw new NotSupportedException($"'{name}' contains escape sequences; they are not interpreted by this port.");
        }

        return value;
    }

    private static IReadOnlyList<string> ListLiteral(string code, string name)
    {
        var match = Regex.Match(code, $@"^{Regex.Escape(name)}\s*=\s*\[([^\]]*)\]", RegexOptions.Multiline);
        if (!match.Success)
        {
            throw new InvalidDataException($"'{name}' was not found in the notebook.");
        }

        return Regex.Matches(match.Groups[1].Value, @"""([^""]*)""").Select(m => m.Groups[1].Value).ToList();
    }

    private static string QuotedAssignment(string code, string name)
    {
        var match = Regex.Match(code, $@"^{Regex.Escape(name)}\s*=\s*'([^']*)'", RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value : throw new InvalidDataException($"'{name}' was not found in the notebook.");
    }

    private static string NumberArgument(string code, string name)
    {
        var match = Regex.Match(code, $@"\b{Regex.Escape(name)}\s*=\s*([0-9.]+)");
        return match.Success ? match.Groups[1].Value : throw new InvalidDataException($"'{name}' was not found in the notebook.");
    }

    [GeneratedRegex(@"def run_test_cases.*?usr_prompt = f""""""(.*?)""""""", RegexOptions.Singleline)]
    private static partial Regex SeriesPromptPattern();

    // ---------------------------------------------------------------- prompts

    /// <summary>Builds the prompt of one published case, with or without the lexicon ("primed" / "plain").</summary>
    public static ReferencePrompt BuildPrompt(OriginalSource source, ReferenceOriginalConfig config, string caseDirectory, bool primed)
    {
        var folder = Path.Combine(source.Root, "evaluation_examples", caseDirectory.Replace('/', Path.DirectorySeparatorChar));
        var model = CleanModel(Path.Combine(folder, "base.xml"), config.ModelAttributesToRemove);
        var diffA = CleanDiff(Path.Combine(folder, "diff1.xml"), config.DiffAttributesToRemove);
        var diffB = CleanDiff(Path.Combine(folder, "diff2.xml"), config.DiffAttributesToRemove);
        var user = config.UserPromptTemplate
            .Replace("{c}", model, StringComparison.Ordinal)
            .Replace("{diff1}", diffA, StringComparison.Ordinal)
            .Replace("{diff2}", diffB, StringComparison.Ordinal);
        var system = primed ? config.PrimedInstructions : config.PlainInstructions;
        return new ReferencePrompt(caseDirectory, primed ? "primed" : "plain", system, user, Canonical.Sha256(system), Canonical.Sha256(user),
            model.Length, diffA.Length, diffB.Length, TokenEstimator.Estimate(system) + TokenEstimator.Estimate(user));
    }

    // ---------------------------------------------------------------- upstream model cleaning

    /// <summary>
    /// Port of the upstream <c>extract_model_definition_from_xml</c>: takes the
    /// content of <c>uml:Model</c>, removes the listed attributes, and
    /// minifies. Namespaced attributes come out with the prefix <c>ns0</c>, as
    /// they do upstream.
    /// </summary>
    public static string CleanModel(string path, IReadOnlyList<string> attributesToRemove)
    {
        // Upstream reads the file with a byte-per-character decoding; every byte maps to one character.
        var content = Encoding.Latin1.GetString(File.ReadAllBytes(path)).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var match = Regex.Match(content, @"<uml:Model.*?>(.*?)</uml:Model>", RegexOptions.Singleline);
        if (!match.Success)
        {
            throw new InvalidDataException("No <uml:Model> element found!");
        }

        var inner = match.Groups[1].Value.Trim();
        if (inner.Contains('\\'))
        {
            throw new NotSupportedException("The model contains backslashes; upstream interprets them as escape sequences, which this port does not reproduce.");
        }

        var wrapped = $"<umlModel>{inner}</umlModel>";
        if (!wrapped.Contains("xmlns:xmi", StringComparison.Ordinal))
        {
            wrapped = wrapped.Replace("<packagedElement",
                "<packagedElement xmlns:xmi=\"http://www.omg.org/XMI\" xmlns:uml=\"http://www.omg.org/spec/UML\"", StringComparison.Ordinal);
        }

        var root = XElement.Parse(wrapped, LoadOptions.PreserveWhitespace);
        var builder = new StringBuilder();
        WriteElementTreeStyle(root, builder, attributesToRemove.ToHashSet(StringComparer.Ordinal));
        return Minify(builder.ToString());
    }

    /// <summary>Serializes the way the upstream XML library does after its attribute cleaning.</summary>
    private static void WriteElementTreeStyle(XElement element, StringBuilder builder, HashSet<string> remove)
    {
        if (element.Name.Namespace != XNamespace.None)
        {
            throw new NotSupportedException($"Namespaced element <{element.Name}> inside the model is not handled by this port.");
        }

        builder.Append('<').Append(element.Name.LocalName);
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue; // declarations are dropped upstream by a regular expression
            }

            string name;
            if (attribute.Name.Namespace == XNamespace.None)
            {
                if (remove.Contains(attribute.Name.LocalName))
                {
                    continue;
                }

                name = attribute.Name.LocalName;
            }
            else if (attribute.Name.NamespaceName == "http://www.omg.org/XMI")
            {
                name = "ns0:" + attribute.Name.LocalName; // the only foreign namespace: the library's first generated prefix
            }
            else
            {
                throw new NotSupportedException($"Attribute namespace '{attribute.Name.NamespaceName}' is not handled by this port.");
            }

            builder.Append(' ').Append(name).Append("=\"").Append(EscapeAttribute(attribute.Value, true)).Append('"');
        }

        if (!element.Nodes().Any(n => n is XElement or XText))
        {
            builder.Append(" />");
            return;
        }

        builder.Append('>');
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XElement child:
                    WriteElementTreeStyle(child, builder, remove);
                    break;
                case XText text:
                    builder.Append(text.Value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
                        .Replace(">", "&gt;", StringComparison.Ordinal));
                    break;
            }
        }

        builder.Append("</").Append(element.Name.LocalName).Append('>');
    }

    private static string EscapeAttribute(string value, bool refuseControl)
    {
        if (refuseControl && value.IndexOfAny(new[] { '\r', '\n', '\t' }) >= 0)
        {
            throw new NotSupportedException("An attribute value contains a line break or tab; its upstream rendering is library-version dependent.");
        }

        return value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
    }

    /// <summary>Upstream <c>minify_xml</c>: drop newlines, trim, drop whitespace between tags.</summary>
    private static string Minify(string xml) => Regex.Replace(xml.Replace("\n", "", StringComparison.Ordinal).Trim(), @">\s+<", "><");

    // ---------------------------------------------------------------- upstream change-report cleaning

    /// <summary>
    /// Port of the upstream <c>clean_diff_report</c>: keeps the <c>changes</c>
    /// subtree, removes the listed attributes from everything but
    /// <c>property</c> elements, drops the property lists of new elements, all
    /// diagrams, every property except Name / Type / TypeString, the
    /// ReferenceData package and repeated identical siblings, then minifies.
    /// </summary>
    public static string CleanDiff(string path, IReadOnlyList<string> attributesToRemove)
    {
        var document = SafeXml.Load(path, preserveWhitespace: true);
        XNamespace ns = "http://www.lieberlieber.com";
        var changes = document.Root?.Element(ns + "changes") ?? throw new InvalidDataException("No <changes> element found in the XML file.");

        var remove = attributesToRemove.ToHashSet(StringComparer.Ordinal);
        foreach (var element in changes.DescendantsAndSelf())
        {
            if (element.Name.LocalName != "property")
            {
                element.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.Namespace == XNamespace.None && remove.Contains(a.Name.LocalName)).Remove();
            }
        }

        // Elements that have any content upstream (even only whitespace) are never written in the empty form.
        var hadContent = changes.DescendantsAndSelf().Where(e => e.Nodes().Any(n => n is XElement or XText)).ToHashSet();
        Filter(changes);

        var builder = new StringBuilder();
        WriteDom(changes, builder, hadContent);
        return Minify(builder.ToString());
    }

    private static void Filter(XElement element)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in element.Elements().ToList())
        {
            var tag = child.Name.LocalName;
            if (tag == "changedProperties" && element.Attribute("diffState")?.Value == "New")
            {
                child.Remove();
                continue;
            }

            if (tag == "diagram")
            {
                child.Remove();
                continue;
            }

            if (tag == "property" && child.Attribute("name")?.Value is not ("Name" or "Type" or "EA Specifics 1.0::TypeString"))
            {
                child.Remove();
                continue;
            }

            if (tag == "package" && child.Attribute("qualifiedName")?.Value == "ReferenceData")
            {
                child.Remove();
                continue;
            }

            // Identical siblings (same tag, same attribute set) are kept once.
            var key = tag + "\u0001" + string.Join("\u0001", child.Attributes().Where(a => !a.IsNamespaceDeclaration)
                .Select(a => a.Name.LocalName + "\u0002" + a.Value).OrderBy(x => x, StringComparer.Ordinal));
            if (!seen.Add(key))
            {
                child.Remove();
            }
            else
            {
                Filter(child);
            }
        }
    }

    private static void WriteDom(XElement element, StringBuilder builder, HashSet<XElement> hadContent)
    {
        builder.Append('<').Append(element.Name.LocalName);
        foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
        {
            if (attribute.Name.Namespace != XNamespace.None)
            {
                throw new NotSupportedException($"Namespaced attribute '{attribute.Name}' inside <changes> is not handled by this port.");
            }

            builder.Append(' ').Append(attribute.Name.LocalName).Append("=\"").Append(EscapeAttribute(attribute.Value, true)).Append('"');
        }

        if (!hadContent.Contains(element))
        {
            builder.Append("/>");
            return;
        }

        builder.Append('>');
        foreach (var child in element.Elements())
        {
            WriteDom(child, builder, hadContent);
        }

        if (element.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
        {
            throw new NotSupportedException("Text content inside <changes> is not handled by this port.");
        }

        builder.Append("</").Append(element.Name.LocalName).Append('>');
    }

    // ---------------------------------------------------------------- published responses

    /// <summary>The published response files of a case directory (primed and plain where present).</summary>
    public static IReadOnlyList<PublishedResponse> ReadPublishedResponses(OriginalSource source, string caseDirectory)
    {
        var folder = Path.Combine(source.Root, "evaluation_examples", caseDirectory.Replace('/', Path.DirectorySeparatorChar));
        var responses = new List<PublishedResponse>();
        foreach (var file in Directory.GetFiles(folder, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var variant = name.Contains("plain", StringComparison.Ordinal) ? "plain" : name.Contains("primed", StringComparison.Ordinal) ? "primed" : "unknown";
            var hash = OriginalCaseLibrary.Hash(file, $"evaluation_examples/{caseDirectory}/{name}");
            var conflicts = new List<PublishedConflict>();
            if (JsonNode.Parse(File.ReadAllText(file))?["conflicts"] is JsonArray array)
            {
                foreach (var conflict in array)
                {
                    var classification = conflict?["classification"];
                    var raw = (conflict?["conflicting_elements_ids"] as JsonArray)?.Select(i => i?.ToString() ?? "").ToList() ?? new List<string>();
                    var options = (conflict?["resolution_options"] as JsonArray)?
                        .Select(o => o?["action"]?.ToString() ?? "").Select(a => new SuggestedOption(ClassifyOption(a), a)).ToList() ?? new List<SuggestedOption>();
                    conflicts.Add(new PublishedConflict(
                        classification?["conflict_group"]?.ToString(), classification?["conflict_origin"]?.ToString(),
                        classification?["conflict_concern"]?.ToString(), raw,
                        raw.Select(UmlGraph.NormalizeGuid).Where(g => g is not null).Select(g => g!).Distinct(StringComparer.Ordinal).ToList(), options));
                }
            }

            responses.Add(new PublishedResponse(hash.Path, variant, hash.Sha256, conflicts));
        }

        return responses;
    }

    /// <summary>
    /// Maps a published option text to the publication's vocabulary. The
    /// mapping is lexical and deliberately narrow; anything it does not
    /// recognize is OTHER. Options are suggestions — the original method
    /// executes none of them.
    /// </summary>
    public static string ClassifyOption(string action)
    {
        var text = action.ToLowerInvariant();
        var a = Regex.IsMatch(text, @"\bdiff[_ ]a\b");
        var b = Regex.IsMatch(text, @"\bdiff[_ ]b\b");
        if (Regex.IsMatch(text, @"\bboth\b") || (a && b))
        {
            return "KA,B";
        }

        if (a && Regex.IsMatch(text, @"\b(keep|retain|accept|use|apply|prefer)\b"))
        {
            return "KA";
        }

        if (b && Regex.IsMatch(text, @"\b(keep|retain|accept|use|apply|prefer)\b"))
        {
            return "KB";
        }

        return Regex.IsMatch(text, @"\b(consult|discuss|manual|custom|review|clarif)") ? "C" : "OTHER";
    }

    /// <summary>
    /// Element-level scoring of a published response against a case oracle.
    /// The original method reports element ids, not operations, so the
    /// operation-evidence rule cannot be applied; this weaker, separately
    /// reported rule credits a reported conflict for an expected one when it
    /// cites every element the expectation names. Assignment is one-to-one.
    /// </summary>
    public static ElementLevelScore ScoreElements(CaseOracle oracle, PublishedResponse response)
    {
        var expected = oracle.Conflicts.Select(c => new EvidenceItem("", null, Array.Empty<string>(), Array.Empty<string>(), c.Elements, c.Id)
        {
            Alternatives = c.Alternatives.Select(a => new EvidenceAlternative(Array.Empty<string>(), Array.Empty<string>(), a.Elements)).ToList()
        }).ToList();
        var observed = response.Conflicts.Select((c, i) => new EvidenceItem("", null, Array.Empty<string>(), Array.Empty<string>(), c.ElementGuids, $"#{i}")).ToList();
        var (score, matches) = EvidenceScorer.ScoreWithMatches(expected, observed);
        var matched = matches.Values.ToHashSet();
        return new ElementLevelScore(expected.Count, observed.Count, score.Tp,
            expected.Where((_, i) => !matched.Contains(i)).Select(e => e.Id!).ToList());
    }

    /// <summary>
    /// Rendering of JSON the way the upstream code embeds the lexicon
    /// (<c>json.dumps</c> defaults: <c>", "</c> and <c>": "</c> separators,
    /// non-ASCII characters escaped, key order preserved).
    /// </summary>
    public static class PythonJson
    {
        public static string Dumps(JsonNode? node)
        {
            var builder = new StringBuilder();
            Write(node, builder);
            return builder.ToString();
        }

        private static void Write(JsonNode? node, StringBuilder builder)
        {
            switch (node)
            {
                case null:
                    builder.Append("null");
                    break;
                case JsonObject obj:
                    builder.Append('{');
                    var first = true;
                    foreach (var (key, value) in obj)
                    {
                        builder.Append(first ? "" : ", ");
                        first = false;
                        WriteString(key, builder);
                        builder.Append(": ");
                        Write(value, builder);
                    }

                    builder.Append('}');
                    break;
                case JsonArray array:
                    builder.Append('[');
                    for (var i = 0; i < array.Count; i++)
                    {
                        builder.Append(i == 0 ? "" : ", ");
                        Write(array[i], builder);
                    }

                    builder.Append(']');
                    break;
                case JsonValue value:
                    switch (value.GetValueKind())
                    {
                        case JsonValueKind.String:
                            WriteString(value.GetValue<string>(), builder);
                            break;
                        case JsonValueKind.True:
                            builder.Append("true");
                            break;
                        case JsonValueKind.False:
                            builder.Append("false");
                            break;
                        case JsonValueKind.Number when value.TryGetValue<long>(out var integer):
                            builder.Append(integer.ToString(CultureInfo.InvariantCulture));
                            break;
                        default:
                            throw new NotSupportedException("Non-integer numbers are not rendered by this port.");
                    }

                    break;
            }
        }

        private static void WriteString(string text, StringBuilder builder)
        {
            builder.Append('"');
            foreach (var c in text)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c > 0x7e)
                        {
                            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }

                        break;
                }
            }

            builder.Append('"');
        }
    }
}

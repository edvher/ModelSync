using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelSync.Research.Analysis;

/// <summary>
/// A strict validator for the JSON-Schema subset used by the research kit's
/// response schemas: <c>type</c> (single or list), <c>properties</c>,
/// <c>required</c>, <c>additionalProperties: false</c>, <c>enum</c> and
/// <c>items</c>. Structured-output features of providers differ; the host
/// therefore validates every response itself and never trusts a provider to
/// have enforced the schema.
/// </summary>
public static class JsonSchemaLite
{
    /// <summary>Validates a value against a schema; returns the list of violations (empty = valid).</summary>
    public static IReadOnlyList<string> Validate(JsonNode? value, JsonNode schema)
    {
        var errors = new List<string>();
        Validate(value, schema.AsObject(), "$", errors);
        return errors;
    }

    private static void Validate(JsonNode? value, JsonObject schema, string path, List<string> errors)
    {
        if (schema["type"] is { } typeNode)
        {
            var allowed = typeNode is JsonArray list
                ? list.Select(t => t!.GetValue<string>()).ToList()
                : new List<string> { typeNode.GetValue<string>() };
            if (!allowed.Any(type => IsType(value, type)))
            {
                errors.Add($"{path}: expected {string.Join("|", allowed)}");
                return;
            }
        }

        if (schema["enum"] is JsonArray options)
        {
            var actual = Canonical.SerializeNode(value);
            if (!options.Any(option => Canonical.SerializeNode(option) == actual))
            {
                errors.Add($"{path}: value {actual} is not one of the allowed values");
            }
        }

        if (value is JsonObject obj)
        {
            var properties = schema["properties"] as JsonObject;
            if (schema["required"] is JsonArray required)
            {
                foreach (var name in required.Select(r => r!.GetValue<string>()))
                {
                    if (!obj.ContainsKey(name))
                    {
                        errors.Add($"{path}: missing required property '{name}'");
                    }
                }
            }

            var closed = schema["additionalProperties"] is JsonValue flag && flag.TryGetValue<bool>(out var allowedExtra) && !allowedExtra;
            foreach (var (name, child) in obj)
            {
                if (properties is not null && properties[name] is JsonObject childSchema)
                {
                    Validate(child, childSchema, $"{path}.{name}", errors);
                }
                else if (closed)
                {
                    errors.Add($"{path}: unexpected property '{name}'");
                }
            }
        }

        if (value is JsonArray array && schema["items"] is JsonObject itemSchema)
        {
            for (var i = 0; i < array.Count; i++)
            {
                Validate(array[i], itemSchema, $"{path}[{i}]", errors);
            }
        }
    }

    private static bool IsType(JsonNode? value, string type) => type switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out _),
        _ => false
    };
}

/// <summary>
/// The versioned text contracts shipped with the research kit and embedded in
/// this assembly: response schemas and prompt templates. Each artifact is
/// addressed by name and carries a content hash that is logged with every
/// call, so a result can always be traced to the exact prompt and schema.
/// </summary>
public static class ResearchContracts
{
    public const string AnalysisSchema = "schemas/analysis.schema.json";
    public const string MandatoryDecisionSchema = "schemas/mandatory-decision.schema.json";
    public const string SemanticDecisionSchema = "schemas/semantic-decision.schema.json";

    public const string AnalysisPrompt = "prompts/semantic-analysis.md";
    public const string MandatoryPrompt = "prompts/mandatory-resolution.md";
    public const string SemanticPrompt = "prompts/semantic-resolution.md";

    public const string DefaultLexicon = "lexicon/placeholder-lexicon-v0.json";

    // ---- Version 2 (optimization study). The first-study contracts above are never edited.
    public const string AnalysisSchemaV2 = "v2/schemas/analysis-v2.schema.json";
    public const string DiscoverySchema = "v2/schemas/discovery-v1.schema.json";
    public const string RefinementSchema = "v2/schemas/refinement-v1.schema.json";
    public const string MandatoryDecisionSchemaV2 = "v2/schemas/mandatory-decision-v2.schema.json";
    public const string SemanticDecisionSchemaV2 = "v2/schemas/semantic-decision-v2.schema.json";
    public const string AnalysisPromptV2 = "v2/prompts/semantic-analysis-v2.md";
    public const string DiscoveryPrompt = "v2/prompts/global-discovery-v1.md";
    public const string RefinementPrompt = "v2/prompts/evidence-refinement-v1.md";
    public const string MandatoryPromptV2 = "v2/prompts/mandatory-resolution-v2.md";
    public const string SemanticPromptV2 = "v2/prompts/semantic-resolution-v2.md";

    /// <summary>The lexicon with category definitions only: no example, so none taken from a benchmark family.</summary>
    public const string CategoryOnlyLexicon = "lexicon/category-only-lexicon-v1.json";

    private static readonly Dictionary<string, string> Cache = new(StringComparer.Ordinal);

    /// <summary>Reads an embedded contract by its logical name.</summary>
    public static string Read(string name)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var text))
            {
                return text;
            }

            using var stream = typeof(ResearchContracts).GetTypeInfo().Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Embedded research contract '{name}' is missing.");
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
            Cache[name] = text;
            return text;
        }
    }

    /// <summary>Short content hash of an embedded contract.</summary>
    public static string Hash(string name) => Canonical.Sha256(Read(name))[..16];

    /// <summary>Hashes of every prompt and schema, for run manifests.</summary>
    public static IReadOnlyDictionary<string, string> Hashes() => new[]
        {
            AnalysisSchema, MandatoryDecisionSchema, SemanticDecisionSchema,
            AnalysisPrompt, MandatoryPrompt, SemanticPrompt, DefaultLexicon,
            AnalysisSchemaV2, DiscoverySchema, RefinementSchema, MandatoryDecisionSchemaV2, SemanticDecisionSchemaV2,
            AnalysisPromptV2, DiscoveryPrompt, RefinementPrompt, MandatoryPromptV2, SemanticPromptV2, CategoryOnlyLexicon
        }
        .ToDictionary(name => name, Hash, StringComparer.Ordinal);
}

/// <summary>One category of the conflict lexicon.</summary>
public sealed record LexiconEntry(string Id, string Kind, string Name, string Description);

/// <summary>
/// The conflict lexicon given to the analyst and used to validate reported
/// categories. The embedded default is a clearly labelled placeholder derived
/// from the category names in the paper proposal — it is not the published
/// lexicon and must be replaced before any final experiment.
/// </summary>
public sealed record Lexicon(string Id, string Version, string Status, IReadOnlyList<LexiconEntry> Entries)
{
    /// <summary>The category every analyst may use when no entry fits.</summary>
    public const string Unknown = "UNKNOWN";

    /// <summary>Canonical JSON of the lexicon as sent to the analyst.</summary>
    public string Json => Canonical.Serialize(new { lexiconId = Id, version = Version, entries = Entries, fallbackType = Unknown });

    /// <summary>Content hash logged with every run.</summary>
    public string ContentHash => Canonical.Sha256(Json)[..16];

    /// <summary>True for a known entry id or <see cref="Unknown"/>.</summary>
    public bool IsKnownType(string type) => type == Unknown || Entries.Any(e => e.Id == type);

    /// <summary>The embedded placeholder lexicon.</summary>
    public static Lexicon Default() => Parse(ResearchContracts.Read(ResearchContracts.DefaultLexicon));

    /// <summary>
    /// The embedded category-only variant: the same category ids with abstract definitions and no
    /// examples (see <c>research/lexicon/README.md</c> for the contamination audit behind it).
    /// </summary>
    public static Lexicon CategoryOnly() => Parse(ResearchContracts.Read(ResearchContracts.CategoryOnlyLexicon));

    /// <summary>Loads a lexicon file (same shape as the embedded one).</summary>
    public static Lexicon Load(string path) => Parse(File.ReadAllText(path));

    private static Lexicon Parse(string json)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        var entries = node["entries"]!.AsArray().Select(e => new LexiconEntry(
            e!["id"]!.GetValue<string>(), e["kind"]!.GetValue<string>(),
            e["name"]!.GetValue<string>(), e["description"]!.GetValue<string>())).ToList();
        return new Lexicon(node["id"]!.GetValue<string>(), node["version"]!.GetValue<string>(),
            node["status"]?.GetValue<string>() ?? "", entries);
    }
}

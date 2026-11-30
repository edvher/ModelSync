using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ModelSync.Research;

/// <summary>
/// Canonical JSON and hashing helpers.
///
/// Every artifact the research pipeline pins — candidate ids, context
/// payloads, plan ids, preview hashes, prompt hashes — is derived from a
/// canonical JSON rendering: object keys sorted ordinally, no insignificant
/// whitespace, arrays in their meaningful order. The same logical value
/// therefore always yields the same bytes and the same hash, independent of
/// dictionary iteration order or the GUIDs of a particular run.
/// </summary>
public static class Canonical
{
    /// <summary>Shared serializer options: camelCase, enums as strings, nulls kept, no HTML escaping.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false
    };

    /// <summary>Indented variant for files meant to be read by humans.</summary>
    public static readonly JsonSerializerOptions JsonIndented = new(Json) { WriteIndented = true };

    /// <summary>Serializes any value to canonical JSON (sorted keys, compact).</summary>
    public static string Serialize(object? value)
    {
        var node = value as JsonNode ?? JsonSerializer.SerializeToNode(value, Json);
        return SerializeNode(node);
    }

    /// <summary>Canonical rendering of an existing JSON tree.</summary>
    public static string SerializeNode(JsonNode? node)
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
            {
                builder.Append('{');
                var first = true;
                foreach (var pair in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append(JsonSerializer.Serialize(pair.Key, Json)).Append(':');
                    Write(pair.Value, builder);
                }

                builder.Append('}');
                break;
            }

            case JsonArray array:
            {
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    Write(array[i], builder);
                }

                builder.Append(']');
                break;
            }

            default:
                builder.Append(node.ToJsonString(Json));
                break;
        }
    }

    /// <summary>Lower-case hex SHA-256 of a UTF-8 string.</summary>
    public static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>A short stable identifier: the first <paramref name="length"/> hex digits of the canonical hash.</summary>
    public static string ShortHash(object? value, int length = 24) => Sha256(Serialize(value))[..length];

    /// <summary>
    /// A deterministic GUID derived from a name. Used for resolution operation
    /// ids and transaction ids so that composing the same decisions on the same
    /// frozen heads always yields the same operations — the basis of
    /// idempotent publishing.
    /// </summary>
    public static Guid DeterministicGuid(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        return new Guid(hash.AsSpan(0, 16));
    }
}

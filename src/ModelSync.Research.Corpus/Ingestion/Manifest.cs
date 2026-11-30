using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace ModelSync.Research.Corpus.Ingestion;

/// <summary>One annotated model of the dataset's metadata database (<c>models JOIN metadata</c>).</summary>
public sealed record MetadataRow(string Id, string Repo, string Filename, string Metadata, string? Json);

/// <summary>
/// The content of <c>ecore.db</c> that the evaluation uses. The database is
/// untrusted input: it is copied to a private temporary file first and that
/// copy is opened read-only, so the source can neither be modified nor lock,
/// and no journal file is ever created next to the dataset.
/// </summary>
public sealed class MetadataDatabase
{
    public required string Sha256 { get; init; }
    public required string SourcePath { get; init; }

    /// <summary>Number of rows in <c>models</c> — every registered model, annotated or not. Never a denominator.</summary>
    public required int ModelsRows { get; init; }

    public required int MetadataRows { get; init; }

    /// <summary>Annotated models by id.</summary>
    public required IReadOnlyDictionary<string, MetadataRow> Annotated { get; init; }

    /// <summary>Ids registered in <c>models</c> (annotated or not).</summary>
    public required IReadOnlySet<string> RegisteredIds { get; init; }

    public static MetadataDatabase Load(CorpusSource source, string databasePath)
    {
        var bytes = source.Read(databasePath);
        var directory = Path.Combine(Path.GetTempPath(), "modelsync-corpus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var copy = Path.Combine(directory, "ecore.db");
        try
        {
            File.WriteAllBytes(copy, bytes);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = copy,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var connection = new SqliteConnection(connectionString);
            connection.Open();

            var tables = new HashSet<string>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    tables.Add(reader.GetString(0));
                }
            }

            if (!tables.Contains("models") || !tables.Contains("metadata"))
            {
                throw new CorpusFormatException($"'{databasePath}' has no 'models' and 'metadata' tables (found: {string.Join(", ", tables.OrderBy(t => t, StringComparer.Ordinal))}).");
            }

            var registered = new HashSet<string>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT id FROM models";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    registered.Add(reader.GetString(0));
                }
            }

            int metadataRows;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM metadata";
                metadataRows = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }

            var annotated = new Dictionary<string, MetadataRow>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                // The schema as shipped: plural 'models', and the annotations in 'metadata'.
                command.CommandText =
                    "SELECT mo.id, mo.repo, mo.filename, mm.metadata, mm.json " +
                    "FROM models AS mo JOIN metadata AS mm ON mo.id = mm.id ORDER BY mo.id";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var row = new MetadataRow(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4));
                    annotated[row.Id] = row;
                }
            }

            return new MetadataDatabase
            {
                Sha256 = CorpusSource.Sha256(bytes),
                SourcePath = databasePath,
                ModelsRows = registered.Count,
                MetadataRows = metadataRows,
                Annotated = annotated,
                RegisteredIds = registered
            };
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary copy is harmless; the source was never touched.
            }
        }
    }
}

/// <summary>One line of <c>dataset-manifest.jsonl</c>.</summary>
public sealed record ManifestEntry(
    string ModelId,
    string ArchiveRelativePath,
    string Repo,
    string Filename,
    string Sha256,
    long SizeBytes,
    bool Annotated,
    string? Metadata,
    string? AnnotationsJson)
{
    /// <summary>The path of the entry inside its source (wrapper included); not part of the manifest.</summary>
    public string SourcePath { get; init; } = string.Empty;
}

/// <summary>
/// The cross-check of the raw file inventory against the metadata database.
/// Mismatches are listed, never dropped; <see cref="Verified"/> is what strict
/// mode requires.
/// </summary>
public sealed class IdentityCheck
{
    public int RawEcoreFiles { get; set; }
    public int? ModelsRows { get; set; }
    public int? MetadataRows { get; set; }
    public int? AnnotatedJoinRows { get; set; }
    public List<string> RawWithoutMetadata { get; } = new();
    public List<string> MetadataWithoutRaw { get; } = new();
    public List<string> RawWithoutModelsRow { get; } = new();
    public List<string> RepoFilenameMismatches { get; } = new();
    public List<string> InvalidAnnotationJson { get; } = new();
    public int DistinctContentHashes { get; set; }
    public int FilesWithDuplicateContent { get; set; }
    public bool MetadataAvailable { get; set; }

    /// <summary>Set when the input is the pinned v0.9.4 archive: the count it must have.</summary>
    public int? PinnedExpectedCount { get; set; }

    public bool PinnedExpectationMet => PinnedExpectedCount is null || PinnedExpectedCount == RawEcoreFiles;

    public bool Verified =>
        MetadataAvailable && PinnedExpectationMet && RawWithoutMetadata.Count == 0 && MetadataWithoutRaw.Count == 0 &&
        RawWithoutModelsRow.Count == 0 && RepoFilenameMismatches.Count == 0;

    public int MismatchCount =>
        RawWithoutMetadata.Count + MetadataWithoutRaw.Count + RawWithoutModelsRow.Count + RepoFilenameMismatches.Count;
}

/// <summary>The stable inventory of a corpus and everything known about where it came from.</summary>
public sealed class DatasetManifest
{
    /// <summary>The pinned inputs of the v0.9.4 evaluation. Other inputs are processed, but without an expected count.</summary>
    public const string PinnedDatasetSha256 = "e2f435e5f07c1a66cad5098a19729d1a1bc9e055150e070812ec6e93221bf1af";
    public const string PinnedMetadataSourceSha256 = "1269d41b4bf6ad18b9d583589c177a988ec4c88fe3dc769e974b0c6278f7fb3a";
    public const int PinnedEcoreCount = 5475;

    public required IReadOnlyList<ManifestEntry> Entries { get; init; }
    public required IdentityCheck Identity { get; init; }
    public required string DatasetKind { get; init; }
    public string? DatasetSha256 { get; init; }
    public string? RawWrapper { get; init; }
    public string? MetadataSourceKind { get; init; }
    public string? MetadataSourceSha256 { get; init; }
    public string? MetadataDatabasePath { get; init; }
    public string? MetadataDatabaseSha256 { get; init; }

    /// <summary>The dataset's own copy of the database, when a separate metadata source was given, for comparison.</summary>
    public string? DatasetDatabaseSha256 { get; init; }

    /// <summary>Provenance documents found in the metadata source (README, LICENSE, CITATION), by name with hash.</summary>
    public SortedDictionary<string, string> ProvenanceDocuments { get; init; } = new(StringComparer.Ordinal);

    /// <summary>SHA-256 over the manifest lines: one identity for the corpus, whatever container it came in.</summary>
    public required string ManifestSha256 { get; init; }

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Builds the manifest. The primary corpus is the raw <c>.ecore</c> inventory;
    /// the database only annotates and cross-checks it.
    /// </summary>
    public static DatasetManifest Build(CorpusSource dataset, CorpusSource? metadataSource, CancellationToken cancellation = default)
    {
        var layout = CorpusLayout.Detect(dataset);
        if (layout.RawPrefix is null)
        {
            throw new CorpusFormatException(
                $"No Ecore corpus found: expected files under '[wrapper/]{CorpusLayout.EcoreDataMarker}' in '{dataset.Location}'.");
        }

        var datasetDatabase = layout.DatabasePath is null ? null : MetadataDatabase.Load(dataset, layout.DatabasePath);
        MetadataDatabase? database = datasetDatabase;
        CorpusLayout? metadataLayout = null;
        if (metadataSource is not null)
        {
            metadataLayout = CorpusLayout.Detect(metadataSource);
            if (metadataLayout.DatabasePath is null)
            {
                throw new CorpusFormatException($"No '{CorpusLayout.DatabaseSuffix}' in metadata source '{metadataSource.Location}'.");
            }

            database = MetadataDatabase.Load(metadataSource, metadataLayout.DatabasePath);
        }

        var rawRoot = layout.RawPrefix + CorpusLayout.RawMarker;
        var dataRoot = layout.RawPrefix + CorpusLayout.EcoreDataMarker;
        var selected = dataset.Entries
            .Where(e => e.Path.StartsWith(dataRoot, StringComparison.Ordinal) && e.Path.EndsWith(".ecore", StringComparison.Ordinal))
            .ToList();

        var identity = new IdentityCheck
        {
            RawEcoreFiles = selected.Count,
            MetadataAvailable = database is not null,
            ModelsRows = database?.ModelsRows,
            MetadataRows = database?.MetadataRows,
            AnnotatedJoinRows = database?.Annotated.Count,
            PinnedExpectedCount = dataset.ArchiveSha256 == PinnedDatasetSha256 ? PinnedEcoreCount : null
        };

        var entries = new ManifestEntry[selected.Count];
        try
        {
            Parallel.For(0, selected.Count, new ParallelOptions { CancellationToken = cancellation }, i => Hash(i));
        }
        catch (AggregateException ex)
        {
            // Surface the first cause (e.g. a rejected member) as itself rather than wrapped by the parallel loop.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.Flatten().InnerExceptions[0]).Throw();
        }

        void Hash(int i)
        {
            var entry = selected[i];
            var id = entry.Path[rawRoot.Length..];
            var bytes = dataset.Read(entry.Path);
            var slash = id.IndexOf('/');
            MetadataRow? row = null;
            database?.Annotated.TryGetValue(id, out row);
            entries[i] = new ManifestEntry(
                id,
                CorpusLayout.RawMarker + id,
                id[..slash],
                id[(slash + 1)..],
                CorpusSource.Sha256(bytes),
                bytes.LongLength,
                row is not null,
                row?.Metadata,
                CanonicalJson(row?.Json))
            {
                SourcePath = entry.Path
            };
        }

        Array.Sort(entries, (a, b) => string.CompareOrdinal(a.ModelId, b.ModelId));

        if (database is not null)
        {
            var rawIds = new HashSet<string>(entries.Select(e => e.ModelId), StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (!database.RegisteredIds.Contains(entry.ModelId))
                {
                    identity.RawWithoutModelsRow.Add(entry.ModelId);
                }

                if (!database.Annotated.TryGetValue(entry.ModelId, out var row))
                {
                    identity.RawWithoutMetadata.Add(entry.ModelId);
                    continue;
                }

                if (row.Repo != entry.Repo || row.Filename != entry.Filename)
                {
                    identity.RepoFilenameMismatches.Add(entry.ModelId);
                }

                if (row.Json is not null && entry.AnnotationsJson is null)
                {
                    identity.InvalidAnnotationJson.Add(entry.ModelId);
                }
            }

            identity.MetadataWithoutRaw.AddRange(database.Annotated.Keys.Where(id => !rawIds.Contains(id)).OrderBy(id => id, StringComparer.Ordinal));
        }

        var groups = entries.GroupBy(e => e.Sha256, StringComparer.Ordinal).ToList();
        identity.DistinctContentHashes = groups.Count;
        identity.FilesWithDuplicateContent = groups.Where(g => g.Count() > 1).Sum(g => g.Count());

        var provenance = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (metadataSource is not null && metadataLayout is not null)
        {
            foreach (var name in new[] { "README.md", "LICENSE.md", "CITATION.cff" })
            {
                var path = metadataLayout.WrapperOfDatabase + name;
                if (metadataSource.Contains(path))
                {
                    provenance[name] = CorpusSource.Sha256(metadataSource.Read(path));
                }
            }
        }

        var lines = new StringBuilder();
        foreach (var entry in entries)
        {
            lines.Append(ToJsonLine(entry)).Append('\n');
        }

        return new DatasetManifest
        {
            Entries = entries,
            Identity = identity,
            DatasetKind = dataset.Kind,
            DatasetSha256 = dataset.ArchiveSha256,
            RawWrapper = layout.RawPrefix,
            MetadataSourceKind = metadataSource?.Kind,
            MetadataSourceSha256 = metadataSource?.ArchiveSha256,
            MetadataDatabasePath = (metadataLayout ?? layout).DatabasePath,
            MetadataDatabaseSha256 = database?.Sha256,
            DatasetDatabaseSha256 = datasetDatabase?.Sha256,
            ProvenanceDocuments = provenance,
            ManifestSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString())))
        };
    }

    /// <summary>Re-serializes annotation JSON with sorted keys so the manifest does not depend on how the database stored it.</summary>
    private static string? CanonicalJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return Sort(JsonNode.Parse(json))?.ToJsonString(Compact);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonNode? Sort(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var sorted = new JsonObject();
                foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal).ToList())
                {
                    sorted[key] = Sort(value?.DeepClone());
                }

                return sorted;
            }

            case JsonArray array:
                return new JsonArray(array.Select(item => Sort(item?.DeepClone())).ToArray());
            default:
                return node?.DeepClone();
        }
    }

    public static string ToJsonLine(ManifestEntry entry)
    {
        var node = new JsonObject
        {
            ["model_id"] = entry.ModelId,
            ["archive_relative_path"] = entry.ArchiveRelativePath,
            ["repo"] = entry.Repo,
            ["filename"] = entry.Filename,
            ["sha256"] = entry.Sha256,
            ["size_bytes"] = entry.SizeBytes,
            ["annotated"] = entry.Annotated,
            ["metadata"] = entry.Metadata,
            ["annotations"] = entry.AnnotationsJson is null ? null : JsonNode.Parse(entry.AnnotationsJson)
        };
        return node.ToJsonString(Compact);
    }

    public void WriteJsonl(string path)
    {
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { NewLine = "\n" };
        foreach (var entry in Entries)
        {
            writer.WriteLine(ToJsonLine(entry));
        }
    }
}

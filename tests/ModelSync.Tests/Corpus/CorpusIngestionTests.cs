using System.IO.Compression;
using ModelSync.Research.Corpus.Ingestion;
using Xunit;

namespace ModelSync.Tests.Corpus;

/// <summary>
/// Dataset ingestion: the manifest is the same for a zip and a directory,
/// identities are full paths, the metadata database only annotates and
/// cross-checks, and unsafe archives are rejected.
/// </summary>
public class CorpusIngestionTests
{
    [Fact]
    public void ZipAndDirectory_WithOrWithoutWrapper_YieldTheIdenticalManifest()
    {
        using var temp = new TempCorpus();
        var files = TempCorpus.StandardFiles();
        var database = temp.CreateDatabase("ecore.db", files.Keys);

        // Same corpus four ways: zip with wrapper, zip in reverse member order, wrapped directory, bare directory.
        var zip = temp.CreateZip("a.zip", files, database);
        var reversed = temp.CreateZip("b.zip", files.Reverse(), database);
        var wrappedDirectory = temp.CreateDirectory("dir-wrapped", files, database);
        var bareDirectory = temp.CreateDirectory("dir-bare", files, database, wrapper: string.Empty);

        var manifests = new[] { zip, reversed, wrappedDirectory, Path.Combine(wrappedDirectory, "modelset"), bareDirectory }
            .Select(location =>
            {
                using var source = CorpusSource.Open(location);
                var manifest = DatasetManifest.Build(source, null);
                var path = temp.PathOf(Guid.NewGuid().ToString("N") + ".jsonl");
                manifest.WriteJsonl(path);
                return (Manifest: manifest, Text: File.ReadAllText(path));
            })
            .ToList();

        Assert.All(manifests, m => Assert.Equal(manifests[0].Text, m.Text));
        Assert.All(manifests, m => Assert.Equal(manifests[0].Manifest.ManifestSha256, m.Manifest.ManifestSha256));
        Assert.All(manifests, m => Assert.True(m.Manifest.Identity.Verified));

        var first = manifests[0].Manifest;
        Assert.Equal("zip", first.DatasetKind);
        Assert.NotNull(first.DatasetSha256);
        Assert.Equal("modelset/", first.RawWrapper);
        Assert.Null(manifests[2].Manifest.DatasetSha256);

        // Sorted by id, ids are the path after raw-data/, and the fields are complete.
        Assert.Equal(files.Keys.OrderBy(k => k, StringComparer.Ordinal), first.Entries.Select(e => e.ModelId));
        var entry = first.Entries[0];
        Assert.Equal("repo-ecore-all/data/alice/lib/model/library.ecore", entry.ModelId);
        Assert.Equal("raw-data/" + entry.ModelId, entry.ArchiveRelativePath);
        Assert.Equal("repo-ecore-all", entry.Repo);
        Assert.Equal("data/alice/lib/model/library.ecore", entry.Filename);
        Assert.Equal(CorpusSource.Sha256(Fixtures.Bytes(Fixtures.Library)), entry.Sha256);
        Assert.Equal(Fixtures.Bytes(Fixtures.Library).Length, entry.SizeBytes);
        Assert.True(entry.Annotated);
        Assert.Equal("category: test", entry.Metadata);
        Assert.Equal("{\"category\":[\"test\"],\"tags\":[\"t\"]}", entry.AnnotationsJson); // keys sorted
        Assert.StartsWith("{\"model_id\":\"repo-ecore-all/data/alice/lib/model/library.ecore\",\"archive_relative_path\":", manifests[0].Text);
    }

    [Fact]
    public void FilesWithTheSameName_AtDifferentPaths_AreDifferentModels()
    {
        using var temp = new TempCorpus();
        var files = TempCorpus.StandardFiles();
        using var source = CorpusSource.Open(temp.CreateZip("a.zip", files, temp.CreateDatabase("ecore.db", files.Keys)));

        var manifest = DatasetManifest.Build(source, null);

        var libraries = manifest.Entries.Where(e => e.ModelId.EndsWith("/library.ecore", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, libraries.Count);
        Assert.NotEqual(libraries[0].ModelId, libraries[1].ModelId);
        Assert.NotEqual(libraries[0].Sha256, libraries[1].Sha256);
        Assert.Equal(4, manifest.Identity.RawEcoreFiles);
    }

    [Fact]
    public void TheModelsTable_IsNeverTheDenominator_AndDerivedRepresentationsAreIgnored()
    {
        using var temp = new TempCorpus();
        var files = TempCorpus.StandardFiles();
        var unannotated = Enumerable.Range(0, 9).Select(i => $"repo-ecore-all/data/zed/unannotated{i}.ecore").ToList();
        using var source = CorpusSource.Open(temp.CreateZip("a.zip", files, temp.CreateDatabase("ecore.db", files.Keys, unannotated)));

        var manifest = DatasetManifest.Build(source, null);

        Assert.Equal(4, manifest.Entries.Count);                 // raw .ecore files only; txt/ is not a model
        Assert.Equal(13, manifest.Identity.ModelsRows);          // registered, mostly unannotated
        Assert.Equal(4, manifest.Identity.MetadataRows);
        Assert.Equal(4, manifest.Identity.AnnotatedJoinRows);
        Assert.True(manifest.Identity.Verified);
        Assert.Null(manifest.Identity.PinnedExpectedCount);      // not the pinned archive: no forced 5,475
        Assert.DoesNotContain(manifest.Entries, e => e.ModelId.Contains("txt/"));
    }

    [Fact]
    public void IdentityMismatches_AreListed_AndFailStrictVerification()
    {
        using var temp = new TempCorpus();
        var files = TempCorpus.StandardFiles();
        var annotated = files.Keys.Where(k => !k.Contains("bob")).Append("repo-ecore-all/data/ghost/missing.ecore").ToList();
        using var source = CorpusSource.Open(temp.CreateZip("a.zip", files, temp.CreateDatabase("ecore.db", annotated)));

        var manifest = DatasetManifest.Build(source, null);

        Assert.False(manifest.Identity.Verified);
        Assert.Equal(new[] { "repo-ecore-all/data/bob/other/library.ecore" }, manifest.Identity.RawWithoutMetadata);
        Assert.Equal(new[] { "repo-ecore-all/data/ghost/missing.ecore" }, manifest.Identity.MetadataWithoutRaw);
        Assert.Equal(new[] { "repo-ecore-all/data/bob/other/library.ecore" }, manifest.Identity.RawWithoutModelsRow);

        // The unannotated file is still in the manifest: nothing is dropped.
        Assert.Equal(4, manifest.Entries.Count);
        Assert.False(manifest.Entries.Single(e => e.ModelId.Contains("bob")).Annotated);
    }

    [Fact]
    public void WithoutAMetadataDatabase_TheManifestIsBuilt_ButNotVerified()
    {
        using var temp = new TempCorpus();
        using var source = CorpusSource.Open(temp.CreateZip("a.zip", TempCorpus.StandardFiles(), databasePath: null));

        var manifest = DatasetManifest.Build(source, null);

        Assert.Equal(4, manifest.Entries.Count);
        Assert.False(manifest.Identity.MetadataAvailable);
        Assert.False(manifest.Identity.Verified);
        Assert.All(manifest.Entries, e => Assert.False(e.Annotated));
    }

    [Fact]
    public void ASeparateMetadataSource_IsUsedAndComparedWithTheDatasetsOwnDatabase()
    {
        using var temp = new TempCorpus();
        var files = TempCorpus.StandardFiles();
        var database = temp.CreateDatabase("ecore.db", files.Keys);
        var dataset = temp.CreateZip("modelset.zip", files, database);
        var metadataZip = temp.PathOf("modelset-dataset.zip");
        using (var archive = ZipFile.Open(metadataZip, ZipArchiveMode.Create))
        {
            TempCorpus.Write(archive, "modelset-dataset-0.9.4/datasets/dataset.ecore/data/ecore.db", File.ReadAllBytes(database));
            TempCorpus.Write(archive, "modelset-dataset-0.9.4/README.md", Fixtures.Bytes("readme"));
            TempCorpus.Write(archive, "modelset-dataset-0.9.4/LICENSE.md", Fixtures.Bytes("licence"));
        }

        using var source = CorpusSource.Open(dataset);
        using var metadata = CorpusSource.Open(metadataZip);
        var manifest = DatasetManifest.Build(source, metadata);

        Assert.True(manifest.Identity.Verified);
        Assert.Equal("modelset-dataset-0.9.4/datasets/dataset.ecore/data/ecore.db", manifest.MetadataDatabasePath);
        Assert.Equal(manifest.MetadataDatabaseSha256, manifest.DatasetDatabaseSha256);
        Assert.Equal(new[] { "LICENSE.md", "README.md" }, manifest.ProvenanceDocuments.Keys);
        Assert.NotNull(manifest.MetadataSourceSha256);
    }

    [Theory]
    [InlineData("modelset/raw-data/repo-ecore-all/data/../../../../evil.ecore")]
    [InlineData("../evil.ecore")]
    [InlineData("/etc/evil.ecore")]
    [InlineData("C:/evil.ecore")]
    [InlineData("modelset\\..\\..\\evil.ecore")]
    public void ArchivesWithTraversalOrAbsoluteMembers_AreRejectedAsAWhole(string member)
    {
        using var temp = new TempCorpus();
        var path = temp.PathOf("evil.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            TempCorpus.Write(archive, "modelset/raw-data/repo-ecore-all/data/a/ok.ecore", Fixtures.Bytes(Fixtures.Library));
            TempCorpus.Write(archive, member, Fixtures.Bytes("x"));
        }

        Assert.Throws<CorpusSecurityException>(() => CorpusSource.Open(path));
    }

    [Theory]
    [InlineData("modelset/raw-data/repo-ecore-all/data/a/ok.ecore")]
    [InlineData("modelset/raw-data//repo-ecore-all/data/a/ok.ecore")]
    [InlineData("modelset/./raw-data/repo-ecore-all/data/a/ok.ecore")]
    [InlineData("modelset\\raw-data\\repo-ecore-all\\data\\a\\ok.ecore")]
    public void ArchivesWithDuplicateNormalizedMembers_AreRejected(string duplicate)
    {
        using var temp = new TempCorpus();
        var path = temp.PathOf("dup.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            TempCorpus.Write(archive, "modelset/raw-data/repo-ecore-all/data/a/ok.ecore", Fixtures.Bytes(Fixtures.Library));
            TempCorpus.Write(archive, duplicate, Fixtures.Bytes("<other/>"));
        }

        var error = Assert.Throws<CorpusSecurityException>(() => CorpusSource.Open(path));
        Assert.Contains("Duplicate member", error.Message);
    }

    [Fact]
    public void SymbolicLinkMembers_AreNeverRead()
    {
        using var temp = new TempCorpus();
        var path = temp.PathOf("link.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("modelset/raw-data/repo-ecore-all/data/a/link.ecore");
            entry.ExternalAttributes = unchecked((int)0xA1FF0000); // S_IFLNK | 0777
            using var stream = entry.Open();
            stream.Write(Fixtures.Bytes("/etc/passwd"));
        }

        using var source = CorpusSource.Open(path);
        Assert.Throws<CorpusSecurityException>(() => source.Read("modelset/raw-data/repo-ecore-all/data/a/link.ecore"));
        Assert.Throws<CorpusSecurityException>(() => DatasetManifest.Build(source, null));
    }

    [Fact]
    public void PathNormalization_AcceptsOrdinaryNames_AndRejectsTheRest()
    {
        Assert.Equal("a/b/c.ecore", ArchivePath.Normalize("a/b/c.ecore"));
        Assert.Equal("a/b/c.ecore", ArchivePath.Normalize("a//b/./c.ecore"));
        Assert.Equal("a/Übung 2/c.ecore", ArchivePath.Normalize("a/Übung 2/c.ecore"));
        Assert.Throws<CorpusSecurityException>(() => ArchivePath.Normalize("a/../b"));
        Assert.Throws<CorpusSecurityException>(() => ArchivePath.Normalize("/a"));
        Assert.Throws<CorpusSecurityException>(() => ArchivePath.Normalize("a\0b"));
        Assert.Throws<CorpusSecurityException>(() => ArchivePath.Normalize(""));
    }

    [Fact]
    public void AnInputWithoutAnEcoreCorpus_IsAFormatError()
    {
        using var temp = new TempCorpus();
        var path = temp.PathOf("empty.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            TempCorpus.Write(archive, "something/else.txt", Fixtures.Bytes("x"));
        }

        using var source = CorpusSource.Open(path);
        Assert.Throws<CorpusFormatException>(() => DatasetManifest.Build(source, null));
    }

    [RealArchiveFact]
    public void RealArchive_Inventory_Is5475RawEcoreFiles_AllAnnotated()
    {
        using var source = CorpusSource.Open(RealArchiveFactAttribute.ArchivePath!);
        var manifest = DatasetManifest.Build(source, null);

        Assert.Equal(DatasetManifest.PinnedDatasetSha256, manifest.DatasetSha256);
        Assert.Equal(DatasetManifest.PinnedEcoreCount, manifest.Entries.Count);
        Assert.Equal(DatasetManifest.PinnedEcoreCount, manifest.Identity.AnnotatedJoinRows);
        Assert.Equal(0, manifest.Identity.MismatchCount);
        Assert.True(manifest.Identity.Verified);
        Assert.True(manifest.Identity.ModelsRows > manifest.Entries.Count);
    }
}

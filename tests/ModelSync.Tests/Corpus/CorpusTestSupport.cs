using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using ModelSync.Core;
using ModelSync.Research.Corpus.Ecore;
using ModelSync.Research.Corpus.Ingestion;
using ModelSync.Research.Corpus.Mapping;
using ModelSync.Research.Corpus.Runner;
using Xunit;

namespace ModelSync.Tests.Corpus;

/// <summary>
/// Self-authored Ecore fixtures and helpers for the corpus tests. Nothing here
/// comes from ModelSet; the tests run offline and never need the archives.
/// </summary>
internal static class Fixtures
{
    public const string Header =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<ecore:EPackage xmi:version=\"2.0\" xmlns:xmi=\"http://www.omg.org/XMI\" " +
        "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:ecore=\"http://www.eclipse.org/emf/2002/Ecore\" ";

    public const string EString = "ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EString";
    public const string EInt = "ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EInt";

    /// <summary>Wraps classifier XML into a single-package document.</summary>
    public static string Package(string body, string name = "p") =>
        Header + $"name=\"{name}\" nsURI=\"http://example.org/{name}\" nsPrefix=\"{name}\">\n{body}\n</ecore:EPackage>\n";

    /// <summary>
    /// A small library metamodel that uses most of the profile: a nested package,
    /// an abstract class, an interface, multiple inheritance, an enum, a custom
    /// data type, all four collection kinds, containment with an opposite, bounds,
    /// flags and a default value.
    /// </summary>
    public static readonly string Library = Package("""
          <eClassifiers xsi:type="ecore:EClass" name="Named" abstract="true">
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="name" lowerBound="1" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EString"/>
          </eClassifiers>
          <eClassifiers xsi:type="ecore:EClass" name="Lendable" abstract="true" interface="true"/>
          <eClassifiers xsi:type="ecore:EClass" name="Library" eSuperTypes="#//Named">
            <eStructuralFeatures xsi:type="ecore:EReference" name="books" upperBound="-1" eType="#//Book" containment="true" eOpposite="#//Book/library"/>
            <eStructuralFeatures xsi:type="ecore:EReference" name="members" ordered="false" upperBound="-1" eType="#//people/Member" containment="true"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="openingHours" unique="false" upperBound="-1" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EString"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="visitorsPerDay" ordered="false" unique="false" upperBound="-1" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EInt"/>
          </eClassifiers>
          <eClassifiers xsi:type="ecore:EClass" name="Book" eSuperTypes="#//Named #//Lendable">
            <eStructuralFeatures xsi:type="ecore:EReference" name="library" lowerBound="1" eType="#//Library" eOpposite="#//Library/books"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="tags" ordered="false" upperBound="-1" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EString"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="keywords" upperBound="-1" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EString"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="pages" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EInt" defaultValueLiteral="100"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="genre" eType="#//Genre"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="isbn" eType="#//Isbn" iD="true"/>
            <eStructuralFeatures xsi:type="ecore:EReference" name="authors" lowerBound="1" upperBound="3" eType="#//people/Member"/>
            <eStructuralFeatures xsi:type="ecore:EAttribute" name="title2" eType="ecore:EDataType http://www.eclipse.org/emf/2002/Ecore#//EString" derived="true" transient="true" volatile="true" changeable="false"/>
          </eClassifiers>
          <eClassifiers xsi:type="ecore:EEnum" name="Genre">
            <eLiterals name="FICTION"/>
            <eLiterals name="SCIENCE" value="1" literal="science"/>
          </eClassifiers>
          <eClassifiers xsi:type="ecore:EDataType" name="Isbn" instanceClassName="org.example.Isbn"/>
          <eSubpackages name="people" nsURI="http://example.org/p/people" nsPrefix="people">
            <eClassifiers xsi:type="ecore:EClass" name="Member" eSuperTypes="#//Named"/>
          </eSubpackages>
        """);

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>Loads and resolves a single in-memory document; <paramref name="others"/> are further corpus files by id.</summary>
    public static (EcoreResource Resource, EcoreResourceSet Set) Load(string xml, string id = "repo/data/a/model.ecore", params (string Id, string Xml)[] others)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [id] = Bytes(xml) };
        foreach (var (otherId, otherXml) in others)
        {
            files[otherId] = Bytes(otherXml);
        }

        var set = new EcoreResourceSet(key => files.GetValueOrDefault(key));
        var resource = set.Load(id)!;
        if (resource.XmlWellFormed && resource.Roots.Count > 0)
        {
            set.Resolve(resource);
        }

        return (resource, set);
    }

    public static EcoreObject Classifier(EcoreResource resource, string name) =>
        resource.AllObjects.First(o => o.Is("EClassifier") && o.Name == name);

    public static EcoreObject Feature(EcoreResource resource, string className, string featureName) =>
        Classifier(resource, className).Children("eStructuralFeatures").First(f => f.Name == featureName);

    /// <summary>Imports a resolved document into a fresh native service and returns the service and the import history size.</summary>
    public static (ModelService Service, OperationFactory Factory) Import(EcoreResource resource, string workspace = "import")
    {
        var service = new ModelService();
        service.Checkout(workspace);
        var factory = new OperationFactory(resource.Id, workspace);
        foreach (var operation in MetamodelImporter.BuildOperations(resource, factory))
        {
            service.Apply(workspace, operation);
        }

        return (service, factory);
    }

    public static ExerciseResult Exercise(string xml, int seed = 42, params (string Id, string Xml)[] others)
    {
        var (resource, set) = Load(xml, others: others);
        Assert.False(resource.HasErrors, string.Join("; ", resource.Diagnostics.Select(d => d.Message)));
        var (service, factory) = Import(resource);
        return new InstanceExerciser(service, "import", resource, set, factory, seed, CancellationToken.None).Run();
    }
}

/// <summary>A throw-away directory with builders for tiny ModelSet-shaped inputs (zip, directory, SQLite).</summary>
internal sealed class TempCorpus : IDisposable
{
    public TempCorpus()
    {
        Root = Path.Combine(Path.GetTempPath(), "modelsync-corpus-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string PathOf(string name) => Path.Combine(Root, name);

    /// <summary>The standard tiny corpus: model id (path after raw-data/) → content.</summary>
    public static Dictionary<string, string> StandardFiles() => new(StringComparer.Ordinal)
    {
        ["repo-ecore-all/data/alice/lib/model/library.ecore"] = Fixtures.Library,
        ["repo-ecore-all/data/bob/other/library.ecore"] = Fixtures.Package(
            "<eClassifiers xsi:type=\"ecore:EClass\" name=\"Shelf\" eSuperTypes=\"../../alice/lib/model/library.ecore#//Named\"/>", "shelf"),
        ["repo-ecore-all/data/carol/broken/unbound.ecore"] =
            "<?xml version=\"1.0\"?>\n<ecore:EPackage xmlns:ecore=\"http://www.eclipse.org/emf/2002/Ecore\" name=\"x\">\n" +
            "<eClassifiers xsi:type=\"ecore:EClass\" name=\"A\"/>\n</ecore:EPackage>\n",
        ["repo-ecore-all/data/dave/odd/unknownFeature.ecore"] = Fixtures.Package(
            "<eClassifiers xsi:type=\"ecore:EClass\" name=\"A\" colour=\"red\"/>", "odd")
    };

    /// <summary>Creates a read-only style SQLite database with the dataset's actual schema.</summary>
    public string CreateDatabase(string name, IEnumerable<string> annotatedIds, IEnumerable<string>? unannotatedIds = null)
    {
        var path = PathOf(name);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            Execute(connection, "CREATE TABLE models (id varchar(255) PRIMARY KEY, repo varchar(255) NOT NULL, filename text NOT NULL)");
            Execute(connection, "CREATE TABLE metadata (id varchar(255) PRIMARY KEY, metadata text NOT NULL, json text)");
            foreach (var id in annotatedIds.Concat(unannotatedIds ?? Array.Empty<string>()))
            {
                var slash = id.IndexOf('/');
                Execute(connection, "INSERT INTO models VALUES ($a, $b, $c)", id, id[..slash], id[(slash + 1)..]);
            }

            foreach (var id in annotatedIds)
            {
                Execute(connection, "INSERT INTO metadata VALUES ($a, $b, $c)", id, "category: test", "{\"tags\":[\"t\"],\"category\":[\"test\"]}");
            }
        }

        SqliteConnection.ClearAllPools();
        return path;
    }

    private static void Execute(SqliteConnection connection, string sql, params string[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var names = new[] { "$a", "$b", "$c" };
        for (var i = 0; i < parameters.Length; i++)
        {
            command.Parameters.AddWithValue(names[i], parameters[i]);
        }

        command.ExecuteNonQuery();
    }

    /// <summary>Writes a dataset zip. Members are written in the given order so traversal order can be varied.</summary>
    public string CreateZip(string name, IEnumerable<KeyValuePair<string, string>> files, string? databasePath, string wrapper = "modelset/")
    {
        var path = PathOf(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (id, content) in files)
        {
            Write(archive, wrapper + "raw-data/" + id, Fixtures.Bytes(content));
        }

        if (databasePath is not null)
        {
            Write(archive, wrapper + "datasets/dataset.ecore/data/ecore.db", File.ReadAllBytes(databasePath));
        }

        // Derived representations the evaluation must ignore.
        Write(archive, wrapper + "txt/repo-ecore-all/data/alice/lib/model/library.ecore.txt", Fixtures.Bytes("derived"));
        return path;
    }

    public static void Write(ZipArchive archive, string entryName, byte[] content)
    {
        var entry = archive.CreateEntry(entryName);
        using var stream = entry.Open();
        stream.Write(content);
    }

    /// <summary>Writes the same dataset as an extracted directory.</summary>
    public string CreateDirectory(string name, IEnumerable<KeyValuePair<string, string>> files, string? databasePath, string wrapper = "modelset/")
    {
        var root = PathOf(name);
        foreach (var (id, content) in files)
        {
            var target = Path.Combine(root, (wrapper + "raw-data/" + id).Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, Fixtures.Bytes(content));
        }

        if (databasePath is not null)
        {
            var target = Path.Combine(root, (wrapper + "datasets/dataset.ecore/data/ecore.db").Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(databasePath, target);
        }

        return root;
    }

    /// <summary>Builds the standard corpus as a zip and runs the whole pipeline over it.</summary>
    public (CoverageRun Run, CorpusSource Source) RunStandard(CoverageOptions? options = null, string zipName = "modelset.zip")
    {
        var files = StandardFiles();
        var database = File.Exists(PathOf("ecore.db")) ? PathOf("ecore.db") : CreateDatabase("ecore.db", files.Keys, new[] { "repo-ecore-all/data/zed/unannotated.ecore" });
        var zip = File.Exists(PathOf(zipName)) ? PathOf(zipName) : CreateZip(zipName, files, database);
        var source = CorpusSource.Open(zip);
        var manifest = DatasetManifest.Build(source, null);
        var run = new CoverageRunner(source, manifest, options ?? new CoverageOptions { Workers = 2 }).Run();
        return (run, source);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>
/// A fact that only runs when the real ModelSet archive is available:
/// <c>MODELSYNC_MODELSET_ZIP</c> names modelset.zip itself, or
/// <c>MODELSYNC_MODELSET_DIR</c> a directory that contains it.
/// </summary>
internal sealed class RealArchiveFactAttribute : FactAttribute
{
    public const string Variable = "MODELSYNC_MODELSET_ZIP";
    public const string DirectoryVariable = "MODELSYNC_MODELSET_DIR";

    public RealArchiveFactAttribute()
    {
        if (ArchivePath is null)
        {
            Skip = $"Set {Variable} to modelset.zip, or {DirectoryVariable} to the directory that contains it, to run this test against the real archive.";
        }
    }

    /// <summary>The archive to test against, or null when none is configured.</summary>
    public static string? ArchivePath
    {
        get
        {
            var file = Environment.GetEnvironmentVariable(Variable);
            if (!string.IsNullOrWhiteSpace(file) && File.Exists(file))
            {
                return file;
            }

            var directory = Environment.GetEnvironmentVariable(DirectoryVariable);
            var candidate = string.IsNullOrWhiteSpace(directory) ? null : Path.Combine(directory, "modelset.zip");
            return candidate is not null && File.Exists(candidate) ? candidate : null;
        }
    }
}

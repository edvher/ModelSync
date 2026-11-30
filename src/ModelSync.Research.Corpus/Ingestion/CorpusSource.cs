using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ModelSync.Research.Corpus.Ingestion;

/// <summary>The input violates a safety rule (path traversal, absolute path, duplicate member, symlink, oversized entry).</summary>
public sealed class CorpusSecurityException : Exception
{
    public CorpusSecurityException(string message) : base(message)
    {
    }
}

/// <summary>The input is readable but is not a ModelSet layout, or its identity check failed.</summary>
public sealed class CorpusFormatException : Exception
{
    public CorpusFormatException(string message) : base(message)
    {
    }
}

/// <summary>A file of the input: its normalized, forward-slash path relative to the input root, and its size.</summary>
public sealed record CorpusEntry(string Path, long Length);

/// <summary>
/// Normalizes and vets member paths. Archive member names are untrusted: a
/// name is rejected when it is absolute, contains a <c>..</c> segment, a drive
/// prefix or a NUL, and two members that normalize to the same path are a
/// duplicate. Nothing is ever written to a path derived from a member name —
/// entries are streamed — but the rules are enforced anyway so that a result
/// can never depend on which of two colliding members a tool happens to pick.
/// </summary>
public static class ArchivePath
{
    public static string Normalize(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Contains('\0'))
        {
            throw new CorpusSecurityException($"Illegal member name '{Printable(raw)}'.");
        }

        var path = raw.Replace('\\', '/');
        if (path[0] == '/' || (path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0])))
        {
            throw new CorpusSecurityException($"Absolute member path '{Printable(raw)}' is not allowed.");
        }

        var segments = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            switch (segment)
            {
                case "" or ".":
                    continue;
                case "..":
                    throw new CorpusSecurityException($"Path traversal in member '{Printable(raw)}' is not allowed.");
                default:
                    segments.Add(segment);
                    break;
            }
        }

        if (segments.Count == 0)
        {
            throw new CorpusSecurityException($"Illegal member name '{Printable(raw)}'.");
        }

        return string.Join('/', segments);
    }

    private static string Printable(string? value) =>
        value is null ? "<null>" : new string(value.Select(c => char.IsControl(c) ? '?' : c).Take(200).ToArray());
}

/// <summary>
/// Read-only access to a dataset as a flat list of files, whether it is a ZIP
/// archive or an extracted directory. Both implementations expose the same
/// normalized paths, which is what makes the manifest independent of the
/// container and of traversal order.
/// </summary>
public abstract class CorpusSource : IDisposable
{
    /// <summary>Per-entry and total limits against decompression bombs.</summary>
    public const long MaxEntryBytes = 1L * 1024 * 1024 * 1024;

    public abstract string Kind { get; }
    public abstract string Location { get; }

    /// <summary>SHA-256 of the archive file; null for a directory.</summary>
    public abstract string? ArchiveSha256 { get; }

    /// <summary>All file entries, sorted by ordinal path.</summary>
    public abstract IReadOnlyList<CorpusEntry> Entries { get; }

    /// <summary>Reads one entry completely. Thread-safe.</summary>
    public abstract byte[] Read(string path);

    public bool Contains(string path) => Index.ContainsKey(path);

    protected abstract IReadOnlyDictionary<string, CorpusEntry> Index { get; }

    public abstract void Dispose();

    public static CorpusSource Open(string location)
    {
        if (Directory.Exists(location))
        {
            return new DirectoryCorpusSource(location);
        }

        if (File.Exists(location))
        {
            return new ZipCorpusSource(location);
        }

        throw new FileNotFoundException($"Dataset '{location}' is neither a directory nor a file.", location);
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Reads a stream up to its declared length and fails when it yields more — a lying header is a bomb.</summary>
    protected static byte[] ReadBounded(Stream stream, long declaredLength, string path)
    {
        if (declaredLength > MaxEntryBytes)
        {
            throw new CorpusSecurityException($"Entry '{path}' declares {declaredLength} bytes, above the limit of {MaxEntryBytes}.");
        }

        var buffer = new byte[declaredLength];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0)
            {
                throw new CorpusFormatException($"Entry '{path}' is shorter than declared.");
            }

            read += n;
        }

        if (stream.ReadByte() != -1)
        {
            throw new CorpusSecurityException($"Entry '{path}' expands beyond its declared size.");
        }

        return buffer;
    }
}

/// <summary>
/// A ZIP archive read in place. Every member name is vetted when the archive is
/// opened (the whole archive is rejected on the first violation); members are
/// decompressed into memory on demand and nothing is extracted to disk.
/// </summary>
public sealed class ZipCorpusSource : CorpusSource
{
    private readonly string _path;
    private readonly List<CorpusEntry> _entries = new();
    private readonly Dictionary<string, CorpusEntry> _index = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _rawNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _symlinks = new(StringComparer.Ordinal);
    private readonly ThreadLocal<ZipArchive> _archives;
    private readonly Lazy<string> _sha256;

    public ZipCorpusSource(string path)
    {
        _path = Path.GetFullPath(path);
        _sha256 = new Lazy<string>(() => Sha256File(_path));
        _archives = new ThreadLocal<ZipArchive>(() => ZipFile.OpenRead(_path), trackAllValues: true);

        var normalizedSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _archives.Value!.Entries)
        {
            var isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var normalized = ArchivePath.Normalize(entry.FullName);

            // Compare in NFC as well: two names that differ only in Unicode normalization collide on common file systems.
            var key = (isDirectory ? "d:" : "f:") + normalized.Normalize(NormalizationForm.FormC);
            if (!normalizedSeen.Add(key))
            {
                throw new CorpusSecurityException($"Duplicate member '{normalized}' in archive '{Path.GetFileName(_path)}'.");
            }

            if (isDirectory)
            {
                continue;
            }

            // Unix mode in the high 16 bits: 0xA000 marks a symbolic link.
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
            {
                _symlinks.Add(normalized);
            }

            var corpusEntry = new CorpusEntry(normalized, entry.Length);
            _entries.Add(corpusEntry);
            _index[normalized] = corpusEntry;
            _rawNames[normalized] = entry.FullName;
        }

        _entries.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
    }

    public override string Kind => "zip";
    public override string Location => _path;
    public override string? ArchiveSha256 => _sha256.Value;
    public override IReadOnlyList<CorpusEntry> Entries => _entries;
    protected override IReadOnlyDictionary<string, CorpusEntry> Index => _index;

    public override byte[] Read(string path)
    {
        if (!_index.TryGetValue(path, out var entry))
        {
            throw new FileNotFoundException($"No member '{path}' in the archive.");
        }

        if (_symlinks.Contains(path))
        {
            throw new CorpusSecurityException($"Member '{path}' is a symbolic link.");
        }

        var zipEntry = _archives.Value!.GetEntry(_rawNames[path]) ?? throw new FileNotFoundException($"No member '{path}' in the archive.");
        using var stream = zipEntry.Open();
        return ReadBounded(stream, entry.Length, path);
    }

    public override void Dispose()
    {
        foreach (var archive in _archives.Values)
        {
            archive.Dispose();
        }

        _archives.Dispose();
    }
}

/// <summary>
/// An extracted dataset. Symbolic links are never followed: a link inside the
/// tree is a rejection, because its target may lie outside the dataset.
/// </summary>
public sealed class DirectoryCorpusSource : CorpusSource
{
    private readonly string _root;
    private readonly List<CorpusEntry> _entries = new();
    private readonly Dictionary<string, CorpusEntry> _index = new(StringComparer.Ordinal);

    public DirectoryCorpusSource(string root)
    {
        _root = Path.GetFullPath(root);
        Walk(new DirectoryInfo(_root), string.Empty);
        _entries.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
    }

    public override string Kind => "directory";
    public override string Location => _root;
    public override string? ArchiveSha256 => null;
    public override IReadOnlyList<CorpusEntry> Entries => _entries;
    protected override IReadOnlyDictionary<string, CorpusEntry> Index => _index;

    private void Walk(DirectoryInfo directory, string prefix)
    {
        foreach (var info in directory.EnumerateFileSystemInfos())
        {
            var relative = prefix.Length == 0 ? info.Name : prefix + "/" + info.Name;
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new CorpusSecurityException($"'{relative}' is a symbolic link; links are not followed.");
            }

            if (info is DirectoryInfo child)
            {
                Walk(child, relative);
            }
            else if (info is FileInfo file)
            {
                var entry = new CorpusEntry(ArchivePath.Normalize(relative), file.Length);
                _entries.Add(entry);
                _index[entry.Path] = entry;
            }
        }
    }

    public override byte[] Read(string path)
    {
        if (!_index.TryGetValue(path, out var entry))
        {
            throw new FileNotFoundException($"No file '{path}' in the dataset directory.");
        }

        var full = Path.GetFullPath(Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new CorpusSecurityException($"'{path}' resolves outside the dataset directory.");
        }

        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadBounded(stream, stream.Length, path);
    }

    public override void Dispose()
    {
    }
}

/// <summary>
/// Where the pieces of a ModelSet release sit inside a source: the raw Ecore
/// corpus under <c>[wrapper/]raw-data/repo-ecore-all/data/</c> and the metadata
/// database at <c>[wrapper/]datasets/dataset.ecore/data/ecore.db</c>. The wrapper
/// directory (<c>modelset/</c>, <c>modelset-dataset-0.9.4/</c>, or none) is
/// detected, never assumed.
/// </summary>
public sealed record CorpusLayout(string? RawPrefix, string? DatabasePath, string? WrapperOfDatabase)
{
    public const string RawMarker = "raw-data/";
    public const string EcoreDataMarker = "raw-data/repo-ecore-all/data/";
    public const string DatabaseSuffix = "datasets/dataset.ecore/data/ecore.db";

    public static CorpusLayout Detect(CorpusSource source)
    {
        string? rawPrefix = null;
        string? database = null;
        string? databaseWrapper = null;
        foreach (var entry in source.Entries)
        {
            var path = entry.Path;
            var at = path.IndexOf(EcoreDataMarker, StringComparison.Ordinal);
            if (at >= 0 && IsWrapper(path[..at]) && path.EndsWith(".ecore", StringComparison.Ordinal))
            {
                var prefix = path[..at];
                if (rawPrefix is not null && rawPrefix != prefix)
                {
                    throw new CorpusFormatException($"The input contains two Ecore corpora ('{rawPrefix}' and '{prefix}').");
                }

                rawPrefix = prefix;
            }

            if (path.EndsWith(DatabaseSuffix, StringComparison.Ordinal))
            {
                var wrapper = path[..^DatabaseSuffix.Length];
                if (IsWrapper(wrapper))
                {
                    if (database is not null)
                    {
                        throw new CorpusFormatException($"The input contains two metadata databases ('{database}' and '{path}').");
                    }

                    database = path;
                    databaseWrapper = wrapper;
                }
            }
        }

        return new CorpusLayout(rawPrefix, database, databaseWrapper);
    }

    /// <summary>The empty prefix, or exactly one directory.</summary>
    private static bool IsWrapper(string prefix) =>
        prefix.Length == 0 || (prefix.EndsWith('/') && prefix.IndexOf('/') == prefix.Length - 1);
}

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelSync.Research.Original;

namespace ModelSync.Research.Sources;

/// <summary>Verification states of an upstream source.</summary>
public static class SourceStatus
{
    /// <summary>No local copy was named or found.</summary>
    public const string Missing = "MISSING";
    /// <summary>A local copy exists but the lock pins nothing to verify it against.</summary>
    public const string Acquired = "ACQUIRED";
    /// <summary>Some pinned files are present and match; others are absent.</summary>
    public const string Partial = "PARTIAL";
    /// <summary>A pinned file has a different hash or size, or the checkout is at a different revision.</summary>
    public const string Mismatch = "MISMATCH";
    /// <summary>Every pinned file is present with the pinned SHA-256, and the pinned revision matches where it can be read.</summary>
    public const string HashVerified = "HASH_VERIFIED";
    /// <summary>As <see cref="HashVerified"/>, and the lock records a reviewed licence.</summary>
    public const string LicenseReviewed = "LICENSE_REVIEWED";
}

/// <summary>Licence knowledge about a source. <c>UNKNOWN</c> is a legitimate, honest value.</summary>
/// <param name="Status">UNKNOWN, NONE_FOUND or REVIEWED.</param>
/// <param name="Identifier">SPDX identifier or name — only with REVIEWED.</param>
/// <param name="Detail">What was looked at and what follows from it.</param>
public sealed record SourceLicense(string Status, string? Identifier = null, string? Detail = null);

/// <summary>A pinned file of a source.</summary>
/// <param name="Path">Path relative to the source root, forward slashes.</param>
/// <param name="Sha256">Pinned SHA-256 (lower-case hex).</param>
/// <param name="Bytes">Pinned size, when recorded.</param>
/// <param name="Role">input, published-output, reference or archive.</param>
public sealed record LockedFile(string Path, string Sha256, long? Bytes = null, string? Role = null);

/// <summary>One upstream source in the lock.</summary>
public sealed record LockedSource
{
    public required string Id { get; init; }
    public string? Description { get; init; }
    public string? Doi { get; init; }
    public string? Url { get; init; }
    /// <summary>git-checkout or archives.</summary>
    public string Kind { get; init; } = "git-checkout";
    /// <summary>Whether results in this repository depend on the source (a required source that does not verify fails the check).</summary>
    public bool Required { get; init; }
    public string? Revision { get; init; }
    /// <summary>commit, tag or release — what <see cref="Revision"/> names.</summary>
    public string? RevisionKind { get; init; }
    public SourceLicense License { get; init; } = new("UNKNOWN");
    public string? RetrievedAt { get; init; }
    /// <summary>Environment variable that names the local root of the source.</summary>
    public string? LocateEnv { get; init; }
    /// <summary>Who vouches for the pinned hashes (e.g. recomputed locally, not an official checksum).</summary>
    public string? HashAuthority { get; init; }
    public string? Note { get; init; }
    public IReadOnlyList<LockedFile> Files { get; init; } = Array.Empty<LockedFile>();
}

/// <summary>The source lock file (<c>research/sources.lock.json</c>).</summary>
public sealed record SourceLockFile
{
    public string Schema { get; init; } = SourceLock.Schema;
    public string? Note { get; init; }
    public IReadOnlyList<LockedSource> Sources { get; init; } = Array.Empty<LockedSource>();
}

/// <summary>The outcome of verifying one source.</summary>
/// <param name="Id">Source id.</param>
/// <param name="Status">One of <see cref="SourceStatus"/>.</param>
/// <param name="Required">Copied from the lock.</param>
/// <param name="Root">The local root that was checked, if any.</param>
/// <param name="PinnedFiles">Number of files the lock pins.</param>
/// <param name="VerifiedFiles">Files present with matching hash and size.</param>
/// <param name="MissingFiles">Pinned files that are absent.</param>
/// <param name="MismatchedFiles">Pinned files whose content differs.</param>
/// <param name="RejectedPaths">Pinned paths that are not safe relative paths inside the root (never opened).</param>
/// <param name="Revision">The revision read from the checkout, when one could be read.</param>
/// <param name="RevisionMatches">Whether it equals the pinned revision; null when either side is unknown.</param>
/// <param name="License">Licence knowledge from the lock.</param>
/// <param name="Messages">Human-readable findings.</param>
public sealed record SourceVerification(
    string Id, string Status, bool Required, string? Root, int PinnedFiles, int VerifiedFiles,
    IReadOnlyList<string> MissingFiles, IReadOnlyList<string> MismatchedFiles, IReadOnlyList<string> RejectedPaths,
    string? Revision, bool? RevisionMatches, SourceLicense License, IReadOnlyList<string> Messages)
{
    /// <summary>True when the source's content is established (hash-verified, with or without a reviewed licence).</summary>
    public bool Verified => Status is SourceStatus.HashVerified or SourceStatus.LicenseReviewed;
}

/// <summary>
/// Reads the source lock and verifies local copies against it by recomputing
/// SHA-256 over the actual bytes. The presence of fields in the lock proves
/// nothing; only a matching recomputed hash does.
///
/// Nothing is downloaded and nothing outside a source's root is opened:
/// pinned paths must be relative, free of <c>..</c> segments, and resolve —
/// symbolic links included — to a location inside the root.
/// </summary>
public static class SourceLock
{
    public const string Schema = "modelsync-sources/2";

    private static readonly JsonSerializerOptions Options = new(Canonical.Json)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static SourceLockFile Read(string path)
    {
        var file = JsonSerializer.Deserialize<SourceLockFile>(File.ReadAllText(path), Options)
            ?? throw new InvalidDataException($"{path} is not a source lock.");
        if (file.Schema != Schema)
        {
            throw new InvalidDataException($"{path} has schema '{file.Schema}', expected '{Schema}'.");
        }

        return file;
    }

    public static string Serialize(SourceLockFile file) => JsonSerializer.Serialize(file, Options) + "\n";

    /// <summary>Verifies every source. <paramref name="roots"/> overrides the environment lookup per source id.</summary>
    public static IReadOnlyList<SourceVerification> Verify(SourceLockFile file, IReadOnlyDictionary<string, string>? roots = null) =>
        file.Sources.Select(s => Verify(s, roots is not null && roots.TryGetValue(s.Id, out var root)
            ? root
            : s.LocateEnv is null ? null : Environment.GetEnvironmentVariable(s.LocateEnv))).ToList();

    /// <summary>Verifies one source against a local root (null = not available locally).</summary>
    public static SourceVerification Verify(LockedSource source, string? root)
    {
        var messages = new List<string>();
        var missing = new List<string>();
        var mismatched = new List<string>();
        var rejected = new List<string>();

        if (source.License.Status == "REVIEWED" && string.IsNullOrWhiteSpace(source.License.Identifier))
        {
            messages.Add("licence is marked REVIEWED without an identifier; treated as UNKNOWN");
        }

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            messages.Add(string.IsNullOrWhiteSpace(root)
                ? $"no local copy named{(source.LocateEnv is null ? "" : $" (set {source.LocateEnv})")}"
                : "the named local root does not exist");
            return new SourceVerification(source.Id, SourceStatus.Missing, source.Required, null, source.Files.Count, 0,
                missing, mismatched, rejected, null, null, source.License, messages);
        }

        var fullRoot = Path.GetFullPath(root);
        string? revision = null;
        bool? revisionMatches = null;
        if (source.Kind == "git-checkout")
        {
            revision = OriginalSource.ReadRevision(fullRoot);
            if (source.Revision is not null && revision is not null)
            {
                revisionMatches = string.Equals(revision, source.Revision, StringComparison.OrdinalIgnoreCase);
                if (revisionMatches == false)
                {
                    messages.Add($"checkout is at {revision}, the lock pins {source.Revision}");
                }
            }
            else if (source.Revision is not null)
            {
                messages.Add("the checkout's revision could not be read; only file hashes were checked");
            }
        }

        var verified = 0;
        foreach (var file in source.Files)
        {
            var path = SafeResolve(fullRoot, file.Path);
            if (path is null)
            {
                rejected.Add(file.Path);
                messages.Add($"unsafe path in lock, not opened: {file.Path}");
                continue;
            }

            if (!File.Exists(path))
            {
                missing.Add(file.Path);
                continue;
            }

            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase) || (file.Bytes is { } bytes && bytes != stream.Length))
            {
                mismatched.Add(file.Path);
                messages.Add($"content differs from the lock: {file.Path} (sha256 {hash}, {stream.Length} bytes)");
            }
            else
            {
                verified++;
            }
        }

        string status;
        if (mismatched.Count > 0 || rejected.Count > 0 || revisionMatches == false)
        {
            status = SourceStatus.Mismatch;
        }
        else if (source.Files.Count == 0)
        {
            status = SourceStatus.Acquired;
            messages.Add("a local copy exists, but the lock pins no file hashes: content is not established");
        }
        else if (missing.Count > 0)
        {
            status = verified > 0 ? SourceStatus.Partial : SourceStatus.Missing;
        }
        else
        {
            status = source.License.Status == "REVIEWED" && !string.IsNullOrWhiteSpace(source.License.Identifier)
                ? SourceStatus.LicenseReviewed
                : SourceStatus.HashVerified;
        }

        return new SourceVerification(source.Id, status, source.Required, fullRoot, source.Files.Count, verified,
            missing, mismatched, rejected, revision, revisionMatches, source.License, messages);
    }

    /// <summary>
    /// Resolves a pinned relative path under a root, or returns null when the
    /// path is rooted, contains a <c>..</c> segment, or — after following
    /// symbolic links — leaves the root.
    /// </summary>
    public static string? SafeResolve(string fullRoot, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\0') || Path.IsPathRooted(relative) ||
            relative.Contains('\\') || relative.Split('/').Any(segment => segment is ".." or "." or ""))
        {
            return null;
        }

        var root = fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(root, StringComparison.Ordinal))
        {
            return null;
        }

        // Follow links component by component: a link may not lead outside the root.
        var current = fullRoot;
        foreach (var segment in relative.Split('/'))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (target is null || !(target + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.Ordinal))
                {
                    return null;
                }
            }
        }

        return combined;
    }

    /// <summary>Hashes the given files of a local root into lock entries (used to write a lock from a verified checkout).</summary>
    public static IReadOnlyList<LockedFile> Pin(string root, IEnumerable<(string Path, string Role)> files)
    {
        var fullRoot = Path.GetFullPath(root);
        return files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f =>
        {
            var path = SafeResolve(fullRoot, f.Path) ?? throw new ArgumentException($"Unsafe path '{f.Path}'.");
            var hashed = OriginalCaseLibrary.Hash(path, f.Path);
            return new LockedFile(f.Path, hashed.Sha256, hashed.Bytes, f.Role);
        }).ToList();
    }
}

using System.Security.Cryptography;
using System.Text.Json;

namespace OfflineAnswer;

// M1 teacher authority contract (S1-013, ADR-011 2A).
// - Production defaults strictly to DenyAllTeacherAuthority (zero disk JSON store,
//   zero whitelist changes, plain-text labels never bypass generation).
// - InMemoryTeacherAuthority validates the authorization contract through real
//   LibraryIndexService -> DocumentLibrary -> LocalModel callers only.
// - Formal persistent authority (M17 SqliteFactStore + .olog) is owned by S1-007.
internal interface ITeacherAuthority
{
    bool IsAuthorized(string libraryDir, string relativePath, string indexedSha256);
}

internal sealed class DenyAllTeacherAuthority : ITeacherAuthority
{
    internal static readonly DenyAllTeacherAuthority Instance = new();
    private DenyAllTeacherAuthority() { }
    public bool IsAuthorized(string libraryDir, string relativePath, string indexedSha256) => false;
}

internal sealed class InMemoryTeacherAuthority : ITeacherAuthority
{
    private const int CurrentVersion = 1;
    private sealed record GrantRecord(string LibraryRoot, string RelativePath, string ContentSha256, bool Revoked);

    private readonly object gate = new();
    private readonly List<GrantRecord> records = [];
    private readonly Dictionary<string, string> rawSnapshots = new(StringComparer.OrdinalIgnoreCase);

    private static string? NormalizeLibraryRoot(string? libraryDir)
    {
        if (string.IsNullOrWhiteSpace(libraryDir)) return null;
        try
        {
            return Path.GetFullPath(libraryDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string? NormalizeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        string raw = relativePath.Trim().Replace('\\', '/');
        if (raw.IndexOf('\0') >= 0 || raw.Contains(':') || Path.IsPathRooted(raw)) return null;
        while (raw.StartsWith("./", StringComparison.Ordinal))
            raw = raw[2..];
        if (raw.Length == 0 || raw.StartsWith('/')) return null;

        string[] segments = raw.Split('/', StringSplitOptions.None);
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..") return null;
        }
        return string.Join('/', segments);
    }

    internal static bool IsAllowedExtension(string normalizedRelativePath) =>
        normalizedRelativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
        normalizedRelativePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

    internal static bool IsValidSha256(string? hex)
    {
        if (hex == null || hex.Length != 64) return false;
        foreach (char c in hex)
        {
            bool ok = c is (>= '0' and <= '9') or (>= 'A' and <= 'F') or (>= 'a' and <= 'f');
            if (!ok) return false;
        }
        return true;
    }

    internal static string ComputeFileSha256(string fullPath)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            hasher.AppendData(buffer, 0, read);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    internal void Grant(string libraryDir, string relativePath)
    {
        string libraryRoot = NormalizeLibraryRoot(libraryDir)
            ?? throw new ArgumentException("Invalid library root path.", nameof(libraryDir));
        string normalized = NormalizeRelativePath(relativePath)
            ?? throw new ArgumentException("Invalid relative library path.", nameof(relativePath));
        if (!IsAllowedExtension(normalized))
            throw new ArgumentException("Only .md and .txt files may receive teacher authorization.", nameof(relativePath));

        string fullPath = ResolveInsideLibrary(libraryRoot, normalized)
            ?? throw new ArgumentException("Path escapes library directory.", nameof(relativePath));
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Authorized library file does not exist.", fullPath);

        string sha256 = ComputeFileSha256(fullPath);
        lock (gate)
        {
            rawSnapshots.Remove(libraryRoot);
            records.RemoveAll(g =>
                string.Equals(g.LibraryRoot, libraryRoot, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(g.RelativePath, normalized, StringComparison.OrdinalIgnoreCase));
            records.Add(new GrantRecord(libraryRoot, normalized, sha256, Revoked: false));
        }
    }

    internal void Revoke(string libraryDir, string relativePath)
    {
        string libraryRoot = NormalizeLibraryRoot(libraryDir)
            ?? throw new ArgumentException("Invalid library root path.", nameof(libraryDir));
        string normalized = NormalizeRelativePath(relativePath)
            ?? throw new ArgumentException("Invalid relative library path.", nameof(relativePath));

        lock (gate)
        {
            rawSnapshots.Remove(libraryRoot);
            records.RemoveAll(g =>
                string.Equals(g.LibraryRoot, libraryRoot, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(g.RelativePath, normalized, StringComparison.OrdinalIgnoreCase));
            records.Add(new GrantRecord(libraryRoot, normalized, "", Revoked: true));
        }
    }

    // Loads an untrusted JSON snapshot scoped to a single library root so strict
    // schema/type/null/conflict validation can be exercised through real callers.
    internal void LoadJsonSnapshot(string libraryDir, string json)
    {
        string libraryRoot = NormalizeLibraryRoot(libraryDir)
            ?? throw new ArgumentException("Invalid library root path.", nameof(libraryDir));
        lock (gate)
        {
            records.RemoveAll(g => string.Equals(g.LibraryRoot, libraryRoot, StringComparison.OrdinalIgnoreCase));
            rawSnapshots[libraryRoot] = json;
        }
    }

    public bool IsAuthorized(string libraryDir, string relativePath, string indexedSha256)
    {
        try
        {
            string? libraryRoot = NormalizeLibraryRoot(libraryDir);
            string? normalized = NormalizeRelativePath(relativePath);
            if (libraryRoot == null || normalized == null || !IsAllowedExtension(normalized) || !IsValidSha256(indexedSha256))
                return false;

            string? expectedHash;
            lock (gate)
            {
                if (rawSnapshots.TryGetValue(libraryRoot, out string? snapshotJson))
                {
                    if (!TryResolveSnapshotHash(libraryRoot, snapshotJson, normalized, out expectedHash))
                        return false;
                }
                else
                {
                    if (!TryResolveRecordsHash(records, libraryRoot, normalized, out expectedHash))
                        return false;
                }
            }

            if (expectedHash == null || !string.Equals(expectedHash, indexedSha256, StringComparison.OrdinalIgnoreCase))
                return false;

            // Live disk verification catches same-name replacement before RefreshAsync
            // and fails closed if the file or directory is unavailable (D07).
            string? fullPath = ResolveInsideLibrary(libraryRoot, normalized);
            if (fullPath == null || !File.Exists(fullPath))
                return false;

            string liveHash = ComputeFileSha256(fullPath);
            return string.Equals(liveHash, indexedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryResolveRecordsHash(List<GrantRecord> list, string libraryRoot, string normalized, out string? expectedHash)
    {
        expectedHash = null;
        bool foundActive = false;
        foreach (var entry in list)
        {
            if (entry == null) return false;
            if (!string.Equals(entry.LibraryRoot, libraryRoot, StringComparison.OrdinalIgnoreCase))
                continue;
            string? entryPath = NormalizeRelativePath(entry.RelativePath);
            if (entryPath == null || !IsAllowedExtension(entryPath)) return false;
            if (!string.Equals(entryPath, normalized, StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry.Revoked)
                return false;
            if (!IsValidSha256(entry.ContentSha256))
                return false;
            if (expectedHash != null && !string.Equals(expectedHash, entry.ContentSha256, StringComparison.OrdinalIgnoreCase))
                return false;
            expectedHash = entry.ContentSha256;
            foundActive = true;
        }
        return foundActive && expectedHash != null;
    }

    private static bool TryResolveSnapshotHash(string libraryRoot, string json, string normalized, out string? expectedHash)
    {
        expectedHash = null;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty("version", out var versionProp) ||
            versionProp.ValueKind != JsonValueKind.Number ||
            !versionProp.TryGetInt32(out int version) ||
            version != CurrentVersion)
            return false;
        if (!root.TryGetProperty("grants", out var grantsProp) ||
            grantsProp.ValueKind != JsonValueKind.Array)
            return false;

        var parsed = new List<GrantRecord>();
        foreach (var item in grantsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            if (!item.TryGetProperty("relative_path", out var pathProp) ||
                pathProp.ValueKind != JsonValueKind.String)
                return false;
            if (!item.TryGetProperty("revoked", out var revokedProp) ||
                revokedProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            if (!item.TryGetProperty("content_sha256", out var shaProp) ||
                shaProp.ValueKind != JsonValueKind.String)
                return false;

            string? path = pathProp.GetString();
            string? sha = shaProp.GetString();
            bool revoked = revokedProp.GetBoolean();
            string? entryNorm = NormalizeRelativePath(path);
            if (entryNorm == null || !IsAllowedExtension(entryNorm)) return false;
            if (!revoked && !IsValidSha256(sha)) return false;
            parsed.Add(new GrantRecord(libraryRoot, entryNorm, sha ?? "", revoked));
        }

        return TryResolveRecordsHash(parsed, libraryRoot, normalized, out expectedHash);
    }

    private static string? ResolveInsideLibrary(string libraryDir, string normalizedRelativePath)
    {
        string root = Path.GetFullPath(libraryDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(root, normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
    }
}

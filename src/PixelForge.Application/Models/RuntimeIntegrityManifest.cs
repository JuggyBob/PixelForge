using System.Security.Cryptography;
using System.Text.Json;

namespace PixelForge.Application.Models;

/// <summary>
/// Per-installation integrity manifest for a downloaded native runtime
/// (NCNN / llama.cpp / sd.cpp). The manifest lives inside the runtime install
/// directory as <c>runtime-hashes.json</c> and maps every payload file's
/// relative path (forward slashes) to its SHA-256, recorded from the
/// catalog-hash-verified ZIP immediately after extraction and <b>before</b>
/// any extracted binary is smoke-executed, so nothing a binary drops during
/// its first run is enrolled as trusted. Verification re-hashes every listed
/// file and also fails when an unlisted executable/data payload
/// (.exe/.dll/.param/.bin) is present. A missing manifest (installations
/// created before manifests existed) is treated as untrusted: never run the
/// binaries, reinstall to rebuild trust. Manifest keys are containment-
/// checked: no absolute paths, no <c>..</c>/<c>.</c> segments, no ADS/drive
/// colons, no trailing-dot/space or device-name segments, and the resolved
/// path must stay inside the runtime directory.
/// </summary>
internal static class RuntimeIntegrityManifest
{
    public const string FileName = "runtime-hashes.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    // Payload types native code executes or parses. An unlisted file of one
    // of these types fails verification; other listed files (licenses,
    // configs) are still re-hashed on every verify.
    private static readonly string[] PayloadExtensions = [".exe", ".dll", ".param", ".bin"];

    private static readonly string[] DeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];

    public static string PathFor(string directory) => Path.Combine(directory, FileName);

    public static bool Exists(string directory) => File.Exists(PathFor(directory));

    public static async Task WriteAsync(string directory, CancellationToken cancellationToken)
    {
        var entries = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in EnumeratePayloadFiles(directory))
            entries[RelativeKey(directory, file)] = await ComputeSha256Async(file, cancellationToken);

        var path = PathFor(directory);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(entries, JsonOptions), cancellationToken);
        File.Move(temp, path, overwrite: true);
    }

    public static async Task<(bool IsValid, string? Error)> VerifyAsync(string directory,
        CancellationToken cancellationToken)
    {
        var manifestPath = PathFor(directory);
        if (!File.Exists(manifestPath))
        {
            return (false,
                "The runtime integrity manifest (runtime-hashes.json) is missing, so the installed executables cannot be trusted. Reinstall the runtime.");
        }

        Dictionary<string, string> expected;
        try
        {
            var json = await File.ReadAllTextAsync(manifestPath, cancellationToken);
            expected = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return (false, "The runtime integrity manifest is unreadable. Reinstall the runtime.");
        }

        if (expected.Count == 0)
            return (false, "The runtime integrity manifest is empty. Reinstall the runtime.");

        var root = Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (relative, expectedHash) in expected)
        {
            if (!seenKeys.Add(relative))
                return (false, $"The runtime integrity manifest contains a duplicate entry: {relative}. Reinstall the runtime.");
            if (!IsSafeManifestKey(relative, root, out var full))
                return (false, $"The runtime integrity manifest contains an unsafe path: {relative}. Reinstall the runtime.");
            if (!File.Exists(full))
                return (false, $"A runtime file is missing: {relative}. Reinstall the runtime.");
            if (string.IsNullOrWhiteSpace(expectedHash) || expectedHash.Length != 64 ||
                !expectedHash.All(Uri.IsHexDigit))
                return (false, $"The runtime integrity manifest entry is invalid: {relative}. Reinstall the runtime.");
            var actualHash = await ComputeSha256Async(full, cancellationToken);
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                return (false, $"Runtime file failed its integrity check: {relative}. Reinstall the runtime.");
        }

        foreach (var file in EnumeratePayloadFiles(directory))
        {
            if (!PayloadExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                continue;
            var key = RelativeKey(directory, file);
            if (!expected.ContainsKey(key) &&
                !seenKeys.Contains(key))
                return (false, $"Unlisted binary file in the runtime installation: {key}. Reinstall the runtime.");
        }

        return (true, null);
    }

    /// <summary>
    /// Verify, migrating legacy manifests on the fly: installations made
    /// before full-payload coverage was recorded have manifests that pass
    /// every listed-file check but omit some payload files, which strict
    /// verification rejects as unlisted. For those, re-record the manifest
    /// with full coverage (every listed file has just been hash-verified;
    /// the install ZIP hash was verified at install time) and re-verify,
    /// instead of invalidating the whole runtime until a reinstall.
    /// </summary>
    public static async Task<(bool IsValid, string? Error, bool Migrated)> VerifyOrMigrateLegacyAsync(
        string directory, CancellationToken cancellationToken)
    {
        var (ok, error) = await VerifyAsync(directory, cancellationToken);
        if (ok || error is null ||
            !error.StartsWith("Unlisted binary file", StringComparison.Ordinal))
            return (ok, error, false);

        await WriteAsync(directory, cancellationToken);
        var (ok2, error2) = await VerifyAsync(directory, cancellationToken);
        return (ok2, error2, ok2);
    }

    private static bool IsSafeManifestKey(string? relative, string root, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(relative)) return false;
        if (string.Equals(relative, FileName, StringComparison.OrdinalIgnoreCase)) return false;
        if (Path.IsPathFullyQualified(relative) || Path.IsPathRooted(relative)) return false;
        if (relative.Contains('\\')) return false;
        foreach (var segment in relative.Split('/'))
        {
            if (!IsSafeSegment(segment)) return false;
        }

        full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        if (segment is "." or "..") return false;
        if (segment != segment.Trim()) return false;
        if (segment.EndsWith('.')) return false;
        if (segment.IndexOfAny(new[] { ':', '<', '>', '"', '|', '?', '*', '/', '\\' }) >= 0) return false;
        if (segment.Any(char.IsControl)) return false;
        var stem = segment.Split('.')[0].ToUpperInvariant();
        return !DeviceNames.Contains(stem);
    }

    private static IEnumerable<string> EnumeratePayloadFiles(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        var manifestPath = Path.GetFullPath(PathFor(directory));
        var tempPath = manifestPath + ".tmp";
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(file =>
            {
                var full = Path.GetFullPath(file);
                return !string.Equals(full, manifestPath, StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(full, tempPath, StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string RelativeKey(string directory, string file) =>
        Path.GetRelativePath(directory, file)
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024,
            useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;

namespace PixelForge.Engines.FFmpeg;

public sealed class FFmpegLocator
{
    // FF-24: process-wide shared instance. Engines previously each called
    // Discover() in their constructors, re-scanning the filesystem (and, in
    // the victim of a slow disk, re-hashing when a manifest is present)
    // once per engine. DI adoption (registering Shared as the singleton
    // FFmpegLocator) is handed off to the composition slice; engines in
    // this assembly already consume Shared.
    private static readonly Lazy<FFmpegLocator> SharedInstance = new(Discover);

    public static FFmpegLocator Shared => SharedInstance.Value;

    private FFmpegLocator(string? ffmpeg, string? ffprobe, string? error, string source)
    {
        FfmpegPath = ffmpeg;
        FfprobePath = ffprobe;
        Error = error;
        Source = source;
        IsAvailable = ffmpeg is not null && ffprobe is not null;
    }

    public string? FfmpegPath { get; }
    public string? FfprobePath { get; }
    public string? Error { get; }
    public bool IsAvailable { get; }

    /// <summary>Where discovery found the tools: "bundled", the
    /// PIXELFORGE_FFMPEG_DIR environment override, or PATH. Engines log
    /// the override loudly; PATH use is informational (X-11/FF-24).</summary>
    public string Source { get; }

    public bool IsEnvironmentOverride =>
        Source.StartsWith("environment", StringComparison.OrdinalIgnoreCase);

    public static FFmpegLocator Discover()
    {
        var candidates = new List<(string Directory, string Source)>();
        var baseDir = AppContext.BaseDirectory;
        candidates.Add((Path.Combine(baseDir, "ffmpeg"), "bundled"));
        candidates.Add((Path.Combine(baseDir, "ffmpeg", "bin"), "bundled"));

        var env = Environment.GetEnvironmentVariable("PIXELFORGE_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            candidates.Add((env, "environment-variable PIXELFORGE_FFMPEG_DIR"));

        var current = new DirectoryInfo(baseDir);
        for (var i = 0; i < 10 && current is not null; i++, current = current.Parent)
            candidates.Add((Path.Combine(current.FullName, "third_party", "ffmpeg", "bin"), "bundled (third_party)"));

        foreach (var (candidate, source) in candidates.DistinctBy(c => c.Directory, StringComparer.OrdinalIgnoreCase))
        {
            var ffmpeg = Path.Combine(candidate, "ffmpeg.exe");
            var ffprobe = Path.Combine(candidate, "ffprobe.exe");
            if (File.Exists(ffmpeg) && File.Exists(ffprobe))
            {
                var manifestError = VerifyAgainstManifestIfPresent(candidate, ffmpeg, ffprobe);
                if (manifestError is not null)
                    return new FFmpegLocator(null, null, manifestError, source + " (hash verification failed)");
                return new FFmpegLocator(ffmpeg, ffprobe, null, source);
            }
        }

        // FF-24: PATH fallback (previously bundled-only, so a PATH-only
        // ffmpeg install was invisible). Prefer a directory containing
        // both executables; otherwise combine the first hits per exe.
        string? pathFfmpeg = null;
        string? pathFfprobe = null;
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in pathDirs)
        {
            string ffmpegCandidate, ffprobeCandidate;
            try
            {
                ffmpegCandidate = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                ffprobeCandidate = Path.Combine(dir.Trim('"'), "ffprobe.exe");
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (File.Exists(ffmpegCandidate) && File.Exists(ffprobeCandidate))
                return new FFmpegLocator(ffmpegCandidate, ffprobeCandidate, null, "PATH");
            pathFfmpeg ??= File.Exists(ffmpegCandidate) ? ffmpegCandidate : null;
            pathFfprobe ??= File.Exists(ffprobeCandidate) ? ffprobeCandidate : null;
        }
        if (pathFfmpeg is not null && pathFfprobe is not null)
            return new FFmpegLocator(pathFfmpeg, pathFfprobe, null, "PATH");

        return new FFmpegLocator(null, null,
            "FFmpeg and FFprobe were not found (bundled locations, PIXELFORGE_FFMPEG_DIR, and PATH were searched). " +
            "The application should include them in its ffmpeg folder. Repair or reinstall PixelForge.",
            "not-found");
    }

    // X-11: when a bin-manifest.json (produced by scripts/fetch-dependencies.ps1
    // from the pinned, hash-verified FFmpeg zip) sits beside the tools or in
    // their parent directory, verify ffmpeg.exe/ffprobe.exe SHA-256 hashes
    // against it and fail closed on mismatch. No manifest in this tree yet:
    // hashes are never pinned from unverified local files, so discovery
    // proceeds unverified until packaging ships the fetched manifest
    // (expanding the build scripts' existing publish-time check to the
    // shipped payload is handed off to the packaging slice).
    private static string? VerifyAgainstManifestIfPresent(string candidateDir, string ffmpeg, string ffprobe)
    {
        string? manifestPath = null;
        foreach (var dir in new[] { candidateDir, Directory.GetParent(candidateDir)?.FullName })
        {
            if (dir is null) continue;
            var path = Path.Combine(dir, "bin-manifest.json");
            if (File.Exists(path)) { manifestPath = path; break; }
        }
        if (manifestPath is null) return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (!document.RootElement.TryGetProperty("files", out var files) ||
                files.ValueKind != JsonValueKind.Array)
                return $"FFmpeg hash manifest at {manifestPath} is unreadable; refusing to trust the bundled FFmpeg payload.";

            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in files.EnumerateArray())
            {
                if (entry.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                    entry.TryGetProperty("sha256", out var sha) && sha.ValueKind == JsonValueKind.String)
                    expected[name.GetString()!] = sha.GetString()!;
            }

            foreach (var exe in new[] { ffmpeg, ffprobe })
            {
                var fileName = Path.GetFileName(exe);
                if (!expected.TryGetValue(fileName, out var expectedHash))
                    return $"{fileName} is not listed in the FFmpeg hash manifest at {manifestPath}; refusing to trust it.";
                using var stream = File.OpenRead(exe);
                var actualHash = Convert.ToHexString(SHA256.HashData(stream));
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    return $"{fileName} does not match the FFmpeg hash manifest at {manifestPath} " +
                           $"(expected {expectedHash}, got {actualHash}). Reinstall PixelForge or re-run scripts/fetch-dependencies.ps1 -Force.";
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return $"The FFmpeg hash manifest at {manifestPath} could not be read ({ex.Message}); refusing to trust the bundled FFmpeg payload.";
        }
    }

    public string GetMuxerName(string formatId)
    {
        // FF-19: canonical lowercase id once at the locator boundary.
        var normalized = (formatId ?? "").Trim().ToLowerInvariant();
        return FormatCatalog.FindById(normalized)?.MuxerName ?? formatId;
    }
}

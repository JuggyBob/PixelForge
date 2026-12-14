using System.Collections.Frozen;

namespace PixelForge.Domain.Capabilities;

public static class CompatibilityMatrix
{
    private static readonly Dictionary<string, HashSet<string>> VideoStreams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mp4"] = new(StringComparer.OrdinalIgnoreCase) { "h264", "hevc", "av1", "mpeg4" },
        ["mkv"] = new(StringComparer.OrdinalIgnoreCase) { "h264", "hevc", "av1", "vp9", "vp8", "mpeg4", "prores" },
        ["mov"] = new(StringComparer.OrdinalIgnoreCase) { "h264", "hevc", "prores", "mpeg4" },
        ["webm"] = new(StringComparer.OrdinalIgnoreCase) { "vp8", "vp9", "av1" },
        ["avi"] = new(StringComparer.OrdinalIgnoreCase) { "mpeg4" },
        ["gif"] = new(StringComparer.OrdinalIgnoreCase) { "gif" }
    };

    private static readonly Dictionary<string, HashSet<string>> AudioStreams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mp4"] = new(StringComparer.OrdinalIgnoreCase) { "aac", "mp3", "alac" },
        ["m4a"] = new(StringComparer.OrdinalIgnoreCase) { "aac", "alac" },
        ["mkv"] = new(StringComparer.OrdinalIgnoreCase) { "aac", "mp3", "flac", "opus", "vorbis", "pcm_s16le", "alac" },
        ["mov"] = new(StringComparer.OrdinalIgnoreCase) { "aac", "mp3", "pcm_s16le", "alac" },
        ["webm"] = new(StringComparer.OrdinalIgnoreCase) { "opus", "vorbis" },
        ["avi"] = new(StringComparer.OrdinalIgnoreCase) { "mp3", "pcm_s16le" },
        ["gif"] = new(StringComparer.OrdinalIgnoreCase) { },
        ["mka"] = new(StringComparer.OrdinalIgnoreCase) { "aac", "mp3", "flac", "opus", "vorbis", "pcm_s16le", "alac" },
        ["mp3"] = new(StringComparer.OrdinalIgnoreCase) { "mp3" },
        ["wav"] = new(StringComparer.OrdinalIgnoreCase) { "pcm_s16le" },
        ["flac"] = new(StringComparer.OrdinalIgnoreCase) { "flac" },
        ["aac"] = new(StringComparer.OrdinalIgnoreCase) { "aac" },
        ["ogg"] = new(StringComparer.OrdinalIgnoreCase) { "vorbis", "opus" },
        ["opus"] = new(StringComparer.OrdinalIgnoreCase) { "opus" }
    };

    // DOM-03: null/empty/unknown containers are never compatible and never
    // throw; ids are trimmed before lookup.
    public static bool IsVideoCodecCompatible(string? containerId, string? codecId)
    {
        var container = CatalogLookup.NormalizeId(containerId);
        var codec = CatalogLookup.NormalizeId(codecId);
        return container is not null && codec is not null &&
               VideoStreams.TryGetValue(container, out var set) && set.Contains(codec);
    }

    public static bool IsAudioCodecCompatible(string? containerId, string? codecId)
    {
        var container = CatalogLookup.NormalizeId(containerId);
        var codec = CatalogLookup.NormalizeId(codecId);
        return container is not null && codec is not null &&
               AudioStreams.TryGetValue(container, out var set) && set.Contains(codec);
    }

    public static bool CanCopyVideo(string containerId, string codecId) => IsVideoCodecCompatible(containerId, codecId);

    public static bool CanCopyAudio(string containerId, string codecId) => IsAudioCodecCompatible(containerId, codecId);

    // DOM-04: never hand out the live static sets; callers receive a frozen
    // copy they cannot cast back to a mutable HashSet and use to corrupt the
    // process-wide matrix. Unknown/null containers get an empty frozen set.
    public static IReadOnlySet<string> GetCompatibleVideoCodecs(string? containerId)
    {
        var container = CatalogLookup.NormalizeId(containerId);
        return container is not null && VideoStreams.TryGetValue(container, out var set)
            ? set.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
            : FrozenSet<string>.Empty;
    }

    public static IReadOnlySet<string> GetCompatibleAudioCodecs(string? containerId)
    {
        var container = CatalogLookup.NormalizeId(containerId);
        return container is not null && AudioStreams.TryGetValue(container, out var set)
            ? set.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
            : FrozenSet<string>.Empty;
    }

    public static string GetDefaultVideoCodec(string? containerId) => (CatalogLookup.NormalizeId(containerId) ?? "").ToLowerInvariant() switch
    {
        "webm" => "vp9",
        "avi" => "mpeg4",
        "gif" => "gif",
        _ => "h264"
    };

    public static string GetDefaultAudioCodec(string? containerId) => (CatalogLookup.NormalizeId(containerId) ?? "").ToLowerInvariant() switch
    {
        "webm" => "opus",
        "ogg" => "vorbis",
        "opus" => "opus",
        "flac" => "flac",
        "wav" => "pcm_s16le",
        "avi" => "mp3",
        "mp3" => "mp3",
        "aac" => "aac",
        "m4a" => "aac",
        _ => "aac"
    };

    /// <summary>
    /// True only for known audio-capable containers (DOM-03). Null, empty and
    /// unknown containers return false: a capability predicate must fail
    /// closed, not default to true.
    /// </summary>
    public static bool ContainerSupportsAudio(string? containerId)
    {
        var container = CatalogLookup.NormalizeId(containerId);
        return container is not null &&
               AudioStreams.TryGetValue(container, out var set) && set.Count > 0;
    }

    public static bool ContainerSupportsSubtitles(string? containerId) => (CatalogLookup.NormalizeId(containerId) ?? "").ToLowerInvariant() switch
    {
        "mp4" => true,
        "mkv" => true,
        "mov" => true,
        "avi" => false,
        "webm" => true,
        "gif" => false,
        _ => false
    };

    public static bool ContainerSupportsChapters(string? containerId) => (CatalogLookup.NormalizeId(containerId) ?? "").ToLowerInvariant() switch
    {
        "mp4" => true,
        "mkv" => true,
        "mov" => true,
        "webm" => true,
        "avi" => false,
        "gif" => false,
        _ => false
    };

    public static bool ContainerSupportsFastStart(string? containerId) =>
        string.Equals(CatalogLookup.NormalizeId(containerId), "mp4", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(CatalogLookup.NormalizeId(containerId), "mov", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(CatalogLookup.NormalizeId(containerId), "m4a", StringComparison.OrdinalIgnoreCase);
}

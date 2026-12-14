namespace PixelForge.Domain.Constants;

/// <summary>
/// Single source for the process-wide ImageMagick resource limits every
/// image engine applies (IMG-20). Magick.NET <c>ResourceLimits</c> are
/// process-wide, so whichever engine set them last used to win and the
/// values were duplicated (consts and one-shot bools) in four assemblies.
/// Engines now read these constants and route one-time configuration
/// through <see cref="EnsureMagickConfigured"/> so the limits are applied
/// exactly once, identically, process-wide.
/// </summary>
public static class ImageLimits
{
    /// <summary>1536 MiB native pixel-memory cap.</summary>
    public const ulong MagickMemoryLimitBytes = 1536UL * 1024 * 1024;

    /// <summary>8 GiB native disk (temp/cache) cap.</summary>
    public const ulong MagickDiskLimitBytes = 8UL * 1024 * 1024 * 1024;

    /// <summary>Maximum accepted image width/height in pixels.</summary>
    public const int MagickWidthLimit = 32768;

    /// <summary>Maximum accepted image width/height in pixels.</summary>
    public const int MagickHeightLimit = 32768;

    /// <summary>Magick worker threads: processor count clamped to 1-8.</summary>
    public static ulong MagickThreadLimit =>
        (ulong)Math.Clamp(Environment.ProcessorCount, 1, 8);

    private static readonly object Sync = new();
    private static bool _configured;

    /// <summary>
    /// Runs <paramref name="configure"/> exactly once per process (under a
    /// lock, so concurrent engine construction cannot observe a
    /// half-applied state). Domain intentionally does not reference
    /// Magick.NET; each engine supplies the callback that assigns
    /// <c>ResourceLimits</c> from the constants above.
    /// </summary>
    public static void EnsureMagickConfigured(Action configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (_configured) return;
        lock (Sync)
        {
            if (_configured) return;
            configure();
            _configured = true;
        }
    }
}

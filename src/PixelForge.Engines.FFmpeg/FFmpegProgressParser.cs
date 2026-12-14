using System.Globalization;
using PixelForge.Domain.Models;

namespace PixelForge.Engines.FFmpeg;

/// <summary>
/// Shared FFmpeg <c>-progress pipe:1</c> line parser (FF-22). One
/// implementation serves FFmpegEngine and FFmpegToolsEngine (previously
/// two near-identical private copies that could drift).
///
/// Semantics:
///  - Known duration (&gt; 0): determinate percent clamped to 0.99 while
///    encoding; <c>progress=end</c> reports 0.99 "Finalizing…", never
///    100% — 100% is reported only by callers after output verification.
///  - Unknown duration (0): indeterminate progress with elapsed/media
///    time, throttled; <c>progress=end</c> stays indeterminate.
/// Reports are throttled to at most one per 180 ms unless the fraction
/// moved materially.
/// </summary>
public sealed class FFmpegProgressParser
{
    private readonly double _duration;
    private readonly IProgress<ProcessingProgress> _progress;
    private long _lastReportTick;
    private double _lastFraction = -1;
    private string? _speed;
    private long _lastIndeterminateTick;

    public FFmpegProgressParser(double duration, IProgress<ProcessingProgress> progress)
    {
        _duration = duration;
        _progress = progress;
    }

    public void ParseLine(string line)
    {
        var index = line.IndexOf('=');
        if (index <= 0) return;
        var key = line[..index].Trim();
        var value = line[(index + 1)..].Trim();
        switch (key)
        {
            case "out_time_us":
            case "out_time_ms":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                {
                    var seconds = micros / 1_000_000.0;
                    if (_duration > 0)
                    {
                        var fraction = Math.Clamp(seconds / _duration, 0, 0.99);
                        Report(fraction, seconds);
                    }
                    else
                    {
                        ReportIndeterminate(seconds);
                    }
                }
                break;
            case "speed":
                _speed = value;
                break;
            case "progress" when value == "end":
                // FF-22: encoding finished is not job completion; the
                // caller still has to verify the output before 100%.
                if (_duration > 0)
                    _progress.Report(ProcessingProgress.Percent(0.99, "Finalizing…"));
                else
                    _progress.Report(ProcessingProgress.Indeterminate("Finalizing…"));
                break;
        }
    }

    private void Report(double fraction, double seconds)
    {
        var now = Environment.TickCount64;
        if (now - _lastReportTick < 180 && Math.Abs(fraction - _lastFraction) < 0.005) return;
        _lastReportTick = now;
        _lastFraction = fraction;
        var message = $"{FormatTime(seconds)} of {FormatTime(_duration)}{(_speed is null ? "" : " · " + _speed)}";
        _progress.Report(ProcessingProgress.Percent(fraction, message));
    }

    private void ReportIndeterminate(double mediaSeconds)
    {
        var now = Environment.TickCount64;
        if (now - _lastIndeterminateTick < 500) return;
        _lastIndeterminateTick = now;
        _progress.Report(ProcessingProgress.Indeterminate(
            $"Processing… {FormatTime(mediaSeconds)} encoded{(_speed is null ? "" : " · " + _speed)}"));
    }

    private static string FormatTime(double seconds) => seconds >= 3600
        ? TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss")
        : TimeSpan.FromSeconds(seconds).ToString(@"m\:ss");
}

/// <summary>Pix_fmt helpers shared by the conversion/tools/upscaler engines
/// (FF-18/FF-20): reading the real pixel format from MediaInfo tags (with
/// a legacy fallback for infos produced before FFprobeService recorded
/// pix_fmt separately from color_space), bit-depth detection, and the
/// explicit 10-bit output choice.</summary>
public static class MediaPixFmt
{
    public static string? GetInputPixFmt(MediaInfo? info)
    {
        if (info is null) return null;
        if (info.Tags is not null &&
            info.Tags.TryGetValue("pix_fmt", out var pixFmt) &&
            !string.IsNullOrWhiteSpace(pixFmt))
            return pixFmt.ToLowerInvariant();
        // Legacy fallback: infos built before FF-20 abused ColorSpace to
        // carry the pixel format. Recognize pixel-format-shaped values
        // and ignore real color-space names (bt709, smpte170m, ...).
        var colorSpace = info.ColorSpace;
        if (!string.IsNullOrWhiteSpace(colorSpace) && LooksLikePixFmt(colorSpace))
            return colorSpace.ToLowerInvariant();
        return null;
    }

    private static bool LooksLikePixFmt(string value)
    {
        var v = value.ToLowerInvariant();
        return v.StartsWith("yuv", StringComparison.Ordinal) ||
               v.StartsWith("rgb", StringComparison.Ordinal) ||
               v.StartsWith("bgr", StringComparison.Ordinal) ||
               v.StartsWith("nv12", StringComparison.Ordinal) ||
               v.StartsWith("p0", StringComparison.Ordinal) ||
               v.StartsWith("pal", StringComparison.Ordinal) ||
               v.Contains("420", StringComparison.Ordinal) ||
               v.Contains("422", StringComparison.Ordinal) ||
               v.Contains("444", StringComparison.Ordinal);
    }

    /// <summary>8, 10, 12 or 16 for common ffmpeg pixel formats; 8 when unknown.</summary>
    public static int GetBitDepth(string? pixFmt)
    {
        if (string.IsNullOrWhiteSpace(pixFmt)) return 8;
        var pf = pixFmt.ToLowerInvariant();
        if (pf.Contains("p016", StringComparison.Ordinal) || pf.Contains("16le", StringComparison.Ordinal) ||
            pf.Contains("16be", StringComparison.Ordinal) || pf.EndsWith("16", StringComparison.Ordinal))
            return 16;
        if (pf.Contains("12", StringComparison.Ordinal)) return 12;
        if (pf.Contains("10", StringComparison.Ordinal) || pf.Contains("p010", StringComparison.Ordinal))
            return 10;
        return 8;
    }

    public static bool IsHighBitDepth(MediaInfo? info) => GetBitDepth(GetInputPixFmt(info)) > 8;

    /// <summary>PQ/HLG/ARIB transfer characteristics (HDR), by ffprobe name.</summary>
    public static bool IsHdrTransfer(string? transfer) =>
        transfer is not null && (transfer.Contains("2084", StringComparison.OrdinalIgnoreCase) ||
                                 transfer.Contains("pq", StringComparison.OrdinalIgnoreCase) ||
                                 transfer.Contains("hlg", StringComparison.OrdinalIgnoreCase) ||
                                 transfer.Contains("arib", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Output pixel format for a re-encode (FF-18): yuv420p10le only when
    /// the input is high-bit-depth AND the encoder is known to accept
    /// 10-bit 4:2:0; otherwise yuv420p, with <paramref name="lossWarning"/>
    /// explaining the reduction instead of dropping bit depth silently.
    /// ProRes keeps its existing yuv422p10le handling at call sites.
    /// </summary>
    public static string ChooseOutputPixFmt(string encoderId, MediaInfo? input, out string? lossWarning)
    {
        lossWarning = null;
        var inputPixFmt = GetInputPixFmt(input);
        var bitDepth = GetBitDepth(inputPixFmt);
        if (bitDepth <= 8) return "yuv420p";
        if (Supports10Bit420(encoderId)) return "yuv420p10le";
        lossWarning = $"The source is {bitDepth}-bit ({inputPixFmt}); encoder {encoderId} does not accept " +
                      "10-bit 4:2:0, so the output is reduced to 8-bit yuv420p.";
        return "yuv420p";
    }

    private static bool Supports10Bit420(string encoderId)
    {
        var id = (encoderId ?? "").ToLowerInvariant();
        return id.Contains("265", StringComparison.Ordinal) ||
               id.Contains("hevc", StringComparison.Ordinal) ||
               id.Contains("av1", StringComparison.Ordinal) ||
               id.Contains("svtav1", StringComparison.Ordinal) ||
               id.Contains("aom", StringComparison.Ordinal) ||
               id.Contains("vpx", StringComparison.Ordinal) ||
               // Hardware encoders accept 10-bit 4:2:0 only for HEVC/AV1.
               ((id.Contains("hevc", StringComparison.Ordinal) || id.Contains("av1", StringComparison.Ordinal)) &&
                (id.Contains("_nvenc", StringComparison.Ordinal) ||
                 id.Contains("_qsv", StringComparison.Ordinal) ||
                 id.Contains("_amf", StringComparison.Ordinal))) ||
               id.Contains("vaapi", StringComparison.Ordinal) ||
               id.Contains("videotoolbox", StringComparison.Ordinal);
    }
}

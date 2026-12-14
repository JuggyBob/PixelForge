using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Engines.FFmpeg;

namespace PixelForge.Engines.FFmpegTools;

public sealed partial class FFmpegToolsEngine
{
    // FF-26: video merge input ceiling (see audio merge rationale).
    private const int MaxVideoMergeInputs = 50;

    // FF-19: canonical lowercase ids once at engine entry.
    internal static void NormalizeVideoSettings(OperationSettings settings)
    {
        static string Lower(string? value) => (value ?? "").Trim().ToLowerInvariant();
        if (settings is VideoToolSettings video)
        {
            video.ContainerFormatId = Lower(video.ContainerFormatId);
            video.VideoCodecId = Lower(video.VideoCodecId);
            video.VideoEncoderId = Lower(video.VideoEncoderId);
            video.AudioCodecId = Lower(video.AudioCodecId);
            video.AudioEncoderId = Lower(video.AudioEncoderId);
            video.ExtractAudioFormatId = Lower(video.ExtractAudioFormatId);
            video.ExtractAudioCodecId = Lower(video.ExtractAudioCodecId);
            video.ExtractAudioEncoderId = Lower(video.ExtractAudioEncoderId);
            video.ThumbnailFormatId = Lower(video.ThumbnailFormatId);
            video.SubtitleFormatId = Lower(video.SubtitleFormatId);
        }
    }

    private ValidationResult ValidateVideoTool(VideoToolSettings settings, ProcessingRequest request,
        FFmpegCapabilities capabilities)
    {
        var issues = new List<ValidationIssue>();
        var info = request.InputInfo;
        if (info is not { Category: MediaCategory.Video })
        {
            issues.Add(ValidationIssue.Error("video.tools.input", "Choose a video file for this tool."));
            return new ValidationResult { Issues = issues };
        }

        if (settings.Tool == VideoToolOperation.Thumbnail)
        {
            var format = FormatCatalog.FindById(settings.ThumbnailFormatId);
            if (format is null || format.Category != MediaCategory.Image ||
                format.Id is not ("jpg" or "png" or "webp" or "avif" or "tif" or "bmp"))
                issues.Add(ValidationIssue.Error("video.thumbnail.format", "Choose a supported thumbnail image format."));
            if (info.DurationSeconds is > 0 && settings.ThumbnailTimeSeconds >= info.DurationSeconds)
                issues.Add(ValidationIssue.Error("video.thumbnail.time", "Choose a timestamp inside the video.", "ThumbnailTimeSeconds"));
            return new ValidationResult { Issues = issues };
        }

        if (settings.Tool == VideoToolOperation.ExtractAudio)
        {
            var format = FormatCatalog.FindById(settings.ExtractAudioFormatId);
            if (format is null || format.Category != MediaCategory.Audio ||
                !capabilities.Capability.Formats.Any(f => f.Id == format.Id && f.Category == MediaCategory.Audio && f.CanWrite))
                issues.Add(ValidationIssue.Error("video.audio.format", "Choose an available audio format."));
            if (info.AudioCodec is null)
                issues.Add(ValidationIssue.Error("video.audio.none", "The video has no audio stream to extract."));
            return new ValidationResult { Issues = issues };
        }

        if (settings.Tool == VideoToolOperation.Subtitles && settings.SubtitleMode is SubtitleToolMode.Extract or SubtitleToolMode.Convert)
        {
            if (settings.SubtitleFormatId is not ("srt" or "vtt" or "ass"))
                issues.Add(ValidationIssue.Error("video.subtitles.format", "Choose SRT, VTT or ASS subtitle output."));
            if ((info.SubtitleStreamCount ?? 0) == 0)
                issues.Add(ValidationIssue.Error("video.subtitles.none", "The video has no subtitle streams."));
            var subtitle = GetSubtitleStream(info, settings.SubtitleStreamIndex);
            if (subtitle is not null && IsBitmapSubtitle(subtitle.Codec))
                issues.Add(ValidationIssue.Error("video.subtitles.bitmap",
                    "Image-based subtitles cannot be converted to text without OCR. Choose a text subtitle track."));
            return new ValidationResult { Issues = issues };
        }

        if (settings.Tool == VideoToolOperation.Merge)
        {
            var paths = MergePaths(request.InputPath, settings.MergeInputPaths);
            if (paths.Count < 2)
                issues.Add(ValidationIssue.Error("video.merge.count", "Add at least two compatible videos to merge."));
            if (paths.Count > MaxVideoMergeInputs)
                issues.Add(ValidationIssue.Error("video.merge.count",
                    $"At most {MaxVideoMergeInputs} videos can be merged at once ({paths.Count} were given).", "MergeInputPaths"));
            var missing = paths.Where(p => !File.Exists(p)).ToList();
            if (missing.Count > 0)
                issues.Add(ValidationIssue.Error("video.merge.missing",
                    $"These merge inputs do not exist: {string.Join(", ", missing.Select(Path.GetFileName))}"));
        }

        if (settings.Tool == VideoToolOperation.ReplaceAudio)
        {
            if (string.IsNullOrWhiteSpace(settings.ReplacementAudioPath) || !File.Exists(settings.ReplacementAudioPath))
                issues.Add(ValidationIssue.Error("video.audio.replacement", "Choose an audio file to use as the replacement."));
            if (info.VideoCodec is null)
                issues.Add(ValidationIssue.Error("video.audio.novideo", "The input has no video stream."));
        }

        if (settings.Tool == VideoToolOperation.Trim)
        {
            var duration = info.DurationSeconds ?? 0;
            if (settings.TrimStartSeconds < 0)
                issues.Add(ValidationIssue.Error("video.trim.start", "Trim start cannot be negative."));
            if (settings.TrimEndSeconds > 0 && settings.TrimEndSeconds <= settings.TrimStartSeconds)
                issues.Add(ValidationIssue.Error("video.trim.range", "Trim end must be after trim start.", "TrimEndSeconds"));
            if (duration > 0 && settings.TrimStartSeconds >= duration)
                issues.Add(ValidationIssue.Error("video.trim.start", "Trim start is beyond the end of the video."));
        }

        if (settings.Tool == VideoToolOperation.Gif)
        {
            if (settings.GifEndSeconds <= settings.GifStartSeconds)
                issues.Add(ValidationIssue.Error("video.gif.range", "GIF end must be after the start.", "GifEndSeconds"));
            if (settings.GifFps is < 1 or > 30)
                issues.Add(ValidationIssue.Error("video.gif.fps", "GIF frame rate must be between 1 and 30 fps."));
            if (settings.GifWidth is < 16 or > 1920)
                issues.Add(ValidationIssue.Error("video.gif.width", "GIF width must be between 16 and 1920 pixels."));
        }

        if (settings.Tool == VideoToolOperation.Compress)
        {
            if (settings.TargetSizeMb <= 0)
                issues.Add(ValidationIssue.Error("video.targetsize", "Choose a target size greater than zero.", "TargetSizeMb"));
        }

        if (settings.Tool == VideoToolOperation.ResizeFrameRate)
        {
            if (settings.ResizeWidth is <= 0)
                issues.Add(ValidationIssue.Error("video.resize.width", "Width must be greater than zero."));
            if (settings.ResizeHeight is <= 0)
                issues.Add(ValidationIssue.Error("video.resize.height", "Height must be greater than zero."));
            if (settings.FrameRate is < 0 or > 240)
                issues.Add(ValidationIssue.Error("video.resize.fps", "Frame rate must be between 0 and 240."));
        }

        // FF-08/FF-18: explicit QualityValue/VideoBitrateKbps overrides are
        // range-checked here (defaults 23 / 8000 kbps are always in range).
        if (settings.Tool is not (VideoToolOperation.Thumbnail or VideoToolOperation.ExtractAudio))
        {
            if (!double.IsFinite(settings.QualityValue) || settings.QualityValue is < 0 or > 63)
                issues.Add(ValidationIssue.Error("video.tools.quality", "Quality must be between 0 and 63.", "QualityValue"));
            if (settings.VideoBitrateKbps != 8000 && settings.VideoBitrateKbps is < 100 or > 200_000)
                issues.Add(ValidationIssue.Error("video.tools.bitrate", "Video bitrate must be between 100 and 200,000 kbps.", "VideoBitrateKbps"));
            if (settings.AudioBitrateKbps is < 8 or > 1536)
                issues.Add(ValidationIssue.Warning("video.tools.audiobitrate", "Audio bitrate will be clamped to the supported 8-1536 kbps range.", "AudioBitrateKbps"));
        }

        if (settings.Tool is not (VideoToolOperation.Thumbnail or VideoToolOperation.ExtractAudio))
        {
            var container = settings.Tool == VideoToolOperation.Gif ? "gif" : settings.ContainerFormatId;
            var format = capabilities.Capability.Formats.FirstOrDefault(f =>
                f.Category == MediaCategory.Video && f.CanWrite &&
                string.Equals(f.Id, container, StringComparison.OrdinalIgnoreCase));
            if (format is null)
                issues.Add(ValidationIssue.Error("video.tools.container", "The selected video container is not available."));
        }

        // B4: Subtitles Embed/Drop re-encode through ExecuteWithVideoEncoderAsync
        // in ProcessSubtitleAsync (Extract/Convert return early above and
        // need no video encoder), so they require one here. EditMetadata
        // requires one only when a video encode is statically required:
        // a different container, no source video codec, or a codec that
        // cannot be stream-copied into the container. When the video can
        // be copied, metadata editing first tries a remux and needs no
        // encoder unless that remux fails at runtime.
        var needsVideoEncoder = (settings.Tool is VideoToolOperation.Compress or VideoToolOperation.Stabilize or
            VideoToolOperation.HdrToSdr or VideoToolOperation.ResizeFrameRate or
            VideoToolOperation.Merge or VideoToolOperation.ReplaceAudio) ||
            (settings.Tool == VideoToolOperation.Trim && settings.FrameAccurateTrim) ||
            // FF-10: Embed/Drop stream-copy the video when the container and
            // codec allow it (see ProcessSubtitleAsync); an encoder is
            // required only when that copy path is unavailable.
            (settings.Tool == VideoToolOperation.Subtitles &&
                settings.SubtitleMode is SubtitleToolMode.Embed or SubtitleToolMode.Drop &&
                !CanStreamCopyForSubtitles(settings, info)) ||
            (settings.Tool == VideoToolOperation.EditMetadata && VideoMetadataRequiresEncode(settings, info));
        if (needsVideoEncoder)
        {
            var container = settings.ContainerFormatId;
            var requestedCodec = string.IsNullOrWhiteSpace(settings.VideoCodecId) || string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase)
                ? DefaultVideoCodec(container)
                : settings.VideoCodecId;
            var codec = capabilities.Capability.VideoCodecs.FirstOrDefault(c =>
                            string.Equals(c.Id, requestedCodec, StringComparison.OrdinalIgnoreCase))
                        ?? capabilities.Capability.VideoCodecs.FirstOrDefault(c =>
                            string.Equals(c.Id, DefaultVideoCodec(container), StringComparison.OrdinalIgnoreCase));
            if (codec is null || !codec.Encoders.Any(e => e.IsAvailable))
                issues.Add(ValidationIssue.Error("video.tools.encoder", "No usable video encoder is available for this container."));
            else if (!CompatibilityMatrix.IsVideoCodecCompatible(container, codec.Id))
                issues.Add(ValidationIssue.Warning("video.tools.codec",
                    $"{codec.DisplayName} is not compatible with the selected container; PixelForge will use the container default."));
        }

        return new ValidationResult { Issues = issues };
    }

    // FF-10: subtitle-only changes (Embed/Drop) can stream-copy audio/video
    // when the container is unchanged, the requested video codec already
    // matches the source (or is copy/default-equal), and the source codec
    // is copyable into that container. Anything else re-encodes.
    private static bool CanStreamCopyForSubtitles(VideoToolSettings settings, MediaInfo? info)
    {
        if (info?.VideoCodec is null) return false;
        var container = (settings.ContainerFormatId ?? "").Trim().ToLowerInvariant();
        if (!string.Equals(info.FormatId, container, StringComparison.OrdinalIgnoreCase)) return false;
        if (!CompatibilityMatrix.CanCopyVideo(container, info.VideoCodec)) return false;
        return string.IsNullOrWhiteSpace(settings.VideoCodecId) ||
               string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(settings.VideoCodecId, info.VideoCodec, StringComparison.OrdinalIgnoreCase);
    }

    private static bool VideoMetadataRequiresEncode(VideoToolSettings settings, MediaInfo info)
    {
        var sameContainer = string.Equals(info.FormatId, settings.ContainerFormatId,
            StringComparison.OrdinalIgnoreCase);
        return !sameContainer || info.VideoCodec is null ||
               !CompatibilityMatrix.CanCopyVideo(settings.ContainerFormatId, info.VideoCodec);
    }

    private async Task<ProcessingResult> ProcessVideoToolAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        // FF-26: repeat CanWrite on the process path (direct calls bypass
        // queue validation). Thumbnail uses the static catalog (image
        // formats are validated there); other tools check the runtime
        // capability formats.
        var writeCheckCapabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var (writeFormatId, writeCategory) = settings.Tool switch
        {
            VideoToolOperation.Thumbnail => (settings.ThumbnailFormatId, MediaCategory.Image),
            VideoToolOperation.ExtractAudio => (settings.ExtractAudioFormatId, MediaCategory.Audio),
            VideoToolOperation.Gif => ("gif", MediaCategory.Video),
            _ => (settings.ContainerFormatId, MediaCategory.Video)
        };
        var writeFormat = writeCheckCapabilities.Capability.Formats.FirstOrDefault(f =>
            f.Category == writeCategory &&
            string.Equals(f.Id, writeFormatId, StringComparison.OrdinalIgnoreCase));
        if (settings.Tool == VideoToolOperation.Thumbnail)
        {
            // FormatDefinition carries no CanWrite flag (runtime writability
            // lives on capability MediaFormats, which may not list every
            // image2 variant); repeat the catalog category/existence check
            // that validation performs.
            var catalogFormat = FormatCatalog.FindById(writeFormatId);
            if (catalogFormat is null || catalogFormat.Category != MediaCategory.Image)
                return ProcessingResult.Fail("The selected thumbnail format is not available for writing.");
        }
        else if (writeFormat is null || !writeFormat.CanWrite)
            return ProcessingResult.Fail("The selected output format is not available for writing.");

        return settings.Tool switch
        {
            VideoToolOperation.Compress => await ProcessVideoCompressAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.Trim => await ProcessVideoTrimAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.Merge => await ProcessVideoMergeAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.Stabilize => await ProcessVideoStabilizeAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.Thumbnail => await ProcessThumbnailAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.Gif => await ProcessGifAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.ExtractAudio => await ProcessVideoExtractAudioAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.ReplaceAudio => await ProcessVideoReplaceAudioAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.Subtitles => await ProcessSubtitleAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.EditMetadata => await ProcessVideoMetadataAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.HdrToSdr => await ProcessHdrAsync(request, settings, progress, cancellationToken),
            VideoToolOperation.ResizeFrameRate => await ProcessResizeFrameRateAsync(request, settings, progress, cancellationToken),
            _ => ProcessingResult.Fail("The selected video tool is not available.")
        };
    }

    private async Task<ProcessingResult> ProcessVideoCompressAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var plan = ResolveVideoPlan(settings, capabilities, out var planWarnings);
        // FF-03: never map bitmap subtitles into a text encoder.
        if (settings.SubtitleMode != SubtitleToolMode.Drop &&
            CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId))
        {
            var plannedSubtitleCodec = settings.SubtitleMode == SubtitleToolMode.Embed
                ? ResolveSubtitleCodecPreservingCopy(settings.ContainerFormatId, request.InputInfo, out _)
                : ResolveSubtitleCodec(settings.ContainerFormatId) ?? "copy";
            if (!string.Equals(plannedSubtitleCodec, "copy", StringComparison.OrdinalIgnoreCase) &&
                request.InputInfo?.Streams.Any(s => s.Type == "subtitle" && IsBitmapSubtitle(s.Codec)) == true)
            {
                return ProcessingResult.Fail("Bitmap subtitle tracks (PGS/DVD/DVB) cannot be converted to text subtitles in this container. Use Subtitles Embed with a Matroska (.mkv) copy or extract the subtitles instead.");
            }
        }

        var attempts = GetEncoderAttempts(plan, settings.PreferHardware, capabilities);
        var duration = await GetDurationAsync(request, cancellationToken);
        var warnings = new List<string>(planWarnings);
        var subtitleWarning = GetSubtitleTranscodeWarning(settings, settings.ContainerFormatId, request.InputInfo);
        if (subtitleWarning is not null) warnings.Add(subtitleWarning);
        var compressDropWarning = GetSubtitleDropWarning(settings, settings.ContainerFormatId, request.InputInfo);
        if (compressDropWarning is not null) warnings.Add(compressDropWarning);
        var container = settings.ContainerFormatId;
        var audioPlan = ResolveVideoAudioPlan(settings, container, capabilities, request.InputInfo);
        var targetBitrate = 0;
        if (settings.TargetSizeMb > 0 && duration > 0)
        {
            targetBitrate = ComputeTargetVideoBitrate(settings.TargetSizeMb, duration, audioPlan);
            if (targetBitrate < 100)
            {
                targetBitrate = 100;
                warnings.Add("The requested target is very small; the video bitrate was raised to the minimum practical value.");
            }
        }
        else if (settings.TargetSizeMb > 0)
        {
            warnings.Add("The source duration is unknown, so the target size could not be converted into a bitrate.");
        }

        var useBitrate = targetBitrate > 0 || plan.UseBitrate;
        var bitrate = targetBitrate > 0 ? targetBitrate : plan.BitrateKbps;
        var filter = BuildVideoFilter(settings, request.InputInfo, out var filterWarnings);
        warnings.AddRange(filterWarnings);

        foreach (var encoder in attempts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var passLog = Path.Combine(_paths.TempDirectory, "ffmpeg2pass-" + Guid.NewGuid().ToString("N"));
            var twoPass = targetBitrate > 0 && settings.AllowTwoPass && SupportsTwoPass(encoder);
            try
            {
                if (twoPass)
                {
                    var first = BuildCompressArgs(request, settings, plan with { EncoderId = encoder },
                        filter, audioPlan, useBitrate, bitrate, pass: 1, passLog, isFirstPass: true, outputPath: "-", warnings: warnings);
                    progress.Report(ProcessingProgress.Indeterminate("Two-pass compression · analysis pass…"));
                    var firstResult = await RunVideoCommandAsync(first, 0, progress, null,
                        TimeSpan.FromHours(24), cancellationToken);
                    if (firstResult.WasCancelled) throw new OperationCanceledException(cancellationToken);
                    if (!firstResult.Succeeded)
                    {
                        if (IsHardwareEncoder(encoder, capabilities) &&
                            IsEncoderAttributableFailure(firstResult.StandardError, encoder))
                        {
                            warnings.Add($"{encoder} could not complete the analysis pass; falling back to a software encoder.");
                            continue;
                        }

                        return ProcessingResult.Fail(FriendlyError(firstResult.StandardError),
                            firstResult.StandardError);
                    }
                }

                var args = BuildCompressArgs(request, settings, plan with { EncoderId = encoder },
                    filter, audioPlan, useBitrate, bitrate, twoPass ? 2 : 0, passLog, isFirstPass: false,
                    outputPath: request.TempOutputPath, warnings: warnings);
                var started = Stopwatch.StartNew();
                var result = await RunVideoCommandAsync(args, duration, progress, null,
                    TimeSpan.FromHours(24), cancellationToken);
                started.Stop();
                if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
                if (result.TimedOut)
                {
                    if (IsHardwareEncoder(encoder, capabilities) && IsEncoderAttributableFailure(result.StandardError, encoder)) { warnings.Add($"{encoder} timed out during encoder startup; retrying on the CPU."); continue; }
                    return ProcessingResult.Fail("FFmpeg timed out while compressing the video.", result.StandardError, started.Elapsed);
                }

                if (!result.Succeeded)
                {
                    if (IsHardwareEncoder(encoder, capabilities) &&
                        IsEncoderAttributableFailure(result.StandardError, encoder))
                    {
                        warnings.Add($"{encoder} failed: {FriendlyError(result.StandardError)} Retrying on the CPU.");
                        continue;
                    }

                    return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError, started.Elapsed);
                }

                if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
                    return ProcessingResult.Fail("FFmpeg completed but produced no video output.");

                var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath,
                    cancellationToken);
                if (!verification.IsValid)
                    return ProcessingResult.Fail(verification.Summary, verification.Details, started.Elapsed);
                var actualBytes = new FileInfo(request.TempOutputPath).Length;
                if (settings.TargetSizeMb > 0)
                {
                    var targetBytes = (long)(settings.TargetSizeMb * 1024 * 1024);
                    var over = actualBytes - targetBytes;
                    if (over > Math.Max(1024 * 1024, targetBytes * 0.08))
                    {
                        warnings.Add($"The output is {FormatBytes(actualBytes)}, about {over * 100d / targetBytes:0.0}% over the requested {settings.TargetSizeMb:0.##} MB target. Exact size guarantees are not always possible.");
                    }
                    else if (actualBytes < targetBytes * 0.65)
                    {
                        warnings.Add($"The output is {FormatBytes(actualBytes)}, well below the requested target. The source may not contain enough detail to use the budget.");
                    }
                }

                var summary = verification with
                {
                    Summary = $"{verification.Summary}{(targetBitrate > 0 ? $" · target {settings.TargetSizeMb:0.##} MB" : "")}",
                    Issues = verification.Issues.Concat(warnings.Select(w => ValidationIssue.Info("video.compress.info", w))).ToList()
                };
                progress.Report(ProcessingProgress.Percent(1, "Video ready."));
                return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo, actualBytes,
                    started.Elapsed, summary, warnings);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (IsHardwareEncoder(encoder, capabilities) &&
                    IsEncoderAttributableFailure(ex.Message, encoder))
                {
                    warnings.Add($"{encoder} failed: {ex.Message} Retrying on the CPU.");
                    continue;
                }

                return ProcessingResult.Fail(FriendlyError(ex.Message), ex.ToString());
            }
            finally
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(_paths.TempDirectory,
                                 Path.GetFileName(passLog) + "*"))
                        File.Delete(file);
                }
                catch { }
            }
        }

        return ProcessingResult.Fail("Video compression failed on every available encoder.", string.Join(Environment.NewLine, warnings));
    }

    private List<string> BuildCompressArgs(ProcessingRequest request, VideoToolSettings settings, VideoEncodePlan plan,
        string? filter, VideoAudioPlan audioPlan, bool useBitrate, int bitrate, int pass, string passLog,
        bool isFirstPass, string outputPath, List<string>? warnings = null)
    {
        var args = BaseVideoInput(request.InputPath);
        if (!string.IsNullOrWhiteSpace(filter)) args.AddRange(["-vf", filter]);
        AddVideoEncoderArgs(args, plan, useBitrate, bitrate, pass, passLog, request.InputInfo, warnings);
        if (isFirstPass)
        {
            args.AddRange(["-an", "-sn", "-dn", "-f", "null", outputPath]);
            return args;
        }

        AppendVideoAudio(args, settings, audioPlan, "0:a:0?");
        AppendVideoSubtitles(args, settings, settings.ContainerFormatId, request.InputInfo);
        AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, outputPath);
        return args;
    }

    private async Task<ProcessingResult> ProcessVideoTrimAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var duration = await GetDurationAsync(request, cancellationToken);
        var end = settings.TrimEndSeconds > 0 ? settings.TrimEndSeconds : duration;
        if (end <= settings.TrimStartSeconds)
            return ProcessingResult.Fail("Trim end must be after trim start.");
        var length = end - settings.TrimStartSeconds;
        var warnings = new List<string>();

        if (!settings.FrameAccurateTrim)
        {
            var args = new List<string>
            {
                "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-loglevel", "warning",
                "-ss", F(settings.TrimStartSeconds), "-i", request.InputPath,
                "-t", F(length), "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero",
                "-map_metadata", settings.RemoveAllMetadata ? "-1" : "0",
                "-max_muxing_queue_size", "4096",
                "-f", FormatCatalog.FindById(settings.ContainerFormatId)?.MuxerName ?? settings.ContainerFormatId,
                request.TempOutputPath
            };
            var result = await RunVideoCommandAsync(args, length, progress, null, TimeSpan.FromHours(12), cancellationToken);
            // FF-23: a cancelled copy must not fall through to re-encode.
            if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
            if (result.Succeeded && File.Exists(request.TempOutputPath) && new FileInfo(request.TempOutputPath).Length > 0)
            {
                warnings.Add("Stream-copy trimming cuts at the nearest keyframe; enable frame-accurate trim to re-encode.");
                var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
                if (verification.IsValid)
                    return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
                        new FileInfo(request.TempOutputPath).Length, result.Duration, verification, warnings);
            }

            warnings.Add("Stream-copy trimming was not possible; the selected range was re-encoded.");
        }

        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var plan = ResolveVideoPlan(settings, capabilities, out var planWarnings);
        warnings.AddRange(planWarnings);
        var audioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, capabilities, request.InputInfo);
        return await ExecuteWithVideoEncoderAsync(request, settings, progress, length, capabilities, plan,
            encoder =>
            {
                var args = BaseVideoInput(request.InputPath);
                args.AddRange(["-ss", F(settings.TrimStartSeconds), "-t", F(length)]);
                AppendVideoAudio(args, settings, audioPlan, "0:a:0?");
                AppendVideoSubtitles(args, settings, settings.ContainerFormatId, request.InputInfo);
                AddVideoEncoderArgs(args, plan with { EncoderId = encoder }, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
                AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, request.TempOutputPath);
                return args;
            }, warnings, cancellationToken);
    }

    private async Task<ProcessingResult> ProcessVideoMergeAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var paths = MergePaths(request.InputPath, settings.MergeInputPaths);
        if (paths.Count < 2) return ProcessingResult.Fail("Add at least two videos to merge.");
        if (paths.Count > MaxVideoMergeInputs)
            return ProcessingResult.Fail($"At most {MaxVideoMergeInputs} videos can be merged at once ({paths.Count} were given).");
        var infos = new List<MediaInfo>();
        foreach (var path in paths)
        {
            if (!File.Exists(path)) return ProcessingResult.Fail($"The merge input does not exist: {Path.GetFileName(path)}");
            var info = await _probe.InspectAsync(path, cancellationToken);
            if (!info.IsReadable || info.Category != MediaCategory.Video)
                return ProcessingResult.Fail($"{Path.GetFileName(path)} is not a readable video.");
            infos.Add(info);
        }

        var totalDuration = infos.Sum(i => i.DurationSeconds ?? 0);
        var warnings = new List<string>();
        var outputFormatId = settings.ContainerFormatId;

        if (CanStreamCopyMerge(infos, outputFormatId))
        {
            var listPath = Path.Combine(_paths.TempDirectory, "merge-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                await File.WriteAllLinesAsync(listPath, paths.Select(p => "file '" + p.Replace("'", "'\\''") + "'"),
                    new UTF8Encoding(false), cancellationToken);
                var args = new List<string>
                {
                    "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-loglevel", "warning",
                    "-f", "concat", "-safe", "0", "-i", listPath,
                    "-map", "0", "-c", "copy", "-map_metadata", settings.RemoveAllMetadata ? "-1" : "0",
                    "-max_muxing_queue_size", "4096"
                };
                if (outputFormatId is "mp4" or "mov") args.AddRange(["-movflags", "+faststart"]);
                args.AddRange(["-f", FormatCatalog.FindById(outputFormatId)?.MuxerName ?? outputFormatId,
                    request.TempOutputPath]);
                var result = await RunVideoCommandAsync(args, totalDuration, progress, null,
                    TimeSpan.FromHours(12), cancellationToken);
                // FF-23: cancellation must not fall through to re-encode.
                if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
                if (result.Succeeded && File.Exists(request.TempOutputPath) && new FileInfo(request.TempOutputPath).Length > 0)
                {
                    warnings.Add("The videos were stream-copied into a single file without re-encoding.");
                    var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
                    if (verification.IsValid)
                        return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
                            new FileInfo(request.TempOutputPath).Length, result.Duration, verification, warnings);
                }

                warnings.Add("Stream-copy merge was not possible; the videos were re-encoded to a common format.");
            }
            catch (OperationCanceledException)
            {
                // FF-23: never convert cancellation into a re-encode attempt.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stream-copy merge failed; falling back to re-encoding");
            }
            finally
            {
                try { if (File.Exists(listPath)) File.Delete(listPath); } catch { }
            }
        }

        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var plan = ResolveVideoPlan(settings, capabilities, out var planWarnings);
        warnings.AddRange(planWarnings);
        var first = infos[0];
        var width = RoundEven(settings.ResizeWidth ?? first.Width ?? 1920);
        var height = RoundEven(settings.ResizeHeight ?? first.Height ?? 1080);
        var fps = settings.FrameRate > 0 ? settings.FrameRate : first.FrameRate is > 0 ? first.FrameRate!.Value : 30;
        var anyAudio = infos.Any(i => i.AudioCodec is not null);
        var audioPlan = anyAudio
            ? new VideoAudioPlan(false, false, ResolveVideoAudioEncoder(outputFormatId, capabilities), settings.AudioBitrateKbps)
            : VideoAudioPlan.NoAudio;
        warnings.Add("Re-encoded merging scales each input to a common resolution and frame rate; " +
                       "audio is resampled to 48 kHz stereo for concatenation; subtitle streams are not preserved.");
        if (!anyAudio) warnings.Add("None of the inputs contained audio, so the merged video has no audio stream.");

        return await ExecuteWithVideoEncoderAsync(request, settings, progress, totalDuration, capabilities, plan,
            encoder =>
            {
                var args = BaseVideoInput(paths[0]);
                for (var i = 1; i < paths.Count; i++) args.AddRange(["-i", paths[i]]);
                var filters = new List<string>();
                for (var i = 0; i < infos.Count; i++)
                {
                    // FF-13: first video/audio stream per input only
                    // ([i:v]/[i:a] bound every matching stream).
                    filters.Add($"[{i}:v:0]scale={width}:{height}:force_original_aspect_ratio=decrease:flags=lanczos," +
                                $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={F(fps)}[v{i}]");
                    if (anyAudio)
                    {
                        var duration = infos[i].DurationSeconds ?? 0;
                        if (infos[i].AudioCodec is not null)
                            filters.Add($"[{i}:a:0]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a{i}]");
                        else
                            filters.Add($"anullsrc=channel_layout=stereo:sample_rate=48000,atrim=duration={F(Math.Max(0.1, duration))},asetpts=PTS-STARTPTS[a{i}]");
                    }
                }

                var streams = string.Concat(Enumerable.Range(0, infos.Count)
                    .Select(i => $"[v{i}]" + (anyAudio ? $"[a{i}]" : "")));
                filters.Add(anyAudio
                    ? $"{streams}concat=n={infos.Count}:v=1:a=1[vout][aout]"
                    : $"{streams}concat=n={infos.Count}:v=1:a=0[vout]");
                args.AddRange(["-filter_complex", string.Join(";", filters), "-map", "[vout]"]);
                if (anyAudio) args.AddRange(["-map", "[aout]"]);
                AddVideoEncoderArgs(args, plan with { EncoderId = encoder }, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
                if (anyAudio)
                {
                    args.AddRange(["-c:a", audioPlan.EncoderId, "-b:a",
                        Math.Clamp(audioPlan.BitrateKbps, 8, 1536).ToString(CultureInfo.InvariantCulture) + "k"]);
                }
                else args.Add("-an");
                AppendVideoMetadataAndOutput(args, settings, outputFormatId, request.TempOutputPath);
                return args;
            }, warnings, cancellationToken);
    }

    private async Task<ProcessingResult> ProcessVideoStabilizeAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var plan = ResolveVideoPlan(settings, capabilities, out var planWarnings);
        var audioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, capabilities, request.InputInfo);
        var duration = await GetDurationAsync(request, cancellationToken);
        var search = Math.Clamp((int)Math.Round((8 + settings.StabilizationStrength * 56) / 16.0) * 16, 16, 64);
        var filter = $"deshake=rx={search}:ry={search}:edge=mirror";
        var warnings = new List<string>(planWarnings)
        {
            "Stabilisation analyses every frame and re-encodes the video; long clips can take several times the source duration."
        };
        return await ExecuteWithVideoEncoderAsync(request, settings, progress, duration, capabilities, plan,
            encoder =>
            {
                var args = BaseVideoInput(request.InputPath);
                args.AddRange(["-vf", filter]);
                AppendVideoAudio(args, settings, audioPlan, "0:a:0?");
                AppendVideoSubtitles(args, settings, settings.ContainerFormatId, request.InputInfo);
                AddVideoEncoderArgs(args, plan with { EncoderId = encoder }, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
                AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, request.TempOutputPath);
                return args;
            }, warnings, cancellationToken);
    }

    private async Task<ProcessingResult> ProcessResizeFrameRateAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var plan = ResolveVideoPlan(settings, capabilities, out var planWarnings);
        var audioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, capabilities, request.InputInfo);
        var duration = await GetDurationAsync(request, cancellationToken);
        var filter = BuildVideoFilter(settings, request.InputInfo, out var filterWarnings);
        var warnings = new List<string>(planWarnings);
        warnings.AddRange(filterWarnings);
        if (request.InputInfo is { Width: > 0, Height: > 0 } info &&
            settings.ResizeWidth is > 0 && settings.ResizeWidth > info.Width)
            warnings.Add("The requested resolution is larger than the source. This uses Lanczos scaling, not AI upscaling.");
        return await ExecuteWithVideoEncoderAsync(request, settings, progress, duration, capabilities, plan,
            encoder =>
            {
                var args = BaseVideoInput(request.InputPath);
                if (!string.IsNullOrWhiteSpace(filter)) args.AddRange(["-vf", filter]);
                AppendVideoAudio(args, settings, audioPlan, "0:a:0?");
                AppendVideoSubtitles(args, settings, settings.ContainerFormatId, request.InputInfo);
                AddVideoEncoderArgs(args, plan with { EncoderId = encoder }, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
                AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, request.TempOutputPath);
                return args;
            }, warnings, cancellationToken);
    }

    private async Task<ProcessingResult> ProcessHdrAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var plan = ResolveVideoPlan(settings, capabilities, out var planWarnings);
        var audioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, capabilities, request.InputInfo);
        var duration = await GetDurationAsync(request, cancellationToken);
        var color = await GetColorInfoAsync(request.InputPath, cancellationToken);
        var warnings = new List<string>(planWarnings);
        var knownHdr = color is not null && IsHdrTransfer(color.Value.Transfer);
        // FF-20: ColorSpace now carries the real color_space; the pixel
        // format (bit-depth signal) lives in Tags["pix_fmt"].
        var highBitDepth = MediaPixFmt.IsHighBitDepth(request.InputInfo);
        if (!knownHdr && !highBitDepth)
            return ProcessingResult.Fail(
                "The input does not carry HDR transfer metadata (PQ or HLG). HDR-to-SDR conversion is not applicable to this file.");
        if (!knownHdr)
            warnings.Add("HDR transfer metadata was not detected; a BT.2020 input was assumed because the source is high bit depth.");
        else
            warnings.Add($"HDR input detected ({color!.Value.Primaries} / {color.Value.Transfer}); the output is SDR BT.709.");
        var peak = Math.Clamp(settings.ToneMapPeakNits, 50, 1000);
        var use2020 = color?.Primaries?.Contains("2020", StringComparison.OrdinalIgnoreCase) == true || knownHdr || highBitDepth;
        var inputAll = use2020 ? "bt2020" : "bt709";
        var filter = $"colorspace=iall={inputAll}:all=bt709:trc=linear,format=gbrpf32le," +
                     $"tonemap=tonemap=hable:desat=0:peak={F(peak)}," +
                     "colorspace=iall=bt709:all=bt709,format=yuv420p";
        return await ExecuteWithVideoEncoderAsync(request, settings, progress, duration, capabilities, plan,
            encoder =>
            {
                var args = BaseVideoInput(request.InputPath);
                args.AddRange(["-vf", filter]);
                AppendVideoAudio(args, settings, audioPlan, "0:a:0?");
                AppendVideoSubtitles(args, settings, settings.ContainerFormatId, request.InputInfo);
                AddVideoEncoderArgs(args, plan with { EncoderId = encoder }, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
                args.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709"]);
                AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, request.TempOutputPath);
                return args;
            }, warnings, cancellationToken);
    }

    private async Task<ProcessingResult> ProcessThumbnailAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var duration = await GetDurationAsync(request, cancellationToken);
        var time = Math.Clamp(settings.ThumbnailTimeSeconds, 0, duration > 0 ? Math.Max(0, duration - 0.1) : 0);
        var formatId = (settings.ThumbnailFormatId ?? "").Trim().ToLowerInvariant();
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-loglevel", "warning",
            "-ss", F(time), "-i", request.InputPath,
            "-frames:v", "1", "-an", "-sn", "-dn",
            "-vf", "thumbnail=30"
        };
        if (formatId == "jpg") args.AddRange(["-q:v", "2"]);
        if (formatId == "png") args.AddRange(["-compression_level", "6"]);
        args.AddRange(["-update", "1", "-f", "image2", request.TempOutputPath]);
        progress.Report(ProcessingProgress.Indeterminate("Extracting a representative frame…"));
        var result = await RunVideoCommandAsync(args, 0, progress, null, TimeSpan.FromMinutes(10), cancellationToken);
        if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (!result.Succeeded)
            return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError);
        if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
            return ProcessingResult.Fail("FFmpeg produced no thumbnail.");
        var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
        if (!verification.IsValid) return ProcessingResult.Fail(verification.Summary, verification.Details);
        progress.Report(ProcessingProgress.Percent(1, "Thumbnail ready."));
        return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
            new FileInfo(request.TempOutputPath).Length, result.Duration, verification,
            [$"Frame selected at {time:0.###}s using FFmpeg's thumbnail filter."]);
    }

    private async Task<ProcessingResult> ProcessGifAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var length = settings.GifEndSeconds - settings.GifStartSeconds;
        if (length <= 0) return ProcessingResult.Fail("GIF end must be after the start.");
        var width = Math.Clamp(settings.GifWidth, 16, 1920);
        width -= width % 2;
        var filter = $"fps={F(Math.Clamp(settings.GifFps, 1, 30))},scale={width}:-2:flags=lanczos," +
                     "split[gifA][gifB];[gifA]palettegen=stats_mode=diff[palette];" +
                     "[gifB][palette]paletteuse=dither=bayer:bayer_scale=5[gifout]";
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-loglevel", "warning",
            "-ss", F(settings.GifStartSeconds), "-t", F(length), "-i", request.InputPath,
            "-filter_complex", filter, "-map", "[gifout]", "-an", "-sn", "-dn",
            "-c:v", "gif", "-loop", "0",
            "-f", "gif", request.TempOutputPath
        };
        var result = await RunVideoCommandAsync(args, length, progress, null, TimeSpan.FromHours(6), cancellationToken);
        if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (!result.Succeeded) return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError);
        if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
            return ProcessingResult.Fail("FFmpeg produced no GIF output.");
        var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
        if (!verification.IsValid) return ProcessingResult.Fail(verification.Summary, verification.Details);
        return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
            new FileInfo(request.TempOutputPath).Length, result.Duration, verification,
            ["GIF is less efficient than modern video formats; the output can be substantially larger."]);
    }

    private async Task<ProcessingResult> ProcessVideoExtractAudioAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var inputCodec = request.InputInfo?.Streams
            .Where(s => s.Type == "audio")
            .OrderBy(s => s.Index)
            .Skip(Math.Max(0, settings.AudioStreamIndex))
            .FirstOrDefault()?.Codec;
        var copy = settings.CopyAudioStream && inputCodec is not null &&
                   CompatibilityMatrix.CanCopyAudio(settings.ExtractAudioFormatId, inputCodec);
        var args = BuildAudioInput(request.InputPath);
        args.AddRange(["-map", $"0:a:{Math.Max(0, settings.AudioStreamIndex)}?", "-vn", "-sn", "-dn"]);
        var encoder = copy ? string.Empty
            : await ResolveAudioEncoderAsync(settings.ExtractAudioFormatId, settings.ExtractAudioCodecId,
                settings.ExtractAudioEncoderId, cancellationToken);
        AppendAudioOutput(args, request, settings.ExtractAudioFormatId, encoder, settings.AudioBitrateKbps,
            0, 0, copy, true);
        var started = Stopwatch.StartNew();
        var result = await RunVideoCommandAsync(args, request.InputInfo?.DurationSeconds ?? 0, progress, null,
            TimeSpan.FromHours(6), cancellationToken);
        started.Stop();
        if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (!result.Succeeded) return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError);
        if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
            return ProcessingResult.Fail("FFmpeg produced no audio output.");
        var verification = await VerifyVideoExtractAudioAsync(request, settings, request.TempOutputPath, cancellationToken);
        if (!verification.IsValid) return ProcessingResult.Fail(verification.Summary, verification.Details);
        return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
            new FileInfo(request.TempOutputPath).Length, started.Elapsed, verification,
            copy ? ["The original audio stream was copied without re-encoding."] : []);
    }

    private async Task<ProcessingResult> ProcessVideoReplaceAudioAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.ReplacementAudioPath) || !File.Exists(settings.ReplacementAudioPath))
            return ProcessingResult.Fail("The replacement audio file does not exist.");
        var replacement = await _probe.InspectAsync(settings.ReplacementAudioPath, cancellationToken);
        if (!replacement.IsReadable || replacement.AudioCodec is null)
            return ProcessingResult.Fail("The replacement file has no readable audio stream.");

        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var duration = await GetDurationAsync(request, cancellationToken);
        var warnings = new List<string>();
        if (duration > 0 && replacement.DurationSeconds is > 0 &&
            Math.Abs(duration - replacement.DurationSeconds.Value) > Math.Max(1.5, duration * 0.03))
            warnings.Add($"The replacement audio is {replacement.DurationSeconds:0.0}s while the video is {duration:0.0}s; the output will follow the shorter or longer stream as determined by FFmpeg.");
        if (settings.OffsetAudio && Math.Abs(settings.AudioOffsetSeconds) > 0.001)
            warnings.Add($"Audio offset {settings.AudioOffsetSeconds:0.###}s applied. Check synchronisation before sharing.");

        var videoCopy = request.InputInfo?.VideoCodec is not null &&
                        CompatibilityMatrix.CanCopyVideo(settings.ContainerFormatId, request.InputInfo.VideoCodec);
        var audioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, capabilities, replacement);
        if (audioPlan.None)
            audioPlan = new VideoAudioPlan(false, false, ResolveVideoAudioEncoder(settings.ContainerFormatId, capabilities),
                settings.AudioBitrateKbps);
        var plan = ResolveVideoPlan(settings, capabilities, out var planWarnings);
        warnings.AddRange(planWarnings);
        if (!videoCopy) warnings.Add("The source video codec is not compatible with the selected container, so the video was re-encoded.");

        var arguments = BaseVideoInput(request.InputPath);
        if (settings.OffsetAudio && Math.Abs(settings.AudioOffsetSeconds) > 0.001)
            arguments.AddRange(["-itsoffset", F(settings.AudioOffsetSeconds)]);
        arguments.AddRange(["-i", settings.ReplacementAudioPath, "-map", "0:v:0", "-map", "1:a:0?"]);
        if (videoCopy) arguments.AddRange(["-c:v", "copy"]);
        else AddVideoEncoderArgs(arguments, plan, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
        if (audioPlan.Copy) arguments.AddRange(["-c:a", "copy"]);
        else arguments.AddRange(["-c:a", audioPlan.EncoderId, "-b:a",
            Math.Clamp(audioPlan.BitrateKbps, 8, 1536).ToString(CultureInfo.InvariantCulture) + "k"]);
        // FF-03: bitmap sources cannot become text subtitles here either.
        if (CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId) &&
            settings.SubtitleMode != SubtitleToolMode.Drop)
        {
            var plannedReplaceCodec = settings.SubtitleMode == SubtitleToolMode.Embed
                ? ResolveSubtitleCodecPreservingCopy(settings.ContainerFormatId, request.InputInfo, out _)
                : ResolveSubtitleCodec(settings.ContainerFormatId) ?? "copy";
            if (!string.Equals(plannedReplaceCodec, "copy", StringComparison.OrdinalIgnoreCase) &&
                request.InputInfo?.Streams.Any(s => s.Type == "subtitle" && IsBitmapSubtitle(s.Codec)) == true)
                return ProcessingResult.Fail("Bitmap subtitle tracks (PGS/DVD/DVB) cannot be converted to text subtitles in this container. Use a Matroska (.mkv) copy or extract the subtitles instead.");
        }
        if (!CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId))
        {
            arguments.Add("-sn");
            var replaceDropWarning = GetSubtitleDropWarning(settings, settings.ContainerFormatId, request.InputInfo);
            if (replaceDropWarning is not null) warnings.Add(replaceDropWarning);
        }
        else if (settings.SubtitleMode == SubtitleToolMode.Embed)
        {
            var subtitleCodec = ResolveSubtitleCodecPreservingCopy(settings.ContainerFormatId,
                request.InputInfo, out var subtitleTranscodeWarning);
            if (subtitleTranscodeWarning is not null) warnings.Add(subtitleTranscodeWarning);
            arguments.AddRange(["-map", "0:s?", "-c:s", subtitleCodec]);
        }
        else if (settings.SubtitleMode == SubtitleToolMode.Drop)
        {
            // FF-09: an explicit Drop must drop (previously fell into the
            // transcode mapping below and kept subtitles).
            arguments.Add("-sn");
        }
        else
        {
            var subtitleCodec = ResolveSubtitleCodec(settings.ContainerFormatId);
            if (subtitleCodec is null) arguments.Add("-sn");
            else arguments.AddRange(["-map", "0:s?", "-c:s", subtitleCodec]);
        }
        AppendVideoMetadataAndOutput(arguments, settings, settings.ContainerFormatId, request.TempOutputPath);

        var started = Stopwatch.StartNew();
        var result = await RunVideoCommandAsync(arguments, duration, progress, null, TimeSpan.FromHours(12), cancellationToken);
        started.Stop();
        if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (!result.Succeeded) return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError);
        var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
        if (!verification.IsValid) return ProcessingResult.Fail(verification.Summary, verification.Details);
        return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
            new FileInfo(request.TempOutputPath).Length, started.Elapsed, verification, warnings);
    }

    private async Task<ProcessingResult> ProcessSubtitleAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var info = request.InputInfo;
        var subtitle = GetSubtitleStream(info, settings.SubtitleStreamIndex);
        if (settings.SubtitleMode is SubtitleToolMode.Extract or SubtitleToolMode.Convert)
        {
            if (subtitle is null)
                return ProcessingResult.Fail("The selected subtitle stream was not found.");
            if (IsBitmapSubtitle(subtitle.Codec))
                return ProcessingResult.Fail("Image-based subtitles cannot be converted to text without OCR.");
            var subtitleFormatId = (settings.SubtitleFormatId ?? "").Trim().ToLowerInvariant();
            var format = subtitleFormatId is "vtt" ? "webvtt" : subtitleFormatId;
            var args = new List<string>
            {
                "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-loglevel", "warning",
                "-i", request.InputPath,
                "-map", $"0:s:{Math.Max(0, settings.SubtitleStreamIndex)}",
                "-c:s", format, "-f", format, request.TempOutputPath
            };
            var result = await RunVideoCommandAsync(args, 0, progress, null, TimeSpan.FromHours(2), cancellationToken);
            if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
            if (!result.Succeeded) return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError);
            var verification = await VerifySubtitleOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
            if (!verification.IsValid) return ProcessingResult.Fail(verification.Summary, verification.Details);
            return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
                new FileInfo(request.TempOutputPath).Length, result.Duration, verification,
                [$"{subtitle.Codec} subtitle track {settings.SubtitleStreamIndex} converted to {settings.SubtitleFormatId.ToUpperInvariant()}."]);
        }

        var preWarnings = new List<string>();
        if (CanStreamCopyForSubtitles(settings, info))
        {
            // FF-10: subtitle-only change — stream-copy audio/video
            // verbatim instead of always re-encoding the video.
            var copyCapabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
            var copyAudioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, copyCapabilities, request.InputInfo);
            var copyWarnings = new List<string>
            {
                settings.SubtitleMode == SubtitleToolMode.Drop
                    ? "Subtitle streams were removed as requested; audio and video were stream-copied without re-encoding."
                    : "Audio and video were stream-copied without re-encoding; only the subtitle streams were changed."
            };
            var copyArgs = BaseVideoInput(request.InputPath);
            copyArgs.AddRange(["-map", "0:v:0", "-c:v", "copy"]);
            var audioStreamCopy = !copyAudioPlan.None && info?.AudioCodec is not null &&
                                  CompatibilityMatrix.CanCopyAudio(settings.ContainerFormatId, info.AudioCodec) &&
                                  (copyAudioPlan.Copy ||
                                   string.Equals(settings.AudioCodecId, info.AudioCodec, StringComparison.OrdinalIgnoreCase));
            if (copyAudioPlan.None) copyArgs.Add("-an");
            else
            {
                copyArgs.AddRange(["-map", "0:a:0?"]);
                if (audioStreamCopy) copyArgs.AddRange(["-c:a", "copy"]);
                else copyArgs.AddRange(["-c:a", copyAudioPlan.EncoderId, "-b:a",
                    Math.Clamp(copyAudioPlan.BitrateKbps, 8, 1536).ToString(CultureInfo.InvariantCulture) + "k"]);
            }
            if (settings.SubtitleMode == SubtitleToolMode.Drop)
            {
                copyArgs.Add("-sn");
            }
            else
            {
                var subtitleCodec = ResolveSubtitleCodecPreservingCopy(settings.ContainerFormatId,
                    request.InputInfo, out var subtitleTranscodeWarning);
                if (subtitleTranscodeWarning is not null) copyWarnings.Add(subtitleTranscodeWarning);
                copyArgs.AddRange(["-map", "0:s?", "-c:s", subtitleCodec]);
            }
            AppendVideoMetadataAndOutput(copyArgs, settings, settings.ContainerFormatId, request.TempOutputPath);
            var copyDuration = await GetDurationAsync(request, cancellationToken);
            var copyResult = await RunVideoCommandAsync(copyArgs, copyDuration, progress, null,
                TimeSpan.FromHours(12), cancellationToken);
            if (copyResult.WasCancelled) throw new OperationCanceledException(cancellationToken);
            if (copyResult.Succeeded && File.Exists(request.TempOutputPath) && new FileInfo(request.TempOutputPath).Length > 0)
            {
                var copyVerification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
                if (copyVerification.IsValid)
                {
                    progress.Report(ProcessingProgress.Percent(1, "Video ready."));
                    return ProcessingResult.Ok(request.TempOutputPath, copyVerification.ActualInfo,
                        new FileInfo(request.TempOutputPath).Length, copyResult.Duration, copyVerification, copyWarnings);
                }
            }

            _logger.LogWarning("Subtitle-only stream copy failed for {Input}; falling back to re-encoding", request.InputPath);
            preWarnings.Add("Subtitle-only stream copy was not possible; the video was re-encoded.");
            try { if (File.Exists(request.TempOutputPath)) File.Delete(request.TempOutputPath); } catch { }
        }

        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        VideoEncodePlan plan;
        List<string> planWarnings;
        try
        {
            plan = ResolveVideoPlan(settings, capabilities, out planWarnings);
        }
        catch (InvalidOperationException ex)
        {
            // B4: validation normally rejects this earlier; surface the
            // specific reason instead of the generic catch in ProcessAsync.
            return ProcessingResult.Fail(ex.Message, ex.ToString());
        }

        var audioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, capabilities, request.InputInfo);
        var duration = await GetDurationAsync(request, cancellationToken);
        var warnings = new List<string>(planWarnings);
        warnings.AddRange(preWarnings);
        if (settings.SubtitleMode == SubtitleToolMode.Drop)
            warnings.Add("Subtitle streams were removed as requested.");
        else if ((info?.SubtitleStreamCount ?? 0) == 0)
            warnings.Add("The source has no subtitle streams; the video was remuxed without subtitles.");
        return await ExecuteWithVideoEncoderAsync(request, settings, progress, duration, capabilities, plan,
            encoder =>
            {
                var args = BaseVideoInput(request.InputPath);
                AppendVideoAudio(args, settings, audioPlan, "0:a:0?");
                AppendVideoSubtitles(args, settings, settings.ContainerFormatId, request.InputInfo);
                AddVideoEncoderArgs(args, plan with { EncoderId = encoder }, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
                AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, request.TempOutputPath);
                return args;
            }, warnings, cancellationToken);
    }

    private async Task<ProcessingResult> ProcessVideoMetadataAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var audioPlan = ResolveVideoAudioPlan(settings, settings.ContainerFormatId, capabilities, request.InputInfo);
        var duration = await GetDurationAsync(request, cancellationToken);
        var sameContainer = string.Equals(request.InputInfo?.FormatId, settings.ContainerFormatId,
            StringComparison.OrdinalIgnoreCase);
        var videoCopy = sameContainer && request.InputInfo?.VideoCodec is not null &&
                        CompatibilityMatrix.CanCopyVideo(settings.ContainerFormatId, request.InputInfo.VideoCodec);
        var warnings = new List<string>();
        if (!sameContainer)
            warnings.Add("Changing the container requires re-encoding the video and audio.");
        string? subtitleTranscodeWarning = null;

        if (videoCopy)
        {
            var args = BaseVideoInput(request.InputPath);
            args.AddRange(["-map", "0:v:0", "-map", "0:a:0?", "-map", "0:s?", "-c:v", "copy"]);
            if (audioPlan.None) args.Add("-an");
            else if (audioPlan.Copy) args.AddRange(["-c:a", "copy"]);
            else args.AddRange(["-c:a", audioPlan.EncoderId, "-b:a",
                Math.Clamp(audioPlan.BitrateKbps, 8, 1536).ToString(CultureInfo.InvariantCulture) + "k"]);
            if (!CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId))
            {
                args.Add("-sn");
            }
            else
            {
                // B7: metadata remux copies subtitles verbatim where the
                // container allows it; any transcoding is made explicit.
                var subtitleCodec = ResolveSubtitleCodecPreservingCopy(settings.ContainerFormatId,
                    request.InputInfo, out subtitleTranscodeWarning);
                args.AddRange(["-c:s", subtitleCodec]);
            }

            AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, request.TempOutputPath);
            // FF-10: surface a subtitle transcode/drop warning on every
            // exit path, not only when the remux succeeds.
            if (subtitleTranscodeWarning is not null && !warnings.Contains(subtitleTranscodeWarning))
                warnings.Add(subtitleTranscodeWarning);
            var subtitleDropWarning = GetSubtitleDropWarning(settings, settings.ContainerFormatId, request.InputInfo);
            if (subtitleDropWarning is not null && !warnings.Contains(subtitleDropWarning))
                warnings.Add(subtitleDropWarning);
            var result = await RunVideoCommandAsync(args, duration, progress, null, TimeSpan.FromHours(12), cancellationToken);
            // FF-23: a cancelled remux must not fall through to re-encode.
            if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
            if (result.Succeeded && File.Exists(request.TempOutputPath) && new FileInfo(request.TempOutputPath).Length > 0)
            {
                var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
                if (verification.IsValid)
                {
                    return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
                        new FileInfo(request.TempOutputPath).Length, result.Duration, verification, warnings);
                }
            }

            warnings.Add("Metadata-only remux was not possible; the video was re-encoded.");
        }

        // B4: resolve the encode plan only when encoding is actually
        // required (different/incompatible container, or remux failed),
        // so a copy-compatible metadata job never throws here.
        VideoEncodePlan plan;
        try
        {
            plan = ResolveVideoPlan(settings, capabilities, out var encodePlanWarnings);
            warnings.AddRange(encodePlanWarnings);
        }
        catch (InvalidOperationException ex)
        {
            return ProcessingResult.Fail(ex.Message, ex.ToString());
        }

        return await ExecuteWithVideoEncoderAsync(request, settings, progress, duration, capabilities, plan,
            encoder =>
            {
                var args = BaseVideoInput(request.InputPath);
                AppendVideoAudio(args, settings, audioPlan, "0:a:0?");
                AppendVideoSubtitles(args, settings, settings.ContainerFormatId, request.InputInfo);
                AddVideoEncoderArgs(args, plan with { EncoderId = encoder }, plan.UseBitrate, plan.BitrateKbps, 0, null, request.InputInfo, warnings);
                AppendVideoMetadataAndOutput(args, settings, settings.ContainerFormatId, request.TempOutputPath);
                return args;
            }, warnings, cancellationToken);
    }

    // FF-02: hardware->software fallback only for encoder-attributable
    // failures (mirrors FFmpegEngine.ShouldRetryWithSoftwareEncoder).
    // Input/filter/muxer errors and bare timeouts reproduce identically on
    // software and must not multiply wall-clock (up to ~96h with two-pass).
    private static bool IsEncoderAttributableFailure(string stderr, string encoderId)
    {
        if (ContainsInputError(stderr)) return false;
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        string[] phrases =
        [
            "Error while opening encoder", "Unknown encoder", "Could not open encoder",
            "Failed to open encoder", "Could not find encoder", "Cannot load",
            "InitializeEncoder failed", "failed to initialize encoder", "Error initializing encoder",
            "Cannot open encoder", "failed to init"
        ];
        if (phrases.Any(phrase => stderr.Contains(phrase, StringComparison.OrdinalIgnoreCase))) return true;
        foreach (var line in stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains(encoderId, StringComparison.OrdinalIgnoreCase)) continue;
            string[] markers = ["fail", "error", "could not", "cannot", "unable", "init", "not supported", "no device"];
            if (markers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    private static bool ContainsInputError(string stderr) =>
        stderr.Contains("Invalid data found when processing input", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("Error opening input", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("moov atom not found", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("matches no streams", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase);

    private async Task<ProcessingResult> ExecuteWithVideoEncoderAsync(ProcessingRequest request, VideoToolSettings settings,
        IProgress<ProcessingProgress> progress, double duration, FFmpegCapabilities capabilities, VideoEncodePlan plan,
        Func<string, List<string>> buildArgs, List<string> warnings, CancellationToken cancellationToken)
    {
        var subtitleWarning = GetSubtitleTranscodeWarning(settings, settings.ContainerFormatId, request.InputInfo);
        if (subtitleWarning is not null && !warnings.Contains(subtitleWarning)) warnings.Add(subtitleWarning);
        // FF-10: -sn drops inside the builders must be visible here too.
        var subtitleDropWarning = GetSubtitleDropWarning(settings, settings.ContainerFormatId, request.InputInfo);
        if (subtitleDropWarning is not null && !warnings.Contains(subtitleDropWarning)) warnings.Add(subtitleDropWarning);
        // FF-03: never map bitmap subtitles into a text encoder. Merge is
        // exempt (RA2-01): its builder never maps subtitles (and warns they
        // won't be preserved), so the guard would false-fail merge re-encodes.
        if (settings.Tool != VideoToolOperation.Merge &&
            settings.SubtitleMode != SubtitleToolMode.Drop &&
            CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId))
        {
            var plannedSubtitleCodec = settings.SubtitleMode == SubtitleToolMode.Embed
                ? ResolveSubtitleCodecPreservingCopy(settings.ContainerFormatId, request.InputInfo, out _)
                : ResolveSubtitleCodec(settings.ContainerFormatId) ?? "copy";
            if (!string.Equals(plannedSubtitleCodec, "copy", StringComparison.OrdinalIgnoreCase) &&
                request.InputInfo?.Streams.Any(s => s.Type == "subtitle" && IsBitmapSubtitle(s.Codec)) == true)
            {
                return ProcessingResult.Fail("Bitmap subtitle tracks (PGS/DVD/DVB) cannot be converted to text subtitles in this container. Use Subtitles Embed with a Matroska (.mkv) copy or extract the subtitles instead.");
            }
        }

        var attempts = GetEncoderAttempts(plan, settings.PreferHardware, capabilities);
        foreach (var encoder in attempts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var args = buildArgs(encoder);
                var started = Stopwatch.StartNew();
                var result = await RunVideoCommandAsync(args, duration, progress, null,
                    TimeSpan.FromHours(24), cancellationToken);
                started.Stop();
                if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
                if (result.TimedOut && IsHardwareEncoder(encoder, capabilities) &&
                    IsEncoderAttributableFailure(result.StandardError, encoder))
                {
                    warnings.Add($"{encoder} timed out during encoder startup; retrying on the CPU.");
                    continue;
                }

                if (result.TimedOut)
                    return ProcessingResult.Fail("FFmpeg timed out while processing the video.", result.StandardError, started.Elapsed);

                if (!result.Succeeded)
                {
                    if (IsHardwareEncoder(encoder, capabilities) &&
                        IsEncoderAttributableFailure(result.StandardError, encoder))
                    {
                        warnings.Add($"{encoder} failed: {FriendlyError(result.StandardError)} Retrying on the CPU.");
                        continue;
                    }

                    return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError, started.Elapsed);
                }

                if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
                    return ProcessingResult.Fail("FFmpeg completed but produced no output.");
                var verification = await VerifyVideoOutputAsync(request, settings, request.TempOutputPath, cancellationToken);
                if (!verification.IsValid)
                    return ProcessingResult.Fail(verification.Summary, verification.Details, started.Elapsed);
                progress.Report(ProcessingProgress.Percent(1, "Video ready."));
                return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
                    new FileInfo(request.TempOutputPath).Length, started.Elapsed, verification, warnings);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (IsHardwareEncoder(encoder, capabilities) &&
                    IsEncoderAttributableFailure(ex.Message, encoder))
                {
                    warnings.Add($"{encoder} failed: {ex.Message} Retrying on the CPU.");
                    continue;
                }

                return ProcessingResult.Fail(FriendlyError(ex.Message), ex.ToString());
            }
        }

        return ProcessingResult.Fail("Video processing failed on every available encoder.",
            string.Join(Environment.NewLine, warnings));
    }

    private async Task<VerificationResult> VerifyVideoOutputAsync(ProcessingRequest request, VideoToolSettings settings,
        string outputPath, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length < 64)
                return VerificationResult.Fail("The output file is empty or missing.");
            if (settings.Tool is VideoToolOperation.Thumbnail)
            {
                var thumb = await _probe.InspectAsync(outputPath, cancellationToken);
                if (!thumb.IsReadable || thumb.Width is null || thumb.Height is null)
                    return VerificationResult.Fail($"The thumbnail could not be inspected: {thumb.Error}", thumb);
                var thumbInfo = thumb with { Category = MediaCategory.Image, EngineId = Id };
                return VerificationResult.Ok(thumbInfo,
                    $"{settings.ThumbnailFormatId.ToUpperInvariant()} · {thumb.Width} × {thumb.Height} · {FormatBytes(new FileInfo(outputPath).Length)}");
            }

            var actual = await _probe.InspectAsync(outputPath, cancellationToken);
            if (!actual.IsReadable)
                return VerificationResult.Fail($"The output could not be inspected: {actual.Error}", actual);
            var issues = new List<ValidationIssue>();
            var input = request.InputInfo;

            if (settings.Tool == VideoToolOperation.ExtractAudio)
            {
                if (actual.AudioCodec is null)
                    return VerificationResult.Fail("The extracted file contains no audio stream.", actual);
                if (input?.DurationSeconds is > 0 && actual.DurationSeconds is > 0 &&
                    Math.Abs(input.DurationSeconds.Value - actual.DurationSeconds.Value) > 2.0)
                    issues.Add(ValidationIssue.Warning("video.extract.duration",
                        $"The extracted audio is {actual.DurationSeconds:0.0}s while the source is {input.DurationSeconds:0.0}s."));
                var audioInfo = actual with { Category = MediaCategory.Audio, EngineId = Id };
                return new VerificationResult
                {
                    IsValid = true,
                    Summary = $"{actual.FormatName ?? settings.ExtractAudioFormatId} · {actual.AudioCodec} · {actual.DurationSeconds:0.0}s",
                    Issues = issues,
                    ActualInfo = audioInfo
                };
            }

            if (actual.VideoCodec is null)
                return VerificationResult.Fail("The output contains no video stream.", actual);

            var expectedContainer = settings.Tool == VideoToolOperation.Gif ? "gif" : settings.ContainerFormatId;
            if (settings.Tool is not (VideoToolOperation.Gif or VideoToolOperation.Thumbnail) &&
                !string.Equals(actual.FormatId, expectedContainer, StringComparison.OrdinalIgnoreCase))
                return VerificationResult.Fail($"The output container is {actual.FormatId ?? actual.FormatName}, expected {expectedContainer}.", actual);

            var expectedVideoCodec = settings.Tool switch
            {
                VideoToolOperation.Gif => "gif",
                VideoToolOperation.Trim when !settings.FrameAccurateTrim => input?.VideoCodec,
                VideoToolOperation.ReplaceAudio when input?.VideoCodec is not null &&
                    CompatibilityMatrix.CanCopyVideo(settings.ContainerFormatId, input.VideoCodec) => input.VideoCodec,
                VideoToolOperation.EditMetadata when input?.VideoCodec is not null &&
                    string.Equals(input.FormatId, settings.ContainerFormatId, StringComparison.OrdinalIgnoreCase) => input.VideoCodec,
                // FF-10: subtitle-only stream copy keeps the source codec;
                // the re-encode fallback produces the resolved codec. The
                // allowance below accepts either for this tool.
                VideoToolOperation.Subtitles when CanStreamCopyForSubtitles(settings, input) => input!.VideoCodec,
                _ => ResolveExpectedVideoCodec(settings, expectedContainer)
            };
            if (!string.IsNullOrWhiteSpace(expectedVideoCodec) &&
                !string.Equals(actual.VideoCodec, expectedVideoCodec, StringComparison.OrdinalIgnoreCase))
            {
                var subtitleReencodeEquivalent = settings.Tool == VideoToolOperation.Subtitles &&
                    CanStreamCopyForSubtitles(settings, input) &&
                    string.Equals(actual.VideoCodec, ResolveExpectedVideoCodec(settings, expectedContainer), StringComparison.OrdinalIgnoreCase);
                if (!subtitleReencodeEquivalent)
                    return VerificationResult.Fail($"The output video codec is {actual.VideoCodec}, expected {expectedVideoCodec}.", actual);
            }

            // FF-01: audio the tools were asked (or expected) to preserve
            // must actually be present; silent output must not pass.
            var expectsAudio = settings.Tool is not (VideoToolOperation.Gif or VideoToolOperation.Thumbnail or VideoToolOperation.ExtractAudio)
                && !string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase)
                && (input?.AudioCodec is not null || settings.Tool == VideoToolOperation.ReplaceAudio);
            if (expectsAudio && actual.AudioCodec is null)
                return VerificationResult.Fail("The output has no audio stream, but the source audio was expected to be preserved.", actual);

            var expectedDuration = settings.Tool switch
            {
                VideoToolOperation.Trim => settings.TrimEndSeconds > 0
                    ? settings.TrimEndSeconds - settings.TrimStartSeconds
                    : (input?.DurationSeconds ?? 0) - settings.TrimStartSeconds,
                VideoToolOperation.Gif => settings.GifEndSeconds - settings.GifStartSeconds,
                VideoToolOperation.Merge => await SumDurationsAsync(request.InputPath, settings.MergeInputPaths, cancellationToken),
                _ => input?.DurationSeconds ?? 0
            };
            if (expectedDuration > 0 && actual.DurationSeconds is > 0)
            {
                var tolerance = settings.Tool switch
                {
                    VideoToolOperation.Trim when !settings.FrameAccurateTrim => Math.Max(3.0, expectedDuration * 0.08),
                    VideoToolOperation.Merge => Math.Max(3.0, expectedDuration * 0.05),
                    VideoToolOperation.Gif => Math.Max(1.0, expectedDuration * 0.08),
                    _ => Math.Max(2.0, expectedDuration * 0.04)
                };
                if (Math.Abs(actual.DurationSeconds.Value - expectedDuration) > tolerance)
                {
                    if (settings.Tool == VideoToolOperation.Trim && !settings.FrameAccurateTrim)
                        issues.Add(ValidationIssue.Warning("video.verify.trim",
                            $"The stream-copied output is {actual.DurationSeconds:0.0}s, expected about {expectedDuration:0.0}s; keyframe alignment can shift the cut."));
                    else
                        return VerificationResult.Fail(
                            $"The output duration is {actual.DurationSeconds:0.0}s, expected about {expectedDuration:0.0}s.", actual);
                }
            }

            if (settings.Tool == VideoToolOperation.ResizeFrameRate && input is { Width: > 0, Height: > 0 })
            {
                // FF-11: requested dimensions (width AND height) are hard
                // gates. Both-requested outputs land exactly on the box
                // (fit+pad or stretch); single-dimension requests derive
                // the other side from the source aspect (tolerance for
                // even rounding).
                int? expectedWidth = settings.ResizeWidth is > 0 ? RoundEven(settings.ResizeWidth.Value) : null;
                int? expectedHeight = settings.ResizeHeight is > 0 ? RoundEven(settings.ResizeHeight.Value) : null;
                if (expectedWidth is null && expectedHeight is not null)
                    expectedWidth = RoundEven((int)Math.Round(input.Width.Value * (expectedHeight.Value / (double)input.Height.Value)));
                if (expectedHeight is null && expectedWidth is not null)
                    expectedHeight = RoundEven((int)Math.Round(input.Height.Value * (expectedWidth.Value / (double)input.Width.Value)));
                if (expectedWidth is not null || expectedHeight is not null)
                {
                    var tolerance = expectedWidth is not null && expectedHeight is not null &&
                                    settings.ResizeWidth is > 0 && settings.ResizeHeight is > 0 ? 2 : 4;
                    if ((expectedWidth is not null && Math.Abs((actual.Width ?? 0) - expectedWidth.Value) > tolerance) ||
                        (expectedHeight is not null && Math.Abs((actual.Height ?? 0) - expectedHeight.Value) > tolerance))
                        return VerificationResult.Fail(
                            $"The output is {actual.Width} × {actual.Height}, requested {expectedWidth ?? input.Width} × {expectedHeight ?? input.Height}.", actual);
                }
                if (settings.FrameRate > 0 && actual.FrameRate is > 0 &&
                    Math.Abs(actual.FrameRate.Value - settings.FrameRate) > 0.25)
                    return VerificationResult.Fail(
                        $"The output frame rate is {actual.FrameRate:0.###}, requested {settings.FrameRate:0.###}.", actual);
            }

            if (settings.Tool == VideoToolOperation.Compress && settings.TargetSizeMb > 0)
            {
                var targetBytes = (long)(settings.TargetSizeMb * 1024 * 1024);
                var actualBytes = new FileInfo(outputPath).Length;
                if (actualBytes > targetBytes * 1.08 + 1024 * 1024)
                    return VerificationResult.Fail(
                        $"The output is {FormatBytes(actualBytes)}, over the requested {settings.TargetSizeMb:0.##} MB target.", actual);
            }

            if (settings.Tool == VideoToolOperation.ReplaceAudio)
            {
                if (actual.AudioCodec is null)
                    return VerificationResult.Fail("The output has no audio stream after replacement.", actual);
                if (input?.AudioCodec is not null && actual.AudioCodec == input.AudioCodec)
                    issues.Add(ValidationIssue.Info("video.audio.same",
                        "The output audio codec matches the original; check synchronisation and content."));
            }

            if (settings.Tool is VideoToolOperation.Subtitles or VideoToolOperation.EditMetadata &&
                input?.SubtitleStreamCount is > 0 && settings.SubtitleMode != SubtitleToolMode.Drop &&
                CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId) &&
                (actual.SubtitleStreamCount ?? 0) < input.SubtitleStreamCount)
                issues.Add(ValidationIssue.Warning("video.verify.subtitles", "Some subtitle streams were not preserved."));

            // B7: for Embed, verify the subtitle codec was actually copied
            // when the container allows it; a differing codec means the
            // streams were transcoded and must not be reported as a copy.
            if (settings.SubtitleMode == SubtitleToolMode.Embed && input?.SubtitleStreamCount is > 0 &&
                CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId))
            {
                var sourceSubtitles = input.Streams.Where(s => s.Type == "subtitle" && s.Codec is not null)
                    .OrderBy(s => s.Index).Select(s => s.Codec!).ToList();
                var actualSubtitles = actual.Streams.Where(s => s.Type == "subtitle" && s.Codec is not null)
                    .OrderBy(s => s.Index).Select(s => s.Codec!).ToList();
                var copied = sourceSubtitles.Count == actualSubtitles.Count &&
                             sourceSubtitles.Zip(actualSubtitles).All(pair =>
                                 string.Equals(NormalizeSubtitleCodec(pair.First), NormalizeSubtitleCodec(pair.Second),
                                     StringComparison.OrdinalIgnoreCase));
                if (!copied && sourceSubtitles.Count > 0 && actualSubtitles.Count > 0)
                    issues.Add(ValidationIssue.Warning("video.verify.subtitles.transcoded",
                        $"Subtitle streams were transcoded to {string.Join("/", actualSubtitles.Distinct(StringComparer.OrdinalIgnoreCase))} " +
                        $"instead of copied (source: {string.Join("/", sourceSubtitles.Distinct(StringComparer.OrdinalIgnoreCase))}); " +
                        "the selected container cannot store the source subtitle codec verbatim."));
            }

            var info = actual with { EngineId = Id };
            return new VerificationResult
            {
                IsValid = true,
                Summary = $"{actual.FormatName ?? expectedContainer} · {actual.VideoCodec}" +
                          $"{(actual.AudioCodec is null ? "" : " · " + actual.AudioCodec)} · " +
                          $"{actual.Width} × {actual.Height} · {actual.DurationSeconds:0.0}s · {FormatBytes(new FileInfo(outputPath).Length)}",
                Issues = issues,
                ActualInfo = info
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return VerificationResult.Fail("The output video could not be verified.", details: ex.ToString());
        }
    }

    private async Task<VerificationResult> VerifyVideoExtractAudioAsync(ProcessingRequest request,
        VideoToolSettings settings, string outputPath, CancellationToken cancellationToken)
    {
        var actual = await _probe.InspectAsync(outputPath, cancellationToken);
        if (!actual.IsReadable || actual.AudioCodec is null)
            return VerificationResult.Fail($"The extracted audio could not be inspected: {actual.Error}", actual);
        var issues = new List<ValidationIssue>();
        if (request.InputInfo?.DurationSeconds is > 0 && actual.DurationSeconds is > 0 &&
            Math.Abs(request.InputInfo.DurationSeconds.Value - actual.DurationSeconds.Value) > 2.0)
            issues.Add(ValidationIssue.Warning("video.audio.duration",
                $"The extracted audio is {actual.DurationSeconds:0.0}s while the video is {request.InputInfo.DurationSeconds:0.0}s."));
        return new VerificationResult
        {
            IsValid = true,
            Summary = $"{actual.FormatName ?? settings.ExtractAudioFormatId} · {actual.AudioCodec} · {actual.SampleRate ?? 0} Hz · {actual.Channels ?? 0} ch",
            Issues = issues,
            ActualInfo = actual with { Category = MediaCategory.Audio, EngineId = Id }
        };
    }

    private async Task<VerificationResult> VerifySubtitleOutputAsync(ProcessingRequest request,
        VideoToolSettings settings, string outputPath, CancellationToken cancellationToken)
    {
        try
        {
            var file = new FileInfo(outputPath);
            if (!file.Exists || file.Length < 4)
                return VerificationResult.Fail("The subtitle output is empty.");
            // FF-21: scan in chunks instead of loading the whole subtitle
            // file into memory. A short overlap tail covers markers split
            // across chunk boundaries; scanning stops once every required
            // marker has been seen.
            var subtitleFormat = (settings.SubtitleFormatId ?? "").Trim().ToLowerInvariant();
            var requiredMarkers = subtitleFormat switch
            {
                "srt" => new[] { "-->" },
                "vtt" => new[] { "WEBVTT", "-->" },
                "ass" => new[] { "[Script Info]", "[Events]" },
                _ => Array.Empty<string>()
            };
            var foundMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (requiredMarkers.Length > 0)
            {
                await using var stream = File.OpenRead(outputPath);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var buffer = new char[4096];
                var carry = "";
                int read;
                while ((read = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken)) > 0)
                {
                    var chunk = carry + new string(buffer, 0, read);
                    foreach (var marker in requiredMarkers)
                    {
                        if (!foundMarkers.Contains(marker) &&
                            chunk.Contains(marker, StringComparison.OrdinalIgnoreCase))
                            foundMarkers.Add(marker);
                    }
                    if (foundMarkers.Count == requiredMarkers.Length) break;
                    carry = chunk.Length > 64 ? chunk[^64..] : chunk;
                }
            }
            var valid = requiredMarkers.Length > 0 && foundMarkers.Count == requiredMarkers.Length;
            if (!valid) return VerificationResult.Fail("The subtitle output does not contain the expected structure.");
            var info = new MediaInfo
            {
                FilePath = outputPath,
                FileName = Path.GetFileName(outputPath),
                Extension = "." + settings.SubtitleFormatId,
                FileSizeBytes = file.Length,
                Category = MediaCategory.Document,
                FormatId = settings.SubtitleFormatId,
                FormatName = settings.SubtitleFormatId.ToUpperInvariant() + " subtitles",
                EngineId = Id
            };
            return VerificationResult.Ok(info,
                $"{settings.SubtitleFormatId.ToUpperInvariant()} subtitles · {FormatBytes(file.Length)}");
        }
        catch (OperationCanceledException)
        {
            // FF-23: cancellation is not a verification failure.
            throw;
        }
        catch (Exception ex)
        {
            return VerificationResult.Fail("The subtitle output could not be verified.", details: ex.ToString());
        }
    }

    private async Task<ProcessResult> RunVideoCommandAsync(List<string> args, double duration,
        IProgress<ProcessingProgress> progress, string? workingDirectory, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var parser = new FFmpegProgressParser(duration, progress);
        return await _runner.RunStreamingAsync(new ProcessRequest
        {
            FileName = _locator.FfmpegPath!,
            Arguments = args,
            WorkingDirectory = workingDirectory ?? _paths.TempDirectory,
            Timeout = timeout,
            MaxCapturedLines = 800
        }, parser.ParseLine, null, cancellationToken);
    }

    private static List<string> BaseVideoInput(string path) =>
    [
        "-hide_banner", "-nostdin", "-y",
        "-progress", "pipe:1", "-nostats",
        "-loglevel", "warning",
        "-i", path
    ];

    private async Task<double> GetDurationAsync(ProcessingRequest request, CancellationToken cancellationToken)
    {
        if (request.InputInfo?.DurationSeconds is > 0) return request.InputInfo.DurationSeconds.Value;
        var info = await _probe.InspectAsync(request.InputPath, cancellationToken);
        return info.DurationSeconds ?? 0;
    }

    private VideoEncodePlan ResolveVideoPlan(VideoToolSettings settings, FFmpegCapabilities capabilities,
        out List<string> warnings)
    {
        warnings = new List<string>();
        var container = settings.Tool == VideoToolOperation.Gif ? "gif" : settings.ContainerFormatId;
        var requestedCodec = string.IsNullOrWhiteSpace(settings.VideoCodecId) || string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase)
            ? DefaultVideoCodec(container)
            : settings.VideoCodecId;
        var codec = capabilities.Capability.VideoCodecs.FirstOrDefault(c =>
                        string.Equals(c.Id, requestedCodec, StringComparison.OrdinalIgnoreCase))
                    ?? capabilities.Capability.VideoCodecs.FirstOrDefault(c =>
                        string.Equals(c.Id, DefaultVideoCodec(container), StringComparison.OrdinalIgnoreCase));
        if (codec is null)
            throw new InvalidOperationException("No video codec is available for the selected container.");
        if (!CompatibilityMatrix.IsVideoCodecCompatible(container, codec.Id))
        {
            codec = capabilities.Capability.VideoCodecs.FirstOrDefault(c =>
                        string.Equals(c.Id, DefaultVideoCodec(container), StringComparison.OrdinalIgnoreCase))
                    ?? capabilities.Capability.VideoCodecs.FirstOrDefault(c =>
                        CompatibilityMatrix.IsVideoCodecCompatible(container, c.Id));
            if (codec is null)
                throw new InvalidOperationException($"No video codec is compatible with {container}.");
            warnings.Add($"{requestedCodec} is not compatible with the selected container; {codec.DisplayName} will be used.");
        }

        var available = codec.Encoders.Where(e => e.IsAvailable).ToList();
        if (available.Count == 0)
            throw new InvalidOperationException($"No usable encoder is available for {codec.DisplayName}.");
        var encoder = available.FirstOrDefault(e =>
                          !string.IsNullOrWhiteSpace(settings.VideoEncoderId) &&
                          string.Equals(e.Id, settings.VideoEncoderId, StringComparison.OrdinalIgnoreCase))
                      ?? (settings.PreferHardware
                          ? available.Where(e => e.IsHardware).OrderBy(e => e.Priority).FirstOrDefault()
                          : null)
                      ?? available.OrderBy(e => e.IsHardware).ThenBy(e => e.Priority).First();
        if (!string.IsNullOrWhiteSpace(settings.VideoEncoderId) &&
            !string.Equals(encoder.Id, settings.VideoEncoderId, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"Requested video encoder '{settings.VideoEncoderId}' is unavailable; '{encoder.Id}' will be used instead.");

        var definition = CodecCatalog.FindEncoder(encoder.Id);
        var min = definition?.QualityMin ?? 0;
        var max = definition?.QualityMax ?? 51;
        var span = Math.Max(1, max - min);
        var (quality, bitrate) = settings.CompressionPreset switch
        {
            VideoCompressionPreset.MaximumQuality => (min + span * 0.18, 12000),
            VideoCompressionPreset.SmallestFile => (min + span * 0.72, 2500),
            VideoCompressionPreset.WebOptimized => (min + span * 0.38, 5000),
            _ => (min + span * 0.45, 6000)
        };
        // Bitrate-only definitions (e.g. libkvazaar, FF-17) must use
        // bitrate mode. HasFlag(None) is always true for the zero-valued
        // None flag, so require the Bitrate flag explicitly instead of
        // negating None here.
        var useBitrate = definition is null ||
                         (definition.RateControl.HasFlag(RateControlCapabilities.Bitrate) &&
                          !definition.RateControl.HasFlag(RateControlCapabilities.ConstantQuality) &&
                          !definition.RateControl.HasFlag(RateControlCapabilities.Quantizer));
        if (container is "webm" && encoder.Id is "libvpx" or "libvpx-vp9")
            useBitrate = false;
        var bitrateOnlyEncoder = encoder.Id is "prores_ks" or "gif" or "libopenh264" or "h264_mf" or "hevc_mf";
        if (bitrateOnlyEncoder)
            useBitrate = true;

        // FF-08: wire the explicit QualityValue/VideoBitrateKbps settings
        // into plan resolution. They carry class defaults (23 / 8000) that
        // the tools UI never sets, so a value differing from the default
        // is treated as an explicit user/API choice and overrides the
        // preset-derived value, while untouched defaults keep pure preset
        // behavior. Encoder capability limits still win: quality is
        // clamped to the encoder range, and bitrate-only encoders stay in
        // bitrate mode (with a warning when quality was requested).
        var explicitQuality = double.IsFinite(settings.QualityValue) && Math.Abs(settings.QualityValue - 23) > 0.001;
        var explicitBitrate = settings.VideoBitrateKbps != 8000;
        if (explicitQuality)
        {
            var clamped = Math.Clamp(Math.Round(settings.QualityValue), min, max);
            if (Math.Abs(clamped - settings.QualityValue) > 0.001)
                warnings.Add($"Quality {settings.QualityValue:0} is outside the {encoder.DisplayName} range ({min}-{max}); {clamped:0} will be used.");
            quality = clamped;
            if (bitrateOnlyEncoder)
                warnings.Add($"{encoder.DisplayName} encodes at a target bitrate only; the requested quality value was ignored.");
            else
                useBitrate = false;
        }
        if (explicitBitrate)
        {
            bitrate = Math.Clamp(settings.VideoBitrateKbps, 100, 200_000);
            if (!bitrateOnlyEncoder)
                useBitrate = true;
        }

        if (settings.CompressionPreset == VideoCompressionPreset.WebOptimized &&
            (container is not ("mp4" or "mov") || !string.Equals(codec.Id, "h264", StringComparison.OrdinalIgnoreCase)))
            warnings.Add("Web Optimized is most compatible with MP4, H.264 and AAC.");

        return new VideoEncodePlan(encoder.Id, codec.Id, (int)Math.Round(quality), bitrate, useBitrate,
            ResolvePreset(settings.CompressionPreset, encoder.Id));
    }

    private IEnumerable<string> GetEncoderAttempts(VideoEncodePlan plan, bool preferHardware,
        FFmpegCapabilities capabilities)
    {
        var encoders = capabilities.Capability.VideoCodecs
            .SelectMany(c => c.Encoders)
            .Where(e => e.IsAvailable)
            .ToList();
        var hardware = encoders.FirstOrDefault(e => string.Equals(e.Id, plan.EncoderId, StringComparison.OrdinalIgnoreCase))?.IsHardware == true;
        yield return plan.EncoderId;
        if (!hardware) yield break;
        var fallback = encoders.Where(e => !e.IsHardware &&
                                            string.Equals(e.CodecId, plan.CodecId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Priority).FirstOrDefault();
        if (fallback is not null) yield return fallback.Id;
    }

    private static bool IsHardwareEncoder(string encoderId, FFmpegCapabilities capabilities) =>
        capabilities.Capability.VideoCodecs.SelectMany(c => c.Encoders)
            .Any(e => e.IsHardware && string.Equals(e.Id, encoderId, StringComparison.OrdinalIgnoreCase));

    private static bool SupportsTwoPass(string encoderId) =>
        encoderId is "libvpx-vp9" or "libvpx" or "libaom-av1" or "libsvtav1";

    private static string DefaultVideoCodec(string container) => (container ?? "").Trim().ToLowerInvariant() switch
    {
        "webm" => "vp9",
        "avi" => "mpeg4",
        "mkv" => "h264",
        "gif" => "gif",
        _ => "h264"
    };

    private static string? ResolveExpectedVideoCodec(VideoToolSettings settings, string container)
    {
        var requested = string.IsNullOrWhiteSpace(settings.VideoCodecId) || string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase)
            ? DefaultVideoCodec(container)
            : settings.VideoCodecId;
        var codec = CodecCatalog.FindVideoCodec(requested);
        if (codec is not null && CompatibilityMatrix.IsVideoCodecCompatible(container, codec.Id))
            return codec.TechnicalId;
        return CodecCatalog.FindVideoCodec(DefaultVideoCodec(container))?.TechnicalId;
    }

    private static string? ResolvePreset(VideoCompressionPreset preset, string encoderId)
    {
        if (encoderId.Contains("_amf", StringComparison.Ordinal))
            return preset switch
            {
                VideoCompressionPreset.MaximumQuality => "quality",
                VideoCompressionPreset.SmallestFile or VideoCompressionPreset.WebOptimized => "speed",
                _ => "balanced"
            };
        if (encoderId.Contains("_nvenc", StringComparison.Ordinal))
            return preset switch
            {
                VideoCompressionPreset.MaximumQuality => "p6",
                VideoCompressionPreset.SmallestFile or VideoCompressionPreset.WebOptimized => "p2",
                _ => "p4"
            };
        if (encoderId.Contains("_qsv", StringComparison.Ordinal))
            return preset switch
            {
                VideoCompressionPreset.MaximumQuality => "slow",
                VideoCompressionPreset.SmallestFile or VideoCompressionPreset.WebOptimized => "fast",
                _ => "medium"
            };
        return encoderId switch
        {
            "libsvtav1" => preset switch
            {
                VideoCompressionPreset.MaximumQuality => "4",
                VideoCompressionPreset.SmallestFile => "12",
                VideoCompressionPreset.WebOptimized => "8",
                _ => "8"
            },
            "libvpx-vp9" => preset switch
            {
                VideoCompressionPreset.MaximumQuality => "0",
                VideoCompressionPreset.SmallestFile => "5",
                VideoCompressionPreset.WebOptimized => "3",
                _ => "2"
            },
            "libvpx" => preset switch
            {
                VideoCompressionPreset.MaximumQuality => "0",
                VideoCompressionPreset.SmallestFile => "8",
                VideoCompressionPreset.WebOptimized => "5",
                _ => "4"
            },
            "libaom-av1" => preset switch
            {
                VideoCompressionPreset.MaximumQuality => "2",
                VideoCompressionPreset.SmallestFile => "8",
                VideoCompressionPreset.WebOptimized => "5",
                _ => "4"
            },
            "libkvazaar" => preset switch
            {
                VideoCompressionPreset.MaximumQuality => "slow",
                VideoCompressionPreset.SmallestFile => "ultrafast",
                VideoCompressionPreset.WebOptimized => "fast",
                _ => "medium"
            },
            "prores_ks" => preset switch
            {
                VideoCompressionPreset.MaximumQuality => "hq",
                VideoCompressionPreset.SmallestFile => "lt",
                _ => "standard"
            },
            _ => null
        };
    }

    private void AddVideoEncoderArgs(List<string> args, VideoEncodePlan plan, bool useBitrate, int bitrate,
        int pass, string? passLog, MediaInfo? input = null, List<string>? warnings = null)
    {
        var encoderId = plan.EncoderId.ToLowerInvariant();
        args.AddRange(["-c:v", encoderId]);
        if (encoderId == "prores_ks")
        {
            args.AddRange(["-profile:v", plan.Preset ?? "standard", "-pix_fmt", "yuv422p10le"]);
            return;
        }

        // FF-18: 10-bit output where the encoder accepts it, explicit
        // warning about the 8-bit reduction otherwise (was silent yuv420p).
        var pixFmt = MediaPixFmt.ChooseOutputPixFmt(encoderId, input, out var pixFmtWarning);
        if (pixFmtWarning is not null && warnings is not null && !warnings.Contains(pixFmtWarning))
            warnings.Add(pixFmtWarning);
        args.AddRange(["-pix_fmt", pixFmt]);
        var q = plan.Quality.ToString(CultureInfo.InvariantCulture);
        var bitrateText = Math.Clamp(bitrate, 100, 100000).ToString(CultureInfo.InvariantCulture) + "k";
        if (encoderId.Contains("_amf", StringComparison.Ordinal))
        {
            args.AddRange(["-quality", plan.Preset ?? "balanced"]);
            if (useBitrate) args.AddRange(["-rc", "cbr", "-b:v", bitrateText]);
            else
            {
                args.AddRange(["-rc", "cqp", "-qp_i", q, "-qp_p", q]);
                if (encoderId == "h264_amf") args.AddRange(["-qp_b", q]);
            }
        }
        else if (encoderId.Contains("_nvenc", StringComparison.Ordinal))
        {
            args.AddRange(["-preset", plan.Preset ?? "p4"]);
            if (useBitrate) args.AddRange(["-rc", "vbr", "-b:v", bitrateText]);
            else args.AddRange(["-rc", "constqp", "-qp", q]);
        }
        else if (encoderId.Contains("_qsv", StringComparison.Ordinal))
        {
            args.AddRange(["-preset", plan.Preset ?? "medium"]);
            if (useBitrate) args.AddRange(["-b:v", bitrateText]);
            else args.AddRange(["-global_quality", q]);
        }
        else if (encoderId is "h264_mf" or "hevc_mf")
        {
            args.AddRange(["-b:v", bitrateText]);
        }
        else if (encoderId == "libopenh264")
        {
            args.AddRange(["-b:v", bitrateText, "-rc_mode", "bitrate", "-profile:v", "high"]);
        }
        else if (encoderId == "libsvtav1")
        {
            args.AddRange(["-preset", plan.Preset ?? "8"]);
            if (useBitrate) args.AddRange(["-b:v", bitrateText]);
            else args.AddRange(["-crf", q]);
        }
        else if (encoderId is "libvpx-vp9" or "libvpx" or "libaom-av1")
        {
            args.AddRange(["-cpu-used", plan.Preset ?? "4"]);
            if (useBitrate)
            {
                args.AddRange(["-b:v", bitrateText]);
                if (encoderId == "libvpx-vp9") args.AddRange(["-row-mt", "1"]);
            }
            else
            {
                args.AddRange(["-crf", q, "-b:v", "0"]);
                if (encoderId == "libvpx-vp9") args.AddRange(["-row-mt", "1"]);
            }
        }
        else if (encoderId == "libkvazaar")
        {
            // FF-17: Kvazaar previously fell through with no bitrate or
            // preset at all. Its catalog definition is bitrate-only, so
            // emit the planned bitrate. Mirror the neighbouring -preset
            // branches, and also pass preset= via -kvazaar-params: the
            // bundled ffmpeg's libkvazaar wrapper ignores the generic
            // -preset AVOption ("has not been used for any stream"), while
            // kvazaar-params preset=... is applied ("Using preset ...").
            var kvazaarPreset = plan.Preset ?? "medium";
            var kvazaarParams = useBitrate
                ? $"preset={kvazaarPreset}"
                : $"preset={kvazaarPreset},qp={q}";
            args.AddRange(["-preset", kvazaarPreset, "-kvazaar-params", kvazaarParams]);
            if (useBitrate) args.AddRange(["-b:v", bitrateText]);
        }
        else if (encoderId == "mpeg4")
        {
            if (useBitrate) args.AddRange(["-b:v", bitrateText]);
            else args.AddRange(["-q:v", q]);
        }

        if (pass > 0 && !string.IsNullOrWhiteSpace(passLog))
            args.AddRange(["-pass", pass.ToString(CultureInfo.InvariantCulture), "-passlogfile", passLog]);
    }

    private static void AppendVideoAudio(List<string> args, VideoToolSettings settings, VideoAudioPlan audio,
        string audioMap)
    {
        args.AddRange(["-map", "0:v:0"]);
        if (audio.None)
        {
            args.Add("-an");
            return;
        }

        args.AddRange(["-map", audioMap]);
        if (audio.Copy) args.AddRange(["-c:a", "copy"]);
        else
        {
            args.AddRange(["-c:a", audio.EncoderId, "-b:a",
                Math.Clamp(audio.BitrateKbps, 8, 1536).ToString(CultureInfo.InvariantCulture) + "k"]);
        }
    }

    private static void AppendVideoSubtitles(List<string> args, VideoToolSettings settings, string containerId,
        MediaInfo? input)
    {
        containerId = (containerId ?? "").Trim().ToLowerInvariant();
        if (settings.SubtitleMode == SubtitleToolMode.Drop ||
            !CompatibilityMatrix.ContainerSupportsSubtitles(containerId))
        {
            args.Add("-sn");
            return;
        }

        args.AddRange(["-map", "0:s?"]);
        // B7: Embed honors stream copy where the container allows it
        // (mkv copies any subtitle codec; MP4/MOV only mov_text/tx3g;
        // WebM only WebVTT). Other modes keep the previous mapping.
        // Transcoding warnings for Embed are surfaced by the processing
        // methods via GetSubtitleTranscodeWarning.
        var codec = settings.SubtitleMode == SubtitleToolMode.Embed
            ? ResolveSubtitleCodecPreservingCopy(containerId, input, out _)
            : ResolveSubtitleCodec(containerId) ?? "copy";
        // FF-03 backstop for callers that bypass ExecuteWithVideoEncoderAsync.
        if (!string.Equals(codec, "copy", StringComparison.OrdinalIgnoreCase) &&
            input?.Streams.Any(s => s.Type == "subtitle" && IsBitmapSubtitle(s.Codec)) == true)
            throw new InvalidOperationException("Bitmap subtitle tracks (PGS/DVD/DVB) cannot be converted to text subtitles in this container.");
        args.AddRange(["-c:s", codec]);
    }

    private static string? ResolveSubtitleCodec(string containerId) =>
        (containerId ?? "").Trim().ToLowerInvariant() switch
        {
            "mp4" or "mov" => "mov_text",
            "webm" => "webvtt",
            "mkv" => "srt",
            _ => null
        };

    // B7: subtitle codec for Embed/metadata-remux paths. True stream copy
    // is used when the target container can store the source subtitle
    // codec verbatim; otherwise the subtitle is transcoded to the
    // container's text format and transcodeWarning explains that the
    // source was not copied, so "copy" is never claimed for a transcode.
    private static string ResolveSubtitleCodecPreservingCopy(string containerId, MediaInfo? input,
        out string? transcodeWarning)
    {
        transcodeWarning = null;
        var sourceCodecs = input?.Streams
            .Where(s => s.Type == "subtitle" && s.Codec is not null)
            .Select(s => s.Codec!)
            .ToList() ?? new List<string>();
        var container = (containerId ?? "").Trim().ToLowerInvariant();
        var resolved = container switch
        {
            "mkv" => "copy",
            "mp4" or "mov" => ResolveMp4SubtitleCodec(sourceCodecs, out transcodeWarning),
            "webm" => ResolveWebmSubtitleCodec(sourceCodecs, out transcodeWarning),
            _ => ResolveSubtitleCodec(containerId) ?? "copy"
        };
        // FF-10: unknown source codecs (uninspected input) must not
        // silently become a transcode presented as a copy.
        if (input is null && transcodeWarning is null && container is "mp4" or "mov" or "webm")
            transcodeWarning = container == "webm"
                ? "Subtitle streams (if present) were transcoded to WebVTT because the source subtitle codecs are unknown (input was not inspected); only WebVTT can be copied into WebM."
                : "Subtitle streams (if present) were transcoded to mov_text because the source subtitle codecs are unknown (input was not inspected); only mov_text/tx3g can be copied into MP4/MOV.";
        return resolved;
    }

    private static string ResolveMp4SubtitleCodec(IReadOnlyList<string> sourceCodecs, out string? transcodeWarning)
    {
        transcodeWarning = null;
        if (sourceCodecs.Count > 0 && sourceCodecs.All(IsMovTextSubtitleCodec)) return "copy";
        if (sourceCodecs.Count > 0)
            transcodeWarning = "Subtitle streams were transcoded to mov_text because MP4/MOV can only store " +
                               "mov_text/tx3g subtitles; the source subtitle streams could not be copied verbatim.";
        return "mov_text";
    }

    private static string ResolveWebmSubtitleCodec(IReadOnlyList<string> sourceCodecs, out string? transcodeWarning)
    {
        transcodeWarning = null;
        if (sourceCodecs.Count > 0 &&
            sourceCodecs.All(c => string.Equals(c, "webvtt", StringComparison.OrdinalIgnoreCase))) return "copy";
        if (sourceCodecs.Count > 0)
            transcodeWarning = "Subtitle streams were transcoded to WebVTT because WebM can only store WebVTT " +
                               "subtitles; the source subtitle streams could not be copied verbatim.";
        return "webvtt";
    }

    private static bool IsMovTextSubtitleCodec(string codec) =>
        string.Equals(codec, "mov_text", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(codec, "tx3g", StringComparison.OrdinalIgnoreCase);

    // FF-10: explicit message when builders will -sn (drop) subtitles
    // because the container cannot store them. Explicit Drop mode is the
    // user's choice and stays silent here; unknown inputs (null) warn
    // because present subtitles would be dropped unseen.
    private static string? GetSubtitleDropWarning(VideoToolSettings settings, string containerId,
        MediaInfo? input)
    {
        if (settings.SubtitleMode == SubtitleToolMode.Drop) return null;
        if (CompatibilityMatrix.ContainerSupportsSubtitles(containerId)) return null;
        if (input is not null && (input.SubtitleStreamCount ?? 0) == 0) return null;
        var display = FormatCatalog.FindById(containerId)?.DisplayName ?? containerId;
        return input is null
            ? $"Subtitle streams (if present) will be dropped (-sn) because the {display} container does not support subtitles; the input was not inspected."
            : $"Subtitle streams were dropped (-sn) because the {display} container does not support subtitles.";
    }

    private static string? GetSubtitleTranscodeWarning(VideoToolSettings settings, string containerId,
        MediaInfo? input)
    {
        if (settings.SubtitleMode != SubtitleToolMode.Embed ||
            !CompatibilityMatrix.ContainerSupportsSubtitles(containerId)) return null;
        _ = ResolveSubtitleCodecPreservingCopy(containerId, input, out var warning);
        return warning;
    }

    private static string NormalizeSubtitleCodec(string codec) =>
        string.Equals(codec, "tx3g", StringComparison.OrdinalIgnoreCase) ? "mov_text" : codec.ToLowerInvariant();

    private static void AppendVideoMetadataAndOutput(List<string> args, VideoToolSettings settings, string formatId,
        string outputPath)
    {
        formatId = (formatId ?? "").Trim().ToLowerInvariant();
        args.AddRange(["-map_metadata", settings.RemoveAllMetadata ? "-1" : "0"]);
        if (!settings.RemoveAllMetadata)
        {
            if (!string.IsNullOrWhiteSpace(settings.MetaTitle)) args.AddRange(["-metadata", "title=" + settings.MetaTitle.Trim()]);
            if (!string.IsNullOrWhiteSpace(settings.MetaArtist)) args.AddRange(["-metadata", "artist=" + settings.MetaArtist.Trim()]);
            if (!string.IsNullOrWhiteSpace(settings.MetaComment)) args.AddRange(["-metadata", "comment=" + settings.MetaComment.Trim()]);
            if (!string.IsNullOrWhiteSpace(settings.MetaYear)) args.AddRange(["-metadata", "date=" + settings.MetaYear.Trim()]);
        }

        if (formatId is "mp4" or "mov") args.AddRange(["-movflags", "+faststart"]);
        args.AddRange(["-max_muxing_queue_size", "4096"]);
        args.AddRange(["-f", FormatCatalog.FindById(formatId)?.MuxerName ?? formatId, outputPath]);
    }

    private static string? BuildVideoFilter(VideoToolSettings settings, MediaInfo? input, out List<string> warnings)
    {
        warnings = new List<string>();
        var filters = new List<string>();
        var sourceWidth = input?.Width ?? 1920;
        var sourceHeight = input?.Height ?? 1080;
        var width = settings.ResizeWidth;
        var height = settings.ResizeHeight;
        if (settings.CompressionPreset == VideoCompressionPreset.WebOptimized &&
            (sourceWidth > 1920 || sourceHeight > 1080))
        {
            width = 1920;
            height = 1080;
            warnings.Add("Web Optimized limits the output to 1920 × 1080.");
        }

        if (width is > 0 || height is > 0)
        {
            if (width is > 0 && height is > 0)
            {
                var w = RoundEven(width.Value);
                var h = RoundEven(height.Value);
                // FF-08: PreserveAspectRatio honored — preserved means
                // fit inside the box with padding (no distortion);
                // unpreserved means stretch exactly to the box.
                if (settings.PreserveAspectRatio)
                {
                    filters.Add($"scale={w}:{h}:force_original_aspect_ratio=decrease:flags=lanczos");
                    filters.Add($"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2");
                }
                else
                {
                    filters.Add($"scale={w}:{h}:flags=lanczos");
                }
            }
            else if (width is > 0)
                filters.Add($"scale={RoundEven(width.Value)}:-2:flags=lanczos");
            else
                filters.Add($"scale=-2:{RoundEven(height!.Value)}:flags=lanczos");
            filters.Add("setsar=1");
        }
        else
        {
            filters.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2:flags=lanczos");
            filters.Add("setsar=1");
        }

        if (settings.FrameRate > 0) filters.Add($"fps={F(settings.FrameRate)}");
        return string.Join(",", filters);
    }

    private static int RoundEven(int value)
    {
        var even = Math.Max(2, value);
        return even % 2 == 0 ? even : even - 1;
    }

    private static int ComputeTargetVideoBitrate(double targetSizeMb, double durationSeconds,
        VideoAudioPlan audioPlan)
    {
        if (durationSeconds <= 0) return 0;
        var totalBits = targetSizeMb * 1024 * 1024 * 8 * 0.98;
        var audioKbps = audioPlan.None ? 0 : Math.Max(8, audioPlan.BitrateKbps);
        var videoKbps = (int)Math.Round(totalBits / durationSeconds / 1000.0 - audioKbps - 24);
        return Math.Clamp(videoKbps, 100, 100000);
    }

    private static VideoAudioPlan ResolveVideoAudioPlan(VideoToolSettings settings, string containerId,
        FFmpegCapabilities capabilities, MediaInfo? input)
    {
        if (input is not null && input.AudioCodec is null)
            return VideoAudioPlan.NoAudio;
        if (string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase))
            return VideoAudioPlan.NoAudio;
        if (string.Equals(settings.AudioCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase))
        {
            if (input?.AudioCodec is not null && CompatibilityMatrix.CanCopyAudio(containerId, input.AudioCodec))
                return new VideoAudioPlan(false, true, "", settings.AudioBitrateKbps);
        }

        var requested = string.IsNullOrWhiteSpace(settings.AudioCodecId) || string.Equals(settings.AudioCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase)
            ? DefaultAudioCodec(containerId)
            : settings.AudioCodecId;
        // FF-01: try codecs in preference order (requested/default first,
        // then every other container-compatible codec) and take the first
        // with a usable encoder. NoAudio is legitimate only when the
        // source/request has no audio or no compatible codec has an
        // encoder at all — never merely because the first-chosen codec's
        // encoder is missing.
        var candidates = new List<string>();
        foreach (var candidateId in new[] { requested, DefaultAudioCodec(containerId) })
        {
            if (!candidates.Contains(candidateId, StringComparer.OrdinalIgnoreCase))
                candidates.Add(candidateId);
        }
        candidates.AddRange(capabilities.Capability.AudioCodecs
            .Where(c => CompatibilityMatrix.IsAudioCodecCompatible(containerId, c.Id))
            .Select(c => c.Id));
        foreach (var candidateId in candidates)
        {
            var codec = capabilities.Capability.AudioCodecs.FirstOrDefault(c =>
                string.Equals(c.Id, candidateId, StringComparison.OrdinalIgnoreCase));
            if (codec is null || !CompatibilityMatrix.IsAudioCodecCompatible(containerId, codec.Id)) continue;
            var encoder = codec.Encoders.FirstOrDefault(e => e.IsAvailable &&
                              !string.IsNullOrWhiteSpace(settings.AudioEncoderId) &&
                              string.Equals(e.Id, settings.AudioEncoderId, StringComparison.OrdinalIgnoreCase))
                          ?? codec.Encoders.Where(e => e.IsAvailable).OrderBy(e => e.Priority).FirstOrDefault();
            if (encoder is not null)
                return new VideoAudioPlan(false, false, encoder.Id, settings.AudioBitrateKbps);
        }
        return VideoAudioPlan.NoAudio;
    }

    private static string ResolveVideoAudioEncoder(string containerId, FFmpegCapabilities capabilities)
    {
        // FF-01: walk container-compatible codecs (default codec first) and
        // take the first available encoder by catalog Priority, instead of
        // throwing when the default codec alone is encoder-less.
        foreach (var codec in capabilities.Capability.AudioCodecs
                     .OrderBy(c => string.Equals(c.Id, DefaultAudioCodec(containerId), StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                     .ThenBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (!CompatibilityMatrix.IsAudioCodecCompatible(containerId, codec.Id)) continue;
            var encoder = codec.Encoders.Where(e => e.IsAvailable).OrderBy(e => e.Priority).FirstOrDefault();
            if (encoder is not null) return encoder.Id;
        }
        // B1: never fall back to a hardcoded encoder that may have failed
        // its probe; fail explicitly instead (callers surface this via
        // FriendlyError in ProcessAsync).
        throw new InvalidOperationException(
            "No usable audio encoder is available for this container.");
    }

    private static string DefaultAudioCodec(string containerId) => (containerId ?? "").Trim().ToLowerInvariant() switch
    {
        "webm" => "opus",
        "avi" => "mp3",
        _ => "aac"
    };

    private static bool CanStreamCopyMerge(IReadOnlyList<MediaInfo> infos, string outputFormatId)
    {
        if (infos.Count < 2) return false;
        var first = infos[0];
        if (!string.Equals(first.FormatId, outputFormatId, StringComparison.OrdinalIgnoreCase)) return false;
        return infos.All(i =>
            string.Equals(i.FormatId, outputFormatId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(i.VideoCodec, first.VideoCodec, StringComparison.OrdinalIgnoreCase) &&
            i.Width == first.Width && i.Height == first.Height &&
            (i.AudioCodec is null && first.AudioCodec is null ||
             string.Equals(i.AudioCodec, first.AudioCodec, StringComparison.OrdinalIgnoreCase)) &&
            i.SampleRate == first.SampleRate && i.Channels == first.Channels &&
            (i.FrameRate is null && first.FrameRate is null ||
             i.FrameRate is not null && first.FrameRate is not null &&
             Math.Abs(i.FrameRate.Value - first.FrameRate.Value) < 0.05) &&
            // FF-13 extended gates: concat stream-copy concatenates the
            // first file's stream set, so SAR/pix_fmt/timebase/rotation/
            // color and the subtitle/data stream sets must also match.
            (i.RotationDegrees ?? 0) == (first.RotationDegrees ?? 0) &&
            MergeTagGate(i, first, "pix_fmt") &&
            MergeTagGate(i, first, "sample_aspect_ratio") &&
            MergeTagGate(i, first, "time_base") &&
            MergeTagGate(i, first, "color_space") &&
            MergeTagGate(i, first, "color_primaries") &&
            MergeTagGate(i, first, "color_transfer") &&
            MergeTagGate(i, first, "color_range") &&
            MergeStreamSetGate(i, first));
    }

    // Both-present values must match; exactly-one-present is a mismatch
    // (the concat demuxer would silently drop/mis-map the difference);
    // both-absent (legacy/hand-built infos without ffprobe tags) passes.
    private static bool MergeTagGate(MediaInfo candidate, MediaInfo first, string key)
    {
        var candidateValue = GetInfoTag(candidate, key);
        var firstValue = GetInfoTag(first, key);
        if (candidateValue is null && firstValue is null) return true;
        if (candidateValue is null || firstValue is null) return false;
        return string.Equals(NormalizeMergeTag(key, candidateValue), NormalizeMergeTag(key, firstValue),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeMergeTag(string key, string value)
    {
        var trimmed = value.Trim();
        // ffprobe reports SAR 0:1 for square/unknown pixel aspect.
        return key == "sample_aspect_ratio" && trimmed == "0:1" ? "1:1" : trimmed;
    }

    private static string? GetInfoTag(MediaInfo info, string key) =>
        info.Tags is not null && info.Tags.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static bool MergeStreamSetGate(MediaInfo candidate, MediaInfo first)
    {
        if (candidate.Streams.Count == 0 || first.Streams.Count == 0)
            return (candidate.SubtitleStreamCount ?? 0) == (first.SubtitleStreamCount ?? 0);
        List<string?> CodecsOf(MediaInfo info, string type) => info.Streams
            .Where(s => string.Equals(s.Type, type, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Index).Select(s => s.Codec).ToList();
        return CodecsOf(candidate, "video").Count == CodecsOf(first, "video").Count &&
               CodecsOf(candidate, "audio").Count == CodecsOf(first, "audio").Count &&
               CodecsOf(candidate, "subtitle").SequenceEqual(CodecsOf(first, "subtitle"), StringComparer.OrdinalIgnoreCase) &&
               CodecsOf(candidate, "data").Count == CodecsOf(first, "data").Count;
    }

    private static MediaStreamInfo? GetSubtitleStream(MediaInfo? info, int index) =>
        info?.Streams.Where(s => s.Type == "subtitle").OrderBy(s => s.Index).Skip(Math.Max(0, index)).FirstOrDefault();

    private static bool IsBitmapSubtitle(string? codec) =>
        codec is not null && (codec.Contains("pgs", StringComparison.OrdinalIgnoreCase) ||
                             codec.Contains("dvd_subtitle", StringComparison.OrdinalIgnoreCase) ||
                             codec.Contains("dvb_subtitle", StringComparison.OrdinalIgnoreCase) ||
                             codec.Contains("xsub", StringComparison.OrdinalIgnoreCase));

    private static bool IsHdrTransfer(string? transfer) =>
        transfer is not null && (transfer.Contains("2084", StringComparison.OrdinalIgnoreCase) ||
                                 transfer.Contains("pq", StringComparison.OrdinalIgnoreCase) ||
                                 transfer.Contains("hlg", StringComparison.OrdinalIgnoreCase) ||
                                 transfer.Contains("arib", StringComparison.OrdinalIgnoreCase));

    private async Task<(string? Primaries, string? Transfer)?> GetColorInfoAsync(string path,
        CancellationToken cancellationToken)
    {
        var result = await _runner.RunAsync(new ProcessRequest
        {
            FileName = _locator.FfprobePath!,
            Arguments =
            [
                "-v", "error", "-select_streams", "v:0",
                "-show_entries", "stream=color_primaries,color_transfer",
                "-of", "default=noprint_wrappers=1", path
            ],
            Timeout = TimeSpan.FromSeconds(30),
            MaxCapturedLines = 20
        }, cancellationToken);
        if (!result.Succeeded) return null;
        string? primaries = null;
        string? transfer = null;
        foreach (var line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('=', 2);
            if (parts.Length != 2) continue;
            if (parts[0] == "color_primaries") primaries = parts[1];
            else if (parts[0] == "color_transfer") transfer = parts[1];
        }

        return (primaries, transfer);
    }

    private sealed record VideoEncodePlan(string EncoderId, string CodecId, int Quality, int BitrateKbps,
        bool UseBitrate, string? Preset);

    private sealed record VideoAudioPlan(bool None, bool Copy, string EncoderId, int BitrateKbps)
    {
        public static VideoAudioPlan NoAudio { get; } = new(true, false, "", 0);
    }
}

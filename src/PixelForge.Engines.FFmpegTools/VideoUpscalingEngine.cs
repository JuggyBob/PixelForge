using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Engines.FFmpeg;

namespace PixelForge.Engines.FFmpegTools;

/// <summary>
/// Streaming video super-resolution and frame interpolation. FFmpeg supplies
/// raw RGB frames over a pipe, the selected ONNX models process each frame or
/// frame pair, and the result is encoded back through a second FFmpeg pipe.
/// The pipeline is bounded: only the previous and current frames are held in
/// memory while a video is processed.
/// </summary>
public sealed class VideoUpscalingEngine : IProcessingEngine
{
    // RIFE runs untiled on the full output frame: one float32 channel
    // plane costs 4 bytes/pixel (59 MB at 14.7 MP, 236 MB at 59 MP) and
    // IFNet keeps multiple full/half-resolution feature maps live, so
    // peak activations scale at roughly 256 bytes/pixel or more (64
    // live float channels). Capping interpolated output at 33 MP keeps
    // that lower-bound peak near 8 GiB -- half a 16 GB VRAM budget, a
    // quarter of 32 GB RAM -- while still allowing 1440p@2x output
    // (5120x2880 = 14.7 MP) and blocking 1440p@4x (10240x5760 = 59 MP,
    // >=15 GiB lower bound). Enforced in ValidateAsync.
    private const long MaxRifeOutputPixels = 33_000_000;

    // B6: stall watchdog bound. Other operations use absolute ProcessRunner
    // timeouts (2 minutes for thumbnails/probes, up to 24 hours for full
    // encodes); the raw pipe processes here have no runner timeout, so
    // 10 minutes without a completed frame read/write is a generous
    // per-frame bound (slow CPU inference on a single frame stays well
    // under it) that still catches a decoder/encoder pipe deadlock which
    // would otherwise hang until explicit cancellation.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(10);

    private readonly IProcessRunner _runner;
    private readonly IModelManager _models;
    private readonly IFrameUpscaler _frameUpscaler;
    private readonly IFrameInterpolator _interpolator;
    private readonly ILogger<VideoUpscalingEngine> _logger;
    private readonly FFmpegLocator _locator;
    private readonly FFprobeService _probe;
    private readonly FFmpegCapabilityService _capabilities;

    public VideoUpscalingEngine(IProcessRunner runner, IModelManager models, IFrameUpscaler frameUpscaler,
        IFrameInterpolator interpolator, IAppPaths paths, ILogger<VideoUpscalingEngine> logger)
    {
        _runner = runner;
        _models = models;
        _frameUpscaler = frameUpscaler;
        _interpolator = interpolator;
        _logger = logger;
        // FF-24: shared process-wide locator.
        _locator = FFmpegLocator.Shared;
        if (_locator.IsEnvironmentOverride)
            _logger.LogWarning("FFmpeg is loaded from the PIXELFORGE_FFMPEG_DIR environment override ({Path}); " +
                               "this location is operator-supplied and unverified beyond the optional hash manifest.", _locator.FfmpegPath);
        _probe = new FFprobeService(runner, _locator);
        _capabilities = new FFmpegCapabilityService(runner, _locator, paths,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FFmpegCapabilityService>.Instance);
    }

    public string Id => EngineIds.VideoUpscaling;
    public string DisplayName => "Video upscaling engine";
    public IReadOnlyList<MediaCategory> Categories => [MediaCategory.Video];

    public async Task<EngineCapability> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!_locator.IsAvailable)
        {
            return new EngineCapability
            {
                EngineId = Id,
                DisplayName = DisplayName,
                IsAvailable = false,
                Error = _locator.Error
            };
        }

        try
        {
            // B8: report the bundled FFmpeg's real version and MP4
            // muxer/demuxer availability instead of hardcoded values.
            var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
            var mp4 = FormatCatalog.VideoFormats.FirstOrDefault(f =>
                string.Equals(f.Id, "mp4", StringComparison.OrdinalIgnoreCase));
            var muxer = mp4?.MuxerName ?? mp4?.Id ?? "mp4";
            var canRead = capabilities.Demuxers.Contains(muxer) || capabilities.Demuxers.Contains("mp4");
            var canWrite = capabilities.Muxers.Contains(muxer);
            var formats = new List<MediaFormat>();
            if (mp4 is not null)
                formats.Add(mp4.ToMediaFormat(Id, canRead, canWrite,
                    unavailableReason: canWrite ? null : "This FFmpeg build does not provide the MP4 muxer."));
            return new EngineCapability
            {
                EngineId = Id,
                DisplayName = DisplayName,
                Version = capabilities.Capability.Version ?? "FFmpeg · ONNX Runtime",
                IsAvailable = capabilities.Capability.IsAvailable && canWrite,
                Error = capabilities.Capability.IsAvailable
                    ? (canWrite ? null : "This FFmpeg build does not provide the MP4 muxer.")
                    : capabilities.Error,
                Formats = formats
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Video upscaling probe failed");
            return new EngineCapability
            {
                EngineId = Id,
                DisplayName = DisplayName,
                IsAvailable = false,
                Error = ex.Message
            };
        }
    }

    public async Task<MediaInfo?> TryInspectAsync(string path, MediaCategory? categoryHint = null,
        CancellationToken cancellationToken = default)
    {
        var info = await _probe.InspectAsync(path, cancellationToken);
        return info.Category == MediaCategory.Video ? info : info with { Category = MediaCategory.Video };
    }

    public async Task<ValidationResult> ValidateAsync(ProcessingRequest request,
        CancellationToken cancellationToken = default)
    {
        // FF-19: canonical lowercase ids at entry.
        if (request.Settings is VideoUpscaleSettings normalizeSettings)
        {
            normalizeSettings.ContainerFormatId = (normalizeSettings.ContainerFormatId ?? "").Trim().ToLowerInvariant();
            normalizeSettings.VideoEncoderId = (normalizeSettings.VideoEncoderId ?? "").Trim().ToLowerInvariant();
            normalizeSettings.AudioCodecId = (normalizeSettings.AudioCodecId ?? "").Trim().ToLowerInvariant();
        }
        var issues = new List<ValidationIssue>();
        if (request.Operation != OperationKind.VideoUpscale || request.Settings is not VideoUpscaleSettings settings)
        {
            issues.Add(ValidationIssue.Error("video.upscale.settings", "The video upscaling settings are invalid."));
            return new ValidationResult { Issues = issues };
        }

        if (!_locator.IsAvailable)
        {
            issues.Add(ValidationIssue.Error("video.upscale.ffmpeg", _locator.Error ?? "FFmpeg is unavailable."));
            return new ValidationResult { Issues = issues };
        }

        if (!settings.EnableSuperResolution && !settings.EnableInterpolation)
            issues.Add(ValidationIssue.Error("video.upscale.none",
                "Enable video super-resolution, frame interpolation, or both."));
        if (!string.Equals(settings.ContainerFormatId, "mp4", StringComparison.OrdinalIgnoreCase))
            issues.Add(ValidationIssue.Error("video.upscale.container", "The Video Upscaler writes MP4 output."));

        var input = request.InputInfo;
        if (input is null || input.Category != MediaCategory.Video || !input.IsReadable)
        {
            issues.Add(ValidationIssue.Error("video.upscale.input", "Choose a readable video file."));
            return new ValidationResult { Issues = issues };
        }
        if (input.Width is not > 0 || input.Height is not > 0)
            issues.Add(ValidationIssue.Error("video.upscale.dimensions", "The input video dimensions could not be determined."));

        if (settings.EnableSuperResolution)
        {
            var model = _models.GetInstalled(settings.ImageModelId);
            if (model is null || !model.IsValid)
                issues.Add(ValidationIssue.Error("video.upscale.model.missing",
                    "The selected image upscaling model is not installed or failed validation."));
            else if (model.Descriptor.Task != ModelTask.ImageUpscale)
                issues.Add(ValidationIssue.Error("video.upscale.model.task",
                    "The selected model is not an image upscaling model."));
            else if (settings.ScaleFactor != model.Descriptor.ScaleFactor)
                issues.Add(ValidationIssue.Error("video.upscale.scale",
                    $"{model.Descriptor.Name} produces {model.Descriptor.ScaleFactor}× output. Select that native scale."));
        }

        if (settings.EnableInterpolation)
        {
            var model = _models.GetInstalled(settings.InterpolationModelId);
            if (model is null || !model.IsValid)
                issues.Add(ValidationIssue.Error("video.upscale.interpolation.missing",
                    "The selected frame interpolation model is not installed or failed validation."));
            else if (model.Descriptor.Task != ModelTask.FrameInterpolation)
                issues.Add(ValidationIssue.Error("video.upscale.interpolation.task",
                    "The selected model is not a frame interpolation model."));
            else if (model.Descriptor.InterpolationMidpointOnly && settings.FrameRateMultiplier != 2)
                issues.Add(ValidationIssue.Error("video.upscale.interpolation.midpoint-only",
                    $"{model.Descriptor.Name} only produces midpoint frames and supports 2x frame-rate conversion only. " +
                    "Select a 2x frame-rate multiplier, or choose a different interpolation model for 3x or 4x."));
            if (settings.FrameRateMultiplier is < 2 or > 4)
                issues.Add(ValidationIssue.Error("video.upscale.interpolation.multiplier",
                    "Frame interpolation must be 2×, 3× or 4×."));
        }

        if (input.Width is > 0 && input.Height is > 0)
        {
            var scale = settings.EnableSuperResolution ? Math.Max(1, settings.ScaleFactor) : 1;
            var width = input.Width.Value * scale;
            var height = input.Height.Value * scale;
            if (width > 15360 || height > 15360 || (long)width * height > 100_000_000)
                issues.Add(ValidationIssue.Error("video.upscale.too.large",
                    $"The output would be {width} × {height}, which exceeds the safe video limit."));
            if (settings.EnableInterpolation && (long)width * height > MaxRifeOutputPixels)
                issues.Add(ValidationIssue.Error("video.upscale.interpolation.too.large",
                    $"Frame interpolation runs untiled on the full {width} × {height} output frame " +
                    $"({(long)width * height} pixels), which exceeds the {MaxRifeOutputPixels}-pixel " +
                    "limit for safe memory use. Disable frame interpolation, or use a smaller output scale."));
        }

        if (input.AudioCodec is null)
            issues.Add(ValidationIssue.Info("video.upscale.noaudio", "The source has no audio stream."));
        if (input.SubtitleStreamCount > 0)
            issues.Add(ValidationIssue.Warning("video.upscale.subtitles",
                "Subtitle streams are not preserved and will be dropped."));
        if (input.ChapterCount > 0)
            issues.Add(ValidationIssue.Warning("video.upscale.chapters", "Chapters are not preserved."));
        if (input.RotationDegrees is not (null or 0))
            issues.Add(ValidationIssue.Warning("video.upscale.rotation",
                "Rotation metadata is applied to the output frames; the MP4 itself does not carry a rotation flag."));
        // FF-16: colorspace/HDR/alpha loss is explicit, not silent. The
        // frame models consume 8-bit RGB, so HDR ranges, >8-bit depth and
        // alpha cannot survive the pipe even though SAR and SDR color
        // tags are passed through to the encoder.
        var inputPixFmt = MediaPixFmt.GetInputPixFmt(input);
        var inputBitDepth = MediaPixFmt.GetBitDepth(inputPixFmt);
        var colorTransfer = GetInfoTag(input, "color_transfer");
        var colorPrimaries = GetInfoTag(input, "color_primaries");
        var isHdrSource = MediaPixFmt.IsHdrTransfer(colorTransfer) ||
                          (colorPrimaries?.Contains("2020", StringComparison.OrdinalIgnoreCase) == true && inputBitDepth > 8);
        if (isHdrSource)
            issues.Add(ValidationIssue.Warning("video.upscale.hdr",
                "The source is HDR; frame models process 8-bit RGB without tone mapping, so HDR brightness range will be compressed or clipped in the SDR output."));
        else if (inputBitDepth > 8)
            issues.Add(ValidationIssue.Warning("video.upscale.bitdepth",
                $"The source is {inputBitDepth}-bit ({inputPixFmt}); the frame models run on 8-bit RGB, so bit depth is reduced in the output."));
        if (input.HasAlpha)
            issues.Add(ValidationIssue.Warning("video.upscale.alpha",
                "The source has an alpha channel; it is dropped by the RGB frame pipeline used by the upscaling models."));

        var encoder = await ResolveEncoderAsync(settings, cancellationToken);
        if (encoder is null)
            issues.Add(ValidationIssue.Error("video.upscale.encoder", "No usable H.264 encoder is available."));

        return new ValidationResult { Issues = issues };
    }

    public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken = default)
    {
        if (request.Settings is not VideoUpscaleSettings settings)
            return ProcessingResult.Fail("The video upscaling settings are invalid.");
        settings.ContainerFormatId = (settings.ContainerFormatId ?? "").Trim().ToLowerInvariant();
        settings.VideoEncoderId = (settings.VideoEncoderId ?? "").Trim().ToLowerInvariant();
        settings.AudioCodecId = (settings.AudioCodecId ?? "").Trim().ToLowerInvariant();
        if (!_locator.IsAvailable || _locator.FfmpegPath is null)
            return ProcessingResult.Fail(_locator.Error ?? "FFmpeg is unavailable.");
        // FF-26: repeat container checks on the process path.
        if (!string.Equals(settings.ContainerFormatId, "mp4", StringComparison.OrdinalIgnoreCase))
            return ProcessingResult.Fail("The Video Upscaler writes MP4 output.");

        var info = request.InputInfo ?? await _probe.InspectAsync(request.InputPath, cancellationToken);
        if (info.Category != MediaCategory.Video || info.Width is not > 0 || info.Height is not > 0)
            return ProcessingResult.Fail("The input video could not be inspected.");

        var sourceWidth = info.Width.Value;
        var sourceHeight = info.Height.Value;
        var sourceFps = info.FrameRate is > 0 ? info.FrameRate.Value : 30;
        var duration = info.DurationSeconds ?? 0;
        var multiplier = settings.EnableInterpolation ? Math.Clamp(settings.FrameRateMultiplier, 2, 4) : 1;
        // FF-16: no average-fps CFR. Per-frame PTS are captured from a
        // concurrent ffprobe pass and carried into the encoder through a
        // Matroska (VFW) pipe (see EbmlFrameWriter); sourceFps remains
        // only as an extrapolation fallback if a PTS value is missing.

        var imageModel = settings.EnableSuperResolution ? _models.GetInstalled(settings.ImageModelId) : null;
        if (settings.EnableSuperResolution && imageModel is null)
            return ProcessingResult.Fail("The selected image upscaling model is not installed.");
        var scale = settings.EnableSuperResolution ? imageModel!.Descriptor.ScaleFactor : 1;
        var outputWidth = MakeEven(sourceWidth * scale);
        var outputHeight = MakeEven(sourceHeight * scale);
        if ((long)outputWidth * outputHeight > 100_000_000)
            return ProcessingResult.Fail("The output frame is too large for safe processing.");

        var interpolationPath = settings.EnableInterpolation
            ? await _models.ResolveModelPathAsync(settings.InterpolationModelId, cancellationToken)
            : null;
        if (settings.EnableInterpolation && interpolationPath is null)
            return ProcessingResult.Fail("The selected frame interpolation model is not installed.");

        var encoder = await ResolveEncoderAsync(settings, cancellationToken);
        if (encoder is null)
            return ProcessingResult.Fail("No usable H.264 encoder is available.");
        // FF-26: MP4 writability repeated on the process path.
        var writeCapabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        if (!writeCapabilities.Capability.Formats.Any(f =>
                f.Category == MediaCategory.Video && f.CanWrite &&
                string.Equals(f.Id, "mp4", StringComparison.OrdinalIgnoreCase)))
            return ProcessingResult.Fail("The MP4 muxer is not available in this FFmpeg build.");

        var audioCopy = info.AudioCodec is "aac" or "mp3" or "ac3" or "eac3" or "alac";
        var warnings = new List<string>();
        if (info.AudioCodec is not null && !audioCopy &&
            !string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"The source audio is {info.AudioCodec}; it was re-encoded to AAC for MP4 compatibility.");
        if (info.SubtitleStreamCount > 0)
            warnings.Add("Subtitle streams were not preserved.");
        if (info.ChapterCount > 0)
            warnings.Add("Chapters were not preserved.");
        if (info.RotationDegrees is not (null or 0))
            warnings.Add("Rotation metadata was applied to the output frames; the MP4 itself has no rotation flag.");
        // FF-16: HDR / bit-depth / alpha / colorspace handling is explicit.
        var inputPixFmt = MediaPixFmt.GetInputPixFmt(info);
        var inputBitDepth = MediaPixFmt.GetBitDepth(inputPixFmt);
        var colorTransfer = GetInfoTag(info, "color_transfer");
        var colorPrimaries = GetInfoTag(info, "color_primaries");
        var isHdrSource = MediaPixFmt.IsHdrTransfer(colorTransfer) ||
                          (colorPrimaries?.Contains("2020", StringComparison.OrdinalIgnoreCase) == true && inputBitDepth > 8);
        if (isHdrSource)
            warnings.Add("The source is HDR; frame models process 8-bit RGB without tone mapping, so HDR brightness range will be compressed or clipped in the SDR output, and HDR color tags are not copied to the output.");
        else if (inputBitDepth > 8)
            warnings.Add($"The source is {inputBitDepth}-bit ({inputPixFmt}); the frame models run on 8-bit RGB, so bit depth is reduced to 8-bit precision in the processed frames.");
        if (info.HasAlpha)
            warnings.Add("The source has an alpha channel; it is dropped by the RGB frame pipeline used by the upscaling models.");
        var chosenPixFmt = MediaPixFmt.ChooseOutputPixFmt(encoder.Id, info, out var pixFmtWarning);
        if (pixFmtWarning is not null)
            warnings.Add(pixFmtWarning);
        else if (inputBitDepth > 8)
            warnings.Add($"Output pixel format is {chosenPixFmt} to match the {inputBitDepth}-bit source (processed frames are 8-bit RGB widened to that format).");

        var stopwatch = Stopwatch.StartNew();
        using var decoder = StartDecoder(request.InputPath, sourceWidth, sourceHeight);
        using var encoderProcess = StartEncoder(request.InputPath, request.TempOutputPath, outputWidth, outputHeight,
            encoder, settings, info, audioCopy);
        var ptsCollector = new PtsCollector();
        Process? ptsProbeProcess = null;

        var decoderErrors = new BoundedText();
        var encoderErrors = new BoundedText();
        decoder.ErrorDataReceived += (_, e) => decoderErrors.Add(e.Data);
        encoderProcess.ErrorDataReceived += (_, e) => encoderErrors.Add(e.Data);
        decoder.BeginErrorReadLine();
        encoderProcess.BeginErrorReadLine();

        var sourceFrameBytes = checked(sourceWidth * sourceHeight * 3);
        var bufferA = new byte[sourceFrameBytes];
        var bufferB = new byte[sourceFrameBytes];
        var currentBuffer = bufferA;
        byte[]? previous = null;
        double? previousPts = null;
        var ebmlWriter = new EbmlFrameWriter(outputWidth, outputHeight);
        var lastProgressReportTick = 0L;
        long inputFrames = 0;
        long outputFrames = 0;
        var totalFrames = duration > 0 ? (long)Math.Round(duration * sourceFps) : 0;
        var sceneCuts = 0;
        ExecutionProviderKind? actualProvider = null;

        // B6: inactivity watchdog. A token linked to the caller's token
        // cancels in-flight reads/writes/inference when no frame progress
        // completes within StallTimeout; user cancellation flows through
        // the same token and is distinguished by checking the caller's.
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var watchdogCts = new CancellationTokenSource();
        var frameProgress = new FrameProgressState { LastProgressTick = Environment.TickCount64 };
        Task? watchdog = null;

        try
        {
            watchdog = Task.Run(async () =>
            {
                try
                {
                    while (!watchdogCts.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), watchdogCts.Token);
                        if (Environment.TickCount64 - Volatile.Read(ref frameProgress.LastProgressTick) >
                            StallTimeout.TotalMilliseconds)
                        {
                            try { stallCts.Cancel(); } catch (ObjectDisposedException) { }
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            });
            var frameToken = stallCts.Token;
            // FF-16: concurrent ffprobe pass supplies per-frame PTS in
            // presentation order; the EBML writer carries them (and any
            // interpolated timestamps) into the encoder pipe.
            ptsProbeProcess = StartPtsProbe(request.InputPath, ptsCollector);
            await ebmlWriter.WriteHeaderAsync(encoderProcess.StandardInput.BaseStream, frameToken);
            while (await ReadFrameAsync(decoder.StandardOutput.BaseStream, currentBuffer, frameToken))
            {
                frameToken.ThrowIfCancellationRequested();
                Volatile.Write(ref frameProgress.LastProgressTick, Environment.TickCount64);
                inputFrames++;
                var currentPts = await ptsCollector.GetAsync((int)(inputFrames - 1), sourceFps, frameToken);
                byte[] processed;
                if (settings.EnableSuperResolution)
                {
                    var upscaled = await _frameUpscaler.UpscaleFrameAsync(currentBuffer, sourceWidth, sourceHeight,
                        settings.ImageModelId, settings.ExecutionProvider, settings.TileSize, settings.TileOverlap,
                        frameToken);
                    processed = upscaled.Rgb24;
                    actualProvider ??= upscaled.Provider;
                    if (upscaled.Warning is not null && !warnings.Contains(upscaled.Warning))
                        warnings.Add(upscaled.Warning);
                    if (upscaled.Width != outputWidth || upscaled.Height != outputHeight)
                        processed = ResizeRgbBilinear(processed, upscaled.Width, upscaled.Height,
                            outputWidth, outputHeight);
                }
                else if (sourceWidth == outputWidth && sourceHeight == outputHeight)
                {
                    processed = currentBuffer;
                }
                else
                {
                    processed = ResizeRgbBilinear(currentBuffer, sourceWidth, sourceHeight, outputWidth, outputHeight);
                }

                var previousSource = processed;
                var isCut = previous is not null &&
                            (settings.EnableInterpolation || settings.EnableTemporalStability) &&
                            IsSceneCut(previous, processed, outputWidth, outputHeight);
                if (settings.EnableTemporalStability && previous is not null && !isCut)
                {
                    processed = StabilizeTemporal(previous, processed, outputWidth, outputHeight,
                        settings.TemporalStabilityStrength);
                }

                if (previous is not null && settings.EnableInterpolation)
                {
                    if (isCut)
                    {
                        sceneCuts++;
                        for (var i = 1; i < multiplier; i++)
                        {
                            await ebmlWriter.WriteFrameAsync(encoderProcess.StandardInput.BaseStream, processed,
                                InterpolatePts(previousPts, currentPts, i, multiplier), frameToken);
                            outputFrames++;
                        }
                    }
                    else
                    {
                        for (var i = 1; i < multiplier; i++)
                        {
                            var interpolated = await _interpolator.InterpolateFrameAsync(interpolationPath!,
                                previous, processed, outputWidth, outputHeight, i / (double)multiplier,
                                settings.ExecutionProvider, frameToken);
                            if (interpolated.Warning is not null && !warnings.Contains(interpolated.Warning))
                                warnings.Add(interpolated.Warning);
                            actualProvider ??= interpolated.Provider;
                            await ebmlWriter.WriteFrameAsync(encoderProcess.StandardInput.BaseStream, interpolated.Rgb24,
                                InterpolatePts(previousPts, currentPts, i, multiplier), frameToken);
                            outputFrames++;
                        }
                    }
                }

                await ebmlWriter.WriteFrameAsync(encoderProcess.StandardInput.BaseStream, processed, currentPts, frameToken);
                outputFrames++;
                previous = previousSource;
                previousPts = currentPts;
                currentBuffer = ReferenceEquals(currentBuffer, bufferA) ? bufferB : bufferA;
                Volatile.Write(ref frameProgress.LastProgressTick, Environment.TickCount64);

                // FF-22: throttle per-frame reports (was every frame through a
                // possibly UI-marshaling IProgress<>).
                var progressTick = Environment.TickCount64;
                if (inputFrames == 1 || progressTick - lastProgressReportTick >= 250)
                {
                    lastProgressReportTick = progressTick;
                    var fraction = totalFrames > 0 ? Math.Clamp(inputFrames / (double)totalFrames, 0, 1) : -1;
                    var elapsed = stopwatch.Elapsed.TotalSeconds;
                    var eta = totalFrames > inputFrames && inputFrames > 0
                        ? elapsed / inputFrames * (totalFrames - inputFrames)
                        : (double?)null;
                    progress.Report(new ProcessingProgress
                    {
                        Fraction = fraction < 0 ? -1 : 0.03 + fraction * 0.92,
                        Message = $"Video upscale · frame {inputFrames}" + (totalFrames > 0 ? $" of {totalFrames}" : "") +
                                  (settings.EnableInterpolation ? $" · {multiplier}× interpolation" : ""),
                        EtaSeconds = eta,
                        CurrentFrame = (int)Math.Min(int.MaxValue, inputFrames),
                        TotalFrames = totalFrames > 0 ? (int)Math.Min(int.MaxValue, totalFrames) : null
                    });
                }
            }

            encoderProcess.StandardInput.BaseStream.Close();
            await encoderProcess.WaitForExitAsync(frameToken);
            await decoder.WaitForExitAsync(frameToken);
            stopwatch.Stop();

            if (decoder.ExitCode != 0)
                return ProcessingResult.Fail("FFmpeg could not decode the input video.",
                    decoderErrors.ToString());
            if (encoderProcess.ExitCode != 0)
                return ProcessingResult.Fail("FFmpeg could not encode the processed video. " +
                                             encoderErrors.ToString(),
                    encoderErrors.ToString());
            if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
                return ProcessingResult.Fail("The encoder produced no output file.");

            if (sceneCuts > 0)
                warnings.Add($"{sceneCuts} scene cut{(sceneCuts == 1 ? "" : "s")} were detected; frames were duplicated across the cut instead of interpolated.");
            if (settings.EnableTemporalStability)
                warnings.Add("Optional temporal stability was applied with motion-adaptive blending; moving edges retain the current frame.");
            // FF-16: call out VFR sources whose irregular timing was kept.
            var capturedPts = ptsCollector.Snapshot();
            if (capturedPts.Count > 2)
            {
                var deltas = new List<double>();
                for (var i = 1; i < capturedPts.Count; i++) deltas.Add(capturedPts[i] - capturedPts[i - 1]);
                if (deltas.Count > 0 && deltas.Max() - deltas.Min() > 0.002)
                    warnings.Add("The source uses variable frame rate; per-frame timestamps were preserved instead of converting to a constant frame rate.");
            }

            var verification = await VerifyOutputAsync(request, request.TempOutputPath, cancellationToken);
            if (!verification.IsValid)
                return ProcessingResult.Fail(verification.Summary, verification.Details);

            var bytes = new FileInfo(request.TempOutputPath).Length;
            progress.Report(ProcessingProgress.Percent(1, "Done"));
            return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo, bytes, stopwatch.Elapsed,
                    verification, warnings)
                with
                {
                    RequestedProvider = settings.ExecutionProvider.ToString(),
                    ActualProvider = actualProvider is null
                        ? "CPU (FFmpeg pipeline only)"
                        : (actualProvider == ExecutionProviderKind.DirectML ? "DirectML (GPU)" : "CPU"),
                    FallbackReason = settings.ExecutionProvider == ExecutionProviderKind.DirectML &&
                                     actualProvider != ExecutionProviderKind.DirectML
                        ? "DirectML was requested but the frame pipeline ran on the CPU."
                        : null,
                    ModelId = string.Join(" + ", new[]
                    {
                        settings.EnableSuperResolution ? settings.ImageModelId : null,
                        settings.EnableInterpolation ? settings.InterpolationModelId : null
                    }.Where(id => !string.IsNullOrWhiteSpace(id))),
                    RuntimeVersion = "FFmpeg + ONNX Runtime"
                };
        }
        catch (OperationCanceledException) when (stallCts.IsCancellationRequested &&
                                                  !cancellationToken.IsCancellationRequested)
        {
            DeletePartialOutput(request.TempOutputPath);
            // B6: watchdog fired (not user cancellation): no frame progress
            // completed within StallTimeout.
            return ProcessingResult.Fail(
                $"Video upscaling timed out: no frame progress for {StallTimeout.TotalMinutes:0} minutes. " +
                "The FFmpeg decoder or encoder appears stalled.",
                $"Decoder:\n{decoderErrors}\nEncoder:\n{encoderErrors}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Video upscaling failed for {Input}", request.InputPath);
            DeletePartialOutput(request.TempOutputPath);
            return ProcessingResult.Fail("Video upscaling failed: " + ex.Message, ex.ToString());
        }
        finally
        {
            // B6/FF-23: stop the watchdog, await its completion (it may
            // still touch stallCts), then kill every pipe process on
            // every exit path. Kill is a no-op for exited processes.
            try { watchdogCts.Cancel(); } catch (ObjectDisposedException) { }
            if (watchdog is not null)
            {
                try { await watchdog; } catch { }
            }
            if (ptsProbeProcess is not null) Kill(ptsProbeProcess);
            Kill(decoder);
            Kill(encoderProcess);
        }
    }

    public async Task<VerificationResult> VerifyOutputAsync(ProcessingRequest request, string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (request.Settings is not VideoUpscaleSettings settings)
            return VerificationResult.Fail("The video upscaling settings are invalid.");
        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length < 1024)
            return VerificationResult.Fail("The output video is empty.");
        var actual = await _probe.InspectAsync(outputPath, cancellationToken);
        if (!actual.IsReadable || actual.Category != MediaCategory.Video)
            return VerificationResult.Fail(actual.Error ?? "The output video could not be reopened.");

        var input = request.InputInfo;
        var sourceWidth = input?.Width ?? 0;
        var sourceHeight = input?.Height ?? 0;
        var sourceFps = input?.FrameRate is > 0 ? input.FrameRate.Value : 30;
        var multiplier = settings.EnableInterpolation ? Math.Clamp(settings.FrameRateMultiplier, 2, 4) : 1;
        var expectedFps = sourceFps * multiplier;
        var expectedWidth = sourceWidth > 0 ? MakeEven(sourceWidth * (settings.EnableSuperResolution ? settings.ScaleFactor : 1)) : 0;
        var expectedHeight = sourceHeight > 0 ? MakeEven(sourceHeight * (settings.EnableSuperResolution ? settings.ScaleFactor : 1)) : 0;

        if (expectedWidth > 0 && (actual.Width != expectedWidth || actual.Height != expectedHeight))
            return VerificationResult.Fail(
                $"The output is {actual.Width} × {actual.Height}, expected {expectedWidth} × {expectedHeight}.");
        if (actual.FrameRate is > 0 && Math.Abs(actual.FrameRate.Value - expectedFps) > Math.Max(0.5, expectedFps * 0.02))
            return VerificationResult.Fail(
                $"The output is {actual.FrameRate:0.###} fps, expected {expectedFps:0.###} fps.");
        if (input?.DurationSeconds is > 0 && actual.DurationSeconds is > 0 &&
            Math.Abs(actual.DurationSeconds.Value - input.DurationSeconds.Value) > Math.Max(0.6, input.DurationSeconds.Value * 0.03))
            return VerificationResult.Fail(
                $"The output duration is {actual.DurationSeconds:0.00}s, expected about {input.DurationSeconds:0.00}s.");
        if (input?.AudioCodec is not null && !string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase) && actual.AudioCodec is null)
            return VerificationResult.Fail("The source had audio, but the output has no audio stream.");
        if (input?.AudioCodec is null && actual.AudioCodec is not null)
            return VerificationResult.Fail("The output contains an unexpected audio stream.");

        var summary =
            $"{actual.Width} × {actual.Height} · {actual.FrameRate:0.###} fps · {actual.DurationSeconds:0.00}s" +
            (actual.AudioCodec is null ? " · silent" : $" · {actual.AudioCodec}");
        return VerificationResult.Ok(actual, summary);
    }

    public async Task<string?> CreateThumbnailAsync(string inputPath, string outputPath, int maxSize,
        CancellationToken cancellationToken = default)
    {
        if (!_locator.IsAvailable || _locator.FfmpegPath is null) return null;
        maxSize = Math.Clamp(maxSize, 16, 4096);
        ProcessResult result;
        try
        {
            result = await _runner.RunAsync(new ProcessRequest
            {
                FileName = _locator.FfmpegPath,
                Arguments =
                [
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                    "-ss", "1", "-i", inputPath,
                    "-frames:v", "1", "-vf", $"scale={maxSize}:-2:flags=lanczos",
                    outputPath
                ],
                Timeout = TimeSpan.FromMinutes(2),
                MaxCapturedLines = 80
            }, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            return null;
        }
        // FF-25: an existing but empty file is a failed thumbnail, not one.
        if (result.Succeeded && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            return outputPath;
        try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
        return null;
    }

    private Process StartDecoder(string inputPath, int width, int height)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _locator.FfmpegPath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false
        };
        // Bound FFmpeg-side queueing: inference is far slower than
        // decoding, so deep packet queues would only hold whole
        // (uncompressed) frames in memory. -max_muxing_queue_size is an
        // output option (before pipe:1); small values keep read-ahead
        // to a handful of frames and the pipe itself back-pressures.
        // (-thread_queue_size was removed: FFmpeg 9.1 rejects it as an
        // input option for these demuxers.)
        foreach (var argument in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-nostdin",
                     "-i", inputPath,
                     "-map", "0:v:0", "-an", "-sn", "-dn",
                     "-max_muxing_queue_size", "8",
                     "-f", "rawvideo", "-pix_fmt", "rgb24", "-fps_mode", "passthrough", "pipe:1"
                 })
            startInfo.ArgumentList.Add(argument);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Start();
        return process;
    }

    // FF-16: the encoder reads Matroska (VFW raw BGR24) from pipe:0 so
    // per-frame timestamps written by EbmlFrameWriter are preserved
    // exactly (the bundled ffmpeg has no setpts/sendcmd/showinfo filters
    // and the rawvideo/image2pipe demuxers accept no timestamp input).
    private Process StartEncoder(string inputPath, string outputPath, int width, int height,
        EncoderCapability encoder, VideoUpscaleSettings settings, MediaInfo input, bool audioCopy)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _locator.FfmpegPath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false
        };
        void Add(params string[] values)
        {
            foreach (var value in values) startInfo.ArgumentList.Add(value);
        }

        Add("-hide_banner", "-loglevel", "error", "-nostdin", "-y");
        // No -thread_queue_size (FFmpeg 9.1 rejects it for these inputs;
        // see StartDecoder) and no -threads (acceptance/effect differs
        // across software and hardware encoders; the one-video-job cap
        // already bounds encoder process count). The pipe input is
        // back-pressured by EbmlFrameWriter; the second input (source
        // file) is read ahead only for its audio.
        Add("-i", "pipe:0");
        Add("-i", inputPath);
        // FF-15: AudioCodecId=None must drop audio entirely.
        var dropAudio = string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase);
        Add("-map", "0:v:0");
        if (!dropAudio) Add("-map", "1:a:0?");
        Add("-c:v", encoder.Id);
        Add("-b:v", $"{Math.Clamp(settings.VideoBitrateKbps, 100, 200_000)}k");
        if (encoder.Id == "libopenh264") Add("-rc_mode", "bitrate");
        // FF-16: preserve SAR and SDR colorspace tags from the source;
        // HDR sources keep the explicit SDR warning instead of copying
        // HDR tags onto SDR-converted frames.
        var sourceSar = GetInfoTag(input, "sample_aspect_ratio");
        if (sourceSar is not null && sourceSar is not ("1:1" or "0:1"))
            Add("-vf", $"setsar={sourceSar}");
        var outputPixFmt = MediaPixFmt.ChooseOutputPixFmt(encoder.Id, input, out _);
        Add("-pix_fmt", outputPixFmt);
        var colorTransfer = GetInfoTag(input, "color_transfer");
        var colorPrimaries = GetInfoTag(input, "color_primaries");
        var sourceBitDepth = MediaPixFmt.GetBitDepth(MediaPixFmt.GetInputPixFmt(input));
        var isHdrSource = MediaPixFmt.IsHdrTransfer(colorTransfer) ||
                          (colorPrimaries?.Contains("2020", StringComparison.OrdinalIgnoreCase) == true && sourceBitDepth > 8);
        if (!isHdrSource)
        {
            if (colorPrimaries is not null) Add("-color_primaries", colorPrimaries);
            if (colorTransfer is not null) Add("-color_trc", colorTransfer);
            if (GetInfoTag(input, "color_space") is { } colorSpaceTag) Add("-colorspace", colorSpaceTag);
            if (GetInfoTag(input, "color_range") is { } colorRangeTag) Add("-color_range", colorRangeTag);
        }
        if (audioCopy) Add("-c:a", "copy");
        else if (!dropAudio && input.AudioCodec is not null) Add("-c:a", "aac", "-b:a", $"{Math.Clamp(settings.AudioBitrateKbps, 8, 1536)}k");
        Add("-max_muxing_queue_size", "32", "-shortest", "-movflags", "+faststart", outputPath);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Start();
        return process;
    }

    // FF-16: concurrent ffprobe pass streaming per-frame presentation
    // timestamps (presentation order) while the decoder streams frames.
    private Process StartPtsProbe(string inputPath, PtsCollector collector)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _locator.FfprobePath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-select_streams", "v:0",
                     "-show_entries", "frame=pts_time,best_effort_timestamp_time",
                     "-of", "csv=p=0", "-i", inputPath
                 })
            startInfo.ArgumentList.Add(argument);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && TryParsePtsLine(e.Data, out var pts))
                collector.Add(pts);
        };
        process.ErrorDataReceived += (_, _) => { };
        process.Exited += (_, _) => collector.Complete();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static bool TryParsePtsLine(string line, out double pts)
    {
        foreach (var token in line.Split(',', StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(token, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) &&
                double.IsFinite(value))
            {
                pts = value;
                return true;
            }
        }
        pts = 0;
        return false;
    }

    private static string? GetInfoTag(MediaInfo info, string key) =>
        info.Tags is not null && info.Tags.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) &&
        !string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase)
            ? value
            : null;

    private async Task<EncoderCapability?> ResolveEncoderAsync(VideoUpscaleSettings settings,
        CancellationToken cancellationToken)
    {
        if (!_locator.IsAvailable) return null;
        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        if (!capabilities.Capability.IsAvailable) return null;
        var codec = capabilities.Capability.VideoCodecs.FirstOrDefault(c =>
            string.Equals(c.Id, "h264", StringComparison.OrdinalIgnoreCase));
        if (codec is null) return null;
        var encoders = codec.Encoders.Where(e => e.IsAvailable).OrderBy(e => e.Priority).ToList();
        if (!string.IsNullOrWhiteSpace(settings.VideoEncoderId))
        {
            var requested = encoders.FirstOrDefault(e =>
                string.Equals(e.Id, settings.VideoEncoderId, StringComparison.OrdinalIgnoreCase));
            if (requested is not null) return requested;
        }
        if (!string.IsNullOrWhiteSpace(settings.VideoEncoderId))
            _logger.LogWarning("Requested video encoder {Requested} is unavailable; falling back by encoder priority", settings.VideoEncoderId);
        // FF-05: catalog Priority decides (encoders is already sorted by
        // Priority ascending): best software encoder first, then best
        // overall. libopenh264 no longer jumps ahead of higher-priority
        // (including hardware) encoders.
        return encoders.FirstOrDefault(e => !e.IsHardware)
               ?? encoders.FirstOrDefault();
    }

    private static async Task<bool> ReadFrameAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken);
            if (read == 0) return offset == 0 ? false : throw new EndOfStreamException("The decoder ended in the middle of a frame.");
            offset += read;
        }
        return true;
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] frame, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(frame.AsMemory(0, frame.Length), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Motion-adaptive temporal stabilization. Only pixels whose local luma
    /// difference is small are blended; moving edges remain the current frame.
    /// Scene cuts are handled by the caller and reset the blend.
    /// </summary>
    private static byte[] StabilizeTemporal(byte[] previous, byte[] current, int width, int height, int strength)
    {
        if (previous.Length != current.Length || width <= 0 || height <= 0) return current;
        var amount = Math.Clamp(strength, 0, 100) / 100.0 * 0.55;
        if (amount <= 0) return current;
        var output = new byte[current.Length];
        const double threshold = 20.0;
        for (var i = 0; i < current.Length; i += 3)
        {
            var lumaPrevious = (previous[i] * 299 + previous[i + 1] * 587 + previous[i + 2] * 114) / 1000.0;
            var lumaCurrent = (current[i] * 299 + current[i + 1] * 587 + current[i + 2] * 114) / 1000.0;
            var difference = Math.Abs(lumaPrevious - lumaCurrent);
            if (difference >= threshold)
            {
                output[i] = current[i];
                output[i + 1] = current[i + 1];
                output[i + 2] = current[i + 2];
                continue;
            }

            var blend = amount * (1.0 - difference / threshold);
            output[i] = (byte)Math.Clamp((int)Math.Round(current[i] * (1 - blend) + previous[i] * blend), 0, 255);
            output[i + 1] = (byte)Math.Clamp((int)Math.Round(current[i + 1] * (1 - blend) + previous[i + 1] * blend), 0, 255);
            output[i + 2] = (byte)Math.Clamp((int)Math.Round(current[i + 2] * (1 - blend) + previous[i + 2] * blend), 0, 255);
        }
        return output;
    }

    private static bool IsSceneCut(byte[] first, byte[] second, int width, int height)
    {
        if (first.Length != second.Length || width <= 0 || height <= 0) return false;
        long difference = 0;
        var samples = 0;
        var stepY = Math.Max(1, height / 36);
        var stepX = Math.Max(1, width / 36);
        for (var y = 0; y < height; y += stepY)
        {
            for (var x = 0; x < width; x += stepX)
            {
                var index = (y * width + x) * 3;
                var lumaFirst = (first[index] * 299 + first[index + 1] * 587 + first[index + 2] * 114) / 1000;
                var lumaSecond = (second[index] * 299 + second[index + 1] * 587 + second[index + 2] * 114) / 1000;
                difference += Math.Abs(lumaFirst - lumaSecond);
                samples++;
            }
        }
        return samples > 0 && difference / (double)samples > 42;
    }

    private static byte[] ResizeRgbBilinear(byte[] source, int sourceWidth, int sourceHeight, int width, int height)
    {
        var target = new byte[width * height * 3];
        var scaleX = sourceWidth / (double)width;
        var scaleY = sourceHeight / (double)height;
        for (var y = 0; y < height; y++)
        {
            var sy = Math.Clamp((y + 0.5) * scaleY - 0.5, 0, sourceHeight - 1);
            var y0 = (int)Math.Floor(sy);
            var y1 = Math.Min(sourceHeight - 1, y0 + 1);
            var fy = sy - y0;
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Clamp((x + 0.5) * scaleX - 0.5, 0, sourceWidth - 1);
                var x0 = (int)Math.Floor(sx);
                var x1 = Math.Min(sourceWidth - 1, x0 + 1);
                var fx = sx - x0;
                for (var channel = 0; channel < 3; channel++)
                {
                    var top = source[(y0 * sourceWidth + x0) * 3 + channel] * (1 - fx) +
                              source[(y0 * sourceWidth + x1) * 3 + channel] * fx;
                    var bottom = source[(y1 * sourceWidth + x0) * 3 + channel] * (1 - fx) +
                                 source[(y1 * sourceWidth + x1) * 3 + channel] * fx;
                    target[(y * width + x) * 3 + channel] =
                        (byte)Math.Clamp(top * (1 - fy) + bottom * fy, 0, 255);
                }
            }
        }
        return target;
    }

    private static double InterpolatePts(double? previousPts, double currentPts, int step, int multiplier)
    {
        if (previousPts is null || multiplier <= 1) return currentPts;
        return previousPts.Value + (currentPts - previousPts.Value) * (step / (double)multiplier);
    }

    private static void DeletePartialOutput(string? path)
    {
        try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static int MakeEven(int value) => Math.Max(2, value % 2 == 0 ? value : value - 1);

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process may already have exited.
        }
    }

    /// <summary>Collects per-frame PTS values arriving from the concurrent
    /// ffprobe pass, in presentation order, with extrapolation fallback
    /// once the probe has finished (or produced nothing).</summary>
    private sealed class PtsCollector
    {
        private readonly List<double> _values = [];
        private volatile bool _done;

        public void Add(double pts)
        {
            lock (_values) _values.Add(pts);
        }

        public void Complete() => _done = true;

        public List<double> Snapshot()
        {
            lock (_values) return [.. _values];
        }

        public async Task<double> GetAsync(int index, double fallbackFps, CancellationToken cancellationToken)
        {
            var fallbackDelta = fallbackFps > 0 ? 1.0 / fallbackFps : 1.0 / 30;
            while (true)
            {
                lock (_values)
                {
                    if (_values.Count > index) return _values[index];
                    if (_done)
                    {
                        if (_values.Count == 0) return index * fallbackDelta;
                        var last = _values[^1];
                        return last + EstimateDeltaLocked(fallbackDelta) * (index - _values.Count + 1);
                    }
                }
                await Task.Delay(20, cancellationToken);
            }
        }

        private double EstimateDeltaLocked(double fallbackDelta)
        {
            if (_values.Count < 2) return fallbackDelta;
            var deltas = new List<double>();
            for (var i = Math.Max(1, _values.Count - 16); i < _values.Count; i++)
                deltas.Add(_values[i] - _values[i - 1]);
            deltas.Sort();
            var median = deltas[deltas.Count / 2];
            return median > 0 ? median : fallbackDelta;
        }
    }

    /// <summary>Minimal streaming Matroska (VFW/BGR24) muxer written to the
    /// encoder pipe so every processed frame carries its exact PTS
    /// (microsecond TimestampScale, one cluster per frame, unknown-size
    /// segment). Verified against the bundled ffmpeg demuxer: frames are
    /// delivered top-first with the BITMAPINFOHEADER biHeight negative.</summary>
    private sealed class EbmlFrameWriter
    {
        private static readonly byte[] EbmlId = { 0x1A, 0x45, 0xDF, 0xA3 };
        private static readonly byte[] SegmentId = { 0x18, 0x53, 0x80, 0x67 };
        private static readonly byte[] InfoId = { 0x15, 0x49, 0xA9, 0x66 };
        private static readonly byte[] TracksId = { 0x16, 0x54, 0xAE, 0x6B };
        private static readonly byte[] TrackEntryId = { 0xAE };
        private static readonly byte[] VideoId = { 0xE0 };
        private static readonly byte[] ClusterId = { 0x1F, 0x43, 0xB6, 0x75 };
        private static readonly byte[] TimestampId = { 0xE7 };
        private static readonly byte[] SimpleBlockId = { 0xA3 };

        private readonly int _width;
        private readonly int _height;
        private readonly byte[] _bgr;
        private long _lastTimestampUs = -1;

        public EbmlFrameWriter(int width, int height)
        {
            _width = width;
            _height = height;
            _bgr = new byte[checked(width * height * 3)];
        }

        public async Task WriteHeaderAsync(Stream stream, CancellationToken cancellationToken)
        {
            var header = BuildHeader();
            await stream.WriteAsync(header, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        public async Task WriteFrameAsync(Stream stream, byte[] rgb24, double ptsSeconds, CancellationToken cancellationToken)
        {
            // Model frames are RGB24 top-first; VFW payloads here are
            // BGR24 top-first (negative BITMAPINFOHEADER height).
            for (var i = 0; i < _bgr.Length; i += 3)
            {
                _bgr[i] = rgb24[i + 2];
                _bgr[i + 1] = rgb24[i + 1];
                _bgr[i + 2] = rgb24[i];
            }
            var ptsUs = Math.Max(0L, (long)Math.Round(ptsSeconds * 1_000_000));
            if (ptsUs < _lastTimestampUs) ptsUs = _lastTimestampUs;
            _lastTimestampUs = ptsUs;

            var blockPayloadLength = 4 + _bgr.Length;
            var timestampElementLength = 1 + 8 + UIntByteCount((ulong)ptsUs);
            var simpleBlockElementLength = 1 + 8 + blockPayloadLength;
            var clusterPayloadLength = timestampElementLength + simpleBlockElementLength;
            using var header = new MemoryStream(64);
            header.Write(ClusterId);
            WriteSize(header, (ulong)clusterPayloadLength);
            header.Write(TimestampId);
            WriteSize(header, (ulong)UIntByteCount((ulong)ptsUs));
            WriteUIntBytes(header, (ulong)ptsUs);
            header.Write(SimpleBlockId);
            WriteSize(header, (ulong)blockPayloadLength);
            header.WriteByte(0x81); // track 1, EBML vint
            header.WriteByte(0); // int16 timestamp offset 0 (cluster carries PTS)
            header.WriteByte(0);
            header.WriteByte(0x80); // keyframe, no lacing
            await stream.WriteAsync(header.ToArray(), cancellationToken);
            await stream.WriteAsync(_bgr, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        private byte[] BuildHeader()
        {
            using var stream = new MemoryStream(512);
            // EBML header
            using (var payload = new MemoryStream())
            {
                WriteUIntElement(payload, new byte[] { 0x42, 0x86 }, 1);
                WriteUIntElement(payload, new byte[] { 0x42, 0xF7 }, 1);
                WriteUIntElement(payload, new byte[] { 0x42, 0xF2 }, 4);
                WriteUIntElement(payload, new byte[] { 0x42, 0xF3 }, 8);
                WriteStringElement(payload, new byte[] { 0x42, 0x82 }, "matroska");
                WriteUIntElement(payload, new byte[] { 0x42, 0x87 }, 4);
                WriteUIntElement(payload, new byte[] { 0x42, 0xF5 }, 2);
                WriteElement(stream, EbmlId, payload.ToArray());
            }
            // Segment (unknown size, streamed)
            stream.Write(SegmentId);
            for (var i = 0; i < 8; i++) stream.WriteByte(i == 0 ? (byte)0x01 : (byte)0xFF);
            // Info: TimestampScale = 1000 (units are microseconds)
            using (var payload = new MemoryStream())
            {
                WriteUIntElement(payload, new byte[] { 0x2A, 0xD7, 0xB1 }, 1000);
                WriteStringElement(payload, new byte[] { 0x4D, 0x80 }, "PixelForge");
                WriteStringElement(payload, new byte[] { 0x57, 0x41 }, "PixelForge");
                WriteElement(stream, InfoId, payload.ToArray());
            }
            // Tracks: one VFW raw-video track
            using (var video = new MemoryStream())
            {
                WriteUIntElement(video, new byte[] { 0xB0 }, (ulong)_width);
                WriteUIntElement(video, new byte[] { 0xBA }, (ulong)_height);
                using var track = new MemoryStream();
                WriteUIntElement(track, new byte[] { 0xD7 }, 1);
                WriteUIntElement(track, new byte[] { 0x73, 0xC5 }, 1);
                WriteUIntElement(track, new byte[] { 0x83 }, 1);
                WriteUIntElement(track, new byte[] { 0x9C }, 0);
                WriteStringElement(track, new byte[] { 0x86 }, "V_MS/VFW/FOURCC");
                WriteElement(track, new byte[] { 0x63, 0xA2 }, BuildBitmapInfoHeader());
                WriteElement(track, VideoId, video.ToArray());
                using var tracks = new MemoryStream();
                WriteElement(tracks, TrackEntryId, track.ToArray());
                WriteElement(stream, TracksId, tracks.ToArray());
            }
            return stream.ToArray();
        }

        private byte[] BuildBitmapInfoHeader()
        {
            var header = new byte[40];
            PutU32LE(header, 0, 40);
            PutI32LE(header, 4, _width);
            PutI32LE(header, 8, -_height);
            PutU16LE(header, 12, 1);
            PutU16LE(header, 14, 24);
            PutU32LE(header, 16, 0);
            PutU32LE(header, 20, (uint)(_width * _height * 3));
            return header;
        }

        private static void PutU16LE(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }

        private static void PutU32LE(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private static void PutI32LE(byte[] buffer, int offset, int value) =>
            PutU32LE(buffer, offset, unchecked((uint)value));

        private static int UIntByteCount(ulong value)
        {
            var count = 1;
            while (value > 0xFF) { value >>= 8; count++; }
            return count;
        }

        private static void WriteUIntBytes(Stream stream, ulong value)
        {
            var count = UIntByteCount(value);
            for (var i = count - 1; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i)));
        }

        // 8-byte EBML variable-size integer (marker bit + 56 value bits).
        private static void WriteSize(Stream stream, ulong size)
        {
            stream.WriteByte(0x01);
            for (var shift = 48; shift >= 0; shift -= 8) stream.WriteByte((byte)(size >> shift));
        }

        private static void WriteUIntElement(Stream stream, byte[] id, ulong value)
        {
            stream.Write(id);
            WriteSize(stream, (ulong)UIntByteCount(value));
            WriteUIntBytes(stream, value);
        }

        private static void WriteStringElement(Stream stream, byte[] id, string value)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            stream.Write(id);
            WriteSize(stream, (ulong)bytes.Length);
            stream.Write(bytes);
        }

        private static void WriteElement(Stream stream, byte[] id, byte[] payload)
        {
            stream.Write(id);
            WriteSize(stream, (ulong)payload.Length);
            stream.Write(payload);
        }
    }

    private sealed class FrameProgressState
    {
        public long LastProgressTick;
    }

    private sealed class BoundedText
    {
        private readonly Queue<string> _lines = new();
        public void Add(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (_lines)
            {
                _lines.Enqueue(line);
                while (_lines.Count > 30) _lines.Dequeue();
            }
        }
        public override string ToString()
        {
            lock (_lines) return string.Join(Environment.NewLine, _lines);
        }
    }
}

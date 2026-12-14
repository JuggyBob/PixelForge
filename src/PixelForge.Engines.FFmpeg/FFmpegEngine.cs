using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Engines.FFmpeg;

public sealed class FFmpegEngine : IProcessingEngine
{
    private readonly IProcessRunner _processRunner;
    private readonly FFmpegLocator _locator;
    private readonly FFprobeService _probe;
    private readonly FFmpegCapabilityService _capabilities;
    private readonly ILogger<FFmpegEngine> _logger;

    public FFmpegEngine(IProcessRunner processRunner, IAppPaths paths, ILogger<FFmpegEngine> logger)
    {
        _processRunner = processRunner;
        _logger = logger;
        // FF-24: shared process-wide locator (no per-engine Discover).
        _locator = FFmpegLocator.Shared;
        if (_locator.IsEnvironmentOverride)
            _logger.LogWarning("FFmpeg is loaded from the PIXELFORGE_FFMPEG_DIR environment override ({Path}); " +
                               "this location is operator-supplied and unverified beyond the optional hash manifest.", _locator.FfmpegPath);
        _probe = new FFprobeService(processRunner, _locator);
        _capabilities = new FFmpegCapabilityService(processRunner, _locator, paths,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FFmpegCapabilityService>.Instance);
    }

    public string Id => EngineIds.FFmpeg;
    public string DisplayName => "FFmpeg";
    public IReadOnlyList<MediaCategory> Categories => [MediaCategory.Audio, MediaCategory.Video];

    public async Task<EngineCapability> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var capabilities = await _capabilities.GetAsync(forceRefresh: false, cancellationToken);
        return capabilities.Capability;
    }

    public Task<MediaInfo?> TryInspectAsync(string path, MediaCategory? categoryHint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_locator.IsAvailable) return Task.FromResult<MediaInfo?>(null);
        return InspectInternalAsync(path, cancellationToken);
    }

    private async Task<MediaInfo?> InspectInternalAsync(string path, CancellationToken cancellationToken)
    {
        var info = await _probe.InspectAsync(path, cancellationToken);
        return info;
    }

    // FF-19: normalize format/container/codec/encoder ids to lowercase
    // once at engine entry so every downstream ordinal switch (defaults,
    // lossless checks, faststart, subtitle resolvers) sees canonical ids.
    // Settings objects are per-item clones; lowercasing is idempotent.
    internal static void NormalizeSettings(OperationSettings settings)
    {
        switch (settings)
        {
            case AudioConversionSettings audio:
                audio.OutputFormatId = Lower(audio.OutputFormatId);
                audio.CodecId = Lower(audio.CodecId);
                audio.EncoderId = Lower(audio.EncoderId);
                break;
            case VideoConversionSettings video:
                video.ContainerFormatId = Lower(video.ContainerFormatId);
                video.VideoCodecId = Lower(video.VideoCodecId);
                video.VideoEncoderId = Lower(video.VideoEncoderId);
                video.AudioCodecId = Lower(video.AudioCodecId);
                video.AudioEncoderId = Lower(video.AudioEncoderId);
                break;
        }
    }

    private static string Lower(string? value) => (value ?? "").Trim().ToLowerInvariant();

    public async Task<ValidationResult> ValidateAsync(ProcessingRequest request, CancellationToken cancellationToken = default)
    {
        NormalizeSettings(request.Settings);
        if (!_locator.IsAvailable)
            return ValidationResult.Failure("ffmpeg.missing", _locator.Error ?? "FFmpeg is unavailable.");

        var capabilities = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        if (!capabilities.Capability.IsAvailable)
            return ValidationResult.Failure("ffmpeg.unavailable", capabilities.Error ?? "FFmpeg is unavailable.");

        return request.Operation switch
        {
            OperationKind.AudioConvert when request.Settings is AudioConversionSettings audio =>
                ValidateAudioRequest(audio, request, capabilities.Capability),
            OperationKind.VideoConvert when request.Settings is VideoConversionSettings video =>
                ValidateVideoRequest(video, request, capabilities.Capability),
            _ => ValidationResult.Failure("ffmpeg.operation", "FFmpeg does not support this operation.")
        };
    }

    private static ValidationResult ValidateAudioRequest(AudioConversionSettings settings, ProcessingRequest request,
        EngineCapability capability)
    {
        var issues = new List<ValidationIssue>();
        var container = capability.Formats.FirstOrDefault(f =>
            f.Category == MediaCategory.Audio && f.CanWrite &&
            string.Equals(f.Id, settings.OutputFormatId, StringComparison.OrdinalIgnoreCase));
        if (container is null)
            return ValidationResult.Failure("ffmpeg.audio.container", "The selected audio container is not available.");

        var codec = capability.AudioCodecs.FirstOrDefault(c => string.Equals(c.Id, settings.CodecId, StringComparison.OrdinalIgnoreCase));
        if (codec is null)
            return ValidationResult.Failure("ffmpeg.audio.codec", "The selected audio codec is not available.");
        if (!CompatibilityMatrix.IsAudioCodecCompatible(container.Id, codec.Id))
            issues.Add(ValidationIssue.Error("ffmpeg.audio.incompatible",
                $"{codec.DisplayName} cannot be stored in {container.DisplayName}.", "CodecId"));

        var encoder = codec.Encoders.FirstOrDefault(e => e.IsAvailable && string.Equals(e.Id, settings.EncoderId, StringComparison.OrdinalIgnoreCase))
                      ?? codec.Encoders.FirstOrDefault(e => e.IsAvailable);
        if (encoder is null)
            issues.Add(ValidationIssue.Error("ffmpeg.audio.encoder", "No usable audio encoder is available."));

        if (request.InputInfo is { IsReadable: true } info && info.AudioCodec is null)
            issues.Add(ValidationIssue.Error("ffmpeg.audio.noaudio", "The input has no audio stream."));

        if (settings.BitrateKbps is < 8 or > 1536)
            issues.Add(ValidationIssue.Error("ffmpeg.audio.bitrate", "Bitrate must be between 8 and 1536 kbps."));
        // FF-18: mirror the queue-side ranges so direct engine calls are
        // held to the same contract JobValidator enforces.
        if (settings.SampleRate != 0 && (settings.SampleRate < 8000 || settings.SampleRate > 192000))
            issues.Add(ValidationIssue.Error("ffmpeg.audio.samplerate", "Sample rate must be between 8000 and 192000 Hz.", "SampleRate"));
        if (settings.Channels is < 0 or > 8)
            issues.Add(ValidationIssue.Error("ffmpeg.audio.channels", "Channels must be between 0 (source) and 8.", "Channels"));
        return new ValidationResult { Issues = issues };
    }

    private static ValidationResult ValidateVideoRequest(VideoConversionSettings settings, ProcessingRequest request,
        EngineCapability capability)
    {
        var issues = new List<ValidationIssue>();
        var container = capability.Formats.FirstOrDefault(f =>
            f.Category == MediaCategory.Video && f.CanWrite &&
            string.Equals(f.Id, settings.ContainerFormatId, StringComparison.OrdinalIgnoreCase));
        if (container is null)
            return ValidationResult.Failure("ffmpeg.video.container", "The selected video container is not available.");

        var copyVideo = string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase);
        if (copyVideo && (settings.ResizeMode != VideoResizeMode.None || settings.FrameRate > 0))
            issues.Add(ValidationIssue.Error("ffmpeg.video.copy.filters",
                "Resolution and frame-rate changes require transcoding; stream copy cannot apply filters."));

        if (!copyVideo && !string.Equals(container.Id, "gif", StringComparison.OrdinalIgnoreCase))
        {
            var codec = capability.VideoCodecs.FirstOrDefault(c =>
                string.Equals(c.Id, settings.VideoCodecId, StringComparison.OrdinalIgnoreCase));
            if (codec is null)
                issues.Add(ValidationIssue.Error("ffmpeg.video.codec", "The selected video codec is not available."));
            else if (!CompatibilityMatrix.IsVideoCodecCompatible(container.Id, codec.Id))
                issues.Add(ValidationIssue.Error("ffmpeg.video.incompatible",
                    $"{codec.DisplayName} cannot be stored in {container.DisplayName}."));
            else if (!codec.Encoders.Any(e => e.IsAvailable))
                issues.Add(ValidationIssue.Error("ffmpeg.video.encoder", "No usable video encoder is available for this codec."));
        }

        var copyAudio = string.Equals(settings.AudioCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase);
        var noAudio = string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase);
        if (!copyAudio && !noAudio && CompatibilityMatrix.ContainerSupportsAudio(container.Id))
        {
            var audioCodec = capability.AudioCodecs.FirstOrDefault(c =>
                string.Equals(c.Id, settings.AudioCodecId, StringComparison.OrdinalIgnoreCase));
            if (audioCodec is null)
                issues.Add(ValidationIssue.Error("ffmpeg.video.audiocodec", "The selected audio codec is not available."));
            else if (!CompatibilityMatrix.IsAudioCodecCompatible(container.Id, audioCodec.Id))
                issues.Add(ValidationIssue.Error("ffmpeg.video.audioincompatible",
                    $"{audioCodec.DisplayName} cannot be stored in {container.DisplayName}."));
        }

        // FF-18: mirror queue-side ranges (JobValidator.ValidateVideo) into
        // the engine so direct Process/Validate calls cannot smuggle
        // out-of-range quality/bitrate/fps/dimensions past the queue.
        if (settings.FrameRate != 0 && !(settings.FrameRate >= 1 && settings.FrameRate <= 240))
            issues.Add(ValidationIssue.Error("ffmpeg.video.framerate", "Frame rate must be between 1 and 240 fps, or 0 to keep the source.", "FrameRate"));
        if (settings.VideoBitrateKbps is < 100 or > 200_000)
            issues.Add(ValidationIssue.Error("ffmpeg.video.bitrate", "Video bitrate must be between 100 and 200,000 kbps.", "VideoBitrateKbps"));
        if (settings.AudioChannels is < 0 or > 8)
            issues.Add(ValidationIssue.Error("ffmpeg.video.audio.channels", "Audio channels must be between 0 (source) and 8.", "AudioChannels"));
        if (settings.AudioSampleRate != 0 && (settings.AudioSampleRate < 8000 || settings.AudioSampleRate > 192000))
            issues.Add(ValidationIssue.Error("ffmpeg.video.audio.samplerate", "Audio sample rate must be between 8000 and 192000 Hz.", "AudioSampleRate"));
        if (settings.Width is not null && (settings.Width < 1 || settings.Width > 32768))
            issues.Add(ValidationIssue.Error("ffmpeg.video.width", "Width must be between 1 and 32768 pixels.", "Width"));
        if (settings.Height is not null && (settings.Height < 1 || settings.Height > 32768))
            issues.Add(ValidationIssue.Error("ffmpeg.video.height", "Height must be between 1 and 32768 pixels.", "Height"));
        if (!copyAudio && !noAudio && CompatibilityMatrix.ContainerSupportsAudio(container.Id) &&
            (settings.AudioBitrateKbps < 8 || settings.AudioBitrateKbps > 1536))
            issues.Add(ValidationIssue.Error("ffmpeg.video.audio.bitrate", "Audio bitrate must be between 8 and 1536 kbps.", "AudioBitrateKbps"));

        if (!copyVideo && !string.Equals(container.Id, "gif", StringComparison.OrdinalIgnoreCase))
        {
            var videoCodecForRate = capability.VideoCodecs.FirstOrDefault(c =>
                string.Equals(c.Id, settings.VideoCodecId, StringComparison.OrdinalIgnoreCase));
            var rateEncoder = videoCodecForRate?.Encoders
                .Where(e => e.IsAvailable)
                .OrderBy(e => string.Equals(e.Id, settings.VideoEncoderId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(e => e.Priority)
                .FirstOrDefault();
            if (rateEncoder is not null && rateEncoder.RateControl != RateControlCapabilities.None)
            {
                if (settings.RateControlMode == VideoRateControlMode.ConstantQuality)
                {
                    if (!rateEncoder.RateControl.HasFlag(RateControlCapabilities.ConstantQuality) &&
                        !rateEncoder.RateControl.HasFlag(RateControlCapabilities.Quantizer))
                        issues.Add(ValidationIssue.Error("ffmpeg.video.ratecontrol",
                            $"{rateEncoder.DisplayName} does not expose constant-quality encoding. Use a target bitrate instead.", "RateControlMode"));
                    else if (rateEncoder.QualityMin is not null && rateEncoder.QualityMax is not null &&
                             (settings.QualityValue < rateEncoder.QualityMin.Value || settings.QualityValue > rateEncoder.QualityMax.Value))
                        issues.Add(ValidationIssue.Error("ffmpeg.video.quality",
                            $"{rateEncoder.QualityLabel ?? "Quality"} must be between {rateEncoder.QualityMin:0} and {rateEncoder.QualityMax:0} for {rateEncoder.DisplayName}.", "QualityValue"));
                }
                else if (!rateEncoder.RateControl.HasFlag(RateControlCapabilities.Bitrate))
                    issues.Add(ValidationIssue.Error("ffmpeg.video.ratecontrol.bitrate",
                        $"{rateEncoder.DisplayName} does not support target-bitrate encoding.", "RateControlMode"));
            }
        }

        var info = request.InputInfo;
        if (info is not null)
        {
            if (copyVideo && info.VideoCodec is not null && !CompatibilityMatrix.CanCopyVideo(container.Id, info.VideoCodec))
                issues.Add(ValidationIssue.Error("ffmpeg.video.copy.incompatible",
                    $"{info.FileName} uses {info.VideoCodec}, which cannot be copied into {container.DisplayName}."));
            if (copyAudio && info.AudioCodec is not null && !CompatibilityMatrix.CanCopyAudio(container.Id, info.AudioCodec))
                issues.Add(ValidationIssue.Error("ffmpeg.video.audiocopy.incompatible",
                    $"{info.FileName} audio uses {info.AudioCodec}, which cannot be copied into {container.DisplayName}."));
            // FF-03: bitmap subtitle tracks cannot be transcoded to text
            // subtitle codecs; reject at validation instead of failing (or
            // silently emptying tracks) mid-encode.
            if (settings.SubtitleMode != SubtitleMode.Drop &&
                CompatibilityMatrix.ContainerSupportsSubtitles(container.Id))
            {
                var subtitleCodec = ResolveConversionSubtitleCodec(container.Id, settings.SubtitleMode, info, out _);
                if (!string.Equals(subtitleCodec, "copy", StringComparison.OrdinalIgnoreCase) &&
                    info.Streams.Any(s => s.Type == "subtitle" && IsBitmapSubtitleCodec(s.Codec)))
                    issues.Add(ValidationIssue.Error("ffmpeg.video.subtitles.bitmap",
                        "Bitmap subtitle tracks (PGS/DVD/DVB) cannot be converted to text subtitles in this container. Extract the subtitles or use a Matroska (.mkv) copy."));
            }
        }

        return new ValidationResult { Issues = issues };
    }

    public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request, IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken = default)
    {
        NormalizeSettings(request.Settings);
        if (!_locator.IsAvailable)
            return ProcessingResult.Fail(_locator.Error ?? "FFmpeg is unavailable.");

        try
        {
            return request.Operation switch
            {
                OperationKind.AudioConvert when request.Settings is AudioConversionSettings audio =>
                    await ProcessAudioAsync(request, audio, progress, cancellationToken),
                OperationKind.VideoConvert when request.Settings is VideoConversionSettings video =>
                    await ProcessVideoAsync(request, video, progress, cancellationToken),
                _ => ProcessingResult.Fail("FFmpeg does not support this operation.")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FFmpeg processing failed for {Input}", request.InputPath);
            DeletePartialOutput(request.TempOutputPath);
            return ProcessingResult.Fail("FFmpeg failed to process this file.", ex.ToString());
        }
    }

    // FF-25: never leave a partial temp output behind on failure paths
    // that bubble up as exceptions.
    private static void DeletePartialOutput(string? path)
    {
        try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private async Task<ProcessingResult> ProcessAudioAsync(ProcessingRequest request, AudioConversionSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capability = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var codec = capability.Capability.AudioCodecs.FirstOrDefault(c =>
            string.Equals(c.Id, settings.CodecId, StringComparison.OrdinalIgnoreCase));
        if (codec is null)
            return ProcessingResult.Fail("The selected audio codec is not available.");
        var warnings = new List<string>();
        var requestedEncoder = codec.Encoders.FirstOrDefault(e => e.IsAvailable &&
                            string.Equals(e.Id, settings.EncoderId, StringComparison.OrdinalIgnoreCase));
        // FF-05: fall back by catalog Priority, never silently.
        var encoder = requestedEncoder
                      ?? codec.Encoders.Where(e => e.IsAvailable).OrderBy(e => e.Priority).FirstOrDefault();
        if (encoder is not null && requestedEncoder is null &&
            !string.IsNullOrWhiteSpace(settings.EncoderId))
            warnings.Add($"Requested audio encoder '{settings.EncoderId}' is unavailable; '{encoder.Id}' will be used instead.");
        if (encoder is null)
            return ProcessingResult.Fail("No usable audio encoder is available.");

        // FF-26: repeat the CanWrite check on the process path (validation
        // alone must not be the trust boundary).
        var format = capability.Capability.Formats.FirstOrDefault(f =>
            f.Category == MediaCategory.Audio &&
            string.Equals(f.Id, settings.OutputFormatId, StringComparison.OrdinalIgnoreCase));
        if (format is null || !format.CanWrite)
            return ProcessingResult.Fail("The selected audio format is not available for writing.");

        var args = CommonInputArguments(request.InputPath);
        args.AddRange(["-map", "0:a:0?", "-vn", "-sn", "-dn"]);
        args.AddRange(["-c:a", encoder.Id]);
        ApplyAudioOptions(args, CodecCatalog.FindEncoder(encoder.Id), settings);
        if (settings.PreserveMetadata && !string.Equals(format.Id, "aac", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-map_metadata", "0"]);
        else
            args.AddRange(["-map_metadata", "-1"]);
        if (string.Equals(format.Id, "mp3", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-id3v2_version", "3"]);
        if (string.Equals(format.Id, "m4a", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-movflags", "+faststart"]);
        args.AddRange(["-f", format.MuxerName ?? format.Id, request.TempOutputPath]);

        var duration = request.InputInfo?.DurationSeconds ?? 0;
        var parser = new FFmpegProgressParser(duration, progress);
        var started = Stopwatch.StartNew();
        var result = await _processRunner.RunStreamingAsync(new ProcessRequest
        {
            FileName = _locator.FfmpegPath!,
            Arguments = args,
            Timeout = TimeSpan.FromHours(12),
            MaxCapturedLines = 300
        }, parser.ParseLine, null, cancellationToken);
        started.Stop();

        if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (result.TimedOut) return ProcessingResult.Fail("FFmpeg timed out while converting the audio.", result.StandardError);
        if (!result.Succeeded)
            return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError, started.Elapsed);
        if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
            return ProcessingResult.Fail("FFmpeg completed but produced no audio output.");

        var verification = await VerifyOutputAsync(request, request.TempOutputPath, cancellationToken);
        if (!verification.IsValid)
            return ProcessingResult.Fail(verification.Summary, verification.Details, started.Elapsed, result.StandardError);
        return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
            new FileInfo(request.TempOutputPath).Length, started.Elapsed, verification, warnings);
    }

    private async Task<ProcessingResult> ProcessVideoAsync(ProcessingRequest request, VideoConversionSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var capability = await _capabilities.GetAsync(cancellationToken: cancellationToken);
        var container = capability.Capability.Formats.FirstOrDefault(f =>
            f.Category == MediaCategory.Video && f.CanWrite &&
            string.Equals(f.Id, settings.ContainerFormatId, StringComparison.OrdinalIgnoreCase));
        if (container is null)
            return ProcessingResult.Fail("The selected video container is not available for writing.");

        var isGif = string.Equals(container.Id, "gif", StringComparison.OrdinalIgnoreCase);
        var warnings = new List<string>();
        EncoderCapability? selectedEncoder = null;
        var args = CommonInputArguments(request.InputPath);
        if (isGif)
        {
            BuildGifCommand(args, request, settings);
        }
        else
        {
            args.AddRange(["-map", "0:v:0"]);
            selectedEncoder = BuildVideoCommand(args, request, settings, container, capability.Capability, warnings: warnings);
            if (settings.SubtitleMode == SubtitleMode.Copy &&
                CompatibilityMatrix.ContainerSupportsSubtitles(container.Id))
            {
                _ = ResolveConversionSubtitleCodec(container.Id, settings.SubtitleMode, request.InputInfo,
                    out var subtitleTranscodeWarning);
                if (subtitleTranscodeWarning is not null) warnings.Add(subtitleTranscodeWarning);
            }
        }

        args.AddRange(["-f", container.MuxerName ?? container.Id, request.TempOutputPath]);
        var duration = request.InputInfo?.DurationSeconds ?? 0;
        var started = Stopwatch.StartNew();
        var result = await _processRunner.RunStreamingAsync(new ProcessRequest
        {
            FileName = _locator.FfmpegPath!,
            Arguments = args,
            Timeout = TimeSpan.FromHours(24),
            MaxCapturedLines = 400
        }, new FFmpegProgressParser(duration, progress).ParseLine, null, cancellationToken);

        // B5: retry once on a software encoder when the selected hardware
        // encoder fails in an encoder-attributable way (mirrors the tools
        // hardware->software fallback, but scoped so genuine input errors
        // are not masked and there is never a second retry). The retry
        // rebuilds the command so encoder-specific options (preset/rate
        // control) match the software encoder.
        var fallbackEncoder = !isGif && selectedEncoder is { IsHardware: true } &&
                              ShouldRetryWithSoftwareEncoder(selectedEncoder, result)
            ? capability.Capability.VideoCodecs.SelectMany(c => c.Encoders)
                .Where(e => e.IsAvailable && !e.IsHardware &&
                            string.Equals(e.CodecId, selectedEncoder.CodecId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Priority)
                .FirstOrDefault()
            : null;
        if (fallbackEncoder is not null)
        {
            warnings.Add($"{selectedEncoder!.Id} could not be used ({FriendlyError(result.StandardError)}); " +
                         $"retrying once with the software encoder {fallbackEncoder.Id}.");
            _logger.LogWarning("Video encoder {FailedEncoder} failed ({Error}); retrying once with software encoder {FallbackEncoder}",
                selectedEncoder.Id, FriendlyError(result.StandardError), fallbackEncoder.Id);
            var retryArgs = CommonInputArguments(request.InputPath);
            retryArgs.AddRange(["-map", "0:v:0"]);
            _ = BuildVideoCommand(retryArgs, request, settings, container, capability.Capability, fallbackEncoder);
            retryArgs.AddRange(["-f", container.MuxerName ?? container.Id, request.TempOutputPath]);
            result = await _processRunner.RunStreamingAsync(new ProcessRequest
            {
                FileName = _locator.FfmpegPath!,
                Arguments = retryArgs,
                Timeout = TimeSpan.FromHours(24),
                MaxCapturedLines = 400
            }, new FFmpegProgressParser(duration, progress).ParseLine, null, cancellationToken);
        }

        started.Stop();

        if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (result.TimedOut) return ProcessingResult.Fail("FFmpeg timed out while converting the video.", result.StandardError);
        if (!result.Succeeded)
            return ProcessingResult.Fail(FriendlyError(result.StandardError), result.StandardError, started.Elapsed);
        if (!File.Exists(request.TempOutputPath) || new FileInfo(request.TempOutputPath).Length == 0)
            return ProcessingResult.Fail("FFmpeg completed but produced no video output.");

        var verification = await VerifyOutputAsync(request, request.TempOutputPath, cancellationToken);
        if (!verification.IsValid)
            return ProcessingResult.Fail(verification.Summary, verification.Details, started.Elapsed, result.StandardError);
        return ProcessingResult.Ok(request.TempOutputPath, verification.ActualInfo,
            new FileInfo(request.TempOutputPath).Length, started.Elapsed, verification, warnings);
    }

    private EncoderCapability? BuildVideoCommand(List<string> args, ProcessingRequest request, VideoConversionSettings settings,
        MediaFormat container, EngineCapability capability, EncoderCapability? forcedEncoder = null,
        List<string>? warnings = null)
    {
        var copyVideo = string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase);
        EncoderCapability? encoder = null;
        if (!copyVideo)
        {
            var codec = capability.VideoCodecs.FirstOrDefault(c =>
                string.Equals(c.Id, settings.VideoCodecId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"The video codec {settings.VideoCodecId} is not available.");
            encoder = forcedEncoder
                      ?? codec.Encoders.FirstOrDefault(e => e.IsAvailable &&
                        string.Equals(e.Id, settings.VideoEncoderId, StringComparison.OrdinalIgnoreCase))
                      ?? codec.Encoders.Where(e => e.IsAvailable).OrderBy(e => e.Priority).First();
            if (forcedEncoder is null && warnings is not null &&
                !string.IsNullOrWhiteSpace(settings.VideoEncoderId) &&
                !string.Equals(encoder.Id, settings.VideoEncoderId, StringComparison.OrdinalIgnoreCase))
                warnings.Add($"Requested video encoder '{settings.VideoEncoderId}' is unavailable; '{encoder.Id}' will be used instead.");
            args.AddRange(["-c:v", encoder.Id]);
            ApplyVideoOptions(args, CodecCatalog.FindEncoder(encoder.Id), settings, request.InputInfo, encoder, warnings);
        }
        else
        {
            args.AddRange(["-c:v", "copy"]);
        }

        if (string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase) ||
            !CompatibilityMatrix.ContainerSupportsAudio(container.Id))
        {
            args.Add("-an");
        }
        else if (string.Equals(settings.AudioCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-map", "0:a:0?", "-c:a", "copy"]);
        }
        else
        {
            var audioCodec = capability.AudioCodecs.FirstOrDefault(c =>
                string.Equals(c.Id, settings.AudioCodecId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"The audio codec {settings.AudioCodecId} is not available.");
            var audioEncoder = audioCodec.Encoders.FirstOrDefault(e => e.IsAvailable &&
                                string.Equals(e.Id, settings.AudioEncoderId, StringComparison.OrdinalIgnoreCase))
                               ?? audioCodec.Encoders.Where(e => e.IsAvailable).OrderBy(e => e.Priority).First();
            if (warnings is not null &&
                !string.IsNullOrWhiteSpace(settings.AudioEncoderId) &&
                !string.Equals(audioEncoder.Id, settings.AudioEncoderId, StringComparison.OrdinalIgnoreCase))
                warnings.Add($"Requested audio encoder '{settings.AudioEncoderId}' is unavailable; '{audioEncoder.Id}' will be used instead.");
            args.AddRange(["-map", "0:a:0?", "-c:a", audioEncoder.Id]);
            ApplyAudioOptions(args, CodecCatalog.FindEncoder(audioEncoder.Id), new AudioConversionSettings
            {
                CodecId = audioCodec.Id,
                EncoderId = audioEncoder.Id,
                BitrateKbps = settings.AudioBitrateKbps,
                SampleRate = settings.AudioSampleRate,
                Channels = settings.AudioChannels,
                RateControlMode = AudioRateControlMode.ConstantBitrate,
                Quality = 5
            });
        }

        if (settings.SubtitleMode == SubtitleMode.Drop || !CompatibilityMatrix.ContainerSupportsSubtitles(container.Id))
        {
            args.Add("-sn");
            // FF-10: an -sn drop must never be silent when subtitles were
            // expected (known subtitle streams, or unknown because the
            // input was never inspected).
            if (warnings is not null && settings.SubtitleMode != SubtitleMode.Drop &&
                (request.InputInfo?.SubtitleStreamCount is > 0 || request.InputInfo is null))
                warnings.Add(!CompatibilityMatrix.ContainerSupportsSubtitles(container.Id)
                    ? $"Subtitle streams were dropped (-sn) because the {container.DisplayName} container does not support subtitles."
                    : "Subtitle streams were dropped (-sn).");
        }
        else
        {
            var subtitleCodec = ResolveConversionSubtitleCodec(container.Id, settings.SubtitleMode,
                request.InputInfo, out _);
            // FF-03: direct ProcessAsync calls bypass validation; never map
            // bitmap subtitles into a text encoder.
            if (!string.Equals(subtitleCodec, "copy", StringComparison.OrdinalIgnoreCase) &&
                request.InputInfo?.Streams.Any(s => s.Type == "subtitle" && IsBitmapSubtitleCodec(s.Codec)) == true)
                throw new InvalidOperationException("Bitmap subtitle tracks (PGS/DVD/DVB) cannot be converted to text subtitles in this container. Extract the subtitles or use a Matroska (.mkv) copy.");
            args.AddRange(["-map", "0:s?"]);
            args.AddRange(["-c:s", subtitleCodec]);
        }

        if (settings.PreserveChapters && CompatibilityMatrix.ContainerSupportsChapters(container.Id))
            args.AddRange(["-map_chapters", "0"]);
        else
            args.AddRange(["-map_chapters", "-1"]);

        if (settings.PreserveMetadata) args.AddRange(["-map_metadata", "0"]);
        else args.AddRange(["-map_metadata", "-1"]);

        if (settings.FastStart && CompatibilityMatrix.ContainerSupportsFastStart(container.Id))
            args.AddRange(["-movflags", "+faststart"]);
        args.AddRange(["-max_muxing_queue_size", "4096"]);
        return encoder;
    }

    // B7: honor SubtitleMode.Copy with true stream copy where the target
    // container can store the source subtitle codec verbatim (mkv: copy;
    // MP4/MOV: copy only mov_text/tx3g, otherwise mov_text transcode is
    // unavoidable; WebM: copy only WebVTT). Convert keeps the previous
    // transcoding targets. When Copy was requested but transcoding is
    // unavoidable, transcodeWarning says so explicitly so a transcode is
    // never reported as a copy.
    private static string ResolveConversionSubtitleCodec(string containerId, SubtitleMode mode, MediaInfo? input,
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
            "mkv" => mode == SubtitleMode.Convert ? "srt" : "copy",
            "mp4" or "mov" => ResolveMp4SubtitleCodec(sourceCodecs, mode, out transcodeWarning),
            "webm" => ResolveWebmSubtitleCodec(sourceCodecs, mode, out transcodeWarning),
            _ => mode == SubtitleMode.Copy ? "copy" : "mov_text"
        };
        // FF-10: empty source-codec list because the input was never
        // inspected (InputInfo null) must not silently become a transcode
        // presented as copy; say so explicitly.
        if (mode == SubtitleMode.Copy && input is null && transcodeWarning is null &&
            container is "mp4" or "mov" or "webm")
            transcodeWarning = container == "webm"
                ? "Subtitle streams (if present) were transcoded to WebVTT because the source subtitle codecs are unknown (input was not inspected); only WebVTT can be copied into WebM."
                : "Subtitle streams (if present) were transcoded to mov_text because the source subtitle codecs are unknown (input was not inspected); only mov_text/tx3g can be copied into MP4/MOV.";
        return resolved;
    }

    private static string ResolveMp4SubtitleCodec(IReadOnlyList<string> sourceCodecs, SubtitleMode mode,
        out string? transcodeWarning)
    {
        transcodeWarning = null;
        if (mode == SubtitleMode.Copy && sourceCodecs.Count > 0 && sourceCodecs.All(IsMovTextSubtitleCodec))
            return "copy";
        if (mode == SubtitleMode.Copy && sourceCodecs.Count > 0)
            transcodeWarning = "Subtitle streams were transcoded to mov_text because MP4/MOV can only store " +
                               "mov_text/tx3g subtitles; the source subtitle streams could not be copied verbatim.";
        return "mov_text";
    }

    private static string ResolveWebmSubtitleCodec(IReadOnlyList<string> sourceCodecs, SubtitleMode mode,
        out string? transcodeWarning)
    {
        transcodeWarning = null;
        if (mode == SubtitleMode.Copy && sourceCodecs.Count > 0 &&
            sourceCodecs.All(c => string.Equals(c, "webvtt", StringComparison.OrdinalIgnoreCase))) return "copy";
        if (mode == SubtitleMode.Copy && sourceCodecs.Count > 0)
            transcodeWarning = "Subtitle streams were transcoded to WebVTT because WebM can only store WebVTT " +
                               "subtitles; the source subtitle streams could not be copied verbatim.";
        return "webvtt";
    }

    private static bool IsBitmapSubtitleCodec(string? codec) =>
        codec is not null && (codec.Contains("pgs", StringComparison.OrdinalIgnoreCase) ||
                             codec.Contains("dvd_subtitle", StringComparison.OrdinalIgnoreCase) ||
                             codec.Contains("dvb_subtitle", StringComparison.OrdinalIgnoreCase) ||
                             codec.Contains("xsub", StringComparison.OrdinalIgnoreCase));

    private static bool IsMovTextSubtitleCodec(string codec) =>
        string.Equals(codec, "mov_text", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(codec, "tx3g", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeSubtitleCodec(string codec) =>
        string.Equals(codec, "tx3g", StringComparison.OrdinalIgnoreCase) ? "mov_text" : codec.ToLowerInvariant();

    // B5: encoder-attributable failure detection for the one-time
    // hardware->software retry. Mirrors the tools' GetEncoderAttempts
    // (hardware first, one software fallback for the same codec) and
    // their timeout retry, but is scoped to encoder initialization/run
    // failures so genuine input errors are not masked by a retry.
    private static bool ShouldRetryWithSoftwareEncoder(EncoderCapability firstEncoder, ProcessResult result)
    {
        if (!firstEncoder.IsHardware || result.WasCancelled || result.Succeeded) return false;
        // FF-02: a bare timeout must not double the worst case with a second
        // 24h run; retry only when captured output points at the encoder
        // (a hung mid-encode attempts reproduces identically on software).
        if (result.TimedOut) return IsEncoderInitializationFailure(result.StandardError, firstEncoder.Id);
        if (ContainsInputError(result.StandardError)) return false;
        return IsEncoderInitializationFailure(result.StandardError, firstEncoder.Id);
    }

    private static bool ContainsInputError(string stderr) =>
        stderr.Contains("Invalid data found when processing input", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("Error opening input", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("moov atom not found", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("matches no streams", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase);

    private static bool IsEncoderInitializationFailure(string stderr, string encoderId)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        string[] phrases =
        [
            "Error while opening encoder", "Unknown encoder", "Could not open encoder",
            "Failed to open encoder", "Could not find encoder", "Cannot load",
            "InitializeEncoder failed", "failed to initialize encoder", "Error initializing encoder",
            "Cannot open encoder", "failed to init"
        ];
        if (phrases.Any(phrase => stderr.Contains(phrase, StringComparison.OrdinalIgnoreCase))) return true;
        // Hardware encoders log a per-encoder init failure line such as
        // "[h264_nvenc] InitializeEncoder failed: ...".
        foreach (var line in stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains(encoderId, StringComparison.OrdinalIgnoreCase)) continue;
            string[] markers = ["fail", "error", "could not", "cannot", "unable", "init", "not supported", "no device"];
            if (markers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase))) return true;
        }

        return false;
    }

    private void BuildGifCommand(List<string> args, ProcessingRequest request, VideoConversionSettings settings)
    {
        var inputWidth = request.InputInfo?.Width ?? 640;
        var inputHeight = request.InputInfo?.Height ?? 360;
        var targetWidth = settings.Width ?? inputWidth;
        var targetHeight = settings.Height ?? inputHeight;
        if (settings.ResizeMode != VideoResizeMode.None && settings.Width is not null && settings.Height is not null)
        {
            var (width, height) = ComputeVideoDimensions(inputWidth, inputHeight, settings, 2);
            targetWidth = width;
            targetHeight = height;
        }

        var fps = settings.FrameRate > 0
            ? settings.FrameRate
            : Math.Clamp(request.InputInfo?.FrameRate ?? 12, 1, 15);
        var scale = settings.ResizeMode switch
        {
            VideoResizeMode.Fit when settings.Width is not null && settings.Height is not null =>
                $"scale={targetWidth}:{targetHeight}:force_original_aspect_ratio=decrease:flags=lanczos,pad={targetWidth}:{targetHeight}:(ow-iw)/2:(oh-ih)/2:color=black",
            VideoResizeMode.Crop when settings.Width is not null && settings.Height is not null =>
                $"scale={targetWidth}:{targetHeight}:force_original_aspect_ratio=increase:flags=lanczos,crop={targetWidth}:{targetHeight}",
            VideoResizeMode.Stretch when settings.Width is not null && settings.Height is not null =>
                $"scale={targetWidth}:{targetHeight}:flags=lanczos",
            _ => $"scale={targetWidth}:-2:flags=lanczos"
        };

        var filter = $"{scale},fps={fps.ToString(CultureInfo.InvariantCulture)},split[gifA][gifB];" +
                     "[gifA]palettegen=stats_mode=diff[gifPalette];" +
                     "[gifB][gifPalette]paletteuse=dither=bayer:bayer_scale=5[gifOut]";
        args.AddRange(["-filter_complex", filter, "-map", "[gifOut]", "-an", "-sn", "-dn", "-c:v", "gif", "-loop", "0"]);
        if (settings.PreserveMetadata) args.AddRange(["-map_metadata", "0"]);
        else args.AddRange(["-map_metadata", "-1"]);
    }

    private static void ApplyVideoOptions(List<string> args, EncoderDefinition? definition,
        VideoConversionSettings settings, MediaInfo? input, EncoderCapability encoder,
        List<string>? warnings = null)
    {
        var encoderId = encoder.Id.ToLowerInvariant();
        var preset = ResolvePreset(settings, definition, encoderId);

        // FF-18: preserve 10-bit where the encoder accepts it; otherwise
        // warn explicitly about the 8-bit reduction instead of forcing
        // yuv420p silently (ProRes keeps yuv422p10le).
        if (encoderId == "prores_ks")
        {
            args.AddRange(["-pix_fmt", "yuv422p10le"]);
        }
        else
        {
            var pixFmt = MediaPixFmt.ChooseOutputPixFmt(encoderId, input, out var pixFmtWarning);
            if (pixFmtWarning is not null) warnings?.Add(pixFmtWarning);
            args.AddRange(["-pix_fmt", pixFmt]);
        }

        var filters = BuildVideoFilters(settings, input, encoder.DimensionMultiple);
        if (!string.IsNullOrWhiteSpace(filters)) args.AddRange(["-vf", filters]);

        if (encoderId == "prores_ks")
        {
            args.AddRange(["-profile:v", preset ?? "standard"]);
            return;
        }

        if (settings.RateControlMode == VideoRateControlMode.ConstantQuality &&
            (encoder.RateControl.HasFlag(RateControlCapabilities.ConstantQuality) ||
             encoder.RateControl.HasFlag(RateControlCapabilities.Quantizer)))
        {
            var q = Math.Round(settings.QualityValue, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
            if (encoderId.Contains("_amf", StringComparison.Ordinal))
            {
                args.AddRange(["-rc", "cqp", "-qp_i", q, "-qp_p", q]);
                if (encoderId == "h264_amf") args.AddRange(["-qp_b", q]);
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-quality", preset]);
            }
            else if (encoderId.Contains("_nvenc", StringComparison.Ordinal))
            {
                args.AddRange(["-rc", "constqp", "-qp", q]);
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-preset", preset]);
            }
            else if (encoderId.Contains("_qsv", StringComparison.Ordinal))
            {
                args.AddRange(["-global_quality", q]);
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-preset", preset]);
            }
            else if (encoderId == "libsvtav1")
            {
                args.AddRange(["-crf", q]);
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-preset", preset]);
            }
            else if (encoderId is "libvpx-vp9" or "libvpx" or "libaom-av1")
            {
                args.AddRange(["-crf", q, "-b:v", "0"]);
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-cpu-used", preset]);
            }
            else if (encoderId == "mpeg4")
            {
                args.AddRange(["-q:v", q]);
            }
        }
        else
        {
            // FF-18: ConstantQuality was requested but this encoder is
            // bitrate-only. Validation rejects this on the queue path;
            // direct ProcessAsync calls get an explicit warning here
            // instead of a silent rate-control switch.
            if (settings.RateControlMode == VideoRateControlMode.ConstantQuality)
                warnings?.Add($"Constant-quality encoding was requested, but {encoder.DisplayName} does not support it; " +
                              $"{settings.VideoBitrateKbps} kbps target bitrate was used instead.");
            var bitrate = settings.VideoBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k";
            args.AddRange(["-b:v", bitrate]);
            if (encoderId.Contains("_amf", StringComparison.Ordinal))
            {
                args.AddRange(["-rc", "cbr"]);
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-quality", preset]);
            }
            else if (encoderId.Contains("_nvenc", StringComparison.Ordinal))
            {
                args.AddRange(["-rc", "vbr"]);
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-preset", preset]);
            }
            else if (encoderId.Contains("_qsv", StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-preset", preset]);
            }
            else if (encoderId == "libopenh264")
            {
                args.AddRange(["-rc_mode", "bitrate", "-profile:v", "high"]);
            }
            else if (encoderId == "libsvtav1")
            {
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-preset", preset]);
            }
            else if (encoderId is "libvpx-vp9" or "libvpx" or "libaom-av1")
            {
                if (!string.IsNullOrWhiteSpace(preset)) args.AddRange(["-cpu-used", preset]);
            }
        }

        if (settings.EncoderPreset.Length > 0 && encoder.SupportsPresets && !string.Equals(settings.EncoderPreset, preset, StringComparison.OrdinalIgnoreCase))
        {
            // The explicit preset is used by ResolvePreset; this branch is intentionally empty.
        }
    }

    private static string? ResolvePreset(VideoConversionSettings settings, EncoderDefinition? definition, string encoderId)
    {
        if (!string.IsNullOrWhiteSpace(settings.EncoderPreset) &&
            (definition is null || definition.Presets.Count == 0 ||
             definition.Presets.Contains(settings.EncoderPreset, StringComparer.OrdinalIgnoreCase)))
            return settings.EncoderPreset;

        return encoderId switch
        {
            "h264_amf" or "hevc_amf" or "av1_amf" => settings.Preset switch
            {
                ConversionPreset.Fast => "speed",
                ConversionPreset.HighQuality => "quality",
                _ => "balanced"
            },
            "h264_nvenc" or "hevc_nvenc" or "av1_nvenc" => settings.Preset switch
            {
                ConversionPreset.Fast => "p3",
                ConversionPreset.HighQuality => "p6",
                _ => "p4"
            },
            "h264_qsv" or "hevc_qsv" or "av1_qsv" => settings.Preset switch
            {
                ConversionPreset.Fast => "fast",
                ConversionPreset.HighQuality => "slow",
                _ => "medium"
            },
            "libsvtav1" => settings.Preset switch
            {
                ConversionPreset.Fast => "10",
                ConversionPreset.HighQuality => "4",
                _ => "8"
            },
            "libvpx-vp9" => settings.Preset switch
            {
                ConversionPreset.Fast => "5",
                ConversionPreset.HighQuality => "0",
                _ => "2"
            },
            "libvpx" => settings.Preset switch
            {
                ConversionPreset.Fast => "8",
                ConversionPreset.HighQuality => "0",
                _ => "4"
            },
            "libaom-av1" => settings.Preset switch
            {
                ConversionPreset.Fast => "8",
                ConversionPreset.HighQuality => "0",
                _ => "4"
            },
            "prores_ks" => settings.Preset switch
            {
                ConversionPreset.Fast => "lt",
                ConversionPreset.HighQuality => "hq",
                _ => "standard"
            },
            _ => definition?.DefaultPreset
        };
    }

    private static string? BuildVideoFilters(VideoConversionSettings settings, MediaInfo? input, int dimensionMultiple)
    {
        var filters = new List<string>();
        if (settings.ResizeMode != VideoResizeMode.None && (settings.Width is not null || settings.Height is not null))
        {
            var inputWidth = input?.Width ?? 1920;
            var inputHeight = input?.Height ?? 1080;
            var (targetWidth, targetHeight) = ComputeVideoDimensions(inputWidth, inputHeight, settings, dimensionMultiple);
            switch (settings.ResizeMode)
            {
                case VideoResizeMode.Fit:
                    filters.Add($"scale={targetWidth}:{targetHeight}:force_original_aspect_ratio=decrease:flags=lanczos");
                    filters.Add($"pad={targetWidth}:{targetHeight}:(ow-iw)/2:(oh-ih)/2:color=black");
                    break;
                case VideoResizeMode.Crop:
                    filters.Add($"scale={targetWidth}:{targetHeight}:force_original_aspect_ratio=increase:flags=lanczos");
                    filters.Add($"crop={targetWidth}:{targetHeight}");
                    break;
                default:
                    filters.Add($"scale={targetWidth}:{targetHeight}:flags=lanczos");
                    break;
            }
        }
        else if (dimensionMultiple > 2)
        {
            var multiple = dimensionMultiple.ToString(CultureInfo.InvariantCulture);
            filters.Add($"scale=trunc(iw/{multiple})*{multiple}:trunc(ih/{multiple})*{multiple}:flags=lanczos");
        }
        else
        {
            filters.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2:flags=lanczos");
        }

        filters.Add("setsar=1");
        if (settings.FrameRate > 0)
            filters.Add($"fps={settings.FrameRate.ToString(CultureInfo.InvariantCulture)}");
        return string.Join(",", filters);
    }

    private static (int Width, int Height) ComputeVideoDimensions(int sourceWidth, int sourceHeight,
        VideoConversionSettings settings, int multiple)
    {
        var width = settings.Width;
        var height = settings.Height;
        if (width is null && height is null) return (RoundTo(sourceWidth, multiple), RoundTo(sourceHeight, multiple));

        if (settings.ResizeMode == VideoResizeMode.Stretch || !settings.PreserveAspectRatio)
            return (RoundTo(width ?? sourceWidth, multiple), RoundTo(height ?? sourceHeight, multiple));

        if (width is not null && height is not null)
        {
            var scale = settings.ResizeMode == VideoResizeMode.Crop
                ? Math.Max(width.Value / (double)sourceWidth, height.Value / (double)sourceHeight)
                : Math.Min(width.Value / (double)sourceWidth, height.Value / (double)sourceHeight);
            if (settings.ResizeMode == VideoResizeMode.Fit)
                return (RoundTo(width.Value, multiple), RoundTo(height.Value, multiple));
            return (RoundTo((int)Math.Round(sourceWidth * scale), multiple),
                RoundTo((int)Math.Round(sourceHeight * scale), multiple));
        }

        if (width is not null)
            return (RoundTo(width.Value, multiple), RoundTo((int)Math.Round(sourceHeight * (width.Value / (double)sourceWidth)), multiple));
        var computedWidth = (int)Math.Round(sourceWidth * (height!.Value / (double)sourceHeight));
        return (RoundTo(computedWidth, multiple), RoundTo(height.Value, multiple));
    }

    private static int RoundTo(int value, int multiple)
    {
        if (multiple <= 1) return Math.Max(2, value);
        var rounded = (int)Math.Round(value / (double)multiple, MidpointRounding.AwayFromZero) * multiple;
        return Math.Max(multiple, rounded);
    }

    private static void ApplyAudioOptions(List<string> args, EncoderDefinition? definition, AudioConversionSettings settings)
    {
        if (definition is null) return;

        if (settings.SampleRate > 0)
            args.AddRange(["-ar", settings.SampleRate.ToString(CultureInfo.InvariantCulture)]);
        if (settings.Channels > 0)
            args.AddRange(["-ac", settings.Channels.ToString(CultureInfo.InvariantCulture)]);

        if (definition.Id == "flac")
        {
            args.AddRange(["-compression_level", Math.Clamp(settings.CompressionLevel ?? 5, 0, 12).ToString(CultureInfo.InvariantCulture)]);
            return;
        }

        if (definition.Id == "pcm_s16le") return;

        if (settings.RateControlMode == AudioRateControlMode.VariableQuality &&
            definition.RateControl.HasFlag(RateControlCapabilities.ConstantQuality))
        {
            args.AddRange(["-q:a", settings.Quality.ToString(CultureInfo.InvariantCulture)]);
        }
        else if (definition.RateControl.HasFlag(RateControlCapabilities.Bitrate))
        {
            args.AddRange(["-b:a", settings.BitrateKbps.ToString(CultureInfo.InvariantCulture) + "k"]);
        }

        if (definition.Id == "libopus")
            args.AddRange(["-vbr", "on"]);
    }

    private static List<string> CommonInputArguments(string inputPath) =>
    [
        "-hide_banner", "-nostdin", "-y",
        "-progress", "pipe:1", "-nostats",
        "-loglevel", "warning",
        "-i", inputPath
    ];

    public async Task<VerificationResult> VerifyOutputAsync(ProcessingRequest request, string outputPath,
        CancellationToken cancellationToken = default)
    {
        NormalizeSettings(request.Settings);
        try
        {
            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length < 64)
                return VerificationResult.Fail("The output file is empty or missing.");

            var actual = await _probe.InspectAsync(outputPath, cancellationToken);
            if (!actual.IsReadable)
                return VerificationResult.Fail($"The output could not be verified: {actual.Error}", actual);

            return request.Operation switch
            {
                OperationKind.AudioConvert when request.Settings is AudioConversionSettings audio =>
                    VerifyAudio(request, actual, audio),
                OperationKind.VideoConvert when request.Settings is VideoConversionSettings video =>
                    VerifyVideo(request, actual, video),
                _ => VerificationResult.Fail("The output verification settings are invalid.", actual)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return VerificationResult.Fail("The output could not be inspected.", details: ex.ToString());
        }
    }

    private static bool ContainerAliasesMatch(string actualFormatId, string expectedFormatId)
    {
        var actual = (actualFormatId ?? "").Trim().ToLowerInvariant();
        var expected = (expectedFormatId ?? "").Trim().ToLowerInvariant();
        if (actual == expected) return true;
        string[] Family(string id) => id switch
        {
            "mp4" or "mov" or "m4a" => ["mp4", "mov", "m4a"],
            "mkv" or "matroska" => ["mkv", "matroska"],
            "ogg" or "opus" => ["ogg", "opus"],
            "jpg" or "jpeg" => ["jpg", "jpeg"],
            _ => [id]
        };
        return Family(actual).Contains(expected);
    }

    private static VerificationResult VerifyAudio(ProcessingRequest request, MediaInfo actual, AudioConversionSettings settings)
    {
        var issues = new List<ValidationIssue>();
        var input = request.InputInfo;
        if (actual.AudioCodec is null)
            return VerificationResult.Fail("The output contains no audio stream.", actual);
        if (!string.Equals(actual.AudioCodec, settings.CodecId, StringComparison.OrdinalIgnoreCase))
            return VerificationResult.Fail($"The output audio codec is {actual.AudioCodec}, expected {settings.CodecId}.", actual);
        // FF-11: requested-setting mismatches fail verification (with
        // container alias families accepted: mp4/mov/m4a, mkv/matroska,
        // ogg/opus, jpg/jpeg all describe the same muxer).
        if (actual.FormatId is not null && !ContainerAliasesMatch(actual.FormatId, settings.OutputFormatId))
            return VerificationResult.Fail(
                $"The output container is {actual.FormatId ?? actual.FormatName}, expected {settings.OutputFormatId}.", actual);

        if (input?.DurationSeconds is > 0 && actual.DurationSeconds is > 0)
        {
            var tolerance = Math.Max(1.5, input.DurationSeconds.Value * 0.03);
            if (Math.Abs(input.DurationSeconds.Value - actual.DurationSeconds.Value) > tolerance)
                return VerificationResult.Fail(
                    $"The output duration is {actual.DurationSeconds:0.0}s, expected about {input.DurationSeconds:0.0}s.", actual);
        }

        if (settings.SampleRate > 0 && actual.SampleRate is > 0 && actual.SampleRate != settings.SampleRate)
            return VerificationResult.Fail(
                $"The output sample rate is {actual.SampleRate} Hz, expected {settings.SampleRate} Hz.", actual);
        if (settings.Channels > 0 && actual.Channels is > 0 && actual.Channels != settings.Channels)
            return VerificationResult.Fail(
                $"The output has {actual.Channels} channel(s), expected {settings.Channels}.", actual);

        if (settings.PreserveMetadata && input is not null)
        {
            var sourceHasMetadata = input.Tags.Keys.Any(k => k is "title" or "artist" or "album" or "comment");
            var outputHasMetadata = actual.Tags.Keys.Any(k => k is "title" or "artist" or "album" or "comment");
            if (sourceHasMetadata && !outputHasMetadata)
                issues.Add(ValidationIssue.Warning("verify.metadata", "Source audio metadata was not found in the output."));
        }

        return new VerificationResult
        {
            IsValid = true,
            Summary = $"{actual.FormatName ?? settings.OutputFormatId} · {actual.AudioCodec} · " +
                      $"{actual.SampleRate ?? 0} Hz · {actual.Channels ?? 0} ch · {actual.DurationSeconds:0.0}s",
            Issues = issues,
            ActualInfo = actual
        };
    }

    private static VerificationResult VerifyVideo(ProcessingRequest request, MediaInfo actual, VideoConversionSettings settings)
    {
        var issues = new List<ValidationIssue>();
        var input = request.InputInfo;
        var isGif = string.Equals(settings.ContainerFormatId, "gif", StringComparison.OrdinalIgnoreCase);
        if (actual.VideoCodec is null)
            return VerificationResult.Fail("The output contains no video stream.", actual);

        var expectedVideoCodec = string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase)
            ? input?.VideoCodec
            : settings.VideoCodecId;
        if (!isGif && expectedVideoCodec is not null &&
            !string.Equals(actual.VideoCodec, expectedVideoCodec, StringComparison.OrdinalIgnoreCase))
            return VerificationResult.Fail($"The output video codec is {actual.VideoCodec}, expected {expectedVideoCodec}.", actual);

        if (!isGif && !string.Equals(actual.FormatId, settings.ContainerFormatId, StringComparison.OrdinalIgnoreCase))
            return VerificationResult.Fail(
                $"The output container is {actual.FormatId ?? actual.FormatName}, expected {settings.ContainerFormatId}.", actual);

        string? expectedAudio;
        if (string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase))
            expectedAudio = null;
        else if (string.Equals(settings.AudioCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase))
            expectedAudio = input?.AudioCodec;
        else
            expectedAudio = settings.AudioCodecId;
        if (isGif)
        {
            expectedAudio = null;
            if (actual.AudioCodec is not null)
                issues.Add(ValidationIssue.Warning("verify.gif.audio", "The GIF output unexpectedly contains an audio stream."));
        }
        else if (expectedAudio is null && input?.AudioCodec is not null && !string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase))
            issues.Add(ValidationIssue.Warning("verify.audio", "The source had audio but no audio codec was selected."));
        // FF-12: requested audio must be present even when InputInfo is
        // absent (expectedAudio is already null for known audio-less copies).
        if (expectedAudio is not null && actual.AudioCodec is null)
            return VerificationResult.Fail("The output is missing the requested audio stream.", actual);
        if (expectedAudio is not null && actual.AudioCodec is not null &&
            !string.Equals(actual.AudioCodec, expectedAudio, StringComparison.OrdinalIgnoreCase))
            return VerificationResult.Fail($"The output audio codec is {actual.AudioCodec}, expected {expectedAudio}.", actual);
        if (string.Equals(settings.AudioCodecId, FormatIds.None, StringComparison.OrdinalIgnoreCase) && actual.AudioCodec is not null)
            return VerificationResult.Fail("The output unexpectedly contains an audio stream.", actual);

        if (!isGif && input?.DurationSeconds is > 0 && actual.DurationSeconds is > 0)
        {
            var tolerance = Math.Max(2.0, input.DurationSeconds.Value * 0.03);
            if (Math.Abs(input.DurationSeconds.Value - actual.DurationSeconds.Value) > tolerance)
                return VerificationResult.Fail(
                    $"The output duration is {actual.DurationSeconds:0.0}s, expected about {input.DurationSeconds:0.0}s.", actual);
        }

        if (input is { Width: > 0, Height: > 0 } && !string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase))
        {
            var encoderMultiple = settings.VideoEncoderId.Contains("libkvazaar", StringComparison.OrdinalIgnoreCase) ? 8 : 2;
            var (expectedWidth, expectedHeight) = ComputeVideoDimensions(input.Width.Value, input.Height.Value, settings, encoderMultiple);
            if (actual.Width != expectedWidth || actual.Height != expectedHeight)
            {
                // FF-11: an explicitly requested resize (both dimensions)
                // must match exactly — height included. Under
                // ResizeMode.None the expected size is the source size
                // rounded to the encoder multiple, so a difference is a
                // warning (visible, no longer silent), not a failure.
                if (settings.ResizeMode is VideoResizeMode.None)
                    issues.Add(ValidationIssue.Warning("verify.resolution",
                        $"The output is {actual.Width} × {actual.Height}, expected about {expectedWidth} × {expectedHeight} (source size)."));
                else
                    return VerificationResult.Fail(
                        $"The output is {actual.Width} × {actual.Height}, expected {expectedWidth} × {expectedHeight}.", actual);
            }
        }

        if (settings.FrameRate > 0 && actual.FrameRate is > 0 &&
            Math.Abs(actual.FrameRate.Value - settings.FrameRate) > 0.25)
            return VerificationResult.Fail(
                $"The output frame rate is {actual.FrameRate:0.###}, expected {settings.FrameRate:0.###}.", actual);

        if (!isGif && input?.SubtitleStreamCount is > 0 && settings.SubtitleMode != SubtitleMode.Drop &&
            CompatibilityMatrix.ContainerSupportsSubtitles(settings.ContainerFormatId) &&
            (actual.SubtitleStreamCount ?? 0) < input.SubtitleStreamCount)
            issues.Add(ValidationIssue.Warning("verify.subtitles", "Some subtitle streams were not preserved."));

        // B7: when Copy was requested, verify the subtitle codec survived;
        // a different codec means the streams were transcoded (unavoidable
        // for e.g. SubRip into MP4) and must not be reported as a copy.
        if (!isGif && settings.SubtitleMode == SubtitleMode.Copy && input?.SubtitleStreamCount is > 0 &&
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
                issues.Add(ValidationIssue.Warning("verify.subtitles.transcoded",
                    $"Subtitle streams were transcoded to {string.Join("/", actualSubtitles.Distinct(StringComparer.OrdinalIgnoreCase))} " +
                    $"instead of copied (source: {string.Join("/", sourceSubtitles.Distinct(StringComparer.OrdinalIgnoreCase))}); " +
                    "the selected container cannot store the source subtitle codec verbatim."));
        }

        if (!isGif && settings.PreserveChapters && CompatibilityMatrix.ContainerSupportsChapters(settings.ContainerFormatId) &&
            input?.ChapterCount is > 0 && (actual.ChapterCount ?? 0) == 0)
            issues.Add(ValidationIssue.Warning("verify.chapters", "Chapters were not preserved."));

        if (string.Equals(settings.VideoCodecId, FormatIds.Copy, StringComparison.OrdinalIgnoreCase) && input?.VideoCodec is not null &&
            actual.Streams.FirstOrDefault(s => s.Type == "video") is { Profile: not null } actualVideo &&
            input.Streams.FirstOrDefault(s => s.Type == "video") is { Profile: not null } inputVideo &&
            !string.Equals(actualVideo.Profile, inputVideo.Profile, StringComparison.OrdinalIgnoreCase))
            issues.Add(ValidationIssue.Warning("verify.copyprofile", "The stream-copied video profile differs from the source."));

        return new VerificationResult
        {
            IsValid = true,
            Summary = $"{actual.FormatName ?? settings.ContainerFormatId} · {actual.VideoCodec}" +
                      $"{(actual.AudioCodec is null ? "" : " · " + actual.AudioCodec)} · {actual.Width} × {actual.Height} · {actual.DurationSeconds:0.0}s",
            Issues = issues,
            ActualInfo = actual
        };
    }

    public async Task<string?> CreateThumbnailAsync(string inputPath, string outputPath, int maxSize,
        CancellationToken cancellationToken = default)
    {
        if (!_locator.IsAvailable) return null;
        // FF-25: clamp thumbnail size everywhere (was interpolated raw).
        maxSize = Math.Clamp(maxSize, 16, 4096);
        foreach (var seek in new[] { "1", "0" })
        {
            try
            {
                var result = await _processRunner.RunAsync(new ProcessRequest
                {
                    FileName = _locator.FfmpegPath!,
                    Arguments =
                    [
                        "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                        "-ss", seek, "-i", inputPath,
                        "-frames:v", "1", "-an", "-sn",
                        "-vf", $"scale={maxSize}:-2:flags=lanczos",
                        outputPath
                    ],
                    Timeout = TimeSpan.FromSeconds(60),
                    MaxCapturedLines = 40
                }, cancellationToken);
                if (result.Succeeded && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                    return outputPath;
                try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Thumbnail extraction failed for {Path}", inputPath);
                DeletePartialOutput(outputPath);
                return null;
            }
        }

        return null;
    }

    private static string FriendlyError(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var text = string.Join("\n", lines);
        if (text.Contains("Unknown encoder", StringComparison.OrdinalIgnoreCase))
            return "The selected encoder is not available in this FFmpeg build.";
        if (text.Contains("Could not find tag for codec", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("not currently supported in container", StringComparison.OrdinalIgnoreCase))
            return "The selected codec is not compatible with the output container.";
        if (text.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            return "The output file could not be written. Check folder permissions.";
        if (text.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase))
            return "A source file or folder could not be found.";
        if (text.Contains("Invalid argument", StringComparison.OrdinalIgnoreCase))
            return "FFmpeg rejected one of the selected settings.";
        if (text.Contains("Error while opening encoder", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Cannot load", StringComparison.OrdinalIgnoreCase))
            return "The selected encoder could not be initialized. Try another encoder or the CPU path.";
        if (text.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Stream map", StringComparison.OrdinalIgnoreCase) && text.Contains("matches no streams", StringComparison.OrdinalIgnoreCase))
            return "The requested stream is not present in the source file.";
        var last = lines.LastOrDefault();
        return string.IsNullOrWhiteSpace(last) ? "FFmpeg could not complete the conversion." : last;
    }
}

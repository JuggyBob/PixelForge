// Stable Diffusion (sd.cpp) engine: drives a warm, loopback-only
// sd-server.exe through its native async API (POST /sdcpp/v1/img_gen,
// poll GET /sdcpp/v1/jobs/{id}, cancel POST /sdcpp/v1/jobs/{id}/cancel).
// The server is session-managed per (runtime, model, components, backend)
// with refcounting and idle eviction; see SdServerSession.cs. JobService
// already serializes generation jobs onto one GPU slot, and the session
// gate keeps direct engine calls serialized as well, so a generation never
// overlaps another server's model load.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImageMagick;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Constants;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Engines.StableDiffusion;

public sealed class StableDiffusionEngine : IProcessingEngine, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    // IMG-14: upper bound for any single extended-canvas dimension.
    internal const int MaxCanvasDimension = 4096;
    // IMG-02: overall generation deadline and retryable-poll-error budget so
    // an unrecognised or persistently failing server state can never hang
    // the job (and its single generation slot) forever.
    private static readonly TimeSpan GenerationPollDeadline = TimeSpan.FromMinutes(30);
    private const int MaxConsecutivePollErrors = 240; // ~60s at the 250ms poll interval
    // IMG-03: a single status poll must never block on the HttpClient-wide
    // 10-minute timeout. Status polls are cheap GETs that answer promptly
    // even mid-generation (verified live on 9e2415c), so 30s is generous;
    // a poll that exceeds it counts as a poll error, and the outage budget
    // below caps the total time without one good poll at ~60s instead of
    // 240 slow timeouts.
    private static readonly TimeSpan PollRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollOutageBudget = TimeSpan.FromSeconds(60);

    private readonly ISdCppRuntimeManager _runtimes;
    private readonly ISdImageModelManager _sdModels;
    private readonly ILogger<StableDiffusionEngine> _logger;
    private readonly ISettingsService? _settings;
    private readonly SdServerSessionManager _sessions;
    private bool _disposed;

    public StableDiffusionEngine(
        ISdCppRuntimeManager runtimes,
        ISdImageModelManager sdModels,
        ILogger<StableDiffusionEngine> logger,
        ISettingsService? settings = null)
    {
        _runtimes = runtimes ?? throw new ArgumentNullException(nameof(runtimes));
        _sdModels = sdModels ?? throw new ArgumentNullException(nameof(sdModels));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings;
        EnsureMagickInitialized();
        _sessions = new SdServerSessionManager(logger);
    }

    public string Id => EngineIds.ImageGeneration;
    public string DisplayName => "Stable Diffusion (sd.cpp)";
    public IReadOnlyList<MediaCategory> Categories => [MediaCategory.Image];

    // IMG-20: single-sourced in Domain.Constants.ImageLimits.
    private static void EnsureMagickInitialized() => ImageLimits.EnsureMagickConfigured(() =>
    {
        ResourceLimits.Memory = ImageLimits.MagickMemoryLimitBytes;
        ResourceLimits.Disk = ImageLimits.MagickDiskLimitBytes;
        ResourceLimits.Thread = ImageLimits.MagickThreadLimit;
        ResourceLimits.Width = (ulong)ImageLimits.MagickWidthLimit;
        ResourceLimits.Height = (ulong)ImageLimits.MagickHeightLimit;
    });

    public Task<EngineCapability> ProbeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Probe never starts the server and never touches downloads: it
            // only reads the runtime manager's cached install state.
            InstalledSdCppRuntime? runtime = null;
            try
            {
                runtime = _runtimes.GetInstalled();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the installed sd.cpp runtime during probe");
            }

            // IMG-17: advertise exactly the formats the write path can
            // honor (IsSupportedOutputFormat), no more, no fewer.
            var formats = new List<MediaFormat>
            {
                FormatCatalog.Png.ToMediaFormat(Id, canRead: false, canWrite: true),
                FormatCatalog.Jpeg.ToMediaFormat(Id, canRead: false, canWrite: true),
                FormatCatalog.WebP.ToMediaFormat(Id, canRead: false, canWrite: true),
                FormatCatalog.Tiff.ToMediaFormat(Id, canRead: false, canWrite: true),
                FormatCatalog.Bmp.ToMediaFormat(Id, canRead: false, canWrite: true),
                FormatCatalog.Gif.ToMediaFormat(Id, canRead: false, canWrite: true)
            };

            return Task.FromResult(new EngineCapability
            {
                EngineId = Id,
                DisplayName = DisplayName,
                Version = runtime?.Descriptor.Version ?? "sd.cpp (runtime not installed)",
                // IMG-06: only claim availability when a valid, executable
                // runtime is actually installed; never start the server here.
                IsAvailable = runtime is { IsValid: true } && File.Exists(runtime.ExecutablePath),
                Formats = formats,
                ExecutionProviders = [ProviderForRuntime(runtime)]
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stable Diffusion engine probe failed");
            return Task.FromResult(new EngineCapability
            {
                EngineId = Id,
                DisplayName = DisplayName,
                IsAvailable = false,
                Error = ex.Message
            });
        }
    }

    private static ExecutionProviderInfo ProviderForRuntime(InstalledSdCppRuntime? runtime)
    {
        if (runtime is null || !runtime.IsValid || !File.Exists(runtime.ExecutablePath))
        {
            return new ExecutionProviderInfo
            {
                Kind = ExecutionProviderKind.Cpu,
                DisplayName = "CPU",
                // IMG-06: no valid runtime -> not available (was: always true).
                IsAvailable = false,
                Details = runtime is null
                    ? "Install the sd.cpp runtime from AI Images to enable GPU generation."
                    : "The installed sd.cpp runtime is invalid or its executable is missing. Reinstall it from AI Images."
            };
        }

        var token = SdServerSession.BackendToken(runtime.Descriptor.Id);
        // ExecutionProviderKind has no CUDA/ROCm member. Those backends are
        // reported as Auto with an explicit display name rather than
        // falsely claiming DirectML or Vulkan execution.
        var (kind, label) = token switch
        {
            "cpu" => (ExecutionProviderKind.Cpu, "CPU (sd.cpp)"),
            "vulkan" => (ExecutionProviderKind.Vulkan, "Vulkan (sd.cpp)"),
            "cuda12" => (ExecutionProviderKind.Auto, "CUDA 12 (sd.cpp)"),
            "rocm" => (ExecutionProviderKind.Auto, "ROCm (sd.cpp)"),
            _ => (ExecutionProviderKind.Auto, token + " (sd.cpp)")
        };
        return new ExecutionProviderInfo
        {
            Kind = kind,
            DisplayName = label,
            IsAvailable = true,
            DeviceName = runtime.Descriptor.Name,
            Details = runtime.Descriptor.Name
        };
    }

    public Task<MediaInfo?> TryInspectAsync(string path, MediaCategory? categoryHint = null,
        CancellationToken cancellationToken = default)
    {
        // Generation jobs run on placeholder inputs (see JobService), so
        // there is no generated file to inspect here.
        return Task.FromResult<MediaInfo?>(null);
    }

    public Task<string?> CreateThumbnailAsync(string inputPath, string outputPath, int maxSize,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<string?>(null);
    }

    public async Task<ValidationResult> ValidateAsync(ProcessingRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Operation != OperationKind.GenerateImage
            || request.Settings is not ImageGenerationSettings settings)
        {
            return ValidationResult.Failure("image.generation.settings",
                "The Stable Diffusion engine only supports image generation.");
        }

        var issues = new List<ValidationIssue>();

        if (string.IsNullOrWhiteSpace(settings.Prompt))
            issues.Add(ValidationIssue.Error("image.generation.prompt",
                "Enter a prompt describing the image to generate.", "Prompt"));

        InstalledSdCppRuntime? runtime = null;
        try
        {
            runtime = _runtimes.GetInstalled();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the installed sd.cpp runtime during validation");
        }
        if (runtime is null)
            issues.Add(ValidationIssue.Error("image.generation.runtime.missing",
                "The stable-diffusion.cpp runtime is not installed. Install it from AI Images before generating images.",
                "Runtime"));

        if (string.IsNullOrWhiteSpace(settings.ModelId))
        {
            issues.Add(ValidationIssue.Error("image.generation.model.required",
                "Choose an installed image generation model.", "ModelId"));
        }
        else
        {
            InstalledSdModel? model = null;
            string? resolveError = null;
            try
            {
                model = await _sdModels.ResolveModelAsync(settings.ModelId, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                resolveError = ex.Message;
            }

            if (model is null)
            {
                issues.Add(ValidationIssue.Error("image.generation.model.missing",
                    "The selected image generation model is not installed. Open AI Images to download a model.",
                    "ModelId", resolveError));
            }
            else if (!model.IsValid)
            {
                issues.Add(ValidationIssue.Error("image.generation.model.invalid",
                    "The selected image generation model failed validation.",
                    "ModelId", model.ValidationError));
            }
        }

        if (settings.Width is < 256 or > 4096 || settings.Width % 8 != 0)
            issues.Add(ValidationIssue.Error("image.generation.width",
                "Width must be between 256 and 4096 pixels and a multiple of 8.", "Width"));
        if (settings.Height is < 256 or > 4096 || settings.Height % 8 != 0)
            issues.Add(ValidationIssue.Error("image.generation.height",
                "Height must be between 256 and 4096 pixels and a multiple of 8.", "Height"));
        if (settings.Steps is < 1 or > 150)
            issues.Add(ValidationIssue.Error("image.generation.steps",
                "Steps must be between 1 and 150.", "Steps"));
        if (!(settings.Guidance >= 0 && settings.Guidance <= 30))
            issues.Add(ValidationIssue.Error("image.generation.guidance",
                "Guidance must be between 0 and 30.", "Guidance"));
        if (settings.BatchCount is < 1 or > 16)
            issues.Add(ValidationIssue.Error("image.generation.batch",
                "Batch count must be between 1 and 16.", "BatchCount"));
        if (settings.Mode != GenerationMode.Create && !(settings.Strength >= 0 && settings.Strength <= 1))
            issues.Add(ValidationIssue.Error("image.generation.strength",
                "Strength must be between 0 and 1.", "Strength"));

        if (settings.Mode is GenerationMode.Edit or GenerationMode.Transform
            or GenerationMode.Inpaint or GenerationMode.Extend)
        {
            if (string.IsNullOrWhiteSpace(request.InputPath) || !File.Exists(request.InputPath))
            {
                issues.Add(ValidationIssue.Error("image.generation.input.missing",
                    string.IsNullOrWhiteSpace(request.InputPath)
                        ? "Choose a source image for this generation mode."
                        : Path.GetFileName(request.InputPath) + " no longer exists.",
                    "InputPath"));
            }
        }

        if (settings.Mode == GenerationMode.Inpaint)
        {
            if (string.IsNullOrWhiteSpace(settings.MaskPath))
                issues.Add(ValidationIssue.Error("image.generation.mask.required",
                    "Paint or choose a mask image for inpainting.", "MaskPath"));
            else if (!File.Exists(settings.MaskPath))
                issues.Add(ValidationIssue.Error("image.generation.mask.missing",
                    Path.GetFileName(settings.MaskPath) + " no longer exists.", "MaskPath"));
        }

        if (settings.Mode == GenerationMode.Reference)
        {
            if (settings.ReferenceImagePaths is null or { Count: 0 })
            {
                issues.Add(ValidationIssue.Error("image.generation.reference.required",
                    "Add at least one reference image.", "ReferenceImagePaths"));
            }
            else
            {
                foreach (var referencePath in settings.ReferenceImagePaths)
                {
                    if (string.IsNullOrWhiteSpace(referencePath) || !File.Exists(referencePath))
                    {
                        issues.Add(ValidationIssue.Error("image.generation.reference.missing",
                            Path.GetFileName(referencePath ?? "") + " no longer exists.",
                            "ReferenceImagePaths"));
                    }
                }
            }
        }

        if (settings.Mode == GenerationMode.Extend)
        {
            if (settings.ExtendLeft <= 0 && settings.ExtendRight <= 0
                && settings.ExtendTop <= 0 && settings.ExtendBottom <= 0)
            {
                issues.Add(ValidationIssue.Error("image.generation.extend.required",
                    "Choose how far to extend the image on at least one side.", "ExtendLeft"));
            }
            if (settings.ExtendLeft < 0 || settings.ExtendRight < 0
                || settings.ExtendTop < 0 || settings.ExtendBottom < 0)
            {
                issues.Add(ValidationIssue.Error("image.generation.extend.invalid",
                    "Extend amounts cannot be negative."));
            }
            // IMG-14: cap the extended canvas before allocation. Each side
            // is capped, and the resulting canvas (source pinged from the
            // input file when available) must stay within the same bound
            // as generated dimensions.
            if (settings.ExtendLeft > MaxCanvasDimension || settings.ExtendRight > MaxCanvasDimension
                || settings.ExtendTop > MaxCanvasDimension || settings.ExtendBottom > MaxCanvasDimension)
            {
                issues.Add(ValidationIssue.Error("image.generation.extend.tooLarge",
                    $"Each extend amount must be at most {MaxCanvasDimension} pixels.", "ExtendLeft"));
            }
            else if (!string.IsNullOrWhiteSpace(request.InputPath) && File.Exists(request.InputPath))
            {
                try
                {
                    var sourceInfo = new MagickImageInfo(request.InputPath);
                    var canvasWidth = (long)sourceInfo.Width + settings.ExtendLeft + settings.ExtendRight;
                    var canvasHeight = (long)sourceInfo.Height + settings.ExtendTop + settings.ExtendBottom;
                    if (canvasWidth > MaxCanvasDimension || canvasHeight > MaxCanvasDimension)
                    {
                        issues.Add(ValidationIssue.Error("image.generation.extend.tooLarge",
                            $"The extended canvas ({canvasWidth}x{canvasHeight}) exceeds the {MaxCanvasDimension} pixel limit. Reduce the extend amounts or resize the source first.",
                            "ExtendLeft"));
                    }
                }
                catch
                {
                    // Unreadable source: ProcessAsync surfaces the decode error.
                }
            }
        }

        return new ValidationResult { Issues = issues };
    }

    public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (request.Settings is not ImageGenerationSettings settings)
            return ProcessingResult.Fail("The image generation settings are invalid.", duration: stopwatch.Elapsed);
        if (_disposed)
            return ProcessingResult.Fail("The Stable Diffusion engine has been disposed.", duration: stopwatch.Elapsed);

        // IMG-05: fail fast on formats the write path cannot honor instead
        // of generating first and mislabelling a PNG payload afterwards.
        if (!IsSupportedOutputFormat(settings.OutputFormatId))
        {
            return ProcessingResult.Fail(
                $"The output format '{settings.OutputFormatId}' is not supported for generated images. Use PNG, JPG, WebP, TIFF, BMP, or GIF.",
                duration: stopwatch.Elapsed) with { ModelId = settings.ModelId };
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var model = await _sdModels.ResolveModelAsync(settings.ModelId, cancellationToken);
            if (model is null)
            {
                return ProcessingResult.Fail(
                    "Image generation model '" + settings.ModelId + "' is not installed.",
                    duration: stopwatch.Elapsed) with { ModelId = settings.ModelId };
            }

            var selectedRuntime = _runtimes.GetInstalled();
            if (selectedRuntime is null)
            {
                return ProcessingResult.Fail(
                    "sd.cpp runtime not installed. Install the stable-diffusion.cpp runtime from AI Images before generating images.",
                    duration: stopwatch.Elapsed) with { ModelId = settings.ModelId };
            }

            // SDR-01: never launch on cached startup validity; re-verify the
            // integrity manifest immediately before execution (mirrors the
            // llama.cpp OCR path).
            var runtime = await _runtimes.ValidateAsync(selectedRuntime.Descriptor.Id, cancellationToken);
            if (runtime is null || !runtime.IsValid)
            {
                return ProcessingResult.Fail(
                    "The sd.cpp runtime failed its integrity check and will not be started. Reinstall it from AI Images.",
                    runtime?.ValidationError, stopwatch.Elapsed) with { ModelId = settings.ModelId };
            }

            if (!File.Exists(runtime.ExecutablePath))
            {
                return FailWithTelemetry(
                    "sd.cpp runtime executable was not found at '" + runtime.ExecutablePath + "'.",
                    null, runtime, settings, stopwatch.Elapsed);
            }

            progress.Report(ProcessingProgress.Percent(0.01, "Preparing generation request."));
            byte[]? initBytes = null;
            byte[]? maskBytes = null;
            IReadOnlyList<byte[]> refBytes = [];
            var effectiveWidth = settings.Width;
            var effectiveHeight = settings.Height;

            switch (settings.Mode)
            {
                case GenerationMode.Edit:
                case GenerationMode.Transform:
                    initBytes = await File.ReadAllBytesAsync(request.InputPath, cancellationToken);
                    // IMG-14: transcode any container (AVIF/HEIC/TIFF/WebP…)
                    // to PNG before sending; sd-server's loader is not a
                    // generic container reader. Decode failures fall back
                    // to the raw bytes so server-side formats Magick cannot
                    // read still reach the server (which errors clearly).
                    initBytes = TranscodeToPng(initBytes, autoOrient: false);
                    (initBytes, effectiveWidth, effectiveHeight) = PadToMultipleOfEight(initBytes, settings, isMask: false);
                    break;
                case GenerationMode.Inpaint:
                    initBytes = await File.ReadAllBytesAsync(request.InputPath, cancellationToken);
                    // IMG-14/N-01: transcode to PNG, orienting EXIF-rotated
                    // sources first (presentation masks are exported in
                    // oriented space, so dims must match after orienting).
                    initBytes = TranscodeToPng(initBytes, autoOrient: true);
                    maskBytes = await File.ReadAllBytesAsync(settings.MaskPath, cancellationToken);
                    maskBytes = TranscodeToPng(maskBytes, autoOrient: false);
                    var inpaintDims = ProbeDimensions(initBytes, settings);
                    effectiveWidth = inpaintDims.Width;
                    effectiveHeight = inpaintDims.Height;
                    // CAI-01: the mask is sent verbatim; a size mismatch would
                    // silently repaint the wrong region on the server.
                    var maskDims = ProbeDimensions(maskBytes, settings);
                    if (maskDims.Width != inpaintDims.Width || maskDims.Height != inpaintDims.Height)
                    {
                        return FailWithTelemetry(
                            "The inpaint mask (" + maskDims.Width + "x" + maskDims.Height + ") does not match the source image ("
                            + inpaintDims.Width + "x" + inpaintDims.Height + "). Repaint the mask.",
                            null, runtime, settings, stopwatch.Elapsed);
                    }
                    // IMG-14: pad init + mask to a multiple of 8 (mask border
                    // pads white = regenerate, init border pads edge colour).
                    (initBytes, effectiveWidth, effectiveHeight) = PadToMultipleOfEight(initBytes, settings, isMask: false);
                    (maskBytes, _, _) = PadToMultipleOfEight(maskBytes, settings, isMask: true);
                    break;
                case GenerationMode.Extend:
                    var sourceBytes = await File.ReadAllBytesAsync(request.InputPath, cancellationToken);
                    // Task.Run abandon-not-stop (IMG-10): the token stops the
                    // await, but an already-running canvas build finishes in
                    // the background; its result is simply discarded.
                    var (canvasBytes, extendedMaskBytes, canvasWidth, canvasHeight) = await Task.Run(
                        () => PrepareExtendedCanvas(sourceBytes, settings), cancellationToken);
                    (canvasBytes, effectiveWidth, effectiveHeight) = PadToMultipleOfEight(canvasBytes, settings, isMask: false);
                    (extendedMaskBytes, _, _) = PadToMultipleOfEight(extendedMaskBytes, settings, isMask: true);
                    initBytes = canvasBytes;
                    maskBytes = extendedMaskBytes;
                    break;
                case GenerationMode.Reference:
                    var refs = new List<byte[]>();
                    IReadOnlyList<string> referencePaths = settings.ReferenceImagePaths ?? Array.Empty<string>();
                    foreach (var referencePath in referencePaths)
                    {
                        // IMG-14: transcode reference containers to PNG too.
                        var refBytesRaw = await File.ReadAllBytesAsync(referencePath, cancellationToken);
                        refs.Add(TranscodeToPng(refBytesRaw, autoOrient: false));
                    }
                    refBytes = refs;
                    break;
                default:
                    break;
            }

            var placeholderOffset = GetPlaceholderSeedOffset(request.InputPath);
            var generationRequest = BuildGenerationRequest(
                settings, initBytes, maskBytes, refBytes, effectiveWidth, effectiveHeight,
                seedOverride: placeholderOffset is > 0 && settings.Seed >= 0
                    ? settings.Seed + placeholderOffset.Value
                    : null,
                modelArchitecture: SdServerSession.DetectArchitectureHint(model));
            var sessionKey = SdServerSession.BuildCacheKey(runtime, model);
            progress.Report(ProcessingProgress.Percent(0.03, "Starting sd.cpp server."));

            SdServerSession session;
            try
            {
                // Report loading progress while the server starts instead of
                // sitting silent at 3% for the whole cold model load (which
                // can take minutes for multi-GB bundles on the versions
                // that load eagerly at startup). A warm-session reuse
                // completes immediately and reports nothing extra.
                var acquireTask = _sessions.AcquireAsync(
                    sessionKey,
                    acquireCt => SdServerSession.StartAsync(runtime, model, _logger, acquireCt),
                    cancellationToken);
                var loadStopwatch = Stopwatch.StartNew();
                try
                {
                    while (!acquireTask.IsCompleted)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress.Report(ProcessingProgress.Percent(
                            LoadingPhaseFraction(loadStopwatch.Elapsed),
                            "Loading model on the sd.cpp server... (" + FormatElapsed(loadStopwatch.Elapsed) + ")"));
                        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Observe the abandoned acquisition so its gate/session
                    // lease is released instead of leaking a warm server.
                    try { _sessions.Release(await acquireTask); } catch { }
                    throw;
                }
                session = await acquireTask;
                if (session.SupportsProjPreview)
                    generationRequest["preview"] = "proj";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Load failures must surface the server's own log tail (the
                // StartAsync exception message embeds it), not the generic
                // generation-failure summary used for in-flight errors.
                _logger.LogError(ex, "sd.cpp server failed to start for model {ModelId}", settings.ModelId);
                stopwatch.Stop();
                return FailWithTelemetry(
                    "The sd.cpp server failed to start for the selected model.",
                    ex.Message, runtime, settings, stopwatch.Elapsed);
            }
            try
            {
                return await GenerateWithSessionAsync(
                    session, generationRequest, settings, request, runtime, progress, stopwatch, cancellationToken);
            }
            finally
            {
                _sessions.Release(session);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stable Diffusion generation failed for model {ModelId}", settings.ModelId);
            stopwatch.Stop();
            return ProcessingResult.Fail("Stable Diffusion generation failed.", ex.ToString(), stopwatch.Elapsed)
                with { ModelId = settings.ModelId };
        }
    }

    private async Task<ProcessingResult> GenerateWithSessionAsync(
        SdServerSession session,
        JsonObject generationRequest,
        ImageGenerationSettings settings,
        ProcessingRequest request,
        InstalledSdCppRuntime runtime,
        IProgress<ProcessingProgress> progress,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var http = session.Client;
        string? submittedJobId = null;
        try
        {
            progress.Report(ProcessingProgress.Percent(0.06, "Sending generation request to the sd.cpp server."));
            using var content = new StringContent(generationRequest.ToJsonString(), Encoding.UTF8, "application/json");
            HttpResponseMessage submit;
            string submitBody;
            try
            {
                submit = await http.PostAsync("/sdcpp/v1/img_gen", content, cancellationToken);
                submitBody = await submit.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient timeout (not user cancellation): fail with the
                // server log tail instead of the generic outer handler.
                return FailWithTelemetry(
                    "Submitting the generation request to the sd.cpp server timed out.",
                    session.LogTail, runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
            }
            using var submitResponse = submit;
            if (!submit.IsSuccessStatusCode)
            {
                return FailWithTelemetry(
                    "The sd.cpp server rejected the generation request (HTTP " + (int)submit.StatusCode + ").",
                    Truncate(submitBody, 2000), runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
            }

            var jobId = ParseJobId(submitBody);
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return FailWithTelemetry(
                    "The sd.cpp server did not return a job id for the generation request.",
                    Truncate(submitBody, 2000), runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
            }

            submittedJobId = jobId;

            byte[]? imageBytes = null;
            var pollDeadline = DateTime.UtcNow + GenerationPollDeadline;
            var consecutivePollErrors = 0;
            // IMG-02/03 progress state: last server-reported stage/status and
            // the monotonic generation fraction floor, so null-progress
            // polls (loading/waiting stages carry completed=null) still
            // report a moving percentage with stage + elapsed instead of
            // silence or a frozen indeterminate value.
            var generationStopwatch = Stopwatch.StartNew();
            var generationFloor = 0.06;
            string? lastPreviewBase64 = null;
            var lastStatus = (string?)null;
            var lastStage = (string?)null;
            var lastGoodPollAt = DateTime.UtcNow;
            while (imageBytes is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > pollDeadline)
                {
                    // IMG-07: await the bounded cancel before releasing the
                    // session; evict the warm server if unconfirmed.
                    var cancelConfirmed = await session.TryCancelJobAsync(jobId);
                    if (!cancelConfirmed)
                        _sessions.Evict(session);
                    return FailWithTelemetry(
                        "The sd.cpp server did not finish generation job '" + jobId + "' within "
                        + (int)GenerationPollDeadline.TotalMinutes + " minutes; the request was cancelled."
                        + (cancelConfirmed ? "" : " The server did not confirm the cancellation, so the warm session was discarded."),
                        session.LogTail, runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
                }
                if (session.HasExited)
                {
                    return FailWithTelemetry("The sd.cpp server exited during generation.",
                        session.LogTail, runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
                }

                string pollBody;
                try
                {
                    using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    pollCts.CancelAfter(PollRequestTimeout);
                    using var poll = await http.GetAsync(
                        "/sdcpp/v1/jobs/" + Uri.EscapeDataString(jobId), pollCts.Token);
                    pollBody = await poll.Content.ReadAsStringAsync(pollCts.Token);
                    if (!poll.IsSuccessStatusCode)
                    {
                        return FailWithTelemetry(
                            "The sd.cpp server returned HTTP " + (int)poll.StatusCode
                            + " while polling generation job '" + jobId + "'.",
                            Truncate(pollBody, 2000), runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    // Includes the per-poll timeout above (TaskCanceledException
                    // from our linked CTS, not the caller's token).
                    consecutivePollErrors++;
                    var outage = DateTime.UtcNow - lastGoodPollAt;
                    if (consecutivePollErrors >= MaxConsecutivePollErrors || outage >= PollOutageBudget)
                    {
                        return FailWithTelemetry(
                            "Polling sd.cpp generation job '" + jobId + "' failed repeatedly ("
                            + consecutivePollErrors + " consecutive errors, no successful poll for "
                            + FormatElapsed(outage) + ").",
                            Truncate(ex.Message + Environment.NewLine + session.LogTail, 4000),
                            runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
                    }
                    _logger.LogDebug(ex, "Polling sd.cpp job {JobId} failed; retrying ({Elapsed})", jobId, FormatElapsed(generationStopwatch.Elapsed));
                    progress.Report(ProcessingProgress.Percent(
                        generationFloor,
                        DescribeStage(lastStage, lastStatus) + "... retrying poll ("
                        + FormatElapsed(generationStopwatch.Elapsed) + ")",
                        previewBase64: lastPreviewBase64));
                    await Task.Delay(PollInterval, cancellationToken);
                    continue;
                }

                JsonDocument parsed;
                try
                {
                    parsed = JsonDocument.Parse(pollBody);
                }
                catch (JsonException)
                {
                    consecutivePollErrors++;
                    if (consecutivePollErrors >= MaxConsecutivePollErrors)
                    {
                        return FailWithTelemetry(
                            "The sd.cpp server returned unparsable job status repeatedly while polling generation job '" + jobId + "'.",
                            Truncate(pollBody, 2000), runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
                    }
                    progress.Report(ProcessingProgress.Percent(
                        generationFloor,
                        DescribeStage(lastStage, lastStatus) + "... waiting for the sd.cpp server to report progress ("
                        + FormatElapsed(generationStopwatch.Elapsed) + ")"));
                    await Task.Delay(PollInterval, cancellationToken);
                    continue;
                }

                consecutivePollErrors = 0;
                lastGoodPollAt = DateTime.UtcNow;
                using (parsed)
                {
                    var root = parsed.RootElement;
                    var status = LooseScalarString(root, "status")?.Trim().ToLowerInvariant() ?? "";
                    switch (status)
                    {
                        case "completed":
                        case "complete":
                        case "succeeded":
                        case "success":
                        case "done":
                            imageBytes = ExtractImageBytes(root);
                            if (imageBytes is null && TryExtractImageUrl(root, out var imageUrl) && imageUrl is not null)
                            {
                                // IMG-13: URL-form results (relative to this
                                // loopback server or absolute) are fetched
                                // with the session client (carries our key).
                                imageBytes = await DownloadImageUrlAsync(http, imageUrl, cancellationToken);
                            }
                            if (imageBytes is null)
                            {
                                return FailWithTelemetry(
                                    "The sd.cpp server completed generation job '" + jobId + "' without image data.",
                                    Truncate(pollBody, 2000), runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
                            }
                            break;
                        case "failed":
                        case "fail":
                        case "error":
                        case "errored":
                            return FailWithTelemetry(
                                ExtractErrorMessage(root, "sd.cpp generation failed."),
                                Truncate(pollBody, 2000), runtime, settings, stopwatch.Elapsed, session.ReportedBackend);
                        case "cancelled":
                        case "canceled":
                        case "cancel":
                            throw new OperationCanceledException(cancellationToken);
                        default:
                            var stage = ExtractStage(root);
                            if (status.Length > 0)
                                lastStatus = status;
                            if (!string.IsNullOrWhiteSpace(stage))
                                lastStage = stage;
                            var fraction = TryProgressFraction(root);
                            var previewBase64 = TryPreviewBase64(root);
                            if (previewBase64 is not null)
                                lastPreviewBase64 = previewBase64;
                            var mapped = MapGenerationFraction(lastStage, fraction, generationStopwatch.Elapsed);
                            if (mapped > generationFloor)
                                generationFloor = mapped;
                            // Post-sampling "loading" polls on 9e2415c are the
                            // VAE tensor load/decode (both live probes), so
                            // describe them as decoding once sampling is done.
                            var describeStage = string.Equals(lastStage, "loading", StringComparison.OrdinalIgnoreCase)
                                && generationFloor > 0.80 ? "decoding" : lastStage;
                            progress.Report(ProcessingProgress.Percent(
                                generationFloor,
                                DescribeStage(describeStage, lastStatus) + "... "
                                + (int)Math.Round(generationFloor * 100) + "% (elapsed "
                                + FormatElapsed(generationStopwatch.Elapsed) + ")",
                                previewBase64: lastPreviewBase64));
                            break;
                    }
                }

                if (imageBytes is null)
                    await Task.Delay(PollInterval, cancellationToken);
            }

            progress.Report(ProcessingProgress.Percent(0.92, "Writing generated image."));
            var outputFormat = !string.IsNullOrWhiteSpace(request.OutputFormatId)
                ? request.OutputFormatId
                : settings.OutputFormatId;
            await WriteGeneratedImageAsync(imageBytes, request.TempOutputPath, outputFormat, cancellationToken);
            ApplyHiddenAttributeIfRequested(request.TempOutputPath, settings.HideOutputFiles);

            var verification = await VerifyOutputAsync(request, request.TempOutputPath, cancellationToken);
            stopwatch.Stop();
            if (!verification.IsValid)
            {
                return ProcessingResult.Fail(verification.Summary, verification.Details, stopwatch.Elapsed)
                    with
                    {
                        ModelId = settings.ModelId,
                        ActualProvider = ActualProviderFor(session, runtime),
                        RuntimeVersion = runtime.Descriptor.Version,
                        RequestedProvider = settings.ExecutionProvider.ToString()
                    };
            }

            progress.Report(ProcessingProgress.Percent(1, "Done"));
            var warnings = settings.BatchCount > 1
                ? new[] { "Batch count is greater than 1; generation runs one image per job item (server batch locked to 1), so no generated images are silently dropped. Use multiple job items for multiple images." }
                : null;
            var outputBytes = new FileInfo(request.TempOutputPath).Length;
            return ProcessingResult.Ok(
                    request.TempOutputPath, verification.ActualInfo, outputBytes, stopwatch.Elapsed, verification, warnings)
                with
                {
                    ModelId = settings.ModelId,
                    ActualProvider = ActualProviderFor(session, runtime),
                    RuntimeVersion = runtime.Descriptor.Version,
                    RequestedProvider = settings.ExecutionProvider.ToString()
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // IMG-07: await the bounded (10s, own-token) cancel BEFORE
            // ProcessAsync releases the lease; on an unconfirmed cancel
            // evict the warm session instead of reusing it while the job
            // may still be running server-side.
            if (submittedJobId is not null)
            {
                var confirmed = await session.TryCancelJobAsync(submittedJobId);
                if (!confirmed)
                    _sessions.Evict(session);
            }
            throw;
        }
    }

    // IMG-06: prefer the backend the server reported about itself; fall
    // back to the descriptor token only when no server session ran (or it
    // reported nothing), never presenting the guess as a measured fact
    // when a reported value exists.
    private static string ActualProviderFor(SdServerSession session, InstalledSdCppRuntime runtime) =>
        !string.IsNullOrWhiteSpace(session.ReportedBackend)
            ? session.ReportedBackend!
            : SdServerSession.BackendToken(runtime.Descriptor.Id);

    private static ProcessingResult FailWithTelemetry(
        string error, string? details, InstalledSdCppRuntime runtime,
        ImageGenerationSettings settings, TimeSpan duration, string? reportedBackend = null) =>
        ProcessingResult.Fail(error, details, duration) with
        {
            ModelId = settings.ModelId,
            ActualProvider = !string.IsNullOrWhiteSpace(reportedBackend)
                ? reportedBackend!
                : SdServerSession.BackendToken(runtime.Descriptor.Id),
            RuntimeVersion = runtime.Descriptor.Version,
            RequestedProvider = settings.ExecutionProvider.ToString()
        };

    /// <summary>
    /// Pipeline generation placeholders are named "slug-NNN.gen.txt" (one per
    /// requested image, APP-JOB-01). Returns the zero-based placeholder index
    /// so a fixed seed can be offset per requested image, keeping each image
    /// distinct yet reproducible. Returns null for ordinary inputs (direct
    /// generation placeholders never use the .gen.txt pipeline convention).
    /// </summary>
    internal static long? GetPlaceholderSeedOffset(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath)) return null;
        var name = Path.GetFileName(inputPath);
        const string suffix = ".gen.txt";
        if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var stem = name[..^suffix.Length];
        if (stem.Length < 4 || stem[^4] != '-') return null;
        if (!int.TryParse(stem.AsSpan(stem.Length - 3), out var index) || index < 1) return null;
        return index - 1;
    }

    /// <summary>
    /// Builds the POST /sdcpp/v1/img_gen payload. Pure and testable:
    /// init_image/mask_image/ref_images are emitted when bytes are supplied,
    /// strength follows the mode (settings.Strength for Edit/Transform/
    /// Inpaint, forced 1.0 for Extend whose mask region must be fully
    /// regenerated, omitted for Create/Reference), and sample_params always
    /// carries sample_steps plus a guidance object (txt_cfg only) whenever
    /// Guidance is finite and >= 0 (0 included, IMG-13). Width/height default to the settings and are
    /// overridden by the caller with the effective output size (init-image
    /// or extended-canvas dimensions) for image modes. Output is always
    /// PNG; format conversion happens locally after generation.
    /// Z-Image Turbo is a distilled single-guidance model: upstream runs it
    /// at --cfg-scale 1.0, and live probes show a conventional txt_cfg (e.g.
    /// the 7.0 default) produces a degraded image while txt_cfg 1.0 at the
    /// user's step count is clean, so modelArchitecture "z-image" forces
    /// txt_cfg 1.0 regardless of settings.Guidance.
    /// </summary>
    // Step-preview extraction (sd-server poll "preview" field populated
    // when the request asked for preview mode "proj"): { "preview": { "b64_json": "..." } }.
    internal static string? TryPreviewBase64(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "preview", StringComparison.OrdinalIgnoreCase) ||
                property.Value.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var inner in property.Value.EnumerateObject())
            {
                if (string.Equals(inner.Name, "b64_json", StringComparison.OrdinalIgnoreCase) &&
                    inner.Value.ValueKind == JsonValueKind.String)
                {
                    var value = inner.Value.GetString();
                    return string.IsNullOrWhiteSpace(value) ? null : value;
                }
            }
        }
        return null;
    }

    internal static JsonObject BuildGenerationRequest(
        ImageGenerationSettings settings,
        byte[]? initImageBytes,
        byte[]? maskImageBytes,
        IReadOnlyList<byte[]>? refImageBytes,
        int? width = null,
        int? height = null,
        long? seedOverride = null,
        string? modelArchitecture = null)
    {
        var generationRequest = new JsonObject
        {
            ["prompt"] = settings.Prompt ?? "",
            ["negative_prompt"] = settings.NegativePrompt ?? "",
            ["width"] = width ?? settings.Width,
            ["height"] = height ?? settings.Height,
            ["seed"] = seedOverride ?? (settings.Seed < 0 ? -1L : settings.Seed),
            // IMG-13: one job item writes exactly one file, so the server
            // batch is locked to 1 - a larger batch would silently drop
            // images 2..n. BatchCount>1 is disclosed by a ProcessAsync warning.
            ["batch_count"] = 1,
            ["output_format"] = "png"
        };

        if (initImageBytes is { Length: > 0 })
            generationRequest["init_image"] = Convert.ToBase64String(initImageBytes);
        if (maskImageBytes is { Length: > 0 })
            generationRequest["mask_image"] = Convert.ToBase64String(maskImageBytes);
        if (refImageBytes is { Count: > 0 })
        {
            var refs = new JsonArray();
            foreach (var bytes in refImageBytes)
            {
                if (bytes is { Length: > 0 })
                    refs.Add(Convert.ToBase64String(bytes));
            }
            if (refs.Count > 0)
                generationRequest["ref_images"] = refs;
        }

        switch (settings.Mode)
        {
            case GenerationMode.Edit:
            case GenerationMode.Transform:
            case GenerationMode.Inpaint:
                generationRequest["strength"] = settings.Strength;
                break;
            case GenerationMode.Extend:
                generationRequest["strength"] = 1.0;
                break;
            default:
                break;
        }

        var sampleParams = new JsonObject
        {
            ["sample_steps"] = settings.Steps > 0 ? settings.Steps : 20
        };
        if (!string.IsNullOrWhiteSpace(settings.Sampler))
            sampleParams["sample_method"] = settings.Sampler;
        if (!string.IsNullOrWhiteSpace(settings.Scheduler))
            sampleParams["scheduler"] = settings.Scheduler;
        if (IsZImageArchitecture(modelArchitecture))
            sampleParams["guidance"] = new JsonObject { ["txt_cfg"] = 1.0 };
        else if (settings.Guidance >= 0 && double.IsFinite(settings.Guidance))
        {
            // IMG-13: Guidance=0 must emit txt_cfg=0 explicitly; omitting
            // the guidance object silently applied the server default.
            sampleParams["guidance"] = new JsonObject { ["txt_cfg"] = settings.Guidance };
        }
        generationRequest["sample_params"] = sampleParams;
        return generationRequest;
    }

    internal static bool IsZImageArchitecture(string? architecture)
    {
        if (string.IsNullOrWhiteSpace(architecture))
            return false;
        var normalized = architecture.ToLowerInvariant().Replace('_', '-');
        return normalized.Contains("z-image") || normalized.Contains("zimage");
    }

    /// <summary>
    /// Prepares an Extend (outpaint) canvas and mask in memory: the source
    /// image is pasted at (ExtendLeft, ExtendTop) onto a canvas filled with
    /// the average of the four source corner pixels, and the mask is white
    /// over the extended area and black over the original rectangle. Both
    /// are encoded as PNG bytes.
    /// </summary>
    internal static (byte[] CanvasBytes, byte[] MaskBytes, int Width, int Height) PrepareExtendedCanvas(
        byte[] imageBytes, ImageGenerationSettings settings)
    {
        EnsureMagickInitialized();
        using var init = new MagickImage(imageBytes);
        var sourceWidth = (int)init.Width;
        var sourceHeight = (int)init.Height;
        var left = Math.Max(0, settings.ExtendLeft);
        var right = Math.Max(0, settings.ExtendRight);
        var top = Math.Max(0, settings.ExtendTop);
        var bottom = Math.Max(0, settings.ExtendBottom);
        var canvasWidth = sourceWidth + left + right;
        var canvasHeight = sourceHeight + top + bottom;
        // IMG-14: never allocate an unbounded extended canvas.
        if (canvasWidth > MaxCanvasDimension || canvasHeight > MaxCanvasDimension)
        {
            throw new InvalidOperationException(
                $"The extended canvas would be {canvasWidth}x{canvasHeight}, exceeding the {MaxCanvasDimension} pixel limit. Reduce the extend amounts or resize the source first.");
        }

        MagickColor fill;
        {
            using var pixels = init.GetPixels();
            long sumR = 0, sumG = 0, sumB = 0, sumA = 0;
            var corners = new[]
            {
                (0, 0),
                (Math.Max(0, sourceWidth - 1), 0),
                (0, Math.Max(0, sourceHeight - 1)),
                (Math.Max(0, sourceWidth - 1), Math.Max(0, sourceHeight - 1))
            };
            foreach (var (x, y) in corners)
            {
                var color = pixels.GetPixel(x, y).ToColor();
                sumR += color.R;
                sumG += color.G;
                sumB += color.B;
                sumA += color.A;
            }
            fill = new MagickColor(
                (ushort)(sumR / 4), (ushort)(sumG / 4), (ushort)(sumB / 4), (ushort)(sumA / 4));
        }

        using var canvas = new MagickImage(fill, (uint)canvasWidth, (uint)canvasHeight);
        canvas.Composite(init, left, top, CompositeOperator.Over);
        using var mask = new MagickImage(MagickColors.White, (uint)canvasWidth, (uint)canvasHeight);
        using var keepBlack = new MagickImage(MagickColors.Black, (uint)sourceWidth, (uint)sourceHeight);
        mask.Composite(keepBlack, left, top, CompositeOperator.Over);
        return (canvas.ToByteArray(MagickFormat.Png), mask.ToByteArray(MagickFormat.Png), canvasWidth, canvasHeight);
    }

    // IMG-14: transcode an init/mask/reference payload to PNG so any source
    // container reaches sd-server in the one format its loader always
    // accepts. With autoOrient, EXIF rotation is applied first (N-01:
    // presentation inpaint masks are exported in oriented space, so
    // dimensions must match after orienting). If Magick cannot decode the
    // payload at all, the raw bytes are returned unchanged (best effort:
    // the server then produces its own clear error instead of us masking
    // a format Magick lacks but the server may support).
    private byte[] TranscodeToPng(byte[] imageBytes, bool autoOrient)
    {
        try
        {
            EnsureMagickInitialized();
            using var image = new MagickImage(imageBytes);
            if (autoOrient
                && image.Orientation is not (Orientation.Undefined or Orientation.TopLeft))
            {
                image.AutoOrient();
                return image.ToByteArray(MagickFormat.Png);
            }
            return image.ToByteArray(MagickFormat.Png);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not transcode a generation input to PNG; sending the original bytes");
            return imageBytes;
        }
    }

    internal static int PadDimensionToMultipleOfEight(int value) =>
        value <= 0 ? value : (value + 7) / 8 * 8;

    // IMG-14: latent diffusion needs dimensions divisible by 8; pad the
    // right/bottom edges (init: corner edge colour, mask: white =
    // regenerate) instead of sending odd sizes the server may reject or
    // silently crop. Decode failures fall back to probed dimensions.
    private (byte[] Bytes, int Width, int Height) PadToMultipleOfEight(
        byte[] imageBytes, ImageGenerationSettings settings, bool isMask)
    {
        try
        {
            EnsureMagickInitialized();
            using var image = new MagickImage(imageBytes);
            var width = (int)image.Width;
            var height = (int)image.Height;
            var paddedWidth = PadDimensionToMultipleOfEight(width);
            var paddedHeight = PadDimensionToMultipleOfEight(height);
            if (paddedWidth == width && paddedHeight == height)
                return (imageBytes, width, height);
            image.BackgroundColor = isMask
                ? MagickColors.White
                : image.GetPixels().GetPixel(0, 0).ToColor();
            image.Extent((uint)paddedWidth, (uint)paddedHeight, Gravity.Northwest);
            return (image.ToByteArray(MagickFormat.Png), paddedWidth, paddedHeight);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not pad a generation input to a multiple of 8; sending as-is");
            var dims = ProbeDimensions(imageBytes, settings);
            return (imageBytes, dims.Width, dims.Height);
        }
    }

    private (int Width, int Height) ProbeDimensions(byte[] imageBytes, ImageGenerationSettings settings)
    {
        try
        {
            var info = new MagickImageInfo(imageBytes);
            if (info.Width > 0 && info.Height > 0)
                return ((int)info.Width, (int)info.Height);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read source image dimensions; falling back to settings dimensions");
        }
        return (settings.Width, settings.Height);
    }

    private static async Task WriteGeneratedImageAsync(
        byte[] imageBytes, string tempOutputPath, string? outputFormatId, CancellationToken cancellationToken)
    {
        EnsureMagickInitialized();
        var directory = Path.GetDirectoryName(tempOutputPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var format = NormalizeFormatId(outputFormatId);
        MagickFormat? magickFormat = format switch
        {
            "jpg" => MagickFormat.Jpeg,
            "webp" => MagickFormat.WebP,
            "tif" or "tiff" => MagickFormat.Tiff,
            "bmp" => MagickFormat.Bmp,
            "gif" => MagickFormat.Gif,
            _ => null
        };
        if (magickFormat is null)
        {
            // IMG-05: only PNG may write server bytes verbatim; anything
            // else would mislabel a PNG payload with the requested extension.
            if (format == "png")
            {
                await File.WriteAllBytesAsync(tempOutputPath, imageBytes, cancellationToken);
                return;
            }
            throw new InvalidDataException($"The requested output format '{outputFormatId}' is not supported for generated images. Use PNG, JPG, WebP, TIFF, BMP, or GIF.");
        }

        var targetFormat = magickFormat.Value;
        // Task.Run abandon-not-stop (IMG-10): the token abandons the await,
        // and the check below only suppresses the write when cancellation
        // is observed before encoding starts; a native encode already in
        // flight cannot be interrupted.
        await Task.Run(() =>
        {
            using var image = new MagickImage(imageBytes);
            // IMG-14: JPEG cannot store alpha - flatten onto white instead
            // of letting transparent-area RGB (often black) bleed through.
            if (targetFormat == MagickFormat.Jpeg && image.HasAlpha && !image.IsOpaque)
            {
                image.BackgroundColor = MagickColors.White;
                image.Alpha(AlphaAction.Remove);
            }
            image.Quality = 92;
            cancellationToken.ThrowIfCancellationRequested();
            image.Write(tempOutputPath, targetFormat);
        }, cancellationToken);
    }

    // IMG-05: formats the write path can actually honor. Anything else
    // must fail fast instead of writing raw PNG bytes under a wrong extension.
    private static bool IsSupportedOutputFormat(string? formatId) =>
        NormalizeFormatId(formatId) is "png" or "jpg" or "webp" or "tif" or "bmp" or "gif";

    private static string NormalizeFormatId(string? formatId)
    {
        var value = (formatId ?? "").Trim().TrimStart('.').ToLowerInvariant();
        return value switch
        {
            "jpeg" => "jpg",
            "" => "png",
            _ => value
        };
    }

    private void ApplyHiddenAttributeIfRequested(string path, bool hideRequested)
    {
        var hide = hideRequested;
        try
        {
            // Per-job flag OR the app-wide StableDiffusion.HideGeneratedFiles default.
            hide = hideRequested || _settings?.Settings?.StableDiffusion?.HideGeneratedFiles == true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the hide-generated-files setting");
        }
        if (!hide)
            return;
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not hide generated file {Path}", path);
        }
    }

    public async Task<VerificationResult> VerifyOutputAsync(ProcessingRequest request, string outputPath,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            try
            {
                EnsureMagickInitialized();
                if (request.Settings is not ImageGenerationSettings settings)
                    return VerificationResult.Fail("The image generation settings are invalid.");
                if (!File.Exists(outputPath))
                    return VerificationResult.Fail("The generated image file is missing.");
                var file = new FileInfo(outputPath);
                if (file.Length == 0)
                    return VerificationResult.Fail("The generated image file is empty.");

                cancellationToken.ThrowIfCancellationRequested();
                // IMG-12: full pixel decode, not a header ping - a
                // truncated/corrupt body with an intact header must fail.
                using var image = new MagickImage(outputPath);
                var width = (int)image.Width;
                var height = (int)image.Height;
                if (width <= 0 || height <= 0)
                    return VerificationResult.Fail("The generated image has no dimensions.");

                int? expectedWidth = null;
                int? expectedHeight = null;
                switch (settings.Mode)
                {
                    case GenerationMode.Create:
                    case GenerationMode.Reference:
                        if (settings.Width > 0 && settings.Height > 0)
                        {
                            expectedWidth = settings.Width;
                            expectedHeight = settings.Height;
                        }
                        break;
                    case GenerationMode.Extend:
                        {
                            // IMG-21/IMG-12: re-probe the source file when
                            // InputInfo is missing (placeholder generation
                            // inputs typically lack it); the canvas builder
                            // uses raw (un-oriented) source dimensions.
                            int? sourceWidth = request.InputInfo is { Width: > 0 } ? request.InputInfo.Width : null;
                            int? sourceHeight = request.InputInfo is { Height: > 0 } ? request.InputInfo.Height : null;
                            if (sourceWidth is null || sourceHeight is null)
                            {
                                if (TryProbeInputDimensions(request, autoOrient: false, out var probedW, out var probedH))
                                {
                                    sourceWidth = probedW;
                                    sourceHeight = probedH;
                                }
                            }
                            if (sourceWidth is { } sw && sourceHeight is { } sh)
                            {
                                expectedWidth = PadDimensionToMultipleOfEight(sw
                                    + Math.Max(0, settings.ExtendLeft) + Math.Max(0, settings.ExtendRight));
                                expectedHeight = PadDimensionToMultipleOfEight(sh
                                    + Math.Max(0, settings.ExtendTop) + Math.Max(0, settings.ExtendBottom));
                            }
                        }
                        break;
                    case GenerationMode.Edit:
                    case GenerationMode.Transform:
                        // IMG-12: expected size derives from the actual init
                        // file (padded to a multiple of 8 exactly as
                        // ProcessAsync sent it), not from caller InputInfo.
                        if (TryProbeInputDimensions(request, autoOrient: false, out var editW, out var editH))
                        {
                            expectedWidth = PadDimensionToMultipleOfEight(editW);
                            expectedHeight = PadDimensionToMultipleOfEight(editH);
                        }
                        break;
                    case GenerationMode.Inpaint:
                        if (TryProbeInputDimensions(request, autoOrient: true, out var inpaintW, out var inpaintH))
                        {
                            expectedWidth = PadDimensionToMultipleOfEight(inpaintW);
                            expectedHeight = PadDimensionToMultipleOfEight(inpaintH);
                        }
                        break;
                    default:
                        break;
                }

                if (expectedWidth is { } ew && expectedHeight is { } eh && (width != ew || height != eh))
                    return VerificationResult.Fail("The generated image is " + width + " x " + height
                        + ", expected " + ew + " x " + eh + ".");

                var detectedFormat = image.Format switch
                {
                    MagickFormat.Png => "png",
                    MagickFormat.Jpeg => "jpg",
                    MagickFormat.WebP => "webp",
                    MagickFormat.Tiff => "tif",
                    MagickFormat.Bmp => "bmp",
                    MagickFormat.Gif => "gif",
                    _ => null
                };
                // IMG-05: the actual payload format must match the requested
                // format; never fall back to trusting the request.
                if (detectedFormat is null)
                    return VerificationResult.Fail("The generated image format could not be recognized.");
                var requestedFormat = NormalizeFormatId(
                    !string.IsNullOrWhiteSpace(request.OutputFormatId) ? request.OutputFormatId : settings.OutputFormatId);
                if (!string.Equals(detectedFormat, requestedFormat, StringComparison.OrdinalIgnoreCase))
                    return VerificationResult.Fail($"The generated image is {detectedFormat}, expected {requestedFormat}.");
                var formatId = detectedFormat;
                var definition = FormatCatalog.FindById(formatId);
                var actual = new MediaInfo
                {
                    FilePath = outputPath,
                    FileName = Path.GetFileName(outputPath),
                    Extension = Path.GetExtension(outputPath).ToLowerInvariant(),
                    FileSizeBytes = file.Length,
                    Category = MediaCategory.Image,
                    FormatId = formatId,
                    FormatName = definition?.DisplayName ?? image.Format.ToString(),
                    Width = width,
                    Height = height,
                    FrameCount = 1,
                    EngineId = Id
                };
                return VerificationResult.Ok(actual,
                    actual.FormatName + " - " + width + " x " + height + " - " + FormatBytes(file.Length));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return VerificationResult.Fail("The generated image could not be reopened.", details: ex.ToString());
            }
        }, cancellationToken);
    }

    // Probes the source image file's dimensions (header ping) for
    // verification when InputInfo is absent/stale (IMG-12). With
    // autoOrient, EXIF-rotated sources swap width/height, mirroring the
    // oriented init image ProcessAsync sends for Inpaint. Returns false
    // for placeholder/missing/unreadable inputs (e.g. .gen.txt).
    private bool TryProbeInputDimensions(ProcessingRequest request, bool autoOrient, out int width, out int height)
    {
        width = 0;
        height = 0;
        var path = request.InputPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;
        try
        {
            EnsureMagickInitialized();
            var info = new MagickImageInfo(path);
            if (info.Width == 0 || info.Height == 0)
                return false;
            width = (int)info.Width;
            height = (int)info.Height;
            if (autoOrient && info.Orientation is Orientation.LeftTop or Orientation.RightTop
                or Orientation.RightBottom or Orientation.LeftBottom)
                (width, height) = (height, width);
            return width > 0 && height > 0;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not probe source image dimensions for verification");
            return false;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return bytes + " B";
        if (bytes < 1024 * 1024)
            return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        return (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
    }

    internal static string? ParseJobId(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return FindJobId(doc.RootElement, 0);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    // IMG-13: sd.cpp contract variants nest the id (result.id, job.id,
    // data.job_id, …). Root keys win first; then recurse depth-first into
    // nested objects/arrays (bounded depth) so a nested id is still found.
    private static string? FindJobId(JsonElement element, int depth)
    {
        if (depth > 4)
            return null;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "id", "job_id", "jobId" })
            {
                if (TryProperty(element, name, out var value))
                {
                    var text = ScalarToString(value);
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                var nested = FindJobId(property.Value, depth + 1);
                if (!string.IsNullOrWhiteSpace(nested))
                    return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindJobId(item, depth + 1);
                if (!string.IsNullOrWhiteSpace(nested))
                    return nested;
            }
        }
        return null;
    }

    internal static byte[]? ExtractImageBytes(JsonElement root)
    {
        if (TryProperty(root, "result", out var result))
        {
            if (result.ValueKind == JsonValueKind.String)
            {
                var decodedResultString = DecodeBase64(result.GetString());
                if (decodedResultString is not null)
                    return decodedResultString;
            }
            if (TryProperty(result, "images", out var resultImages))
            {
                var fromResult = DecodeFirstImage(resultImages);
                if (fromResult is not null)
                    return fromResult;
            }
            if (TryProperty(result, "media", out var resultMedia))
            {
                var fromMedia = DecodeFirstImage(resultMedia);
                if (fromMedia is not null)
                    return fromMedia;
            }
            // IMG-13: singular result.image (string or object) form.
            if (TryProperty(result, "image", out var resultImage))
            {
                var fromSingular = DecodeImageValue(resultImage);
                if (fromSingular is not null)
                    return fromSingular;
            }
            foreach (var resultName in new[] { "b64_json", "b64" })
            {
                if (TryProperty(result, resultName, out var resultValue) && resultValue.ValueKind == JsonValueKind.String)
                {
                    var decodedResult = DecodeBase64(resultValue.GetString());
                    if (decodedResult is not null)
                        return decodedResult;
                }
            }
        }
        if (TryProperty(root, "media", out var rootMedia))
        {
            var fromRootMedia = DecodeFirstImage(rootMedia);
            if (fromRootMedia is not null)
                return fromRootMedia;
        }
        if (TryProperty(root, "images", out var images))
        {
            var fromImages = DecodeFirstImage(images);
            if (fromImages is not null)
                return fromImages;
        }
        // IMG-13: singular root image form.
        if (TryProperty(root, "image", out var rootImage))
        {
            var fromRootSingular = DecodeImageValue(rootImage);
            if (fromRootSingular is not null)
                return fromRootSingular;
        }
        foreach (var name in new[] { "b64_json", "b64" })
        {
            if (TryProperty(root, name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var decoded = DecodeBase64(value.GetString());
                if (decoded is not null)
                    return decoded;
            }
        }
        return null;
    }

    // Decodes one image-bearing JSON value: a base64 (optionally
    // data:-prefixed) string, or an object carrying the image under a
    // b64/data/base64/image key. URL values return null here; the async
    // poll path downloads those (TryExtractImageUrl).
    internal static byte[]? DecodeImageValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return DecodeBase64(value.GetString());
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "b64_json", "b64", "data", "base64", "image" })
            {
                if (TryProperty(value, name, out var nested) && nested.ValueKind == JsonValueKind.String)
                {
                    var decoded = DecodeBase64(nested.GetString());
                    if (decoded is not null)
                        return decoded;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Finds an image URL in a completed poll payload (IMG-13): string
    /// values under url/image_url/uri/href keys at depth &lt;= 4 that look
    /// like http(s) URLs or server-relative paths. Base64 payloads are
    /// handled synchronously by ExtractImageBytes and never reach here.
    /// </summary>
    internal static bool TryExtractImageUrl(JsonElement root, out string? url)
    {
        url = FindImageUrl(root, 0);
        return url is not null;
    }

    private static string? FindImageUrl(JsonElement element, int depth)
    {
        if (depth > 4)
            return null;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "url", "image_url", "uri", "href" })
            {
                if (TryProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(text)
                        && (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                            || text.StartsWith("/", StringComparison.Ordinal)))
                        return text;
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                var nested = FindImageUrl(property.Value, depth + 1);
                if (nested is not null)
                    return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindImageUrl(item, depth + 1);
                if (nested is not null)
                    return nested;
            }
        }
        return null;
    }

    private static async Task<byte[]?> DownloadImageUrlAsync(
        HttpClient http, string url, CancellationToken cancellationToken)
    {
        try
        {
            var uri = url.StartsWith("/", StringComparison.Ordinal)
                ? new Uri(http.BaseAddress ?? new Uri("http://127.0.0.1/"), url)
                : new Uri(url);
            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadCts.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await http.GetAsync(uri, downloadCts.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadAsByteArrayAsync(downloadCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or UriFormatException)
        {
            return null;
        }
    }

    internal static byte[]? DecodeFirstImage(JsonElement images)
    {
        if (images.ValueKind != JsonValueKind.Array || images.GetArrayLength() == 0)
            return null;
        var first = images[0];
        if (first.ValueKind == JsonValueKind.String)
            return DecodeBase64(first.GetString());
        foreach (var name in new[] { "b64_json", "b64", "data", "image", "base64" })
        {
            if (TryProperty(first, name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var decoded = DecodeBase64(value.GetString());
                if (decoded is not null)
                    return decoded;
            }
        }
        return DecodeImageValue(first);
    }

    internal static byte[]? DecodeBase64(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var value = text.Trim();
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma >= 0)
                value = value[(comma + 1)..];
        }
        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static string ExtractErrorMessage(JsonElement root, string fallback)
    {
        if (TryProperty(root, "error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
                return error.GetString()!;
            if (TryProperty(error, "message", out var message))
            {
                var text = ScalarToString(message);
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }
        foreach (var name in new[] { "message", "error_message", "detail" })
        {
            if (TryProperty(root, name, out var value))
            {
                var text = ScalarToString(value);
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }
        return fallback;
    }

    // Live sd-server poll payloads carry explicit JSON nulls while a stage
    // has no countable units yet (progress.completed/total/unit are
    // "integer | null"); calling TryGetDouble on such a Null element throws
    // InvalidOperationException. Every loose getter below therefore checks
    // ValueKind first and returns null/default on Null or a wrong kind.
    internal static bool TryLooseDouble(JsonElement value, out double result)
    {
        result = 0;
        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetDouble(out result) && double.IsFinite(result);
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(text))
                return false;
            var isPercent = text.EndsWith("%", StringComparison.Ordinal);
            if (isPercent)
                text = text[..^1].Trim();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out result)
                || !double.IsFinite(result))
                return false;
            if (isPercent)
                result /= 100;
            return true;
        }
        return false;
    }

    internal static bool TryLooseDouble(JsonElement element, string property, out double result)
    {
        result = 0;
        return TryProperty(element, property, out var value) && TryLooseDouble(value, out result);
    }

    /// <summary>
    /// Server-reported stage of the current poll: progress.stage first,
    /// then a root-level stage, then a short progress.detail. Returns null
    /// for JSON nulls, empty strings, or wrong kinds (live payloads carry
    /// explicit nulls before a stage starts).
    /// </summary>
    internal static string? ExtractStage(JsonElement root)
    {
        if (TryProperty(root, "progress", out var progress) && progress.ValueKind == JsonValueKind.Object)
        {
            var stage = LooseScalarString(progress, "stage")?.Trim();
            if (!string.IsNullOrWhiteSpace(stage))
                return stage;
            var detail = LooseScalarString(progress, "detail")?.Trim();
            if (!string.IsNullOrWhiteSpace(detail) && detail.Length <= 80)
                return detail;
        }
        var rootStage = LooseScalarString(root, "stage")?.Trim();
        return string.IsNullOrWhiteSpace(rootStage) ? null : rootStage;
    }

    /// <summary>
    /// Server-reported elapsed milliseconds (progress.elapsed_ms, then
    /// root elapsed_ms), or null when absent/null/wrong-kind.
    /// </summary>
    internal static long? ExtractElapsedMilliseconds(JsonElement root)
    {
        if (TryProperty(root, "progress", out var progress)
            && TryLooseDouble(progress, "elapsed_ms", out var elapsed)
            && elapsed >= 0)
            return (long)elapsed;
        if (TryLooseDouble(root, "elapsed_ms", out var rootElapsed) && rootElapsed >= 0)
            return (long)rootElapsed;
        return null;
    }

    /// <summary>
    /// Friendly one-line stage label for progress messages. Live sd-server
    /// stages observed on 9e2415c include waiting/loading while
    /// progress.completed/total are still null; status ("generating") is
    /// the fallback when no stage has been reported yet.
    /// </summary>
    internal static string DescribeStage(string? stage, string? status)
    {
        var key = (!string.IsNullOrWhiteSpace(stage) ? stage : status ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "waiting" or "queued" or "pending" => "Waiting for the sd.cpp server",
            "loading" or "load" or "loading model" => "Loading model on the sd.cpp server",
            "preparing" => "Preparing on the sd.cpp server",
            "conditioning" or "encoding" or "prompt" => "Preparing the prompt on the sd.cpp server",
            "sampling" or "generating" or "generation" or "diffusion" => "Generating image on the sd.cpp server",
            "decoding" or "decode" or "vae" => "Decoding image on the sd.cpp server",
            "saving" or "writing" => "Writing generated image",
            "" => "Working on the sd.cpp server",
            _ => stage is not null && stage.Trim().Length > 0
                ? stage.Trim()
                : "Working on the sd.cpp server (" + status!.Trim() + ")"
        };
    }

    /// <summary>
    /// Maps one poll into the engine's generation band (0.10-0.91, leaving
    /// 0.92+ for writing), stage-aware because live 9e2415c polls report a
    /// completed/total fraction inside EVERY stage: loading reaches
    /// 452/452 (or, for SDXL, a second tensor load reaches 1680/1680)
    /// long before sampling starts, so mapping that raw fraction across
    /// the whole band reported ~100% during loading and then jumped
    /// backwards to 1/8 when sampling began. Bands: waiting 0.10-0.14,
    /// loading 0.12-0.28, preparing 0.26-0.34, sampling 0.34-0.88,
    /// decoding 0.88-0.91. Null server fractions creep asymptotically
    /// inside the band with elapsed time. Callers keep the running
    /// maximum, so a later stage (the post-sampling VAE "loading" polls)
    /// never moves the reported fraction backwards.
    /// </summary>
    internal static double MapGenerationFraction(string? stage, double? serverFraction, TimeSpan elapsed)
    {
        var seconds = Math.Max(0, elapsed.TotalSeconds);
        double Creep(double bandStart, double bandWidth, double tau) =>
            bandStart + bandWidth * (1 - Math.Exp(-seconds / tau));
        double Band(double bandStart, double bandWidth, double fallbackStart, double fallbackWidth, double tau) =>
            serverFraction is { } value
                ? bandStart + bandWidth * Math.Clamp(value, 0, 1)
                : Creep(fallbackStart, fallbackWidth, tau);

        var key = (stage ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "waiting" or "queued" or "pending"
                => Band(0.10, 0.04, 0.10, 0.04, 60.0),
            "loading" or "load" or "loading model"
                => Band(0.12, 0.16, 0.12, 0.16, 45.0),
            "preparing" or "conditioning" or "encoding" or "prompt"
                => Band(0.26, 0.08, 0.26, 0.08, 45.0),
            "sampling" or "generating" or "generation" or "diffusion"
                => Band(0.34, 0.54, 0.34, 0.50, 180.0),
            "decoding" or "decode" or "vae"
                => Band(0.88, 0.03, 0.88, 0.03, 30.0),
            _ => serverFraction is { } value
                ? 0.10 + 0.80 * Math.Clamp(value, 0, 1)
                : Creep(0.10, 0.79, 120.0)
        };
    }

    /// <summary>
    /// Fraction band for the server-start (model load) phase: creeps from
    /// 0.03 toward 0.09 so a cold load under a minute still shows movement.
    /// </summary>
    internal static double LoadingPhaseFraction(TimeSpan elapsed)
    {
        var seconds = Math.Max(0, elapsed.TotalSeconds);
        return 0.03 + 0.06 * (1 - Math.Exp(-seconds / 60.0));
    }

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        var totalSeconds = (long)Math.Max(0, elapsed.TotalSeconds);
        if (totalSeconds < 60)
            return totalSeconds + "s";
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return minutes + "m " + seconds.ToString("00", CultureInfo.InvariantCulture) + "s";
    }

    internal static double? TryLooseEtaSeconds(JsonElement element)
    {
        foreach (var name in new[] { "eta", "eta_relative", "eta_seconds" })
        {
            if (TryLooseDouble(element, name, out var eta) && eta >= 0)
                return eta;
        }
        if (TryProperty(element, "progress", out var progress))
        {
            foreach (var name in new[] { "eta", "eta_relative", "eta_seconds" })
            {
                if (TryLooseDouble(progress, name, out var eta) && eta >= 0)
                    return eta;
            }
        }
        return null;
    }

    internal static double? TryProgressFraction(JsonElement root)
    {
        if (!TryProperty(root, "progress", out var element))
            return null;
        if (element.ValueKind == JsonValueKind.Object)
        {
            // Live sd-server reports progress as { completed, total, ... }
            // with null counts before the sampling stage starts.
            if (TryLooseDouble(element, "completed", out var completed)
                && TryLooseDouble(element, "total", out var total)
                && total > 0)
            {
                return Math.Clamp(completed / total, 0, 1);
            }
            return null;
        }
        if (!TryLooseDouble(element, out var value))
            return null;
        // Tolerate servers reporting 0-100 instead of 0-1.
        if (value > 1)
            value /= 100;
        return Math.Clamp(value, 0, 1);
    }

    internal static string? LooseScalarString(JsonElement element, string property)
    {
        return TryProperty(element, property, out var value) ? ScalarToString(value) : null;
    }

    internal static string? ScalarToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    internal static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        return false;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sessions.Dispose();
    }
}

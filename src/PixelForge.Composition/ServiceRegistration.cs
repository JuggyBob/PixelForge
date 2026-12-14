using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PixelForge.Application.Capabilities;
using PixelForge.Application.HuggingFace;
using PixelForge.Application.Jobs;
using PixelForge.Application.Media;
using PixelForge.Application.Models;
using PixelForge.Application.Pipelines;
using PixelForge.Application.Updates;
using PixelForge.Domain.Interfaces;
using PixelForge.Engines.FFmpeg;
using PixelForge.Engines.Images;
using PixelForge.Engines.Documents;
using PixelForge.Engines.Archives;
using PixelForge.Engines.Upscaling;
using PixelForge.Engines.ImageTools;
using PixelForge.Engines.FFmpegTools;
using PixelForge.Engines.OCR;
using PixelForge.Engines.StableDiffusion;
using PixelForge.Infrastructure.Diagnostics;
using PixelForge.Infrastructure.FileSystem;
using PixelForge.Infrastructure.Logging;
using PixelForge.Infrastructure.Paths;
using PixelForge.Infrastructure.Persistence;
using PixelForge.Infrastructure.Pipelines;
using PixelForge.Infrastructure.ProcessExecution;
using PixelForge.Infrastructure.Settings;
using PixelForge.Infrastructure.Watch;

namespace PixelForge.Composition;

public static class ServiceRegistration
{
    public static IServiceCollection AddPixelForge(this IServiceCollection services)
    {
        // X-17: registration is side-effect free. IAppPaths/FileLogger are
        // constructed lazily by the provider (factories below), so merely
        // calling AddPixelForge in a tool/test creates no directories,
        // starts no log writer, and does not read PIXELFORGE_DATA_DIR
        // before the caller has had a chance to set it. Directory
        // creation happens in InitializeAsync (EnsureCreated).
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
        });

        services.AddSingleton<IAppPaths>(_ => new AppPaths());
        services.AddSingleton<FileLogger>(sp => new FileLogger(sp.GetRequiredService<IAppPaths>().LogsDirectory));
        services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<FileLogger>());
        services.AddSingleton<IAppLogger>(sp => sp.GetRequiredService<FileLogger>());
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IOperationSettingsSerializer, OperationSettingsSerializer>();
        services.AddSingleton<IFileNameService, FileNameService>();
        services.AddSingleton<IOutputPathService, OutputPathService>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<SqliteDatabase>();
        services.AddSingleton<IJobRepository, JobRepository>();
        services.AddSingleton<IHistoryRepository, HistoryRepository>();
        services.AddSingleton<IPipelineStore, PipelineFileStore>();

        services.AddSingleton<ImageEngine>();
        services.AddSingleton<FFmpegEngine>();
        services.AddSingleton<RifeInterpolator>();
        services.AddSingleton<UpscalingEngine>();
        services.AddSingleton<DocumentEngine>();
        services.AddSingleton<ArchiveEngine>();
        services.AddSingleton<ImageToolsEngine>();
        services.AddSingleton<FFmpegToolsEngine>();
        services.AddSingleton<VideoUpscalingEngine>();
        services.AddSingleton<OcrEngine>();
        services.AddSingleton<StableDiffusionEngine>();
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<ImageEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<FFmpegEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<UpscalingEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<DocumentEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<ArchiveEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<ImageToolsEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<FFmpegToolsEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<VideoUpscalingEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<OcrEngine>());
        services.AddSingleton<IProcessingEngine>(sp => sp.GetRequiredService<StableDiffusionEngine>());
        services.AddSingleton<IOcrReviewService>(sp => sp.GetRequiredService<OcrEngine>());
        services.AddSingleton<IFrameUpscaler>(sp => sp.GetRequiredService<UpscalingEngine>());
        services.AddSingleton<IFrameInterpolator>(sp => sp.GetRequiredService<RifeInterpolator>());
        services.AddSingleton<IModelValidator>(sp => sp.GetRequiredService<UpscalingEngine>());

        services.AddSingleton<ICapabilityRegistry, CapabilityRegistry>();
        services.AddSingleton<IMediaInspector, MediaInspector>();
        services.AddSingleton<IFolderScanner, FolderScanner>();
        services.AddSingleton<IThumbnailService, ThumbnailService>();
        services.AddSingleton<IWatchFolderService, WatchFolderService>();
        services.AddSingleton<INcnnRuntimeManager, NcnnRuntimeManager>();
        services.AddSingleton<ILlamaCppRuntimeManager, LlamaCppRuntimeManager>();
        services.AddSingleton<LlamaCppRuntimeUpgradeService>();
        services.AddSingleton<ILlamaCppOcrService, LlamaCppOcrService>();
        services.AddSingleton<IGpuMemoryService, DxgiGpuInfoService>();
        services.AddSingleton<ISdCppRuntimeManager, SdCppRuntimeManager>();
        services.AddSingleton<ISdCppRuntimeUpdateService, SdCppRuntimeUpdateService>();
        services.AddSingleton<IHuggingFaceService, HuggingFaceService>();
        services.AddSingleton<ISdImageModelManager, SdImageModelManager>();
        services.AddSingleton<IModelManager, ModelManager>();
        services.AddSingleton<IOcrModelManager, OcrModelManager>();
        services.AddSingleton<JobValidator>();
        services.AddSingleton<IJobService, JobService>();
        services.AddSingleton<PipelineValidator>();
        services.AddSingleton<IPipelineRunService, PipelineRunService>();
        services.AddSingleton<IDiagnosticsService, SystemDiagnosticsService>();
        services.AddSingleton<IUpdateService, UpdateService>();
        return services;
    }

    /// <summary>
    /// Shared host initialization contract (X-03). Core steps (settings,
    /// capability registry, models) are required and propagate failures.
    /// Optional engine/runtime and watch-folder steps degrade per-step:
    /// a failure is logged as a warning and initialization continues, so
    /// e.g. a corrupt watch-folders.json cannot kill a plain CLI
    /// conversion and a missing NCNN runtime cannot block startup.
    /// Cancellation is never swallowed.
    /// Host adoption: CLI calls this directly. The WinUI host
    /// (App.xaml.cs, PRE slice handoff) should call this same contract
    /// instead of its hand-rolled sequence; pass
    /// <paramref name="includeOptionalRuntimes"/> = false there if the
    /// desktop app prefers lazy on-demand runtime probes.
    /// </summary>
    public static async Task InitializeAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        => await InitializeAsync(services, includeOptionalRuntimes: true, cancellationToken);

    public static async Task InitializeAsync(IServiceProvider services, bool includeOptionalRuntimes,
        CancellationToken cancellationToken = default)
    {
        var paths = services.GetRequiredService<IAppPaths>();
        paths.EnsureCreated();

        FileLogger? logger = null;
        try
        {
            logger = services.GetRequiredService<FileLogger>();
            logger.Initialize(paths.LogsDirectory, "Information");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Logging is infrastructure, not a startup prerequisite:
            // continue unlogged rather than failing every host.
            logger = null;
        }

        var settings = services.GetRequiredService<ISettingsService>();
        await settings.LoadAsync(cancellationToken);
        logger?.SetMinimumLevel(settings.Settings.Processing.LogLevel);

        if (includeOptionalRuntimes)
        {
            await RunOptionalStepAsync("NCNN runtime",
                () => services.GetRequiredService<INcnnRuntimeManager>().InitializeAsync(cancellationToken), logger);
            await RunOptionalStepAsync("llama.cpp runtime",
                () => services.GetRequiredService<ILlamaCppRuntimeManager>().InitializeAsync(cancellationToken), logger);
            await RunOptionalStepAsync("stable-diffusion.cpp runtime",
                () => services.GetRequiredService<ISdCppRuntimeManager>().InitializeAsync(cancellationToken), logger);
            await RunOptionalStepAsync("AI Images model manager",
                () => services.GetRequiredService<ISdImageModelManager>().InitializeAsync(cancellationToken), logger);
        }

        var registry = services.GetRequiredService<ICapabilityRegistry>();
        await registry.InitializeAsync(cancellationToken);

        var models = services.GetRequiredService<IModelManager>();
        await models.InitializeAsync(cancellationToken);

        await RunOptionalStepAsync("watch folders",
            () => services.GetRequiredService<IWatchFolderService>().InitializeAsync(cancellationToken), logger);
    }

    private static async Task RunOptionalStepAsync(string step, Func<Task> action, FileLogger? logger)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            try
            {
                logger?.LogWarning($"Optional initialization step '{step}' failed and was skipped: {ex.Message}");
            }
            catch
            {
                // Best-effort warning only.
            }
        }
    }
}

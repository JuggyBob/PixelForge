using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PixelForge.Application.Models;
using PixelForge.Composition;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Localization;
using PixelForge.Presentation.Services;
using PixelForge.Presentation.ViewModels;
using PixelForge.Presentation.Views;

namespace PixelForge.Presentation;

public partial class App : Microsoft.UI.Xaml.Application
{
    private static Mutex? _singleInstanceMutex;
    private static bool _ownsMutex;
    // PRE-34: retained so ShutdownAsync can unsubscribe the settings
    // handler before the provider is disposed.
    private static ISettingsService? _settingsServiceSource;
    private static EventHandler<AppSettings>? _settingsChangedHandler;
    private bool _runtimeStarted;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    public static IServiceProvider Services { get; private set; } = null!;
    public static MainWindow? MainWindow { get; internal set; }
    public static bool IsClosing { get; private set; }
    public static Stopwatch StartupClock { get; } = Stopwatch.StartNew();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        string userScope;
        try
        {
            userScope = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value
                        ?? Environment.UserName;
        }
        catch
        {
            userScope = Environment.UserName;
        }

        // Single-instance guard. Acquire via WaitOne(0) rather than the
        // initially-owned constructor: if a previous instance crashed while
        // holding the mutex, WaitOne surfaces AbandonedMutexException with
        // ownership transferred to us, and we simply continue as the primary
        // instance (PRE-01). The guard is best-effort: any failure here must
        // never escape OnLaunched (that produced a headless zombie process).
        try
        {
            _singleInstanceMutex = new Mutex(false,
                @"Local\PixelForge.Desktop.SingleInstance." + userScope.Replace('\\', '_'), out _);
            try
            {
                _ownsMutex = _singleInstanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Single-instance mutex unavailable; continuing without the guard: " + ex.Message);
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            _ownsMutex = true;
        }
        if (!_ownsMutex)
        {
            await ShellActivationService.SendToRunningInstanceAsync(commandArgs);
            Exit();
            return;
        }

        try
        {
            var services = new ServiceCollection();
            services.AddPixelForge();
            AddPresentationServices(services);
            Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false });

            var settings = Services.GetRequiredService<ISettingsService>();
            await settings.LoadAsync();
            var logger = Services.GetRequiredService<IAppLogger>();
            logger.LogInformation(
                $"Startup: settings ready at {StartupClock.Elapsed.TotalMilliseconds:0.0} ms");

            // Resolve the language before constructing any window. A stored value
            // is validated; an empty value means this is the first launch.
            var storedLanguage = settings.Settings.General.Language;
            var language = string.IsNullOrWhiteSpace(storedLanguage)
                ? LocalizationService.DetectSystemLanguage()
                : LocalizationService.NormalizeLocale(storedLanguage);
            LocalizationService.Initialize(language);
            if (!string.Equals(storedLanguage, language, StringComparison.Ordinal))
            {
                await settings.UpdateAsync(s => s.General.Language = language);
                logger.LogInformation("Language initialized as {Language}", language);
            }

            var theme = Services.GetRequiredService<IThemeService>();
            theme.Apply(settings.Settings);
            EventHandler<AppSettings> settingsHandler = (_, updated) =>
            {
                if (IsClosing) return;
                var dispatcher = MainWindow?.DispatcherQueue;
                if (dispatcher is null || dispatcher.HasThreadAccess)
                {
                    ApplySettings(updated);
                }
                else
                {
                    dispatcher.TryEnqueue(() => ApplySettings(updated));
                }
            };
            _settingsServiceSource = settings;
            _settingsChangedHandler = settingsHandler;
            settings.SettingsChanged += settingsHandler;

            void ApplySettings(AppSettings updated)
            {
                // PRE-34: never apply against a closing app / disposed
                // provider (late SettingsChanged during shutdown).
                if (IsClosing) return;
                try
                {
                    theme.Apply(updated);
                    Services.GetRequiredService<IAppLogger>().Initialize(
                        Services.GetRequiredService<IAppPaths>().LogsDirectory, updated.Processing.LogLevel);
                }
                catch
                {
                    // Provider may already be disposed during shutdown.
                }
            }

            MainWindow = Services.GetRequiredService<MainWindow>();
            MainWindow.Activate();
            MainWindow.ApplyInitialPlacement();
            Services.GetRequiredService<IAppLogger>().LogInformation(
                $"Startup: window activated at {StartupClock.Elapsed.TotalMilliseconds:0.0} ms");
            _ = Task.Run(LocalizationService.WarmupPatterns);
            // Queue this instance's command-line activation before opening
            // the pipe server. ShellPage keeps activations in a FIFO queue
            // and deduplicates the same verb+paths arriving via both the
            // command line and a forwarded pipe activation during startup.
            if (commandArgs.Length > 0)
                _ = HandleShellActivationAsync(commandArgs);
            ShellActivationService.StartServer(forwarded =>
                MainWindow?.DispatcherQueue.TryEnqueue(async () => await HandleShellActivationAsync(forwarded)),
                message =>
                {
                    try { Services?.GetService<IAppLogger>()?.LogWarning(message); } catch { }
                });
            if (settings.Settings.Updates.CheckOnStartup)
                QueueStartupUpdateCheck();
            QueueSdRuntimeUpdateCheck();
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                async () => await InitializeRuntimeAsync());
        }
        catch (Exception ex)
        {
            try
            {
                Services?.GetService<IAppLogger>()?.LogError(ex, "Application startup failed");
            }
            catch
            {
                // Ignore logging failures during startup.
            }

            var errorWindow = new Window
            {
                Title = LocalizationService.T("PixelForge - startup error"),
                Content = new ScrollViewer
                {
                    Padding = new Thickness(32),
                    Content = new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = LocalizationService.T("PixelForge could not start."), FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                            new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap },
                            new TextBlock { Text = ex.ToString(), FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap }
                        }
                    }
                }
            };
            // PRE-35: closing the startup-error window must run the normal
            // shutdown path (provider disposal, mutex release) and exit,
            // instead of leaving a zombie holding the single-instance guard.
            errorWindow.Closed += async (_, _) =>
            {
                try { await ShutdownAsync(); }
                catch { }
                finally { Exit(); }
            };
            errorWindow.Activate();
        }
    }

    // X-03: presentation registrations grouped behind one named method.
    // ServiceRegistration.AddPixelForge (Composition) owns
    // infrastructure/composition registrations; this method owns the
    // presentation-layer registrations. They cannot live in Composition
    // (it cannot reference the WinUI app project), so the contract is:
    // ConfigureServices calls AddPixelForge() then this method, together,
    // keeping every lifetime in one place. The CLI uses AddPixelForge
    // alone (headless, no presentation services).
    private static void AddPresentationServices(IServiceCollection services)
    {
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<MotionService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<IFilePickerService, FilePickerService>();
        services.AddSingleton<INotificationService, NotificationService>();
        services.AddSingleton<IDownloadActivityService, DownloadActivityService>();
        services.AddSingleton<IModelPanelService, ModelPanelService>();
        services.AddSingleton<IWaveformService, WaveformService>();
        services.AddSingleton<JobNotificationCoordinator>();
        services.AddSingleton<ShellPage>();
        services.AddSingleton<MainWindow>();
        services.AddTransient<HomeViewModel>();
        services.AddSingleton<ConverterStagingSession>();
        services.AddTransient<ConverterViewModel>();
        services.AddTransient<PipelinesViewModel>();
        services.AddTransient<MediaToolsViewModel>();
        services.AddTransient<WatchFoldersViewModel>();
        services.AddTransient<UpscalerViewModel>();
        services.AddTransient<AIImagesViewModel>();
        services.AddTransient<HfBrowserViewModel>();
        services.AddTransient<VideoUpscalerViewModel>();
        services.AddSingleton<OcrViewModel>();
        services.AddTransient<QueueViewModel>();
        services.AddTransient<HistoryViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddSingleton<ModelManagerViewModel>();
    }

    private static void QueueStartupUpdateCheck()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var updates = Services?.GetService<IUpdateService>();
                var notifications = Services?.GetService<INotificationService>();
                var settings = Services?.GetService<ISettingsService>();
                if (updates is null || notifications is null || settings is null) return;
                var result = await updates.CheckAsync(includePreReleases: false);
                if (result.Outcome != UpdateCheckOutcome.UpdateAvailable || result.Release is null) return;
                if (string.Equals(settings.Settings.Updates.LastNotifiedVersion,
                        result.Release.Version, StringComparison.OrdinalIgnoreCase)) return;
                // PRE-15: stamp only after the notification was actually
                // queued; a failed enqueue must not suppress the update
                // notice for this version forever.
                var releaseVersion = result.Release.Version;
                var enqueued = MainWindow?.DispatcherQueue.TryEnqueue(() =>
                    notifications.Notify("PixelForge update available",
                        $"Version {releaseVersion} is available. Open Settings > About to review it.",
                        NotificationSeverity.Info)) ?? false;
                if (!enqueued) return;
                await settings.UpdateAsync(s => s.Updates.LastNotifiedVersion = releaseVersion);
            }
            catch
            {
                // The opt-in startup check must never disturb application startup.
            }
        });
    }

    private static void QueueSdRuntimeUpdateCheck()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var settings = Services?.GetService<ISettingsService>();
                var notifications = Services?.GetService<INotificationService>();
                var runtimeManager = Services?.GetService<ISdCppRuntimeManager>();
                var updateService = Services?.GetService<ISdCppRuntimeUpdateService>();
                var logger = Services?.GetService<IAppLogger>();
                if (settings is null || notifications is null || runtimeManager is null || updateService is null) return;
                if (!settings.Settings.StableDiffusion.CheckRuntimeUpdates) return;
                if (runtimeManager.GetInstalled() is null) return;

                var info = await updateService.CheckAsync();
                if (info is null) return;
                if (string.Equals(info.LatestTag,
                        settings.Settings.StableDiffusion.LastNotifiedSdRuntimeTag,
                        StringComparison.OrdinalIgnoreCase))
                    return;

                var settingsService = settings;
                var notificationService = notifications;
                var runtime = runtimeManager;
                var updates = updateService;

                async Task InstallSdRuntimeUpdateAsync()
                {
                    var downloads = Services?.GetService<IDownloadActivityService>();
                    const string activityId = "sd-runtime-update";
                    try
                    {
                        downloads?.Update(activityId, "AI Images runtime", "Downloading", 0,
                            "Downloading AI Images runtime update...", false, false, false, null, null, null);

                        SdCppRuntimeDescriptor? descriptor;
                        if (updates is SdCppRuntimeUpdateService concrete)
                        {
                            // The notification below names both backends when
                            // this is an alternative-only update, so clicking
                            // its Update action is the user's confirmation to
                            // switch backends; without that confirmation
                            // ToDescriptor refuses the switch.
                            descriptor = concrete.ToDescriptor(info, allowAlternativeBackend: true);
                        }
                        else if (info.IsAlternativeBackendUpdate)
                        {
                            var template = SdCppRuntimeCatalog.Find(info.AlternativeBackendId);
                            descriptor = template with
                            {
                                Version = info.LatestTag,
                                DownloadUrl = info.DownloadUrl,
                                FileSizeBytes = info.AssetSizeBytes,
                                Sha256 = info.AssetSha256
                            };
                        }
                        else
                        {
                            var installed = runtime.GetInstalled(info.BackendId) ?? runtime.GetInstalled();
                            descriptor = installed?.Descriptor with
                            {
                                Version = info.LatestTag,
                                DownloadUrl = info.DownloadUrl,
                                FileSizeBytes = info.AssetSizeBytes,
                                Sha256 = info.AssetSha256
                            };
                        }
                        if (descriptor is null)
                            throw new InvalidOperationException("No AI Images runtime descriptor is available for the update.");

                        var progress = new Progress<SdCppRuntimeProgress>(p =>
                        {
                            try
                            {
                                downloads?.Update(activityId, "AI Images runtime", "Downloading",
                                    p.Fraction * 100, $"{p.Stage} {p.Fraction * 100:0}%",
                                    false, false, false, null, null, null);
                            }
                            catch { }
                        });
                        var result = await runtime.DownloadAsync(descriptor, progress);
                        try { downloads?.Remove(activityId); } catch { }

                        if (result.Success)
                        {
                            await settingsService.UpdateAsync(s =>
                            {
                                s.StableDiffusion.LastNotifiedSdRuntimeTag = info.LatestTag;
                                if (info.IsAlternativeBackendUpdate)
                                {
                                    var preference = GpuBackendSelector.ToPreferenceValue(info.AlternativeBackendId) ??
                                                     GpuBackendSelector.ToPreferenceValue(info.AssetName);
                                    if (preference is not null)
                                        s.StableDiffusion.RuntimeBackendPreference = preference;
                                }
                            });
                            notificationService.Notify("AI Images runtime updated",
                                $"stable-diffusion.cpp {info.LatestTag} is installed.",
                                NotificationSeverity.Success);
                        }
                        else
                        {
                            notificationService.Notify("AI Images runtime update failed",
                                result.Error ?? "The AI Images runtime download could not be completed.",
                                NotificationSeverity.Warning, autoDismiss: false);
                        }
                    }
                    catch (Exception ex)
                    {
                        try { downloads?.Remove(activityId); } catch { }
                        try { logger?.LogWarning($"AI Images runtime update install failed: {ex.Message}"); } catch { }
                        notificationService.Notify("AI Images runtime update failed",
                            "The AI Images runtime download could not be completed.",
                            NotificationSeverity.Warning, autoDismiss: false);
                    }
                }

                Action install = () => { _ = InstallSdRuntimeUpdateAsync(); };
                // PRE-05: localize the alternative-backend message inside a
                // deferred factory so the notification getter is the single
                // localization point (no pre-F + getter double-T).
                var latestTag = info.LatestTag;
                var currentBackend = GpuBackendSelector.BackendDisplayName(info.BackendId);
                var alternativeBackend = GpuBackendSelector.BackendDisplayName(info.AlternativeBackendId ?? info.AssetName);
                notificationService.Notify("AI Images runtime update available",
                    info.IsAlternativeBackendUpdate ? "" : $"stable-diffusion.cpp {latestTag} is available.",
                    NotificationSeverity.Info, autoDismiss: false,
                    actionLabel: "Update", action: install,
                    actionId: $"sd-runtime-update:{info.LatestTag}",
                    messageFactory: info.IsAlternativeBackendUpdate
                        ? () => Loc.F("The latest sd.cpp release ({0}) has no build for your current {1} runtime. Download the {2} build instead, or keep your current runtime?",
                            latestTag, currentBackend, alternativeBackend)
                        : null);
            }
            catch (Exception ex)
            {
                try { Services?.GetService<IAppLogger>()?.LogWarning($"SD runtime update check failed: {ex.Message}"); } catch { }
                // The background runtime update check must never block startup.
            }
        });
    }

    private static async Task HandleShellActivationAsync(string[] args)
    {
        try
        {
            var shell = Services?.GetService<ShellPage>();
            if (shell is not null) await shell.HandleShellActivationAsync(args);
        }
        catch (Exception ex)
        {
            try { Services?.GetService<IAppLogger>()?.LogError(ex, "Shell activation failed"); } catch { }
        }
    }

    private async Task InitializeRuntimeAsync()
    {
        if (_runtimeStarted) return;
        if (IsClosing) return;
        INotificationService? notifications = null;
        try
        {
            // PRE-33: resolution and Start() live inside the try so a
            // disposed provider (launch-then-immediately-close) is caught
            // here instead of escaping the async-void enqueue.
            notifications = Services.GetRequiredService<INotificationService>();
            var coordinator = Services.GetRequiredService<JobNotificationCoordinator>();
            coordinator.Start();
            var logger = Services.GetRequiredService<IAppLogger>();
            logger.LogInformation("Startup: runtime initialization began at {Elapsed:0.0} ms",
                StartupClock.Elapsed.TotalMilliseconds);
            var jobService = Services.GetRequiredService<IJobService>();
            await jobService.StartAsync();
            logger.LogInformation("Startup: queue and engines ready at {Elapsed:0.0} ms",
                StartupClock.Elapsed.TotalMilliseconds);
            try
            {
                var watch = Services.GetRequiredService<IWatchFolderService>();
                await watch.InitializeAsync();
                logger.LogInformation("Startup: watch folders ready at {Elapsed:0.0} ms",
                    StartupClock.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                Services.GetRequiredService<IAppLogger>().LogError(ex, "Watch folder initialization failed");
                notifications.Notify("Watch folders unavailable",
                    "The processing queue started, but watch-folder monitoring could not be initialized.",
                    NotificationSeverity.Warning);
            }

            notifications.Notify("PixelForge is ready", "Processing engines and the queue are initialized.",
                NotificationSeverity.Success);
            QueueLegacyLlamaRuntimeUpgrade(notifications, logger);
            // PRE-33: only a completed runtime start latches the flag, so a
            // failed attempt can be retried instead of never starting.
            _runtimeStarted = true;
        }
        catch (Exception ex)
        {
            try { Services?.GetService<IAppLogger>()?.LogError(ex, "Runtime initialization failed"); } catch { }
            try
            {
                notifications?.Notify("Engine initialization failed",
                    "Open Settings → Diagnostics for details. Some conversion features may be unavailable.",
                    NotificationSeverity.Error, autoDismiss: false);
            }
            catch { }
        }
    }

    private static void QueueLegacyLlamaRuntimeUpgrade(INotificationService notifications, IAppLogger logger)
    {
        try
        {
            var upgrade = Services.GetRequiredService<LlamaCppRuntimeUpgradeService>();
            if (upgrade.FindLegacyRuntimeDirectory() is null) return;

            notifications.Notify("Updating OCR runtime",
                "A newer llama.cpp Vulkan runtime is required. PixelForge is installing it in the background.",
                NotificationSeverity.Info, autoDismiss: true);
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await upgrade.UpgradeAsync();
                    switch (result.Outcome)
                    {
                        case LlamaCppRuntimeUpgradeOutcome.Updated:
                        case LlamaCppRuntimeUpgradeOutcome.AlreadyCurrent:
                            notifications.Notify("OCR runtime updated",
                                "Advanced OCR is ready on the current llama.cpp Vulkan runtime.",
                                NotificationSeverity.Success);
                            break;
                        case LlamaCppRuntimeUpgradeOutcome.Failed:
                            notifications.Notify("OCR runtime update failed",
                                result.Error ?? "Open AI Models to retry the llama.cpp runtime download.",
                                NotificationSeverity.Warning, autoDismiss: false);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "llama.cpp runtime upgrade failed");
                    notifications.Notify("OCR runtime update failed",
                        "Open AI Models to retry the llama.cpp runtime download.",
                        NotificationSeverity.Warning, autoDismiss: false);
                }
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning($"Could not start the llama.cpp runtime upgrade: {ex.Message}");
        }
    }

    public static async Task ShutdownAsync()
    {
        if (IsClosing) return;
        IsClosing = true;
        try
        {
            if (_settingsServiceSource is not null && _settingsChangedHandler is not null)
                _settingsServiceSource.SettingsChanged -= _settingsChangedHandler;
        }
        catch { }
        _settingsServiceSource = null;
        _settingsChangedHandler = null;
        try
        {
            var watch = Services?.GetService<IWatchFolderService>();
            // OP-01: flush pending pipeline-editor autosaves before tearing
        // services down so edits inside the debounce window survive exit.
        try { await PixelForge.Presentation.ViewModels.PipelineEditorViewModel.FlushLiveEditorsAsync(); } catch { }
        if (watch is not null) await watch.StopAsync();
            var jobs = Services?.GetService<IJobService>();
            if (jobs is not null) await jobs.StopAsync();
        }
        catch
        {
            // Shutdown should never throw.
        }

        try
        {
            if (Services is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
            else if (Services is IDisposable disposable) disposable.Dispose();
        }
        catch
        {
            // Ignore disposal errors.
        }

        try
        {
            if (_singleInstanceMutex is not null && _ownsMutex) _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        }
        catch
        {
            // Ignore.
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        try
        {
            Services?.GetService<IAppLogger>()?.LogError(e.Exception, "Unhandled UI exception");
        }
        catch
        {
            // Ignore.
        }

        e.Handled = true;
        try
        {
            var dialog = Services?.GetService<IDialogService>();
            if (dialog is not null)
            {
                _ = dialog.ShowErrorAsync("Something went wrong",
                    "PixelForge recovered from an unexpected error. A running job may have been interrupted; check the Queue and History for details.",
                    e.Exception?.ToString());
            }
        }
        catch
        {
            // Ignore.
        }
    }
}

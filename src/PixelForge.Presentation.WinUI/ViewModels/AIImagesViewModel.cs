using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using PixelForge.Application.Models;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Localization;
using PixelForge.Presentation.Services;

namespace PixelForge.Presentation.ViewModels;

public sealed partial class AIImagesViewModel : ObservableObject, IDisposable
{
    private readonly ISdCppRuntimeManager _runtimes;
    private readonly ISdImageModelManager _sdModels;
    private readonly IJobService _jobs;
    private readonly ISettingsService _settings;
    private readonly INavigationService _navigation;
    private readonly IFilePickerService _filePicker;
    private readonly IAppPaths _paths;
    private readonly IDialogService _dialogs;
    private readonly INotificationService _notifications;
    private readonly IModelManager _upscaleModels;
    private readonly IMediaInspector _inspector;
    private readonly IGpuMemoryService _gpuMemory;
    private readonly IOperationSettingsSerializer _serializer;
    private readonly IAppLogger _logger;
    private readonly ISdCppRuntimeUpdateService? _runtimeUpdates;
    private readonly DispatcherQueue? _dispatcher;
    private readonly HashSet<Guid> _trackedJobs = [];
    private bool _sendingToUpscaler;
    private bool _initialized;
    private bool _disposed;
    private bool _updatingDimensions;
    private bool _refreshingPresets;
    private string? _gpuVendor;
    private string? _preferredRuntimeDescriptorName;
    private long? _lastUsedSeed;
    private string? _activeMaskPath;
    private readonly HashSet<Guid> _maskJobIds = [];

    public AIImagesViewModel(
        ISdCppRuntimeManager runtimes,
        ISdImageModelManager sdModels,
        IJobService jobs,
        ISettingsService settings,
        INavigationService navigation,
        IFilePickerService filePicker,
        IAppPaths paths,
        IDialogService dialogs,
        INotificationService notifications,
        IModelManager upscaleModels,
        IMediaInspector inspector,
        IGpuMemoryService gpuMemory,
        IOperationSettingsSerializer serializer,
        IAppLogger logger,
        ISdCppRuntimeUpdateService? runtimeUpdates = null)
    {
        _runtimeUpdates = runtimeUpdates;
        _runtimes = runtimes;
        _sdModels = sdModels;
        _jobs = jobs;
        _settings = settings;
        _navigation = navigation;
        _filePicker = filePicker;
        _paths = paths;
        _dialogs = dialogs;
        _notifications = notifications;
        _upscaleModels = upscaleModels;
        _inspector = inspector;
        _gpuMemory = gpuMemory;
        _serializer = serializer;
        _logger = logger;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        for (var size = 128; size <= 2048; size += 128)
            ResolutionOptions.Add(size.ToString(CultureInfo.InvariantCulture));

        SelectedAspect = AspectOptions[0];
        WidthText = "1024";
        HeightText = "1024";
        SelectedExecutionProvider = ExecutionProviderOptions[0];

        _jobs.JobChanged += OnJobChanged;
        _sdModels.ModelsChanged += OnSdModelsChanged;
        _upscaleModels.ModelsChanged += OnUpscaleModelsChanged;
        _runtimes.RuntimesChanged += OnRuntimesChanged;
        ReferenceImages.CollectionChanged += OnReferenceImagesChanged;
        GalleryItems.CollectionChanged += OnGalleryItemsChanged;
        UpdateRuntimeStatus();
        RefreshSummary();
    }

    public ObservableCollection<AiImageModelOption> InstalledModels { get; } = [];
    public ObservableCollection<UpscaleModelItem> UpscaleModels { get; } = [];
    public ObservableCollection<AiReferenceImageItem> ReferenceImages { get; } = [];
    public ObservableCollection<AiGalleryItem> GalleryItems { get; } = [];
    public ObservableCollection<AiPresetOption> Presets { get; } = [];
    public ObservableCollection<Option<string>> AspectOptions { get; } =
    [
        new("1:1", "Square (1:1)"),
        new("3:4", "Portrait (3:4)"),
        new("4:3", "Landscape (4:3)"),
        new("16:9", "Wide (16:9)"),
        new("9:16", "Tall (9:16)"),
        new("custom", "Custom")
    ];
    public ObservableCollection<string> ResolutionOptions { get; } = [];
    public ObservableCollection<string> SamplerOptions { get; } =
        ["Auto", "euler", "euler_a", "dpm++2m_sde", "dpm++2m", "ddim", "lcm"];
    public ObservableCollection<string> SchedulerOptions { get; } =
        ["Auto", "simple", "karras", "exponential", "ddim_uniform"];
    public ObservableCollection<Option<ExecutionProviderKind>> ExecutionProviderOptions { get; } =
    [
        new(ExecutionProviderKind.Auto, "Automatic"),
        new(ExecutionProviderKind.Cpu, "CPU"),
        new(ExecutionProviderKind.Vulkan, "Vulkan"),
        new(ExecutionProviderKind.DirectML, "DirectML")
    ];

    /// <summary>
    /// Page-provided mask exporter (Inpaint mode). The page owns the painting
    /// surface, so it assigns this in its constructor; it returns the path of
    /// a freshly written grayscale mask PNG, or null when nothing is painted.
    /// </summary>
    public Func<Task<string?>>? MaskExporter { get; set; }

    /// <summary>Page-provided action that clears all painted mask strokes.</summary>
    public Action? ClearMaskAction { get; set; }

    [ObservableProperty] private AiImageUiMode _selectedMode = AiImageUiMode.Create;
    [ObservableProperty] private bool _isBrowserOpen;
    [ObservableProperty] private bool _isRuntimeAvailable;
    [ObservableProperty] private string _runtimeStatusText = "Stable Diffusion runtime not installed";
    [ObservableProperty] private string _runtimeDetailText = "";
    [ObservableProperty] private bool _isDownloadingRuntime;
    [ObservableProperty] private string _runtimeDownloadProgressText = "";
    [ObservableProperty] private int _runtimeDownloadPercent;
    [ObservableProperty] private bool _isImportingFolder;
    [ObservableProperty] private double _importProgressFraction;
    [ObservableProperty] private string _importProgressText = "";
    [ObservableProperty] private AiImageModelOption? _selectedModel;
    [ObservableProperty] private UpscaleModelItem? _selectedUpscaleModel;
    [ObservableProperty] private AiPresetOption? _selectedPreset;
    [ObservableProperty] private string _presetNameText = "";
    [ObservableProperty] private string _prompt = "";
    [ObservableProperty] private string _negativePrompt = "";
    public ObservableCollection<Option<string>> RuntimeBackendOptions { get; } =
    [
        new("Auto", "Automatic"), new("CUDA", "CUDA"), new("Vulkan", "Vulkan"),
        new("ROCm", "ROCm"), new("CPU", "CPU")
    ];

    [ObservableProperty] private Option<string>? _selectedRuntimeBackend;

    partial void OnSelectedRuntimeBackendChanged(Option<string>? value)
    {
        if (value is null) return;
        _ = PersistRuntimeBackendPreferenceAsync(value.Value);
    }

    private async Task PersistRuntimeBackendPreferenceAsync(string preference)
    {
        try
        {
            await _settings.UpdateAsync(s => s.StableDiffusion.RuntimeBackendPreference = preference);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not persist sd.cpp runtime backend preference");
        }

        _preferredRuntimeDescriptorName = PickRuntimeDescriptor()?.Name;
        if (!IsRuntimeAvailable) UpdateRuntimeStatus();
    }

    [ObservableProperty] private Option<string>? _selectedAspect;
    [ObservableProperty] private string _widthText = "1024";
    [ObservableProperty] private string _heightText = "1024";
    [ObservableProperty] private double _steps = 20;
    [ObservableProperty] private double _guidance = 7.0;
    [ObservableProperty] private double _batchCount = 1;
    [ObservableProperty] private double _runs = 1;
    [ObservableProperty] private string _seedText = "";
    [ObservableProperty] private double _strength = 0.75;
    [ObservableProperty] private double _extendLeft;
    [ObservableProperty] private double _extendRight;
    [ObservableProperty] private double _extendTop;
    [ObservableProperty] private double _extendBottom;
    [ObservableProperty] private string _samplerText = "Auto";
    [ObservableProperty] private string _schedulerText = "Auto";
    [ObservableProperty] private Option<ExecutionProviderKind>? _selectedExecutionProvider;
    [ObservableProperty] private string _outputDirectoryText = "";
    [ObservableProperty] private bool _useInputFolder;
    [ObservableProperty] private bool _hideGeneratedFiles;
    [ObservableProperty] private string? _sourceImagePath;
    [ObservableProperty] private BitmapImage? _sourcePreview;
    [ObservableProperty] private int _sourcePixelWidth;
    [ObservableProperty] private int _sourcePixelHeight;
    [ObservableProperty] private double _brushSize = 24;
    [ObservableProperty] private bool _isEraseMask;
    [ObservableProperty] private bool _canGenerate;
    [ObservableProperty] private bool _isGenerating;
    [ObservableProperty] private string _jobStatusText = "";
    [ObservableProperty] private BitmapImage? _livePreviewImage;
    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private AiGalleryItem? _selectedGalleryItem;

    public bool IsCreateMode => SelectedMode == AiImageUiMode.Create;
    public bool IsEditMode => SelectedMode == AiImageUiMode.Edit;
    public bool IsTransformMode => SelectedMode == AiImageUiMode.Transform;
    public bool IsInpaintMode => SelectedMode == AiImageUiMode.Inpaint;
    public bool IsExtendMode => SelectedMode == AiImageUiMode.Extend;
    public bool IsUpscaleMode => SelectedMode == AiImageUiMode.Upscale;
    public bool IsReferenceMode => SelectedMode == AiImageUiMode.Reference;
    public bool HasSourceMode => SelectedMode is AiImageUiMode.Edit or AiImageUiMode.Transform
        or AiImageUiMode.Inpaint or AiImageUiMode.Extend or AiImageUiMode.Upscale;
    public bool ShowStrength => IsEditMode || IsTransformMode || IsInpaintMode;
    public bool HasSdModels => InstalledModels.Count > 0;
    public bool HasSourceImage => !string.IsNullOrWhiteSpace(SourceImagePath);
    public bool HasReferenceImages => ReferenceImages.Count > 0;
    public bool HasGalleryItems => GalleryItems.Count > 0;
    public bool HasLastSeed => _lastUsedSeed is not null;
    public bool ShowNoSdModelsHint => !IsUpscaleMode && InstalledModels.Count == 0;
    public bool ShowOutputFolder => !(HasSourceMode && UseInputFolder);
    public int TotalImages => IsUpscaleMode ? 1
        : Math.Clamp((int)Math.Round(BatchCount), 1, 16) * Math.Clamp((int)Math.Round(Runs), 1, 8);
    public string SourceFileName => string.IsNullOrWhiteSpace(SourceImagePath) ? "" : Path.GetFileName(SourceImagePath);

    public GenerationMode SelectedGenerationMode => SelectedMode switch
    {
        AiImageUiMode.Edit => GenerationMode.Edit,
        AiImageUiMode.Transform => GenerationMode.Transform,
        AiImageUiMode.Inpaint => GenerationMode.Inpaint,
        AiImageUiMode.Extend => GenerationMode.Extend,
        AiImageUiMode.Reference => GenerationMode.Reference,
        // Upscale never produces ImageGenerationSettings; Create is a harmless placeholder.
        _ => GenerationMode.Create
    };

    public string ModeTitle => SelectedMode switch
    {
        AiImageUiMode.Edit => Loc.T("Edit an image"),
        AiImageUiMode.Transform => Loc.T("Transform an image"),
        AiImageUiMode.Inpaint => Loc.T("Inpaint an image"),
        AiImageUiMode.Extend => Loc.T("Extend an image"),
        AiImageUiMode.Upscale => Loc.T("Upscale an image"),
        AiImageUiMode.Reference => Loc.T("Generate from references"),
        _ => Loc.T("Create an image")
    };

    public string ModeSubtitle => SelectedMode switch
    {
        AiImageUiMode.Edit => Loc.T("Refine a source image with a text prompt; the composition is mostly kept."),
        AiImageUiMode.Transform => Loc.T("Restyle a source image; raise Strength for a bolder change."),
        AiImageUiMode.Inpaint => Loc.T("Paint the area to regenerate, then describe its replacement."),
        AiImageUiMode.Extend => Loc.T("Grow the canvas on any side; the added area is generated to match."),
        AiImageUiMode.Upscale => Loc.T("Enlarge a source image with an installed AI upscale model."),
        AiImageUiMode.Reference => Loc.T("Generate a new image guided by one or more reference images."),
        _ => Loc.T("Describe the image to generate from a text prompt.")
    };

    public string GenerateButtonText => IsUpscaleMode ? Loc.T("Upscale image") : Loc.T("Generate image");

    public string ModelDetailText => IsUpscaleMode
        ? SelectedUpscaleModel?.MetadataDetail ?? Loc.T("No upscale model selected")
        : SelectedModel?.MetadataDetail ?? Loc.T("No image model installed");

    public string StepsText => LocalizationService.FormatNumber(Steps, "0");
    public string GuidanceText => LocalizationService.FormatNumber(Guidance, "0.0");
    public string BatchCountText => LocalizationService.FormatNumber(BatchCount, "0");
    public string RunsText => LocalizationService.FormatNumber(Runs, "0");
    public string StrengthText => LocalizationService.FormatNumber(Strength, "0.00");
    public string BrushSizeText => LocalizationService.FormatNumber(BrushSize, "0");
    public string ExtendLeftText => Loc.F("{0} px", LocalizationService.FormatNumber(ExtendLeft, "0"));
    public string ExtendRightText => Loc.F("{0} px", LocalizationService.FormatNumber(ExtendRight, "0"));
    public string ExtendTopText => Loc.F("{0} px", LocalizationService.FormatNumber(ExtendTop, "0"));
    public string ExtendBottomText => Loc.F("{0} px", LocalizationService.FormatNumber(ExtendBottom, "0"));

    public void RefreshLocalization()
    {
        OnPropertyChanged(string.Empty);
        foreach (var model in InstalledModels) model.RefreshLocalization();
        foreach (var model in UpscaleModels) model.RefreshLocalization();
        foreach (var preset in Presets) preset.RefreshLocalization();
        foreach (var option in AspectOptions) option.RefreshLocalization();
        foreach (var option in ExecutionProviderOptions) option.RefreshLocalization();
        foreach (var option in RuntimeBackendOptions) option.RefreshLocalization();
        UpdateRuntimeStatus();
        RefreshSummary();
    }

    public async Task InitializeAsync(object? parameter = null)
    {
        ApplyNavigationParameter(parameter);
        if (_initialized)
        {
            UpdateCanGenerate();
            return;
        }

        _initialized = true;
        // CAI-07: clear stale generation-input placeholders/masks left by
        // a previous session; no jobs are active at first initialization.
        PruneGenInputsCache(includeMasks: true);
        try
        {
            await _sdModels.InitializeAsync();
            await _runtimes.InitializeAsync();
            try
            {
                var gpu = await _gpuMemory.GetAsync();
                _gpuVendor = gpu.Vendor;
            }
            catch
            {
                _gpuVendor = null;
            }

            await _upscaleModels.InitializeAsync();
            LoadSettingsDefaults();
            RefreshSdModels();
            RefreshUpscaleModels();
            RefreshPresets();
            SelectedRuntimeBackend = RuntimeBackendOptions.FirstOrDefault(o =>
                string.Equals(o.Value, _settings.Settings.StableDiffusion.RuntimeBackendPreference, StringComparison.OrdinalIgnoreCase))
                ?? RuntimeBackendOptions[0];
            _preferredRuntimeDescriptorName = PickRuntimeDescriptor()?.Name;
            UpdateRuntimeStatus();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI Images initialization failed");
            await _dialogs.ShowErrorAsync("AI Images unavailable",
                "The image generation services could not be initialized.", ex.ToString());
        }

        RefreshSummary();
        UpdateCanGenerate();
    }

    public void ApplyNavigationParameter(object? parameter)
    {
        switch (parameter)
        {
            case AiImageUiMode mode:
                SelectMode(mode);
                break;
            case GenerationMode mode:
                SelectMode(mode);
                break;
            case string text when !string.IsNullOrWhiteSpace(text):
                if (Enum.TryParse<AiImageUiMode>(text, ignoreCase: true, out var uiMode))
                    SelectMode(uiMode);
                else if (Enum.TryParse<GenerationMode>(text, ignoreCase: true, out var generationMode))
                    SelectMode(generationMode);
                break;
        }
    }

    public void SelectMode(AiImageUiMode mode)
    {
        if (SelectedMode != mode) SelectedMode = mode;
    }

    public void SelectMode(GenerationMode mode) => SelectMode(mode switch
    {
        GenerationMode.Edit => AiImageUiMode.Edit,
        GenerationMode.Transform => AiImageUiMode.Transform,
        GenerationMode.Inpaint => AiImageUiMode.Inpaint,
        GenerationMode.Extend => AiImageUiMode.Extend,
        GenerationMode.Reference => AiImageUiMode.Reference,
        _ => AiImageUiMode.Create
    });

    private void LoadSettingsDefaults()
    {
        var sd = _settings.Settings.StableDiffusion;
        HideGeneratedFiles = sd.HideGeneratedFiles;
        OutputDirectoryText = !string.IsNullOrWhiteSpace(sd.DefaultOutputDirectory)
            ? sd.DefaultOutputDirectory
            : _paths.DefaultOutputDirectory;
    }

    private void RefreshSdModels()
    {
        var previousId = SelectedModel?.Id;
        InstalledModels.Clear();
        foreach (var model in _sdModels.InstalledModels
                     .OrderByDescending(m => m.IsValid)
                     .ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            InstalledModels.Add(new AiImageModelOption(model));
        }

        // CAI-06: never fall back to an invalid (needs-validation) model;
        // leaving the selection null surfaces the broken state instead of
        // failing only at enqueue time.
        SelectedModel = InstalledModels.FirstOrDefault(o => o.Id == previousId && o.IsValid)
                        ?? InstalledModels.FirstOrDefault(o => o.IsValid);
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(HasSdModels));
        OnPropertyChanged(nameof(ShowNoSdModelsHint));
    }

    private void RefreshUpscaleModels()
    {
        var previousId = SelectedUpscaleModel?.Id;
        UpscaleModels.Clear();
        var installed = _upscaleModels.InstalledModels.ToDictionary(m => m.Descriptor.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in _upscaleModels.AvailableModels
                     .Where(m => (m.Task == ModelTask.ImageUpscale || m.Task == ModelTask.ImageRestore) && m.SupportsStillImage)
                     .OrderByDescending(m => installed.ContainsKey(m.Id)).ThenBy(m => m.SortOrder))
        {
            installed.TryGetValue(descriptor.Id, out var model);
            UpscaleModels.Add(new UpscaleModelItem(descriptor, model));
        }

        var desired = previousId ?? _settings.Settings.Upscaler.ModelId;
        SelectedUpscaleModel = UpscaleModels.FirstOrDefault(m => m.Id == desired && m.IsInstalled)
                               ?? UpscaleModels.FirstOrDefault(m => m.IsInstalled)
                               ?? UpscaleModels.FirstOrDefault(m => m.Id == desired)
                               ?? UpscaleModels.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedUpscaleModel));
    }

    private void RefreshPresets(string? selectName = null)
    {
        var previousName = SelectedPreset?.IsBuiltIn == false ? SelectedPreset.Name : null;
        _refreshingPresets = true;
        try
        {
            Presets.Clear();
            Presets.Add(AiPresetOption.Default);
            foreach (var preset in _settings.Settings.StableDiffusion.Presets
                         .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Name)))
            {
                Presets.Add(new AiPresetOption(preset.Name, preset.Mode, preset.SettingsJson));
            }

            SelectedPreset = Presets.FirstOrDefault(o => selectName is not null &&
                                  string.Equals(o.Name, selectName, StringComparison.OrdinalIgnoreCase))
                             ?? Presets.FirstOrDefault(o => previousName is not null &&
                                  string.Equals(o.Name, previousName, StringComparison.OrdinalIgnoreCase))
                             ?? Presets[0];
            // Presets[0] is the shared AiPresetOption.Default instance: when
            // it was already selected, the assignment above is suppressed by
            // the toolkit while Presets.Clear() nulled the picker selection.
            OnPropertyChanged(nameof(SelectedPreset));
        }
        finally
        {
            _refreshingPresets = false;
        }
    }

    private SdCppRuntimeDescriptor? PickRuntimeDescriptor()
    {
        var available = _runtimes.AvailableRuntimes;
        if (available.Count == 0) return null;
        // Same selector the runtime manager uses for installed builds
        // (GpuBackendSelector.SelectPreferred): explicit settings preference
        // wins, otherwise NVIDIA -> CUDA12 then Vulkan, AMD -> ROCm then
        // Vulkan, Intel/unknown -> Vulkan, CPU only as the last resort.
        // No fallback to the first catalog entry: when nothing suitable
        // is available the caller reports the runtime as unavailable
        // instead of silently downloading a worse/incompatible backend.
        var selectedId = GpuBackendSelector.SelectPreferred(
            _gpuVendor, _settings.Settings.StableDiffusion.RuntimeBackendPreference,
            available.Select(r => r.Id));
        if (selectedId is not null)
        {
            var descriptor = available.FirstOrDefault(r =>
                string.Equals(r.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            if (descriptor is not null) return descriptor;
        }

        return null;
    }

    private void UpdateRuntimeStatus()
    {
        var installed = _runtimes.GetInstalled();
        IsRuntimeAvailable = installed is not null;
        if (installed is not null)
        {
            RuntimeStatusText = Loc.F("sd.cpp runtime ready · {0}", installed.Descriptor.Name);
            RuntimeDetailText = Loc.F("{0} · {1} · installed {2}",
                installed.Descriptor.Id, installed.Descriptor.DisplaySize,
                installed.InstalledAt.ToString("d", LocalizationService.CurrentCulture));
        }
        else
        {
            RuntimeStatusText = Loc.T("Stable Diffusion runtime not installed");
            RuntimeDetailText = Loc.F("No sd.cpp runtime was found. Download the {0} build to enable AI image generation.",
                _preferredRuntimeDescriptorName ?? "sd.cpp");
        }

        DownloadRuntimeCommand?.NotifyCanExecuteChanged();
        UpdateRuntimeCommand?.NotifyCanExecuteChanged();
        UpdateCanGenerate();
    }

    public bool CanDownloadRuntime => !IsRuntimeAvailable && !IsDownloadingRuntime;

    [RelayCommand]
    private void ShowBrowser() => IsBrowserOpen = true;

    [RelayCommand]
    private void HideBrowser() => IsBrowserOpen = false;

    [RelayCommand]
    private void OpenSettings() => _navigation.Navigate("Settings");

    [RelayCommand]
    private void ManageModels() => _navigation.Navigate("Models");

    [RelayCommand(CanExecute = nameof(CanDownloadRuntime))]
    private async Task DownloadRuntimeAsync()
    {
        var descriptor = PickRuntimeDescriptor();
        if (descriptor is null)
        {
            await _dialogs.ShowErrorAsync("Runtime unavailable",
                "No sd.cpp runtime build is available to download.");
            return;
        }

        await DownloadRuntimeDescriptorAsync(descriptor);
    }

    public bool CanUpdateRuntime => IsRuntimeAvailable && !IsDownloadingRuntime && _runtimeUpdates is not null;

    /// <summary>Checks for a newer sd.cpp runtime. When the latest release
    /// has no build for the currently installed backend but offers an
    /// alternative backend, the user confirms the switch in a dialog that
    /// names both backends; the current runtime is kept untouched unless
    /// they confirm.</summary>
    [RelayCommand(CanExecute = nameof(CanUpdateRuntime))]
    private async Task UpdateRuntimeAsync()
    {
        if (_runtimeUpdates is null) return;
        var installed = _runtimes.GetInstalled();
        if (installed is null) return;

        SdRuntimeUpdateInfo? info;
        try
        {
            info = await _runtimeUpdates.CheckAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "sd.cpp runtime update check failed");
            await _dialogs.ShowErrorAsync("AI Images runtime update failed", ex.Message, ex.ToString());
            return;
        }
        if (info is null) return;

        var confirmedAlternative = false;
        if (info.IsAlternativeBackendUpdate)
        {
            var alternativeToken = GpuBackendSelector.ToBackendToken(info.AlternativeBackendId) ??
                                   GpuBackendSelector.ToBackendToken(info.AssetName);
            var confirmed = await _dialogs.ConfirmAsync(
                "AI Images runtime update available",
                Loc.F("The latest sd.cpp release ({0}) has no build for your current {1} runtime. Download the {2} build instead, or keep your current runtime?",
                    info.LatestTag,
                    GpuBackendSelector.BackendDisplayName(info.BackendId),
                    GpuBackendSelector.BackendDisplayName(alternativeToken)),
                "Download sd.cpp runtime");
            if (!confirmed) return;
            confirmedAlternative = true;
        }

        SdCppRuntimeDescriptor? descriptor;
        if (_runtimeUpdates is SdCppRuntimeUpdateService concrete)
        {
            descriptor = concrete.ToDescriptor(info, allowAlternativeBackend: confirmedAlternative);
        }
        else if (!info.IsAlternativeBackendUpdate &&
                 !string.Equals(GpuBackendSelector.ToBackendToken(info.BackendId),
                     GpuBackendSelector.Cuda12Token, StringComparison.OrdinalIgnoreCase))
        {
            // Non-concrete update service (not the registered production
            // implementation): same-backend update from the installed
            // template. CUDA is excluded because it needs the same-release
            // cudart overlay (SDR-06), which only the concrete service tracks.
            descriptor = installed.Descriptor with
            {
                Version = info.LatestTag,
                DownloadUrl = info.DownloadUrl,
                FileSizeBytes = info.AssetSizeBytes,
                Sha256 = info.AssetSha256
            };
        }
        else
        {
            descriptor = null;
        }

        if (descriptor is null)
        {
            await _dialogs.ShowErrorAsync("Runtime download failed",
                Loc.T("The sd.cpp runtime could not be installed."));
            return;
        }

        var downloaded = await DownloadRuntimeDescriptorAsync(descriptor);
        if (downloaded && confirmedAlternative)
        {
            // Record the confirmed choice so runtime selection keeps using
            // the alternative backend instead of reverting to the older
            // preferred-backend install that is still on disk.
            var preference = GpuBackendSelector.ToPreferenceValue(info.AlternativeBackendId) ??
                             GpuBackendSelector.ToPreferenceValue(info.AssetName);
            if (preference is not null)
                await _settings.UpdateAsync(s => s.StableDiffusion.RuntimeBackendPreference = preference);
            UpdateRuntimeStatus();
        }
    }

    private async Task<bool> DownloadRuntimeDescriptorAsync(SdCppRuntimeDescriptor descriptor)
    {
        IsDownloadingRuntime = true;
        RuntimeDownloadPercent = 0;
        RuntimeDownloadProgressText = Loc.T("Downloading sd.cpp runtime…");
        DownloadRuntimeCommand.NotifyCanExecuteChanged();
        UpdateRuntimeCommand.NotifyCanExecuteChanged();
        try
        {
            var progress = new Progress<SdCppRuntimeProgress>(p =>
            {
                RuntimeDownloadPercent = (int)Math.Round(p.Fraction * 100);
                RuntimeDownloadProgressText = Loc.F("Downloading sd.cpp runtime… {0}%", RuntimeDownloadPercent);
            });
            var result = await _runtimes.DownloadAsync(descriptor, progress);
            if (result.Success)
            {
                await _runtimes.InitializeAsync();
                _preferredRuntimeDescriptorName = descriptor.Name;
                UpdateRuntimeStatus();
                RefreshSdModels();
                _notifications.Notify("Stable Diffusion runtime installed", descriptor.Name, NotificationSeverity.Success);
                return true;
            }
            await _dialogs.ShowErrorAsync("Runtime download failed",
                result.Error ?? Loc.T("The sd.cpp runtime could not be installed."), result.Details);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "sd.cpp runtime download failed");
            await _dialogs.ShowErrorAsync("Runtime download failed", ex.Message, ex.ToString());
            return false;
        }
        finally
        {
            IsDownloadingRuntime = false;
            RuntimeDownloadPercent = 0;
            DownloadRuntimeCommand.NotifyCanExecuteChanged();
            UpdateRuntimeCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanImportFolder))]
    private async Task ImportFolderAsync()
    {
        var folder = await _filePicker.PickFolderAsync(OutputDirectoryText);
        if (string.IsNullOrWhiteSpace(folder)) return;

        IsImportingFolder = true;
        ImportProgressFraction = 0;
        ImportProgressText = Loc.T("Scanning folder\u2026");
        ImportFolderCommand.NotifyCanExecuteChanged();
        try
        {
            var progress = new Progress<SdImageImportProgress>(p =>
            {
                ImportProgressFraction = p.Fraction;
                ImportProgressText = p.Stage switch
                {
                    SdImageImportStage.Scanning => Loc.T("Scanning folder\u2026"),
                    SdImageImportStage.Importing => Loc.F("Importing models\u2026 {0}/{1}", p.FilesScanned, Math.Max(p.TotalFiles, 1)),
                    _ => Loc.T("Done")
                };
            });
            var result = await _sdModels.ImportFolderAsync(folder, progress);
            RefreshSdModels();
            if (result.ImportedCount > 0)
            {
                _notifications.Notify("Models imported",
                    Loc.F("{0} model(s) imported from {1}.", result.ImportedCount, Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))),
                    NotificationSeverity.Success);
            }
            else if (result.Errors.Count == 0)
            {
                await _dialogs.ShowErrorAsync("Folder import failed",
                    Loc.T("No diffusion model files were found in that folder."));
            }
            if (result.Errors.Count > 0)
            {
                await _dialogs.ShowErrorAsync("Folder import failed", string.Join("\n", result.Errors.Take(5)));
            }
        }
        catch (OperationCanceledException)
        {
            // Import cancelled by the user.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SD model folder import failed");
            await _dialogs.ShowErrorAsync("Folder import failed", ex.Message, ex.ToString());
        }
        finally
        {
            IsImportingFolder = false;
            ImportFolderCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanImportFolder() => !IsImportingFolder;

    public void SetSourceImagePath(string? path)
    {
        SourceImagePath = string.IsNullOrWhiteSpace(path) ? null : path;
    }

    [RelayCommand]
    private async Task BrowseSourceAsync()
    {
        var files = await _filePicker.PickUpscaleImagesAsync();
        if (files.Count > 0) SetSourceImagePath(files[0]);
    }

    [RelayCommand]
    private void RemoveSource() => SetSourceImagePath(null);

    [RelayCommand]
    private async Task BrowseReferenceAsync()
    {
        var files = await _filePicker.PickUpscaleImagesAsync();
        if (files.Count > 0) await AddReferenceImagesAsync(files);
    }

    public Task AddReferenceImagesAsync(IReadOnlyList<string> paths)
    {
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            if (ReferenceImages.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
            ReferenceImages.Add(new AiReferenceImageItem(path, RemoveReferenceItem));
        }

        return Task.CompletedTask;
    }

    private void RemoveReferenceItem(AiReferenceImageItem item) => ReferenceImages.Remove(item);

    [RelayCommand]
    private async Task ChooseOutputAsync()
    {
        var folder = await _filePicker.PickFolderAsync(
            string.IsNullOrWhiteSpace(OutputDirectoryText) ? null : OutputDirectoryText);
        if (!string.IsNullOrWhiteSpace(folder)) OutputDirectoryText = folder;
    }

    [RelayCommand]
    private void RandomizeSeed() =>
        SeedText = Random.Shared.NextInt64(0, 1_000_000_000L).ToString(CultureInfo.InvariantCulture);

    [RelayCommand]
    private void ReuseLastSeed()
    {
        if (_lastUsedSeed is { } seed)
            SeedText = seed.ToString(CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    private void SwapDimensions()
    {
        _updatingDimensions = true;
        try
        {
            (WidthText, HeightText) = (HeightText, WidthText);
        }
        finally
        {
            _updatingDimensions = false;
        }

        if (!string.Equals(SelectedAspect?.Value, "1:1", StringComparison.Ordinal))
        {
            var custom = AspectOptions.FirstOrDefault(o => o.Value == "custom");
            if (custom is not null) SelectedAspect = custom;
        }

        UpdateCanGenerate();
        RefreshSummary();
    }

    [RelayCommand]
    private void ClearMask() => ClearMaskAction?.Invoke();

    [RelayCommand]
    private async Task SavePresetAsync()
    {
        if (IsUpscaleMode)
        {
            await _dialogs.ShowMessageAsync(Loc.T("Presets unavailable"),
                Loc.T("Presets store generation settings and are not available for AI upscaling."));
            return;
        }

        if (!TryParseSeed(out var seed, out var seedError, Math.Clamp((int)Math.Round(BatchCount), 1, 16)))
        {
            await _dialogs.ShowErrorAsync(Loc.T("Invalid seed"), seedError);
            return;
        }

        if (!DimensionsValid())
        {
            await _dialogs.ShowErrorAsync(Loc.T("Invalid resolution"),
                "Width and height must be between 256 and 4096 pixels and a multiple of 8.");
            return;
        }

        var name = PresetNameText?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
        {
            var number = 1;
            while (_settings.Settings.StableDiffusion.Presets.Any(p =>
                       string.Equals(p.Name, Loc.F("Preset {0}", number), StringComparison.OrdinalIgnoreCase)))
            {
                number++;
            }

            name = Loc.F("Preset {0}", number);
        }

        var mode = SelectedGenerationMode;
        // CAI-05 (VM part): a preset must not persist the current output
        // folder or hide-files choice; applying it must not teleport them.
        // (Runs has no settings field yet: Domain slice handoff.)
        var presetSettings = BuildGenerationSettings(
            seed, "", ResolveOutputDirectory(), Math.Clamp((int)Math.Round(BatchCount), 1, 16));
        presetSettings.OutputDirectory = "";
        presetSettings.HideOutputFiles = false;
        var json = _serializer.Serialize(presetSettings);
        var presetName = name;
        await _settings.UpdateAsync(s =>
        {
            var presets = s.StableDiffusion.Presets
                .Where(p => !string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase)).ToList();
            presets.Add(new GenerationPreset(presetName, mode, json));
            s.StableDiffusion.Presets = presets;
        });
        PresetNameText = "";
        RefreshPresets(presetName);
        _notifications.Notify(Loc.T("Preset saved"), presetName, NotificationSeverity.Success);
    }

    [RelayCommand]
    private async Task DeletePresetAsync()
    {
        var preset = SelectedPreset;
        if (preset is null || preset.IsBuiltIn) return;
        await _settings.UpdateAsync(s =>
            s.StableDiffusion.Presets = s.StableDiffusion.Presets
                .Where(p => !string.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase)).ToList());
        RefreshPresets();
        _notifications.Notify(Loc.T("Preset deleted"), preset.Name, NotificationSeverity.Info);
    }

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task GenerateAsync()
    {
        if (IsGenerating) return;
        // N-02/CAI-03: claim the busy flag BEFORE any await (validation
        // dialogs, inspect, mask export) so a second activation cannot
        // re-enter and enqueue a duplicate batch. Reset by the finally
        // below (and GenerateUpscaleAsync's own).
        IsGenerating = true;
        UpdateCanGenerate();
        try
        {
        if (IsUpscaleMode)
        {
            await GenerateUpscaleAsync();
            return;
        }

        if (!IsRuntimeAvailable)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Stable Diffusion runtime not installed"),
                Loc.T("Download the sd.cpp runtime before generating images."));
            return;
        }

        if (SelectedModel is null)
        {
            await _dialogs.ShowErrorAsync(Loc.T("No image model installed"),
                Loc.T("Explore models to download an image generation model first."));
            return;
        }

        if (string.IsNullOrWhiteSpace(Prompt))
        {
            await _dialogs.ShowErrorAsync(Loc.T("Prompt required"),
                Loc.T("Enter a prompt describing the image to generate."));
            return;
        }

        if (HasSourceMode && !HasSourceImage)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Source image required"),
                Loc.T("Choose a source image for this mode."));
            return;
        }

        if (IsReferenceMode && !HasReferenceImages)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Reference image required"),
                Loc.T("Add at least one reference image."));
            return;
        }

        if (IsExtendMode && ExtendLeft <= 0 && ExtendRight <= 0 && ExtendTop <= 0 && ExtendBottom <= 0)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Extend amount required"),
                Loc.T("Choose how far to extend the image on at least one side."));
            return;
        }

        if (!DimensionsValid())
        {
            await _dialogs.ShowErrorAsync(Loc.T("Invalid resolution"),
                Loc.T("Width and height must be between 256 and 4096 pixels and a multiple of 8."));
            return;
        }

        if (!TryParseSeed(out var baseSeed, out var seedError, TotalImages))
        {
            await _dialogs.ShowErrorAsync(Loc.T("Invalid seed"), seedError);
            return;
        }

        string maskPath = "";
        // N-02: capture the source the mask will be exported for, before
        // the export await, so a mid-export source switch cannot pair the
        // exported mask with a different image at enqueue time.
        var capturedSourcePath = SourceImagePath;
        if (IsInpaintMode)
        {
            if (MaskExporter is null)
            {
                await _dialogs.ShowErrorAsync(Loc.T("Mask painting unavailable"),
                    Loc.T("The mask painting surface is not available right now."));
                return;
            }

            var exported = await MaskExporter();
            if (string.IsNullOrWhiteSpace(exported) || !File.Exists(exported))
            {
                await _dialogs.ShowErrorAsync(Loc.T("Mask required"),
                    Loc.T("Paint the area to regenerate before generating the image."));
                return;
            }

            maskPath = exported;
        }

        IsGenerating = true;
        UpdateCanGenerate();
        // CAI-04: capture counts before the try so the catch handlers can
        // report/advance state for a partially enqueued batch.
        var enqueued = 0;
        var total = TotalImages;
        try
        {
            var outputDirectory = ResolveOutputDirectory();
            var inputsDirectory = Path.Combine(_paths.CacheDirectory, "gen-inputs");
            Directory.CreateDirectory(inputsDirectory);
            var slug = SlugifyPrompt(Prompt);
            var modeKey = SelectedMode.ToString().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(maskPath))
            {
                // CAI-07: the exported mask is deleted once its last
                // tracked job reaches a terminal state (see OnJobChanged).
                _activeMaskPath = maskPath;
            }

            // One job per requested image. JobRequest carries a single
            // settings object, so per-variant seeds (base+i) and the engine's
            // "only the first image of a batch is written per item" behaviour
            // both require one single-item job per image with BatchCount=1;
            // the generation slot cap in JobService serializes them safely.
            for (var i = 0; i < total; i++)
            {
                var seed = baseSeed < 0 ? -1L : baseSeed + i;
                var settings = BuildGenerationSettings(seed, maskPath, outputDirectory, 1);
                JobInput input;
                if (IsReferenceMode || SelectedMode == AiImageUiMode.Create)
                {
                    var placeholder = Path.Combine(inputsDirectory, $"{slug}-{i + 1:D3}.txt");
                    File.WriteAllText(placeholder, "{}");
                    input = new JobInput
                    {
                        Path = placeholder,
                        Info = null,
                        PreferredOutputName = $"{slug}-{i + 1:D3}"
                    };
                }
                else
                {
                    var stem = Path.GetFileNameWithoutExtension(capturedSourcePath!);
                    input = new JobInput
                    {
                        // Info stays null for generation jobs: the validator
                        // only warns about uninspected inputs for
                        // GenerateImage, and the engine reads the file itself.
                        Path = capturedSourcePath!,
                        Info = null,
                        PreferredOutputName = $"{stem}-{modeKey}-{i + 1:D3}"
                    };
                }

                var request = new JobRequest
                {
                    Operation = OperationKind.GenerateImage,
                    Title = total > 1
                        ? Loc.F("Generate image ({0}) {1}/{2}", Loc.T(ModeTitle), i + 1, total)
                        : Loc.F("Generate image ({0})", Loc.T(ModeTitle)),
                    Settings = settings,
                    Inputs = [input]
                };
                var job = await _jobs.EnqueueAsync(request);
                _trackedJobs.Add(job.Id);
                if (!string.IsNullOrWhiteSpace(maskPath))
                    _maskJobIds.Add(job.Id);
                enqueued++;
            }

            if (baseSeed >= 0)
            {
                _lastUsedSeed = baseSeed + Math.Max(0, enqueued - 1);
            }
            else
            {
                _lastUsedSeed = null;
            }

            OnPropertyChanged(nameof(HasLastSeed));
            JobStatusText = Loc.F("Queued {0}", LocalizationService.P("Count.Image", enqueued));
            if (enqueued > 0)
                _notifications.Notify("Added to processing queue", JobStatusText, NotificationSeverity.Success);
        }
        catch (JobValidationException ex)
        {
            HandlePartialEnqueue(enqueued, total, baseSeed, maskPath);
            await _dialogs.ShowJobValidationAsync(ex.Validation);
        }
        catch (Exception ex)
        {
            HandlePartialEnqueue(enqueued, total, baseSeed, maskPath);
            _logger.LogError(ex, "Could not enqueue image generation job");
            await _dialogs.ShowErrorAsync(Loc.T("Could not generate the image"), ex.Message, ex.ToString());
        }
        finally
        {
            IsGenerating = false;
            UpdateCanGenerate();
        }
        }
        finally
        {
            IsGenerating = false;
            UpdateCanGenerate();
        }
    }

    private async Task GenerateUpscaleAsync()
    {
        if (!HasSourceImage)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Source image required"), Loc.T("Choose a source image to upscale."));
            return;
        }

        if (SelectedUpscaleModel?.IsInstalled != true)
        {
            await _dialogs.ShowErrorAsync(Loc.T("AI model required"),
                Loc.T("Install an AI upscale model before upscaling. Open Manage models to install one."));
            return;
        }

        MediaInfo info;
        try
        {
            // Mirrors UpscalerViewModel, which inspects every file at import:
            // the upscaling validator rejects unreadable/animated/vector
            // inputs, and the engine reads dimensions from the file itself.
            info = await _inspector.InspectAsync(SourceImagePath!, MediaCategory.Image);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not inspect the source image for upscaling");
            await _dialogs.ShowErrorAsync("Source image could not be read", ex.Message, ex.ToString());
            return;
        }

        if (!info.IsReadable || info.Category != MediaCategory.Image || info.IsAnimated || info.IsMultipage || info.IsVector)
        {
            await _dialogs.ShowErrorAsync("Unsupported source image",
                "Animated, multi-page and vector images cannot be upscaled; choose a still image instead.");
            return;
        }

        IsGenerating = true;
        UpdateCanGenerate();
        try
        {
            var scale = SelectedUpscaleModel.Descriptor.ScaleFactor > 0
                ? SelectedUpscaleModel.Descriptor.ScaleFactor
                : 4;
            var settings = new UpscaleSettings
            {
                Method = UpscaleMethod.Ai,
                Algorithm = ResamplingAlgorithm.Lanczos,
                ModelId = SelectedUpscaleModel.Id,
                ScaleFactor = scale,
                PreserveAspectRatio = true,
                ExecutionProvider = SelectedExecutionProvider?.Value ?? ExecutionProviderKind.Auto,
                OutputFormatId = FormatIds.Auto,
                OutputQuality = 95,
                PreserveMetadata = true,
                PreserveAlpha = true,
                OutputDirectory = ResolveOutputDirectory(),
                HideOutputFiles = HideGeneratedFiles,
                UseInputFolderAsOutput = HasSourceMode && UseInputFolder,
                CollisionPolicy = CollisionPolicy.UniqueName
            };
            var request = new JobRequest
            {
                Operation = OperationKind.UpscaleAi,
                Title = Loc.F("AI upscale {0} · {1}×", LocalizationService.P("Count.Image", 1), scale),
                Settings = settings,
                Inputs = [new JobInput { Path = SourceImagePath!, Info = info }]
            };
            var job = await _jobs.EnqueueAsync(request);
            _trackedJobs.Add(job.Id);
            JobStatusText = Loc.F("Queued {0}", LocalizationService.P("Count.Image", 1));
            _notifications.Notify("Added to processing queue", job.Title, NotificationSeverity.Success);
        }
        catch (JobValidationException ex)
        {
            await _dialogs.ShowJobValidationAsync(ex.Validation);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not enqueue AI upscale job");
            await _dialogs.ShowErrorAsync("Could not upscale the image", ex.Message, ex.ToString());
        }
        finally
        {
            IsGenerating = false;
            UpdateCanGenerate();
        }
    }

    [RelayCommand]
    private void OpenGalleryFolder()
    {
        var item = SelectedGalleryItem;
        var directory = item is not null ? Path.GetDirectoryName(item.Path) : ResolveOutputDirectory();
        if (string.IsNullOrWhiteSpace(directory)) return;
        try { Directory.CreateDirectory(directory); } catch { }
        if (Directory.Exists(directory))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true
            });
        }
    }

    [RelayCommand]
    private async Task CopyGalleryImageAsync()
    {
        var item = SelectedGalleryItem;
        if (item is null) return;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(item.Path);
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            _notifications.Notify("Image copied", item.FileName, NotificationSeverity.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not copy the gallery image to the clipboard");
            await _dialogs.ShowErrorAsync("Copy failed", ex.Message, ex.ToString());
        }
    }

    [RelayCommand]
    private async Task SendToUpscalerAsync()
    {
        // Previously this only navigated to the Upscaler page with the image
        // staged; users reported it never queued. Mirror the Upscaler page's
        // own AddToQueue flow (UpscalerViewModel.AddToQueueAsync) and this
        // VM's GenerateUpscaleAsync: require an installed AI upscale model
        // (with the same model-required prompt), inspect/validate the still
        // image, honour the collision-policy default (with the same
        // overwrite confirmation), enqueue one AI upscale job, notify with
        // the job title and navigate to the Queue. Never a silent no-op.
        if (_sendingToUpscaler) return;
        if (SelectedGalleryItem is not { } item)
        {
            await _dialogs.ShowErrorAsync("Source image required", "Choose an image to upscale.");
            return;
        }

        if (!File.Exists(item.Path))
        {
            await _dialogs.ShowErrorAsync("Source image required", "Choose an image to upscale.");
            return;
        }

        var model = SelectedUpscaleModel is { IsInstalled: true } selected && UpscaleModels.Contains(selected)
            ? selected
            : UpscaleModels.FirstOrDefault(m => m.IsInstalled)
              ?? (SelectedUpscaleModel?.IsInstalled == true ? SelectedUpscaleModel : null);
        if (model is null)
        {
            var manage = await _dialogs.ConfirmAsync("AI model required",
                "Install an AI model before starting AI upscaling. Open Model Management now?",
                "Manage models", "Cancel");
            if (manage) _navigation.Navigate("Models");
            return;
        }

        SelectedUpscaleModel = model;

        MediaInfo info;
        try
        {
            info = await _inspector.InspectAsync(item.Path, MediaCategory.Image);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not inspect the gallery image for upscaling");
            await _dialogs.ShowErrorAsync("Source image could not be read", ex.Message, ex.ToString());
            return;
        }

        if (!info.IsReadable || info.Category != MediaCategory.Image || info.IsAnimated || info.IsMultipage || info.IsVector)
        {
            await _dialogs.ShowErrorAsync("Unsupported source image",
                "Animated, multi-page and vector images cannot be upscaled; choose a still image instead.");
            return;
        }

        var collisionPolicy = _settings.Settings.Converter.CollisionPolicy;
        if (collisionPolicy == CollisionPolicy.Overwrite)
        {
            var proceed = await _dialogs.ConfirmAsync("Replace existing files?",
                "Existing output files may be replaced only for this batch. Source images are never modified.",
                "Use Replace mode", "Cancel", destructive: true);
            if (!proceed) return;
        }

        _sendingToUpscaler = true;
        try
        {
            var scale = model.Descriptor.ScaleFactor > 0 ? model.Descriptor.ScaleFactor : 4;
            var settings = new UpscaleSettings
            {
                Method = UpscaleMethod.Ai,
                Algorithm = ResamplingAlgorithm.Lanczos,
                ModelId = model.Id,
                ScaleFactor = scale,
                PreserveAspectRatio = true,
                ExecutionProvider = SelectedExecutionProvider?.Value ?? ExecutionProviderKind.Auto,
                OutputFormatId = FormatIds.Auto,
                OutputQuality = 95,
                PreserveMetadata = true,
                PreserveAlpha = true,
                OutputDirectory = ResolveOutputDirectory(),
                HideOutputFiles = HideGeneratedFiles,
                CollisionPolicy = collisionPolicy
            };
            var request = new JobRequest
            {
                Operation = OperationKind.UpscaleAi,
                Title = Loc.F("AI upscale {0} \u00b7 {1}\u00d7", LocalizationService.P("Count.Image", 1), scale),
                Settings = settings,
                Inputs = [new JobInput { Path = item.Path, Info = info }]
            };
            var job = await _jobs.EnqueueAsync(request);
            _trackedJobs.Add(job.Id);
            JobStatusText = Loc.F("Queued {0}", LocalizationService.P("Count.Image", 1));
            _notifications.Notify("Added to processing queue", job.Title, NotificationSeverity.Success);
            _navigation.Navigate("Queue");
        }
        catch (JobValidationException ex)
        {
            await _dialogs.ShowJobValidationAsync(ex.Validation);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not enqueue gallery upscale job");
            await _dialogs.ShowErrorAsync("Could not upscale the image", ex.Message, ex.ToString());
        }
        finally
        {
            _sendingToUpscaler = false;
        }
    }

    private ImageGenerationSettings BuildGenerationSettings(long seed, string maskPath, string outputDirectory, int batchCount)
    {
        ParseDimension(WidthText, out var width);
        ParseDimension(HeightText, out var height);
        return new ImageGenerationSettings
        {
            Prompt = Prompt?.Trim() ?? "",
            NegativePrompt = NegativePrompt?.Trim() ?? "",
            ModelId = SelectedModel?.Id ?? "",
            Mode = SelectedGenerationMode,
            Width = width,
            Height = height,
            Steps = Math.Clamp((int)Math.Round(Steps), 1, 150),
            Guidance = Math.Clamp(Guidance, 0, 30),
            BatchCount = Math.Clamp(batchCount, 1, 16),
            Seed = seed,
            Sampler = MapAutoText(SamplerText),
            Scheduler = MapAutoText(SchedulerText),
            Strength = Math.Clamp(Strength, 0, 1),
            MaskPath = maskPath ?? "",
            ReferenceImagePaths = ReferenceImages.Select(r => r.Path).ToList(),
            ExtendLeft = Math.Clamp((int)Math.Round(ExtendLeft), 0, 1024),
            ExtendRight = Math.Clamp((int)Math.Round(ExtendRight), 0, 1024),
            ExtendTop = Math.Clamp((int)Math.Round(ExtendTop), 0, 1024),
            ExtendBottom = Math.Clamp((int)Math.Round(ExtendBottom), 0, 1024),
            OutputFormatId = "png",
            ExecutionProvider = SelectedExecutionProvider?.Value ?? ExecutionProviderKind.Auto,
            HideOutputFiles = HideGeneratedFiles,
            UseInputFolderAsOutput = HasSourceMode && UseInputFolder,
            OutputDirectory = outputDirectory,
            CollisionPolicy = CollisionPolicy.UniqueName
        };
    }

    private void ApplyGenerationSettings(ImageGenerationSettings settings)
    {
        _updatingDimensions = true;
        try
        {
            WidthText = settings.Width.ToString(CultureInfo.InvariantCulture);
            HeightText = settings.Height.ToString(CultureInfo.InvariantCulture);
            SelectedAspect = AspectOptionFor(settings.Width, settings.Height)
                             ?? AspectOptions.FirstOrDefault(o => o.Value == "custom");
        }
        finally
        {
            _updatingDimensions = false;
        }

        Prompt = settings.Prompt ?? "";
        NegativePrompt = settings.NegativePrompt ?? "";
        Steps = settings.Steps;
        Guidance = settings.Guidance;
        BatchCount = settings.BatchCount;
        SeedText = settings.Seed >= 0 ? settings.Seed.ToString(CultureInfo.InvariantCulture) : "";
        SamplerText = string.IsNullOrWhiteSpace(settings.Sampler) ? "Auto" : settings.Sampler;
        SchedulerText = string.IsNullOrWhiteSpace(settings.Scheduler) ? "Auto" : settings.Scheduler;
        Strength = settings.Strength;
        ExtendLeft = settings.ExtendLeft;
        ExtendRight = settings.ExtendRight;
        ExtendTop = settings.ExtendTop;
        ExtendBottom = settings.ExtendBottom;
        SelectedExecutionProvider = ExecutionProviderOptions.FirstOrDefault(o => o.Value == settings.ExecutionProvider)
                                    ?? ExecutionProviderOptions[0];

        // CAI-05 (VM part): presets no longer restore the output folder or
        // hide-files choice saved with them (older presets may still carry
        // baked-in values; ignore them). Runs restoration is a Domain
        // handoff (no Runs field on ImageGenerationSettings yet).

        ReferenceImages.Clear();
        foreach (var path in settings.ReferenceImagePaths ?? [])
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                ReferenceImages.Add(new AiReferenceImageItem(path, RemoveReferenceItem));
        }

        if (!string.IsNullOrWhiteSpace(settings.ModelId))
        {
            var option = InstalledModels.FirstOrDefault(o => string.Equals(o.Id, settings.ModelId, StringComparison.OrdinalIgnoreCase));
            if (option is not null) SelectedModel = option;
        }

        SelectMode(settings.Mode);
        RaiseEditableComboTexts();
    }

    public void RaiseEditableComboTexts()
    {
        // Width/Height/Sampler/Scheduler are editable (Text-bound)
        // ComboBoxes with no SelectedItem binding: after async option loads,
        // preset/store resets and mode switches (which collapse and rebuild
        // the generation panel), re-raise their Text so the closed control
        // re-displays the current text instead of a stale/null selection.
        OnPropertyChanged(nameof(WidthText));
        OnPropertyChanged(nameof(HeightText));
        OnPropertyChanged(nameof(SamplerText));
        OnPropertyChanged(nameof(SchedulerText));
    }

    private void ResetGenerationDefaults()
    {
        Prompt = "";
        NegativePrompt = "";
        _updatingDimensions = true;
        try
        {
            WidthText = "1024";
            HeightText = "1024";
            SelectedAspect = AspectOptions[0];
        }
        finally
        {
            _updatingDimensions = false;
        }

        Steps = 20;
        Guidance = 7.0;
        BatchCount = 1;
        Runs = 1;
        SeedText = "";
        Strength = 0.75;
        ExtendLeft = 0;
        ExtendRight = 0;
        ExtendTop = 0;
        ExtendBottom = 0;
        SamplerText = "Auto";
        SchedulerText = "Auto";
        SelectedExecutionProvider = ExecutionProviderOptions.FirstOrDefault(o => o.Value == ExecutionProviderKind.Auto)
                                    ?? ExecutionProviderOptions[0];
        BrushSize = 24;
        IsEraseMask = false;
        ReferenceImages.Clear();
        SelectedModel = InstalledModels.FirstOrDefault(o => o.IsValid);
        RaiseEditableComboTexts();
        RefreshSummary();
        UpdateCanGenerate();
    }

    private void ApplyPreset(AiPresetOption preset)
    {
        if (preset.IsBuiltIn)
        {
            ResetGenerationDefaults();
            return;
        }

        try
        {
            if (_serializer.Deserialize(OperationKind.GenerateImage, preset.SettingsJson) is ImageGenerationSettings settings)
                ApplyGenerationSettings(settings);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not apply AI preset {Name}: {Message}", preset.Name, ex.Message);
        }
    }

    private Option<string>? AspectOptionFor(int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var divisor = Gcd(width, height);
        var key = $"{width / divisor}:{height / divisor}";
        return AspectOptions.FirstOrDefault(o => string.Equals(o.Value, key, StringComparison.OrdinalIgnoreCase));
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) { var t = b; b = a % b; a = t; }
        return a;
    }

    private void ApplyAspect(string key)
    {
        if (string.Equals(key, "custom", StringComparison.OrdinalIgnoreCase)) return;
        var parts = key.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var ratioW) || !int.TryParse(parts[1], out var ratioH)) return;
        var longest = 1024;
        if (ParseDimension(WidthText, out var currentW) && ParseDimension(HeightText, out var currentH))
            longest = Math.Clamp(Math.Max(currentW, currentH), 256, 2048);
        var maxRatio = Math.Max(ratioW, ratioH);
        var width = RoundTo8(longest * ratioW / (double)maxRatio);
        var height = RoundTo8(longest * ratioH / (double)maxRatio);
        _updatingDimensions = true;
        try
        {
            WidthText = width.ToString(CultureInfo.InvariantCulture);
            HeightText = height.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _updatingDimensions = false;
        }

        UpdateCanGenerate();
        RefreshSummary();
    }

    private static int RoundTo8(double value) =>
        Math.Clamp((int)(Math.Round(value / 8.0) * 8), 256, 4096);

    private static string MapAutoText(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        return string.IsNullOrWhiteSpace(trimmed) || trimmed.Equals("Auto", StringComparison.OrdinalIgnoreCase)
            ? ""
            : trimmed;
    }

    private static bool ParseDimension(string? text, out int value)
    {
        value = 0;
        return int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private bool DimensionsValid() =>
        ParseDimension(WidthText, out var width) && width is >= 256 and <= 4096 && width % 8 == 0 &&
        ParseDimension(HeightText, out var height) && height is >= 256 and <= 4096 && height % 8 == 0;

    // CAI-04: a mid-batch enqueue failure leaves earlier jobs queued. Advance
    // the last-used seed past exactly those jobs and say so, so a retry does
    // not silently duplicate them. With nothing enqueued, an exported mask
    // has no job to consume it and is deleted immediately.
    private void HandlePartialEnqueue(int enqueued, int total, long baseSeed, string maskPath)
    {
        if (enqueued <= 0)
        {
            if (!string.IsNullOrWhiteSpace(maskPath))
            {
                try { if (File.Exists(maskPath)) File.Delete(maskPath); } catch { }
                if (string.Equals(_activeMaskPath, maskPath, StringComparison.OrdinalIgnoreCase))
                    _activeMaskPath = null;
            }

            return;
        }

        _lastUsedSeed = baseSeed >= 0 ? baseSeed + enqueued - 1 : null;
        OnPropertyChanged(nameof(HasLastSeed));
        JobStatusText = Loc.F("Queued {0} of {1}. The remaining images were not queued.", enqueued, total);
    }

    // CAI-07: prune deterministic placeholder inputs (and, at startup,
    // stale mask exports). Placeholder .txt files are never read by the
    // engine; they only need to exist at enqueue time.
    private void PruneGenInputsCache(bool includeMasks)
    {
        try
        {
            var directory = Path.Combine(_paths.CacheDirectory, "gen-inputs");
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*.txt"))
            {
                try { File.Delete(file); } catch { }
            }

            if (includeMasks)
            {
                foreach (var file in Directory.EnumerateFiles(directory, "mask-*.png"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    private void ReleaseMaskIfUnused()
    {
        if (_activeMaskPath is null || _maskJobIds.Count > 0) return;
        try { if (File.Exists(_activeMaskPath)) File.Delete(_activeMaskPath); } catch { }
        _activeMaskPath = null;
    }

    private bool TryParseSeed(out long seed, out string error, int totalItems = 1)
    {
        seed = -1;
        error = "";
        var text = SeedText?.Trim() ?? "";
        if (text.Length == 0) return true;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            // CAI-29: reject seeds whose per-item successors would wrap
            // past long.MaxValue into negative (random) seeds.
            if (value >= 0 && totalItems > 1 && value > long.MaxValue - (totalItems - 1))
            {
                error = Loc.F("Seed {0} is too large for {1} images. Enter a smaller seed.", value, totalItems);
                return false;
            }

            seed = value;
            return true;
        }

        error = Loc.F("\"{0}\" is not a valid seed. Leave the seed empty for a random result or enter a whole number.", text);
        return false;
    }

    private string ResolveOutputDirectory()
    {
        if (HasSourceMode && UseInputFolder && !string.IsNullOrWhiteSpace(SourceImagePath))
        {
            var directory = Path.GetDirectoryName(SourceImagePath);
            if (!string.IsNullOrWhiteSpace(directory)) return directory;
        }

        if (!string.IsNullOrWhiteSpace(OutputDirectoryText)) return OutputDirectoryText.Trim();
        return _paths.DefaultOutputDirectory;
    }

    private static string SlugifyPrompt(string? prompt)
    {
        var builder = new System.Text.StringBuilder();
        var lastWasDash = true;
        foreach (var c in (prompt ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }

            if (builder.Length >= 40) break;
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "generated-image" : slug;
    }

    private bool ComputeCanGenerate()
    {
        if (!IsRuntimeAvailable || IsGenerating) return false;
        if (IsUpscaleMode)
            return HasSourceImage && SelectedUpscaleModel?.IsInstalled == true &&
                   !string.IsNullOrWhiteSpace(ResolveOutputDirectory());
        // CAI-06: an invalid (needs-validation) model cannot generate.
        if (SelectedModel is not { IsValid: true }) return false;
        if (string.IsNullOrWhiteSpace(Prompt)) return false;
        if (!DimensionsValid()) return false;
        return SelectedMode switch
        {
            AiImageUiMode.Create => true,
            AiImageUiMode.Reference => HasReferenceImages,
            AiImageUiMode.Extend => HasSourceImage &&
                                    (ExtendLeft > 0 || ExtendRight > 0 || ExtendTop > 0 || ExtendBottom > 0),
            _ => HasSourceImage
        };
    }

    private void UpdateCanGenerate()
    {
        CanGenerate = ComputeCanGenerate();
        GenerateCommand?.NotifyCanExecuteChanged();
    }

    private void RefreshSummary()
    {
        if (IsUpscaleMode)
        {
            var scaleFactor = SelectedUpscaleModel?.Descriptor.ScaleFactor ?? 0;
            var scale = scaleFactor > 0 ? $"{scaleFactor}×" : "×4";
            SummaryText = Loc.F("Upscale · {0} · {1}", SelectedUpscaleModel?.Name ?? Loc.T("no model selected"), scale);
            return;
        }

        var seedText = string.IsNullOrWhiteSpace(SeedText)
            ? Loc.T("random seed")
            : Loc.F("seed {0}", SeedText.Trim());
        SummaryText = Loc.F("{0} · {1}×{2} · {3} · {4}",
            ModeTitle, WidthText?.Trim(), HeightText?.Trim(),
            LocalizationService.P("Count.Image", TotalImages), seedText);
    }

    private async Task InspectSourceAsync(string path)
    {
        try
        {
            var info = await _inspector.InspectAsync(path, MediaCategory.Image);
            if (string.Equals(SourceImagePath, path, StringComparison.OrdinalIgnoreCase) &&
                info.Width is > 0 && info.Height is > 0)
            {
                SourcePixelWidth = info.Width.Value;
                SourcePixelHeight = info.Height.Value;
            }
        }
        catch
        {
            // The preview still renders; mask export falls back to canvas size.
        }
    }

    private void OnReferenceImagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasReferenceImages));
        UpdateCanGenerate();
    }

    private void OnGalleryItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasGalleryItems));
        SyncGallerySelection();
    }

    private void SyncGallerySelection()
    {
        foreach (var item in GalleryItems)
            item.SetSelected(ReferenceEquals(item, SelectedGalleryItem));
    }

    private void OnSdModelsChanged(object? sender, EventArgs e) => EnqueueOnUi(RefreshSdModels);

    private void OnUpscaleModelsChanged(object? sender, EventArgs e) => EnqueueOnUi(RefreshUpscaleModels);

    private void OnRuntimesChanged(object? sender, EventArgs e) => EnqueueOnUi(UpdateRuntimeStatus);

    private void EnqueueOnUi(Action action)
    {
        if (_disposed) return;
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            action();
            return;
        }

        _dispatcher.TryEnqueue(() => { if (!_disposed) action(); });
    }

    private async void SetLivePreview(string base64)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            using var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var writer = new Windows.Storage.Streams.DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
            }
            ras.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(ras);
            LivePreviewImage = bitmap;
        }
        catch
        {
            // Step previews are best-effort; the final image arrives via the gallery.
        }
    }

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        if (_disposed || !_trackedJobs.Contains(e.Job.Id)) return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => OnJobChanged(sender, e));
            return;
        }

        if (!e.Job.IsTerminal)
        {
            JobStatusText = Loc.F("{0} · {1}", e.Job.Title, e.Job.ProgressText);
            var previewBase64 = e.Job.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.PreviewBase64))?.PreviewBase64;
            if (previewBase64 is not null) SetLivePreview(previewBase64);
            return;
        }

        _trackedJobs.Remove(e.Job.Id);
        LivePreviewImage = null;
        PruneGenInputsCache(includeMasks: false);
        if (_maskJobIds.Remove(e.Job.Id))
            ReleaseMaskIfUnused();
        AiGalleryItem? firstNew = null;
        var added = 0;
        foreach (var item in e.Job.Items.Where(i => i.State == JobItemState.Completed && i.OutputPath is not null))
        {
            var outputPath = item.OutputPath!;
            if (!File.Exists(outputPath)) continue;
            if (GalleryItems.Any(g => string.Equals(g.Path, outputPath, StringComparison.OrdinalIgnoreCase))) continue;
            var galleryItem = new AiGalleryItem(outputPath);
            GalleryItems.Add(galleryItem);
            firstNew ??= galleryItem;
            added++;
        }

        if (firstNew is not null && SelectedGalleryItem is null)
            SelectedGalleryItem = firstNew;

        if (added > 0)
        {
            JobStatusText = Loc.F("Finished · {0} ready", LocalizationService.P("Count.Image", added));
        }
        else if (e.Job.FailedItems > 0 || e.Job.State is JobState.Failed or JobState.Cancelled or JobState.Interrupted)
        {
            JobStatusText = Loc.F("Generation failed · {0}", e.Job.Title);
        }
        else
        {
            JobStatusText = Loc.F("Finished · {0}", e.Job.Title);
        }

        UpdateCanGenerate();
    }

    partial void OnSelectedModeChanged(AiImageUiMode value)
    {
        LivePreviewImage = null;
        OnPropertyChanged(string.Empty);
        RaiseEditableComboTexts();
        RefreshSummary();
        UpdateCanGenerate();
    }

    partial void OnSelectedModelChanged(AiImageModelOption? value)
    {
        OnPropertyChanged(nameof(ModelDetailText));
        RefreshSummary();
        UpdateCanGenerate();
    }

    partial void OnSelectedUpscaleModelChanged(UpscaleModelItem? value)
    {
        OnPropertyChanged(nameof(ModelDetailText));
        RefreshSummary();
        UpdateCanGenerate();
    }

    partial void OnSelectedPresetChanged(AiPresetOption? value)
    {
        if (_refreshingPresets || value is null) return;
        ApplyPreset(value);
    }

    partial void OnSelectedAspectChanged(Option<string>? value)
    {
        if (_updatingDimensions || value is null) return;
        ApplyAspect(value.Value);
    }

    partial void OnWidthTextChanged(string value)
    {
        if (!_updatingDimensions && !string.Equals(SelectedAspect?.Value, "custom", StringComparison.Ordinal))
        {
            var custom = AspectOptions.FirstOrDefault(o => o.Value == "custom");
            if (custom is not null) SelectedAspect = custom;
        }

        UpdateCanGenerate();
        RefreshSummary();
    }

    partial void OnHeightTextChanged(string value)
    {
        if (!_updatingDimensions && !string.Equals(SelectedAspect?.Value, "custom", StringComparison.Ordinal))
        {
            var custom = AspectOptions.FirstOrDefault(o => o.Value == "custom");
            if (custom is not null) SelectedAspect = custom;
        }

        UpdateCanGenerate();
        RefreshSummary();
    }

    partial void OnPromptChanged(string value) => UpdateCanGenerate();

    partial void OnSeedTextChanged(string value)
    {
        UpdateCanGenerate();
        RefreshSummary();
    }

    partial void OnStepsChanged(double value)
    {
        OnPropertyChanged(nameof(StepsText));
        UpdateCanGenerate();
    }

    partial void OnGuidanceChanged(double value) => OnPropertyChanged(nameof(GuidanceText));

    partial void OnBatchCountChanged(double value)
    {
        OnPropertyChanged(nameof(BatchCountText));
        RefreshSummary();
    }

    partial void OnRunsChanged(double value)
    {
        OnPropertyChanged(nameof(RunsText));
        RefreshSummary();
    }

    partial void OnStrengthChanged(double value) => OnPropertyChanged(nameof(StrengthText));

    partial void OnExtendLeftChanged(double value)
    {
        OnPropertyChanged(nameof(ExtendLeftText));
        UpdateCanGenerate();
    }

    partial void OnExtendRightChanged(double value)
    {
        OnPropertyChanged(nameof(ExtendRightText));
        UpdateCanGenerate();
    }

    partial void OnExtendTopChanged(double value)
    {
        OnPropertyChanged(nameof(ExtendTopText));
        UpdateCanGenerate();
    }

    partial void OnExtendBottomChanged(double value)
    {
        OnPropertyChanged(nameof(ExtendBottomText));
        UpdateCanGenerate();
    }

    partial void OnBrushSizeChanged(double value) => OnPropertyChanged(nameof(BrushSizeText));

    partial void OnUseInputFolderChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOutputFolder));
        UpdateCanGenerate();
    }

    partial void OnSourceImagePathChanged(string? value)
    {
        SourcePreview = string.IsNullOrWhiteSpace(value) ? null : AiImagePreview.Create(value);
        SourcePixelWidth = 0;
        SourcePixelHeight = 0;
        OnPropertyChanged(nameof(HasSourceImage));
        OnPropertyChanged(nameof(SourceFileName));
        OnPropertyChanged(nameof(ShowOutputFolder));
        RefreshSummary();
        UpdateCanGenerate();
        if (!string.IsNullOrWhiteSpace(value))
            _ = InspectSourceAsync(value);
    }

    partial void OnSelectedGalleryItemChanged(AiGalleryItem? value)
    {
        OnPropertyChanged(nameof(SelectedGalleryItem));
        SyncGallerySelection();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _jobs.JobChanged -= OnJobChanged;
        _sdModels.ModelsChanged -= OnSdModelsChanged;
        _upscaleModels.ModelsChanged -= OnUpscaleModelsChanged;
        _runtimes.RuntimesChanged -= OnRuntimesChanged;
        ReferenceImages.CollectionChanged -= OnReferenceImagesChanged;
        GalleryItems.CollectionChanged -= OnGalleryItemsChanged;
    }
}
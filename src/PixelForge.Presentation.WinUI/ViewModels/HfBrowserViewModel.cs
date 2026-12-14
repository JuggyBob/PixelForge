using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using PixelForge.Application.HuggingFace;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Converters;
using PixelForge.Presentation.Localization;
using PixelForge.Presentation.Services;

namespace PixelForge.Presentation.ViewModels;

/// <summary>One sort choice in the Hugging Face browser picker.</summary>
public sealed class HfSortOption : INotifyPropertyChanged
{
    public HfSortOption(HfModelSort sort, bool isSmallestFirst, string label)
    {
        Sort = sort;
        IsSmallestFirst = isSmallestFirst;
        Label = label;
    }

    public HfModelSort Sort { get; }
    public bool IsSmallestFirst { get; }
    public string Label { get; }
    public HfModelSort ServerSort => IsSmallestFirst ? HfModelSort.Recommended : Sort;
    public string DisplayLabel => Loc.T(Label);

    public event PropertyChangedEventHandler? PropertyChanged;

    public void RefreshLocalization() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayLabel)));

    public override string ToString() => DisplayLabel;
}

/// <summary>
/// Hugging Face model browser: debounced search (350 ms, HistoryViewModel
/// pattern), server sort mapping plus client-side "smallest first" and
/// "fits this PC" post-filtering over the fetched page, per-item preview
/// icons throttled to four concurrent loads, model detail with per-file
/// hardware-fit estimates, README state for the Markdown preview builder,
/// pinned starter models, and verified installs through
/// ISdImageModelManager. Total RAM has no service in the composition root,
/// so it is read once via GlobalMemoryStatusEx (SystemDiagnostics also
/// exposes it, but that service is not part of this view model's contract).
/// </summary>
public sealed partial class HfBrowserViewModel : ObservableObject, IDisposable
{
    private const int SearchLimit = 30;
    private const int DebounceMs = 350;

    private readonly IHuggingFaceService _huggingFace;
    private readonly ISdImageModelManager _models;
    private readonly IGpuMemoryService _gpuMemory;
    // Retained per the Wave 3H hosting/DI contract; RAM totals come from
    // GlobalMemoryStatusEx below because there is no RAM service.
    private readonly ISettingsService _settings;
    private readonly INotificationService _notifications;
    private readonly IDialogService _dialogs;
    private readonly ILogger<HfBrowserViewModel> _logger;
    private readonly DispatcherQueue _dispatcher;

    private readonly SemaphoreSlim _hardwareGate = new(1, 1);
    private readonly SemaphoreSlim _iconSemaphore = new(4, 4);
    private readonly SemaphoreSlim _detailSemaphore = new(4, 4);
    private readonly object _detailCacheLock = new();
    private readonly Dictionary<string, HfModelDetail> _detailCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _previewCacheLock = new();
    private readonly Dictionary<string, string> _previewPathCache = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _searchCts;
    private readonly Dictionary<string, Task<HfModelDetail?>> _detailInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<HfModelListItemViewModel> _iconLoadsInFlight = [];
    private readonly object _iconLoadsLock = new();
    private bool _syncingDisplayItems;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _detailCts;
    private CancellationTokenSource? _iconCts;
    private CancellationTokenSource? _downloadCts;
    private int _searchGeneration;
    private int _detailGeneration;
    private bool _disposed;
    private bool _initializationStarted;
    private Task? _initializeTask;

    private long _vramBytes;
    private long _ramBytes;
    private bool _hardwareLoaded;
    private string _downloadStage = "";

    public HfBrowserViewModel(
        IHuggingFaceService huggingFace,
        ISdImageModelManager models,
        IGpuMemoryService gpuMemory,
        ISettingsService settings,
        INotificationService notifications,
        IDialogService dialogs,
        ILogger<HfBrowserViewModel> logger)
    {
        _huggingFace = huggingFace;
        _models = models;
        _gpuMemory = gpuMemory;
        _settings = settings;
        _notifications = notifications;
        _dialogs = dialogs;
        _logger = logger;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _selectedSortOption = SortOptions[0];
        foreach (var starter in SdStarterModelCatalog.All)
        {
            var starterItem = new HfStarterItemViewModel(starter, this);
            StarterModels.Add(starterItem);
            _starterListItems.Add(new HfModelListItemViewModel(CreateStarterSummary(starter), starterItem));
        }
        Results.CollectionChanged += (_, _) => SyncDisplayItems();
        SyncDisplayItems();
        _models.ModelsChanged += OnModelsChanged;
    }

    /// <summary>Raised by BackCommand; the owning view re-raises its own BackRequested event.</summary>
    public event EventHandler? BackRequested;

    public IReadOnlyList<HfSortOption> SortOptions { get; } =
    [
        new(HfModelSort.Recommended, false, "Recommended"),
        new(HfModelSort.Newest, false, "Latest"),
        new(HfModelSort.MostDownloaded, false, "Most downloaded"),
        new(HfModelSort.MostLikes, false, "Most likes"),
        new(HfModelSort.Name, false, "Name A-Z"),
        new(HfModelSort.Recommended, true, "Smallest first")
    ];

    public ObservableCollection<HfModelListItemViewModel> Results { get; } = [];
    public ObservableCollection<HfModelFileItemViewModel> DetailFiles { get; } = [];
    public ObservableCollection<HfStarterItemViewModel> StarterModels { get; } = [];
    public ObservableCollection<HfModelListItemViewModel> DisplayItems { get; } = [];
    private readonly List<HfModelListItemViewModel> _starterListItems = [];

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private HfSortOption? _selectedSortOption;
    [ObservableProperty] private bool _fitsOnly;
    [ObservableProperty] private bool _showStarters = true;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _searchStatusText = "";
    [ObservableProperty] private HfModelListItemViewModel? _selectedItem;
    [ObservableProperty] private HfModelDetail? _selectedModel;
    [ObservableProperty] private HfModelFileItemViewModel? _selectedFile;
    [ObservableProperty] private bool _isLoadingDetail;
    [ObservableProperty] private string? _detailError;
    [ObservableProperty] private string? _readmeMarkdown;
    [ObservableProperty] private IReadOnlyList<string> _previewImages = [];
    [ObservableProperty] private IReadOnlyList<string> _detailChips = [];
    [ObservableProperty] private string? _detailIconPath;
    [ObservableProperty] private ImageSource? _detailIcon;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private bool _isInstalledForSelected;

    public HfModelSort SelectedSort => SelectedSortOption?.ServerSort ?? HfModelSort.Recommended;
    public bool IsSmallestFirst => SelectedSortOption?.IsSmallestFirst == true;
    public bool HasResults => Results.Count > 0;
    public bool HasDetailError => !string.IsNullOrWhiteSpace(DetailError);
    public bool HasReadme => !string.IsNullOrWhiteSpace(ReadmeMarkdown);
    public bool IsGated => SelectedModel?.Gated == true;
    public bool HasSelectedModel => SelectedModel is not null;
    public string DownloadButtonText => IsInstalledForSelected ? Loc.T("Continue") : Loc.T("Download");

    public string DownloadStatusText => string.IsNullOrWhiteSpace(_downloadStage)
        ? ""
        : Loc.F("{0} · {1}", Loc.T(_downloadStage),
            DownloadProgress.ToString("P0", LocalizationService.CurrentCulture));

    public string MetaUpdatedText => SelectedModel is null
        ? ""
        : Loc.F("Updated {0}", LocalizationService.FormatDate(SelectedModel.LastModified));
    public string MetaDownloadsText => SelectedModel is null
        ? ""
        : Loc.F("{0} downloads", FormatCount(SelectedModel.Downloads));
    public string MetaLikesText => SelectedModel is null
        ? ""
        : Loc.F("{0} likes", FormatCount(SelectedModel.Likes));
    public string MetaSizeText => SelectedModel is null
        ? ""
        : Loc.F("{0} total", FileSizeConverter.FormatBytes(SelectedModel.TotalBytes));
    public string MetaLicenseText => SelectedModel?.LicenseName is { Length: > 0 } license
        ? Loc.F("License: {0}", license)
        : Loc.T("License unknown");
    public string MetaSummaryText => string.Join(" · ",
        new[] { MetaUpdatedText, MetaDownloadsText, MetaLikesText, MetaSizeText, MetaLicenseText }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

    public void RefreshLocalization()
    {
        OnPropertyChanged(string.Empty);
        foreach (var option in SortOptions) option.RefreshLocalization();
        foreach (var item in Results) item.RefreshLocalization();
        foreach (var item in DetailFiles) item.RefreshLocalization();
        foreach (var item in StarterModels) item.RefreshLocalization();
        SearchStatusText = ComputeSearchStatus();
    }

    public async Task InitializeAsync() => _initializeTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        _initializationStarted = true;
        try
        {
            await EnsureHardwareAsync(CancellationToken.None);
            try
            {
                await _models.InitializeAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "SD model manager initialization failed in Hugging Face browser");
            }
            RefreshInstalledStates();
            RefreshStarterFits();
            _logger.LogDebug("Hugging Face browser ready; SD model directory {Directory}",
                _settings.Settings?.StableDiffusion?.ModelDirectory ?? _models.ModelDirectory);
            await LoadSearchAsync();
        }
        catch (OperationCanceledException)
        {
            // Superseded or disposed during initialization.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Hugging Face browser initialization failed");
        }
    }

    // -- Search ------------------------------------------------------------

    partial void OnSearchTextChanged(string value)
    {
        // Mirror HistoryViewModel: invalidate/in-flight-cancel immediately,
        // then run the debounced load.
        _searchGeneration++;
        _loadCts?.Cancel();
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        _ = DebouncedSearchAsync(_searchCts.Token);
        UpdateShowStarters();
    }

    private async Task DebouncedSearchAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(DebounceMs, cancellationToken);
            if (!cancellationToken.IsCancellationRequested && !_disposed)
                await LoadSearchAsync();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query.
        }
    }

    partial void OnSelectedSortOptionChanged(HfSortOption? value)
    {
        OnPropertyChanged(nameof(SelectedSort));
        OnPropertyChanged(nameof(IsSmallestFirst));
        if (_initializationStarted) _ = LoadSearchAsync();
    }

    partial void OnFitsOnlyChanged(bool value)
    {
        if (_initializationStarted) _ = LoadSearchAsync();
    }

    [RelayCommand]
    private async Task SearchAsync() => await LoadSearchAsync();

    [RelayCommand]
    private async Task RefreshAsync() => await LoadSearchAsync();

    private async Task LoadSearchAsync()
    {
        if (_disposed) return;
        // CAI-13: kill any pending debounced search so an immediate load
        // (sort/fits/search button) is not followed by a duplicate one.
        _searchCts?.Cancel();
        var generation = ++_searchGeneration;
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var cancellationToken = _loadCts.Token;
        IsLoading = true;
        try
        {
            // Rows always show size + fit dot, so enrichment (detail fetch for
            // main-file size + fit estimate) runs for every search page.
            var needsEnrichment = true;
            if (needsEnrichment)
                await EnsureHardwareAsync(cancellationToken);

            var summaries = await _huggingFace.SearchAsync(
                SearchText?.Trim() ?? "", SelectedSort, SearchLimit, 0, cancellationToken);
            if (_disposed || cancellationToken.IsCancellationRequested || generation != _searchGeneration)
                return;

            var existingByRepo = new Dictionary<string, HfModelListItemViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Results) existingByRepo.TryAdd(item.RepoId, item);

            var desired = new List<HfModelListItemViewModel>(summaries.Count);
            foreach (var summary in summaries)
            {
                if (existingByRepo.Remove(summary.RepoId, out var wrapper))
                {
                    wrapper.Update(summary);
                    desired.Add(wrapper);
                }
                else
                {
                    desired.Add(new HfModelListItemViewModel(summary));
                }
            }

            if (needsEnrichment)
            {
                await EnrichItemsAsync(desired, cancellationToken);
                if (_disposed || cancellationToken.IsCancellationRequested || generation != _searchGeneration)
                    return;
                if (FitsOnly)
                    // CAI-12: unknown fit (no enrichment/detail) is not "fits": excluded.
                    desired = desired.Where(i => i.EnrichedDetail is not null && i.IsFit).ToList();
                if (IsSmallestFirst)
                    desired = desired
                        .OrderBy(i => i.HasModelFile ? i.MainFileSizeBytes : long.MaxValue)
                        .ToList();
            }

            OnUi(() =>
            {
                SyncInPlace(Results, desired);
                OnPropertyChanged(nameof(HasResults));
                SearchStatusText = ComputeSearchStatus();
                UpdateShowStarters();

                // Auto-select the first result whenever the current detail
                // no longer belongs to the visible page.
                if (Results.Count == 0)
                {
                    if (SelectedItem is not null) SelectedItem = null;
                    else ClearDetail();
                }
                else if (SelectedItem is null || !Results.Contains(SelectedItem))
                {
                    SelectedItem = Results[0];
                }
            });

            StartIconLoads(desired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer search.
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _searchGeneration) return;
            _logger.LogWarning(ex, "Hugging Face search failed");
            OnUi(() => SearchStatusText = Loc.T("No models could be loaded. Check your connection and try again."));
        }
        finally
        {
            if (generation == _searchGeneration && !_disposed)
                OnUi(() => IsLoading = false);
        }
    }

    private string ComputeSearchStatus()
    {
        if (Results.Count > 0) return "";
        return string.IsNullOrWhiteSpace(SearchText)
            ? Loc.T("No models could be loaded. Check your connection and try again.")
            : Loc.T("No models matched your search. Try different keywords.");
    }

    private void UpdateShowStarters() => ShowStarters = string.IsNullOrWhiteSpace(SearchText);

    partial void OnShowStartersChanged(bool value) => SyncDisplayItems();

    /// <summary>Unified list: pinned starters first (when not searching), then search results.</summary>
    public void SyncDisplayItems()
    {
        // CAI-11: sync in place instead of Clear()+rebuild. Clearing churned
        // the TwoWay SelectedItem (null -> ClearDetail) and restarted icon
        // loads for every row on each Results change.
        var desired = new List<HfModelListItemViewModel>(Results.Count + _starterListItems.Count);
        if (ShowStarters)
        {
            foreach (var starter in _starterListItems)
            {
                starter.RefreshStarterTexts();
                desired.Add(starter);
            }
        }
        desired.AddRange(Results);

        var existing = new HashSet<HfModelListItemViewModel>(DisplayItems);
        _syncingDisplayItems = true;
        try
        {
            SyncInPlace(DisplayItems, desired);
        }
        finally
        {
            _syncingDisplayItems = false;
        }

        // Icon loads start only for rows that are new to the list.
        var newRows = desired.Where(i => !existing.Contains(i) && i.IconPath is null).ToList();
        if (newRows.Count > 0)
            StartIconLoads(newRows);
        SyncSelectedCard();
    }

    private void SyncSelectedCard()
    {
        foreach (var item in DisplayItems)
            item.IsSelected = ReferenceEquals(item, SelectedItem);
    }

    private static HfModelSummary CreateStarterSummary(SdStarterModel starter)
    {
        var slash = starter.RepoId.IndexOf('/');
        return new HfModelSummary
        {
            RepoId = starter.RepoId,
            Author = slash > 0 ? starter.RepoId[..slash] : starter.RepoId,
            Name = starter.DisplayName,
            PipelineTag = "text-to-image",
            LicenseName = starter.LicenseName
        };
    }

    private async Task EnrichItemsAsync(List<HfModelListItemViewModel> items, CancellationToken cancellationToken)
    {
        var tasks = items.Select(async item =>
        {
            await _detailSemaphore.WaitAsync(cancellationToken);
            try
            {
                var detail = await GetDetailCachedAsync(item.RepoId, includeReadme: false, cancellationToken);
                ApplyEnrichment(item, detail);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not load detail for fit check of {Repo}", item.RepoId);
                ApplyEnrichment(item, detail: null);
            }
            finally
            {
                _detailSemaphore.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    private void ApplyEnrichment(HfModelListItemViewModel item, HfModelDetail? detail)
    {
        var file = SelectModelFileForFit(detail);
        var fit = file is null
            ? null
            : HfModelFitEstimator.Evaluate(file.SizeBytes, IsGguf(file.FileName), _vramBytes, _ramBytes);
        item.SetEnrichment(detail, fit, file?.SizeBytes ?? 0, file is not null);
    }

    private static HfModelFile? SelectModelFileForFit(HfModelDetail? detail)
    {
        if (detail is null || detail.Files.Count == 0) return null;
        return detail.Files.FirstOrDefault(f => f.IsMainModelFile)
               ?? detail.Files.Where(f => IsModelFileName(f.FileName))
                   .OrderByDescending(f => f.SizeBytes)
                   .FirstOrDefault();
    }

    // -- List icons ----------------------------------------------------------

    private void StartIconLoads(IReadOnlyList<HfModelListItemViewModel> items)
    {
        if (_disposed) return;
        // CAI-11: do not cancel loads for rows that remain in the list just
        // because new rows arrived; dedupe via the in-flight set instead.
        _iconCts ??= new CancellationTokenSource();
        var cancellationToken = _iconCts.Token;
        foreach (var item in items)
        {
            if (item.IconPath is not null) continue;
            bool added;
            lock (_iconLoadsLock) added = _iconLoadsInFlight.Add(item);
            if (!added) continue;
            _ = LoadListIconAsync(item, cancellationToken);
        }
    }

    private async Task LoadListIconAsync(HfModelListItemViewModel item, CancellationToken cancellationToken)
    {
        try
        {
            await _iconSemaphore.WaitAsync(cancellationToken);
            try
            {
                if (item.IconPath is not null || cancellationToken.IsCancellationRequested) return;
                string? path = null;
                try
                {
                    var avatarUrl = await _huggingFace.GetAuthorAvatarUrlAsync(item.Author, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(avatarUrl))
                    {
                        var candidate = await CachePreviewImageAsync(avatarUrl, item.RepoId);
                        if (IsRasterImageFile(candidate)) path = candidate;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { path = null; }
                if (path is null)
                {
                    // CAI-14: a thumbnail must not force a README download per
                    // row. Reuse the enrichment detail already fetched for
                    // the fit check (or the readme-less cache entry).
                    var detail = item.EnrichedDetail
                                 ?? await GetDetailCachedAsync(item.RepoId, includeReadme: false, cancellationToken);
                    var url = detail?.IconUrl ?? detail?.PreviewImages.FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(url)) return;
                    path = await CachePreviewImageAsync(url, item.RepoId);
                }
                if (cancellationToken.IsCancellationRequested || _disposed || !IsRasterImageFile(path)) return;
                OnUi(() => item.IconPath = path);
            }
            finally
            {
                _iconSemaphore.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer search batch.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Preview icon failed for {Repo}", item.RepoId);
        }
        finally
        {
            lock (_iconLoadsLock) _iconLoadsInFlight.Remove(item);
        }
    }

    private static bool IsRasterImageFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[12];
            var read = stream.Read(header, 0, header.Length);
            if (read >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47) return true;
            if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return true;
            if (read >= 6 && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F') return true;
            if (read >= 12 && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
                header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P') return true;
            if (read >= 2 && header[0] == (byte)'B' && header[1] == (byte)'M') return true;
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// Resolves a README/list preview URL to a cached local file through
    /// IHuggingFaceService. Relative URLs resolve against the explicitly
    /// supplied owning <paramref name="repoId"/> (never ambient selection
    /// state, which races with the click); absolute http/https URLs pass
    /// through. Results are memoised ONLY by resolved absolute URL for the
    /// life of this view model, so two repositories sharing a relative
    /// path can never receive each other's image.
    /// </summary>
    public async Task<string> CachePreviewImageAsync(string imageUrl, string? repoId = null)
    {
        var resolved = ResolvePreviewUrl(imageUrl, repoId);
        lock (_previewCacheLock)
        {
            if (_previewPathCache.TryGetValue(resolved, out var cached)) return cached;
        }

        var path = await _huggingFace.CachePreviewImageAsync(resolved);
        lock (_previewCacheLock)
        {
            _previewPathCache[resolved] = path;
        }
        return path;
    }

    private static string ResolvePreviewUrl(string imageUrl, string? repoId)
    {
        var url = imageUrl?.Trim() ?? "";
        if (url.Length == 0) return url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return url;
        if (string.IsNullOrWhiteSpace(repoId)) return url;
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith("/", StringComparison.Ordinal))
            return "https://huggingface.co" + url;
        var relative = url;
        while (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        relative = relative.TrimStart('/');
        var repo = string.Join("/", repoId.Trim().Split('/', '\\').Select(Uri.EscapeDataString));
        var path = string.Join("/", relative.Split('/', '\\').Select(Uri.EscapeDataString));
        return $"https://huggingface.co/{repo}/resolve/main/{path}";
    }

    // -- Detail --------------------------------------------------------------

    partial void OnSelectedItemChanged(HfModelListItemViewModel? value)
    {
        SyncSelectedCard();
        // CAI-11: the ListView's TwoWay SelectedItem can transiently go null
        // while DisplayItems is being synced in place; that must not clear
        // the (still valid) detail pane.
        if (_syncingDisplayItems) return;
        if (value is null)
        {
            ClearDetail();
            return;
        }

        if (string.Equals(SelectedModel?.RepoId, value.RepoId, StringComparison.OrdinalIgnoreCase) &&
            (SelectedModel is not null && DetailError is null || _isLoadingDetailForCurrent(value.RepoId)))
            return;
        _ = LoadDetailAsync(value);
    }

    private bool _isLoadingDetailForCurrent(string repoId) =>
        IsLoadingDetail && _loadingRepoId is not null &&
        string.Equals(_loadingRepoId, repoId, StringComparison.OrdinalIgnoreCase);

    private string? _loadingRepoId;

    [RelayCommand]
    private void SelectModel(object? parameter)
    {
        switch (parameter)
        {
            case HfModelListItemViewModel item:
                SelectedItem = item;
                break;
            case HfModelSummary summary:
                SelectedItem = Results.FirstOrDefault(r =>
                    string.Equals(r.RepoId, summary.RepoId, StringComparison.OrdinalIgnoreCase));
                if (SelectedItem is null)
                    _ = LoadDetailForRepoAsync(summary.RepoId, wrapper: null);
                break;
            case string repoId when !string.IsNullOrWhiteSpace(repoId):
                SelectedItem = Results.FirstOrDefault(r =>
                    string.Equals(r.RepoId, repoId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (SelectedItem is null)
                    _ = LoadDetailForRepoAsync(repoId.Trim(), wrapper: null);
                break;
        }
    }

    [RelayCommand]
    private async Task RetryDetailAsync()
    {
        if (SelectedItem is not null)
            await LoadDetailAsync(SelectedItem);
        else if (!string.IsNullOrWhiteSpace(_loadingRepoId))
            await LoadDetailForRepoAsync(_loadingRepoId, wrapper: null);
    }

    private Task LoadDetailAsync(HfModelListItemViewModel item) =>
        LoadDetailForRepoAsync(item.RepoId, item);

    private async Task LoadDetailForRepoAsync(string repoId, HfModelListItemViewModel? wrapper)
    {
        if (_disposed || string.IsNullOrWhiteSpace(repoId)) return;
        var generation = ++_detailGeneration;
        _detailCts?.Cancel();
        _detailCts = new CancellationTokenSource();
        var cancellationToken = _detailCts.Token;
        _loadingRepoId = repoId;

        OnUi(() =>
        {
            DetailError = null;
            ClearDetailStateOnly();
            IsLoadingDetail = true;
        });

        try
        {
            await EnsureHardwareAsync(cancellationToken);
            var detail = await GetDetailCachedAsync(repoId, includeReadme: true, cancellationToken);
            if (_disposed || cancellationToken.IsCancellationRequested || generation != _detailGeneration)
                return;

            OnUi(() =>
            {
                if (detail is null)
                {
                    ClearDetailStateOnly();
                    DetailError = Loc.T("Could not load this model. Check your connection and try again.");
                    return;
                }

                SelectedModel = detail;
                BuildDetailFiles(detail, preserveFileName: null);
                ReadmeMarkdown = detail.ReadmeMarkdown;
                PreviewImages = detail.PreviewImages;
                DetailChips = BuildChips(detail);
                UpdateInstalledForSelected();
                StartDetailIconLoad(detail, wrapper, generation);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer selection.
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _detailGeneration) return;
            _logger.LogWarning(ex, "Hugging Face detail load failed for {Repo}", repoId);
            OnUi(() =>
            {
                ClearDetailStateOnly();
                DetailError = Loc.T("Could not load this model. Check your connection and try again.");
            });
        }
        finally
        {
            if (generation == _detailGeneration && !_disposed)
                OnUi(() => IsLoadingDetail = false);
        }
    }

    private void StartDetailIconLoad(HfModelDetail detail, HfModelListItemViewModel? wrapper, int generation)
    {
        if (wrapper?.IconPath is { } wrapperPath)
        {
            DetailIconPath = wrapperPath;
            return;
        }

        var url = detail.IconUrl ?? detail.PreviewImages.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(url))
        {
            DetailIconPath = null;
            return;
        }

        _ = LoadDetailIconAsync(url, detail.RepoId, generation);
    }

    private async Task LoadDetailIconAsync(string url, string repoId, int generation)
    {
        try
        {
            var path = await CachePreviewImageAsync(url, repoId);
            if (_disposed || generation != _detailGeneration) return;
            OnUi(() =>
            {
                if (generation == _detailGeneration) DetailIconPath = path;
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Detail icon failed to load");
        }
    }

    private void BuildDetailFiles(HfModelDetail detail, string? preserveFileName)
    {
        DetailFiles.Clear();
        var ordered = detail.Files
            .OrderByDescending(f => f.IsMainModelFile)
            .ThenByDescending(f => f.SizeBytes);
        foreach (var file in ordered)
        {
            var fit = HfModelFitEstimator.Evaluate(
                file.SizeBytes, IsGguf(file.FileName), _vramBytes, _ramBytes);
            DetailFiles.Add(new HfModelFileItemViewModel(file, fit));
        }

        SelectedFile = (preserveFileName is not null
                ? DetailFiles.FirstOrDefault(f => string.Equals(
                    f.File.FileName, preserveFileName, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? DetailFiles.FirstOrDefault(f => f.IsMainFile)
            ?? DetailFiles.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedFile));
    }

    private static IReadOnlyList<string> BuildChips(HfModelDetail detail)
    {
        var chips = new List<string>();
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (chips.Any(c => string.Equals(c, value.Trim(), StringComparison.OrdinalIgnoreCase))) return;
            chips.Add(value.Trim());
        }

        Add(detail.PipelineTag);
        foreach (var tag in detail.Tags) Add(tag);
        Add(detail.LicenseName);
        return chips;
    }

    private void ClearDetail()
    {
        _detailGeneration++;
        _detailCts?.Cancel();
        _loadingRepoId = null;
        OnUi(ClearDetailStateOnly);
    }

    private void ClearDetailStateOnly()
    {
        IsLoadingDetail = false;
        SelectedModel = null;
        DetailFiles.Clear();
        SelectedFile = null;
        ReadmeMarkdown = null;
        PreviewImages = [];
        DetailChips = [];
        DetailIconPath = null;
        IsInstalledForSelected = false;
        OnPropertyChanged(nameof(HasReadme));
        OnPropertyChanged(nameof(HasSelectedModel));
    }

    partial void OnSelectedModelChanged(HfModelDetail? value)
    {
        OnPropertyChanged(nameof(MetaUpdatedText));
        OnPropertyChanged(nameof(MetaDownloadsText));
        OnPropertyChanged(nameof(MetaLikesText));
        OnPropertyChanged(nameof(MetaSizeText));
        OnPropertyChanged(nameof(MetaLicenseText));
        OnPropertyChanged(nameof(MetaSummaryText));
        OnPropertyChanged(nameof(IsGated));
        OnPropertyChanged(nameof(HasSelectedModel));
        DownloadSelectedCommand.NotifyCanExecuteChanged();
        UpdateInstalledForSelected();
    }

    partial void OnReadmeMarkdownChanged(string? value) => OnPropertyChanged(nameof(HasReadme));

    partial void OnDetailErrorChanged(string? value) => OnPropertyChanged(nameof(HasDetailError));

    partial void OnDetailIconPathChanged(string? value) =>
        DetailIcon = string.IsNullOrWhiteSpace(value) ? null : CreateBitmap(value, 96);

    partial void OnSelectedFileChanged(HfModelFileItemViewModel? value)
    {
        UpdateInstalledForSelected();
        DownloadSelectedCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsDownloadingChanged(bool value)
    {
        DownloadSelectedCommand.NotifyCanExecuteChanged();
        CancelDownloadCommand.NotifyCanExecuteChanged();
        foreach (var starter in StarterModels) starter.RefreshDownloadCommand();
    }

    partial void OnDownloadProgressChanged(double value) => OnPropertyChanged(nameof(DownloadStatusText));

    partial void OnIsInstalledForSelectedChanged(bool value) =>
        OnPropertyChanged(nameof(DownloadButtonText));

    // -- Detail cache ----------------------------------------------------------

    private async Task<HfModelDetail?> GetDetailCachedAsync(string repoId, bool includeReadme,
        CancellationToken cancellationToken)
    {
        lock (_detailCacheLock)
        {
            // CAI-09: a cached detail without a README is only reused for
            // readme-less requests; readme requests retry the fetch so a
            // transient failure cannot poison the cache permanently.
            if (_detailCache.TryGetValue(repoId, out var cached) &&
                (!includeReadme || cached.ReadmeMarkdown is not null))
                return cached;
        }

        // CAI-14: dedupe concurrent fetches for the same (repoId,
        // includeReadme); enrichment, icon fallback and selection can all
        // ask for the same detail at once.
        var key = repoId + "|" + includeReadme;
        Task<HfModelDetail?> inFlight;
        lock (_detailCacheLock)
        {
            if (_detailInFlight.TryGetValue(key, out var existingTask))
            {
                inFlight = existingTask;
            }
            else
            {
                inFlight = FetchDetailAsync(repoId, includeReadme, cancellationToken);
                _detailInFlight[key] = inFlight;
            }
        }

        try
        {
            // WaitAsync lets this caller cancel its own wait without
            // cancelling the shared fetch other callers depend on.
            return await inFlight.WaitAsync(cancellationToken);
        }
        finally
        {
            lock (_detailCacheLock)
            {
                if (_detailInFlight.TryGetValue(key, out var current) && ReferenceEquals(current, inFlight))
                    _detailInFlight.Remove(key);
            }
        }
    }

    private async Task<HfModelDetail?> FetchDetailAsync(string repoId, bool includeReadme,
        CancellationToken cancellationToken)
    {
        var detail = await _huggingFace.GetDetailAsync(repoId, includeReadme, cancellationToken);
        if (detail is null) return null;

        lock (_detailCacheLock)
        {
            if (_detailCache.TryGetValue(repoId, out var existing))
            {
                // Never let a readme-less enrichment overwrite a readme detail.
                if (existing.ReadmeMarkdown is not null && detail.ReadmeMarkdown is null)
                    return existing;
                detail = detail.ReadmeMarkdown is not null || existing.ReadmeMarkdown is null
                    ? detail
                    : existing;
            }
            _detailCache[repoId] = detail;
            return detail;
        }
    }

    // -- Hardware --------------------------------------------------------------

    private async Task EnsureHardwareAsync(CancellationToken cancellationToken)
    {
        if (_hardwareLoaded) return;
        await _hardwareGate.WaitAsync(cancellationToken);
        try
        {
            if (_hardwareLoaded) return;
            try
            {
                var gpu = await _gpuMemory.GetAsync(cancellationToken);
                _vramBytes = Math.Max(0, gpu.DedicatedBytes);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "GPU memory query failed; fit estimates will use RAM only");
                _vramBytes = 0;
            }

            _ramBytes = GetTotalRamBytes();
            _hardwareLoaded = true;
            OnUi(() =>
            {
                RefreshStarterFits();
                if (SelectedModel is not null)
                {
                    var keep = SelectedFile?.File.FileName;
                    BuildDetailFiles(SelectedModel, keep);
                }
            });
        }
        finally
        {
            _hardwareGate.Release();
        }
    }

    private void RefreshStarterFits()
    {
        foreach (var starter in StarterModels)
        {
            starter.Fit = HfModelFitEstimator.Evaluate(
                starter.Starter.SizeBytes,
                IsGguf(starter.Starter.FileName),
                _vramBytes, _ramBytes);
        }
    }

    private static long GetTotalRamBytes()
    {
        try
        {
            var status = new MemoryStatusEx
            {
                Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
            };
            return GlobalMemoryStatusEx(ref status)
                ? (long)Math.Min(status.TotalPhysical, (ulong)long.MaxValue)
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    // -- Installation ------------------------------------------------------------

    private bool CanDownloadSelected() =>
        SelectedModel is not null && SelectedFile is not null && !IsDownloading;

    private bool CanCancelDownload() => IsDownloading;

    [RelayCommand(CanExecute = nameof(CanDownloadSelected))]
    private async Task DownloadSelectedAsync()
    {
        if (SelectedModel is null || SelectedFile is null) return;
        var detail = SelectedModel;
        var file = SelectedFile.File;
        if (detail.Gated)
        {
            _notifications.Notify("Gated repository",
                "This repository is gated. Accept the access terms on huggingface.co before downloading; without a token the download may fail.",
                NotificationSeverity.Warning);
        }

        var request = new HfInstallRequest
        {
            RepoId = detail.RepoId,
            FileName = file.FileName,
            DisplayName = detail.Name,
            LicenseName = detail.LicenseName,
            Likes = detail.Likes,
            Downloads = detail.Downloads,
            Tags = detail.Tags,
            ExpectedSha256 = file.Sha256,
            ExpectedSizeBytes = file.SizeBytes
        };
        await InstallAsync(request, file.SizeBytes, SelectedFile.FitText);
    }

    internal Task DownloadStarterAsync(HfStarterItemViewModel item) =>
        InstallAsync(new HfInstallRequest
        {
            RepoId = item.Starter.RepoId,
            FileName = item.Starter.FileName,
            DisplayName = item.Starter.DisplayName,
            LicenseName = item.Starter.LicenseName,
            Tags = [],
            ExpectedSha256 = item.Starter.Sha256,
            ExpectedSizeBytes = item.Starter.SizeBytes
        }, item.Starter.SizeBytes, item.FitText);

    private async Task InstallAsync(HfInstallRequest request, long sizeBytes, string fitText)
    {
        if (IsDownloading) return;
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? Path.GetFileNameWithoutExtension(request.FileName)
            : request.DisplayName;

        var confirmed = await _dialogs.ConfirmAsync(
            Loc.F("Download {0}?", displayName),
            Loc.F("The file is {0} ({1}). Downloads are SHA-256 verified before installation.",
                FileSizeConverter.FormatBytes(sizeBytes), fitText),
            "Download model", "Cancel");
        if (!confirmed || IsDownloading) return;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();
        var cancellationToken = _downloadCts.Token;
        IsDownloading = true;
        DownloadProgress = 0;
        _downloadStage = "Downloading";
        try
        {
            void OnProgress(SdImageDownloadProgress progress)
            {
                if (!_dispatcher.HasThreadAccess)
                {
                    _dispatcher.TryEnqueue(() => OnProgress(progress));
                    return;
                }

                _downloadStage = progress.Stage;
                DownloadProgress = progress.Fraction;
                OnPropertyChanged(nameof(DownloadStatusText));
            }

            var result = await _models.InstallFromHuggingFaceAsync(
                request, new Progress<SdImageDownloadProgress>(OnProgress), cancellationToken);

            if (result.Success)
            {
                _notifications.Notify("Model installed",
                    Loc.F("{0} is installed and ready.", displayName),
                    NotificationSeverity.Success);
                RefreshInstalledStates();
            }
            else
            {
                var message = !string.IsNullOrWhiteSpace(result.Details)
                    ? result.Details!
                    : result.Error ?? "The model could not be downloaded.";
                _notifications.Notify("Model download failed", message,
                    cancellationToken.IsCancellationRequested
                        ? NotificationSeverity.Warning
                        : NotificationSeverity.Error);
            }
        }
        catch (OperationCanceledException)
        {
            _notifications.Notify("Model download failed",
                "The model download was cancelled.", NotificationSeverity.Warning);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SD model install failed for {Repo}", request.RepoId);
            _notifications.Notify("Model download failed",
                "The model download failed. Check your connection and try again.",
                NotificationSeverity.Error);
        }
        finally
        {
            _downloadStage = "";
            DownloadProgress = 0;
            OnPropertyChanged(nameof(DownloadStatusText));
            IsDownloading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelDownload))]
    private void CancelDownload() => _downloadCts?.Cancel();

    [RelayCommand]
    private void Back() => BackRequested?.Invoke(this, EventArgs.Empty);

    // -- Installed-state tracking --------------------------------------------------

    private void OnModelsChanged(object? sender, EventArgs e) => OnUi(RefreshInstalledStates);

    private void RefreshInstalledStates()
    {
        foreach (var starter in StarterModels)
            starter.IsInstalled = IsStarterInstalled(starter.Starter);
        UpdateInstalledForSelected();
    }

    private bool IsStarterInstalled(SdStarterModel starter) =>
        _models.InstalledModels.Any(m =>
            string.Equals(m.SourceRepo, starter.RepoId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(m.MainFileName), Path.GetFileName(starter.FileName),
                StringComparison.OrdinalIgnoreCase));

    private void UpdateInstalledForSelected()
    {
        if (SelectedModel is null || SelectedFile is null)
        {
            IsInstalledForSelected = false;
            return;
        }

        var repoId = SelectedModel.RepoId;
        var fileName = Path.GetFileName(SelectedFile.File.FileName);
        IsInstalledForSelected = _models.InstalledModels.Any(m =>
            string.Equals(m.SourceRepo, repoId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(m.MainFileName), fileName, StringComparison.OrdinalIgnoreCase));
    }

    // -- Helpers ---------------------------------------------------------------------

    private void OnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    private static bool IsModelFileName(string fileName) =>
        fileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase);

    private static bool IsGguf(string fileName) =>
        fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    private static string FormatCount(long count) =>
        LocalizationService.FormatNumber(count, "N0");

    private static BitmapImage CreateBitmap(string path, int decodeWidth)
    {
        var bitmap = new BitmapImage(LocalFileUri(path)) { DecodePixelWidth = decodeWidth };
        return bitmap;
    }

    private static Uri LocalFileUri(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeFile)
            return uri;
        return new Uri("file:///" + path.Replace('\\', '/').TrimStart('/'));
    }

    // Diffs target against desired by instance identity (the wrappers do
    // not override Equals), preserving surviving instances and their order.
    private static void SyncInPlace<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
        where T : class
    {
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i]))
                target.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var index = target.IndexOf(desired[i]);
            if (index < 0)
                target.Insert(i, desired[i]);
            else if (index != i)
                target.Move(index, i);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _searchGeneration++;
        _detailGeneration++;
        _models.ModelsChanged -= OnModelsChanged;
        // CancellationTokenSources are deliberately not disposed: in-flight
        // operations may still hold their tokens (HistoryViewModel pattern).
        _searchCts?.Cancel();
        _loadCts?.Cancel();
        _detailCts?.Cancel();
        _iconCts?.Cancel();
        _downloadCts?.Cancel();
    }
}

/// <summary>One search-result row. Icon is the first README preview image, cached locally.</summary>
public sealed partial class HfModelListItemViewModel : ObservableObject
{
    public HfModelListItemViewModel(HfModelSummary summary, HfStarterItemViewModel? starterItem = null)
    {
        _summary = summary;
        StarterItem = starterItem;
    }

    public HfStarterItemViewModel? StarterItem { get; }
    public bool IsStarter => StarterItem is not null;
    public bool ShowStats => !IsStarter;
    public string StarterSizeText => StarterItem?.SizeText ?? "";
    public string StarterFitText => StarterItem?.FitText ?? "";
    public string StarterLicenseText => StarterItem?.LicenseText ?? "";
    public string StarterIntendedUse => StarterItem?.IntendedUse ?? "";
    public IRelayCommand? StarterDownloadCommand => StarterItem?.DownloadCommand;

    internal void RefreshStarterTexts() => OnPropertyChanged(string.Empty);

    [ObservableProperty] private HfModelSummary _summary;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string? _iconPath;
    [ObservableProperty] private ImageSource? _icon;

    public string RepoId => Summary.RepoId;
    public string Name => Summary.Name;
    public string Author => Summary.Author;
    public string? PipelineTag => Summary.PipelineTag;
    public string? IconUrl => Summary.IconUrl;
    public long Likes => Summary.Likes;
    public long Downloads => Summary.Downloads;
    public DateTimeOffset LastModified => Summary.LastModified;
    public DateTimeOffset CreatedAt => Summary.CreatedAt;
    public string TagsText => Summary.Tags.Count == 0
        ? ""
        : string.Join(" · ", Summary.Tags.Take(2));
    public string LikesDownloadsText => Loc.F("{0} likes · {1} downloads",
        FormatCount(Likes), FormatCount(Downloads));
    public string SizeText => IsStarter
        ? StarterItem!.SizeText
        : HasModelFile ? FileSizeConverter.FormatBytes(MainFileSizeBytes) : "";
    public string FitToolTip => BestFit?.MessageKey ?? StarterItem?.FitText ?? "";
    public Brush FitDotBrush => (BestFit?.Level ?? StarterItem?.Fit?.Level) switch
    {
        HfFitLevel.FitsGpu => FitGreenBrush,
        HfFitLevel.PartialOffload or HfFitLevel.FitsRamOnly => FitYellowBrush,
        HfFitLevel.TooLarge => FitRedBrush,
        _ => FitGrayBrush
    };

    private static readonly Brush FitGreenBrush = new SolidColorBrush(Color.FromArgb(255, 63, 185, 80));
    private static readonly Brush FitYellowBrush = new SolidColorBrush(Color.FromArgb(255, 210, 153, 34));
    private static readonly Brush FitRedBrush = new SolidColorBrush(Color.FromArgb(255, 248, 81, 73));
    private static readonly Brush FitGrayBrush = new SolidColorBrush(Color.FromArgb(255, 110, 118, 129));

    private static string FormatCount(long count) =>
        LocalizationService.FormatNumber(count, "N0");

    /// <summary>Detail fetched for fit/size post-processing; null until enrichment runs.</summary>
    public HfModelDetail? EnrichedDetail { get; private set; }
    public HfFitResult? BestFit { get; private set; }
    public long MainFileSizeBytes { get; private set; }
    public bool HasModelFile { get; private set; }
    public bool IsFit => BestFit is not null && BestFit.Level != HfFitLevel.TooLarge;

    public void Update(HfModelSummary summary)
    {
        Summary = summary;
        EnrichedDetail = null;
        BestFit = null;
        MainFileSizeBytes = 0;
        HasModelFile = false;
        // Every exposed property is computed from Summary; raising the
        // empty-name notification refreshes them all. IconPath is kept.
        OnPropertyChanged(string.Empty);
    }

    internal void SetEnrichment(HfModelDetail? detail, HfFitResult? bestFit,
        long mainFileSizeBytes, bool hasModelFile)
    {
        EnrichedDetail = detail;
        BestFit = bestFit;
        MainFileSizeBytes = mainFileSizeBytes;
        HasModelFile = hasModelFile;
        OnPropertyChanged(string.Empty);
    }

    public void RefreshLocalization() => OnPropertyChanged(string.Empty);

    partial void OnIconPathChanged(string? value) =>
        Icon = string.IsNullOrWhiteSpace(value) ? null : CreateBitmap(value, 72);

    private static BitmapImage CreateBitmap(string path, int decodeWidth) =>
        new(LocalFileUri(path)) { DecodePixelWidth = decodeWidth };

    private static Uri LocalFileUri(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeFile)
            return uri;
        return new Uri("file:///" + path.Replace('\\', '/').TrimStart('/'));
    }

    public override string ToString() => Name;
}

/// <summary>One downloadable file in a model repository, with its hardware-fit estimate.</summary>
public sealed partial class HfModelFileItemViewModel : ObservableObject
{
    public HfModelFileItemViewModel(HfModelFile file, HfFitResult fit)
    {
        _file = file;
        _fit = fit;
    }

    [ObservableProperty] private HfModelFile _file;
    [ObservableProperty] private HfFitResult? _fit;

    public string FileName => File.FileName;
    public string LeafName => Path.GetFileName(File.FileName) ?? File.FileName;
    public bool IsMainFile => File.IsMainModelFile;
    public string SizeText => FileSizeConverter.FormatBytes(File.SizeBytes);
    public string DisplayText => Loc.F("{0} · {1}", LeafName, SizeText);

    /// <summary>English source string from HfFitResult.MessageKey; XAML localizes via the Localize converter.</summary>
    public string FitText => Fit?.MessageKey ?? "";
    public Brush FitDotBrush => Fit?.Level switch
    {
        HfFitLevel.FitsGpu => FitGreenBrush,
        HfFitLevel.PartialOffload or HfFitLevel.FitsRamOnly => FitYellowBrush,
        HfFitLevel.TooLarge => FitRedBrush,
        _ => FitGrayBrush
    };

    private static readonly Brush FitGreenBrush = new SolidColorBrush(Color.FromArgb(255, 63, 185, 80));
    private static readonly Brush FitYellowBrush = new SolidColorBrush(Color.FromArgb(255, 210, 153, 34));
    private static readonly Brush FitRedBrush = new SolidColorBrush(Color.FromArgb(255, 248, 81, 73));
    private static readonly Brush FitGrayBrush = new SolidColorBrush(Color.FromArgb(255, 110, 118, 129));
    public HfFitLevel? FitLevel => Fit?.Level;
    public string FitGlyph => Fit?.Level switch
    {
        HfFitLevel.FitsGpu => "✓",
        HfFitLevel.PartialOffload => "!",
        HfFitLevel.FitsRamOnly => "!",
        HfFitLevel.TooLarge => "×",
        _ => ""
    };

    internal void SetFit(HfFitResult? fit) => Fit = fit;

    public void RefreshLocalization() => OnPropertyChanged(string.Empty);

    partial void OnFitChanged(HfFitResult? value)
    {
        OnPropertyChanged(nameof(FitText));
        OnPropertyChanged(nameof(FitGlyph));
        OnPropertyChanged(nameof(FitLevel));
    }

    public override string ToString() => DisplayText;
}

/// <summary>One pinned starter model card (SdStarterModelCatalog).</summary>
public sealed partial class HfStarterItemViewModel : ObservableObject
{
    private readonly HfBrowserViewModel _owner;

    public HfStarterItemViewModel(SdStarterModel starter, HfBrowserViewModel owner)
    {
        Starter = starter;
        _owner = owner;
    }

    public SdStarterModel Starter { get; }

    [ObservableProperty] private HfFitResult? _fit;
    [ObservableProperty] private bool _isInstalled;

    public string DisplayName => Starter.DisplayName;
    public string IntendedUse => Starter.IntendedUse;
    public string LicenseName => Starter.LicenseName;
    public string LicenseText => Loc.F("License: {0}", Starter.LicenseName);
    public string Architecture => Starter.Architecture;
    public string RecommendedSettingsNote => Starter.RecommendedSettingsNote;
    public string RepoId => Starter.RepoId;
    public string SizeText => FileSizeConverter.FormatBytes(Starter.SizeBytes);
    public string FitText => Fit?.MessageKey ?? "";

    [RelayCommand(CanExecute = nameof(CanDownloadStarter))]
    private async Task DownloadAsync() => await _owner.DownloadStarterAsync(this);

    private bool CanDownloadStarter() => !_owner.IsDownloading && !IsInstalled;

    internal void RefreshDownloadCommand() => DownloadCommand.NotifyCanExecuteChanged();

    public void RefreshLocalization() => OnPropertyChanged(string.Empty);

    partial void OnFitChanged(HfFitResult? value) => OnPropertyChanged(nameof(FitText));

    partial void OnIsInstalledChanged(bool value) => DownloadCommand.NotifyCanExecuteChanged();
}
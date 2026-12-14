using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.Services;

public sealed partial class DownloadActivityItem : ObservableObject
{
    // PRE-05/06: sources are stored verbatim (English) and localized exactly
    // once, here, in RefreshLocalization - never pre-translated by callers
    // feeding a converter, and re-evaluated on every language change.
    private string _stateSource = "Downloading";
    private string _progressTextSource = "";

    public DownloadActivityItem(string id, string name) { Id = id; Name = name; }
    public string Id { get; }
    public string Name { get; }
    public string Glyph => "\uE896";
    [ObservableProperty] private string _stateText = "Downloading";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _canCancel;
    private Action? _pause;
    private Action? _resume;
    private Action? _cancel;

    public string StateSource => _stateSource;

    internal void SetSources(string stateSource, string progressTextSource)
    {
        _stateSource = stateSource;
        _progressTextSource = progressTextSource;
        RefreshLocalization();
    }

    public void RefreshLocalization()
    {
        StateText = LocalizationService.T(_stateSource);
        ProgressText = LocalizationService.T(_progressTextSource);
        // Force converter/binding re-evaluation even when a localized value
        // happens to be identical in the new language (PRE-06).
        OnPropertyChanged("");
    }

    public void SetActions(Action? pause, Action? resumeAction, Action? cancel)
    {
        _pause = pause;
        _resume = resumeAction;
        _cancel = cancel;
    }

    [RelayCommand] private void Pause() => _pause?.Invoke();
    [RelayCommand] private void Resume() => _resume?.Invoke();
    [RelayCommand] private void Cancel() => _cancel?.Invoke();
}

public interface IDownloadActivityService
{
    ObservableCollection<DownloadActivityItem> Items { get; }
    event EventHandler? Changed;
    DownloadActivityItem Update(string id, string name, string state, double progress, string progressText,
        bool canPause, bool canResume, bool canCancel, Action? pause, Action? resumeAction, Action? cancel);
    void Remove(string id);
}

public sealed class DownloadActivityService : IDownloadActivityService
{
    private readonly object _gate = new();
    private DispatcherQueue? _dispatcher;

    public ObservableCollection<DownloadActivityItem> Items { get; } = [];
    public event EventHandler? Changed;

    // PRE-21: captured lazily (never assumed from the constructing thread)
    // so mutations and Changed always happen on the UI thread.
    private DispatcherQueue? ResolveDispatcher()
    {
        _dispatcher ??= DispatcherQueue.GetForCurrentThread()
                        ?? App.MainWindow?.DispatcherQueue;
        return _dispatcher;
    }

    public DownloadActivityItem Update(string id, string name, string state, double progress, string progressText,
        bool canPause, bool canResume, bool canCancel, Action? pause, Action? resumeAction, Action? cancel)
    {
        // Recover the English source if a caller pre-translated the state
        // (e.g. T("Paused")); RefreshLocalization then localizes it once,
        // in whatever language is current at display/refresh time.
        var stateSource = LocalizationService.ToSource(state);
        var progressSource = progressText ?? "";
        var dispatcher = ResolveDispatcher();
        if (dispatcher is not null && !dispatcher.HasThreadAccess)
        {
            DownloadActivityItem placeholder;
            lock (_gate)
                placeholder = Items.FirstOrDefault(i => i.Id == id) ?? new DownloadActivityItem(id, name);
            if (!dispatcher.TryEnqueue(() => ApplyUpdate(placeholder, id, name, stateSource, progressSource,
                    progress, canPause, canResume, canCancel, pause, resumeAction, cancel)))
            {
                ApplyUpdate(placeholder, id, name, stateSource, progressSource,
                    progress, canPause, canResume, canCancel, pause, resumeAction, cancel);
            }
            return placeholder;
        }

        return ApplyUpdate(null, id, name, stateSource, progressSource,
            progress, canPause, canResume, canCancel, pause, resumeAction, cancel);
    }

    private DownloadActivityItem ApplyUpdate(DownloadActivityItem? placeholder, string id, string name,
        string stateSource, string progressSource, double progress,
        bool canPause, bool canResume, bool canCancel, Action? pause, Action? resumeAction, Action? cancel)
    {
        DownloadActivityItem item;
        lock (_gate)
        {
            item = Items.FirstOrDefault(i => i.Id == id) ?? placeholder ?? new DownloadActivityItem(id, name);
            if (!Items.Contains(item)) Items.Add(item);
        }
        item.SetSources(stateSource, progressSource);
        item.Progress = progress;
        item.CanPause = canPause;
        item.CanResume = canResume;
        item.CanCancel = canCancel;
        item.SetActions(pause, resumeAction, cancel);
        Changed?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public void Remove(string id)
    {
        var dispatcher = ResolveDispatcher();
        if (dispatcher is not null && !dispatcher.HasThreadAccess)
        {
            if (!dispatcher.TryEnqueue(() => RemoveOnUi(id)))
                RemoveOnUi(id);
            return;
        }
        RemoveOnUi(id);
    }

    private void RemoveOnUi(string id)
    {
        DownloadActivityItem? item;
        lock (_gate)
        {
            item = Items.FirstOrDefault(i => i.Id == id);
            if (item is not null) Items.Remove(item);
        }
        if (item is not null) Changed?.Invoke(this, EventArgs.Empty);
    }
}

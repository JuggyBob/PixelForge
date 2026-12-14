using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PixelForge.Presentation.Localization;
using PixelForge.Presentation.ViewModels;

namespace PixelForge.Presentation.Controls;

/// <summary>
/// Host contract (Wave 3F): UserControl in PixelForge.Presentation.Controls
/// exposing <see cref="BackRequested"/>; DataContext is an
/// <see cref="HfBrowserViewModel"/> supplied by the host via DI. The view
/// forwards the view model's BackRequested event (raised by its BackCommand)
/// as its own, so hosts should subscribe to this view's event only. The view
/// also resolves the view model itself when no DataContext has been set yet
/// (ModelManagerView precedent) and re-hooks whenever the host replaces
/// DataContext. Language changes refresh the view model in place and rebuild
/// the README panel (localized no-README text, cached preview images).
/// </summary>
public sealed partial class HfBrowserView : UserControl
{
    private HfBrowserViewModel? _hookedViewModel;

    public HfBrowserView()
    {
        InitializeComponent();
        // Attach before resolving so the DataContext assignment below (or a
        // host assignment at any later point) is always hooked up.
        DataContextChanged += OnDataContextChanged;
        // CAI-08: do NOT resolve a view model here. Hosts assign DataContext
        // (AIImagesPage does so in its constructor, before Loaded); resolving
        // a transient VM here created a second, orphaned VM that was
        // initialized and then silently replaced by the host's VM.
        // Standalone/design hosts fall back lazily in OnLoaded.
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Raised when the user activates Back; forwarded from the view model.</summary>
    public event EventHandler? BackRequested;

    public HfBrowserViewModel? ViewModel
    {
        get => DataContext as HfBrowserViewModel;
        set => DataContext = value;
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_hookedViewModel is not null)
        {
            _hookedViewModel.BackRequested -= OnViewModelBackRequested;
            _hookedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _hookedViewModel = null;
        }

        if (args.NewValue is HfBrowserViewModel viewModel)
        {
            _hookedViewModel = viewModel;
            viewModel.BackRequested += OnViewModelBackRequested;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            UpdateReadmePanel();
            _ = viewModel.InitializeAsync();
        }
        else
        {
            UpdateReadmePanel();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        LocalizationService.LanguageChanged += OnLanguageChanged;
        // CAI-08: only hosts that never assigned a DataContext fall back to
        // resolving one here (single VM, hooked via OnDataContextChanged).
        ViewModel ??= App.Services.GetService<HfBrowserViewModel>();
        if (ViewModel is not null)
            _ = ViewModel.InitializeAsync();
        UpdateReadmePanel();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        LocalizationService.LanguageChanged -= OnLanguageChanged;

    private void OnLanguageChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            ViewModel?.RefreshLocalization();
            UpdateReadmePanel();
        });

    private void OnViewModelBackRequested(object? sender, EventArgs e) =>
        BackRequested?.Invoke(this, EventArgs.Empty);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName == nameof(HfBrowserViewModel.ReadmeMarkdown) ||
            e.PropertyName == nameof(HfBrowserViewModel.SelectedModel))
        {
            if (_hookedViewModel is not null && ReferenceEquals(sender, _hookedViewModel))
                UpdateReadmePanel();
        }
    }

    private void UpdateReadmePanel()
    {
        var viewModel = ViewModel;
        if (viewModel?.SelectedModel is null)
        {
            ReadmeHost.Content = null;
            return;
        }

        try
        {
            ReadmeHost.Content = MarkdownPreviewBuilder.Build(
                viewModel.ReadmeMarkdown,
                url => viewModel.CachePreviewImageAsync(url),
                Loc.T("This repository has no README."));
        }
        catch
        {
            // Rendering untrusted README content must never take down the
            // whole detail pane: fall back to selectable plain text.
            ReadmeHost.Content = new TextBlock
            {
                Text = viewModel.ReadmeMarkdown ?? string.Empty,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
        }
    }
}
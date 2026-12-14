using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using PixelForge.Presentation.ViewModels;
using System.ComponentModel;
using Windows.Foundation;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.Views;

public sealed partial class WatchFoldersPage : Page, ILocalizationAwarePage
{
    private readonly Dictionary<WatchFolderItemViewModel, FrameworkElement> _editorClips = [];
    private readonly Dictionary<WatchFolderItemViewModel, PropertyChangedEventHandler> _editorHandlers = [];
    private readonly Dictionary<WatchFolderItemViewModel, SizeChangedEventHandler> _editorSizeHandlers = [];
    private readonly Dictionary<WatchFolderItemViewModel, Storyboard> _editorStoryboards = [];
    private readonly Dictionary<WatchFolderItemViewModel, EventHandler<object?>> _editorMarginTickHandlers = [];
    private readonly Dictionary<WatchFolderItemViewModel, int> _editorAnimationVersions = [];

    public WatchFoldersViewModel ViewModel { get; }

    public void RefreshLocalization() => ViewModel.RefreshLocalization();

    public WatchFoldersPage()
    {
        ViewModel = App.Services.GetRequiredService<WatchFoldersViewModel>();
        InitializeComponent();
        DataContext = ViewModel;
        LocalizationPageRegistry.Register(this);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            await ViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            App.Services.GetService<PixelForge.Domain.Interfaces.IAppLogger>()?
                .LogError(ex, "Watch folders page initialization failed");
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private void EditorClip_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement clip || clip.DataContext is not WatchFolderItemViewModel item) return;
        _editorClips[item] = clip;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == nameof(WatchFolderItemViewModel.IsEditing))
                AnimateEditor(item, animate: true);
        };
        _editorHandlers[item] = handler;
        item.PropertyChanged += handler;
        // The animated Border clips itself via a rectangle that follows its
        // rendered size, so collapse/expand never shows overflowing content.
        SizeChangedEventHandler sizeHandler = (_, args) =>
        {
            clip.Clip = new RectangleGeometry { Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };
        };
        _editorSizeHandlers[item] = sizeHandler;
        clip.SizeChanged += sizeHandler;
        if (clip.ActualWidth > 0 && clip.ActualHeight > 0)
            clip.Clip = new RectangleGeometry { Rect = new Rect(0, 0, clip.ActualWidth, clip.ActualHeight) };
        AnimateEditor(item, animate: false);
    }

    private void EditorClip_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement clip || clip.DataContext is not WatchFolderItemViewModel item) return;
        if (_editorHandlers.Remove(item, out var handler)) item.PropertyChanged -= handler;
        if (_editorSizeHandlers.Remove(item, out var sizeHandler))
            clip.SizeChanged -= sizeHandler;
        _editorClips.Remove(item);
        if (_editorStoryboards.Remove(item, out var storyboard)) storyboard.Stop();
        if (_editorMarginTickHandlers.Remove(item, out var marginTick))
            CompositionTarget.Rendering -= marginTick;
        _editorAnimationVersions.Remove(item);
    }

    private void AnimateEditor(WatchFolderItemViewModel item, bool animate)
    {
        if (!_editorClips.TryGetValue(item, out var clip)) return;
        var content = clip;
        var expanded = item.IsEditing;
        // Generation token: every toggle claims a new version and stops the
        // previous storyboard. A Completed handler whose captured version
        // is no longer current must not apply its final Height/Visibility -
        // with rapid toggles an older storyboard could otherwise finish
        // last and leave the editor collapsed while expanded (or visible
        // at Height=NaN but IsHitTestVisible=false while collapsed).
        var version = _editorAnimationVersions.TryGetValue(item, out var previousVersion)
            ? previousVersion + 1
            : 1;
        _editorAnimationVersions[item] = version;
        // OP-20: capture the rendered height/margin BEFORE stopping the
        // previous storyboard - Stop() reverts Height/Margin to their
        // local values, which is what made re-expanding mid-collapse snap.
        var capturedHeight = clip.ActualHeight;
        var wasAnimating = _editorStoryboards.ContainsKey(item);
        if (_editorStoryboards.TryGetValue(item, out var previousStoryboard))
        {
            previousStoryboard.Stop();
            _editorStoryboards.Remove(item);
        }
        if (_editorMarginTickHandlers.Remove(item, out var previousTick))
            CompositionTarget.Rendering -= previousTick;
        clip.Visibility = Visibility.Visible;
        clip.IsHitTestVisible = expanded;
        var width = clip.ActualWidth;
        if (width <= 0) width = (clip.Parent as FrameworkElement)?.ActualWidth ?? 0;
        if (width <= 0) width = WatchRuleList.ActualWidth;
        if (width <= 0) width = 720;
        // Measure with Height temporarily auto: while Height="0" is still applied,
        // DesiredSize clamps to ~0 and the animation would target ~1px. Restored
        // synchronously below, so no frame ever renders at the auto height.
        var previousHeight = clip.Height;
        clip.Height = double.NaN;
        content.Measure(new Size(width, double.PositiveInfinity));
        var measuredHeight = Math.Max(1, content.DesiredSize.Height);
        clip.Height = previousHeight;
        var target = expanded ? measuredHeight : 0;
        var from = capturedHeight > 0 || wasAnimating
            ? Math.Clamp(capturedHeight, 0, measuredHeight)
            : expanded ? 0 : measuredHeight;
        var targetTopMargin = expanded ? 8 : 0;

        if (!animate)
        {
            clip.Height = expanded ? double.NaN : 0;
            clip.Margin = new Thickness(0, targetTopMargin, 0, 0);
            clip.Opacity = expanded ? 1 : 0;
            if (!expanded) clip.Visibility = Visibility.Collapsed;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(expanded ? 220 : 180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var height = new DoubleAnimation { From = from, To = target, Duration = duration, EasingFunction = ease, EnableDependentAnimation = true };
        var opacity = new DoubleAnimation { From = clip.Opacity, To = expanded ? 1 : 0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(height, clip);
        Storyboard.SetTargetProperty(height, "Height");
        Storyboard.SetTarget(opacity, clip);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        // OP-20: WinUI has no ThicknessAnimation, so the top margin is
        // driven per-frame in proportion to the rendered height fraction
        // (subscribed after Begin below). At Height=0 the margin is 0 and
        // it grows to its full 8px exactly as the editor opens, so rows
        // below never jump at toggle start; collapsing mirrors this.
        EventHandler<object?> marginTick = null!;
        marginTick = (_, _) =>
        {
            if (!_editorAnimationVersions.TryGetValue(item, out var tickVersion) || tickVersion != version)
            {
                CompositionTarget.Rendering -= marginTick;
                return;
            }

            var fraction = measuredHeight > 0
                ? Math.Clamp(clip.ActualHeight / measuredHeight, 0, 1)
                : expanded ? 1 : 0;
            clip.Margin = new Thickness(0, 8 * fraction, 0, 0);
        };
        var storyboard = new Storyboard();
        storyboard.Children.Add(height);
        storyboard.Children.Add(opacity);
        _editorStoryboards[item] = storyboard;
        storyboard.Completed += (_, _) =>
        {
            storyboard.Stop();
            if (_editorStoryboards.TryGetValue(item, out var current) &&
                ReferenceEquals(current, storyboard))
                _editorStoryboards.Remove(item);
            if (!_editorAnimationVersions.TryGetValue(item, out var currentVersion) ||
                currentVersion != version)
                return;
            if (_editorMarginTickHandlers.TryGetValue(item, out var tick) && ReferenceEquals(tick, marginTick))
            {
                CompositionTarget.Rendering -= tick;
                _editorMarginTickHandlers.Remove(item);
            }
            clip.Opacity = expanded ? 1 : 0;
            clip.Margin = new Thickness(0, targetTopMargin, 0, 0);
            if (expanded)
            {
                // Auto height wraps the Border content exactly; the rectangle
                // clip (synced in SizeChanged) handled masking during animation.
                clip.Height = double.NaN;
            }
            else
            {
                clip.Height = 0;
                clip.Visibility = Visibility.Collapsed;
            }
        };
        storyboard.Begin();
        _editorMarginTickHandlers[item] = marginTick;
        CompositionTarget.Rendering += marginTick;
    }

    private void RuleRow_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
        {
            for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is Button or ToggleSwitch or TextBox) return;
            }
        }

        if ((sender as FrameworkElement)?.DataContext is WatchFolderItemViewModel item)
            item.ToggleEditCommand.Execute(null);
    }
}

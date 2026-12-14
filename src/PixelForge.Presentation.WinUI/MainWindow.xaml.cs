using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Services;
using PixelForge.Presentation.Views;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace PixelForge.Presentation;

public sealed partial class MainWindow : Window
{
    // The two-column workspaces need the fixed 280 DIP navigation pane, page
    // padding, a 380 DIP content column and the 440 DIP settings sidebar. The
    // Converter's six category tabs also need enough room to keep "Archives"
    // and the output actions fully visible.
    private const int MinimumWindowWidth = 1280;
    private const int MinimumWindowHeight = 720;
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private readonly ISettingsService _settings;
    private readonly IThemeService _theme;
    private readonly IAppLogger _logger;
    private readonly ShellPage _shell;
    private bool _allowClose;
    private bool _closingStarted;
    private bool _placementApplied;
    // PRE-11: last known windowed (non-maximized) rect, kept in the same
    // mixed units the persisted placement uses (position in physical
    // pixels, size in DIPs) so closing while maximized never overwrites
    // the windowed rect with the maximized work-area rect.
    private bool _hasNormalRect;
    private int _normalLeft;
    private int _normalTop;
    private int _normalWidthDip;
    private int _normalHeightDip;

    public MainWindow(ShellPage shell, ISettingsService settings, IThemeService theme, IAppLogger logger)
    {
        InitializeComponent();
        _shell = shell;
        _settings = settings;
        _theme = theme;
        _logger = logger;

        Title = "PixelForge";
        ExtendsContentIntoTitleBar = true;
        Content = shell;
        SetTitleBar(shell.TitleBarDragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        TrySetIcon();
        ApplyPlacement();
        _theme.Attach(this, shell);
        AppWindow.Changed += (_, _) =>
        {
            try { CaptureNormalRect(); } catch { }
        };
        AppWindow.Closing += OnAppWindowClosing;
        Closed += (_, _) => App.MainWindow = null;
    }

    private void OnShellLoaded(object sender, RoutedEventArgs e)
    {
        ApplyInitialPlacement();
    }

    public void ApplyInitialPlacement()
    {
        if (_placementApplied) return;
        _placementApplied = true;
        ApplyPlacement();
    }

    private void TrySetIcon()
    {
        try
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "PixelForge.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Window icon could not be set: {Message}", ex.Message);
        }
    }

    private void ApplyPlacement()
    {
        try
        {
            var placement = _settings.Settings.Window;
            // PRE-03: restore onto the display the saved point belongs to
            // (secondary monitors included). Negative coordinates are valid
            // left/above-primary positions; only the unset sentinel means
            // "no saved point" (center on the primary display).
            var hasSavedPoint = placement.Left != -1 && placement.Top != -1;
            var display = hasSavedPoint
                ? DisplayArea.GetFromPoint(new PointInt32(placement.Left, placement.Top), DisplayAreaFallback.None)
                      ?? DisplayArea.Primary
                : DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            var scale = GetRasterizationScale();
            var minimumWidth = (int)Math.Round(MinimumWindowWidth * scale);
            var minimumHeight = (int)Math.Round(MinimumWindowHeight * scale);
            var width = ClampWindowDimension((int)Math.Round(placement.Width * scale), minimumWidth, work.Width);
            var height = ClampWindowDimension((int)Math.Round(placement.Height * scale), minimumHeight, work.Height);
            var x = hasSavedPoint ? Math.Clamp(placement.Left, work.X - 40, work.X + work.Width - width) : work.X + (work.Width - width) / 2;
            var y = hasSavedPoint ? Math.Clamp(placement.Top, work.Y - 20, work.Y + work.Height - height) : work.Y + (work.Height - height) / 2;
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            // The rect just applied is the windowed rect (maximize, if
            // requested, happens below) - remember it as the normal rect.
            _normalLeft = x;
            _normalTop = y;
            _normalWidthDip = (int)Math.Round(width / scale);
            _normalHeightDip = (int)Math.Round(height / scale);
            _hasNormalRect = true;
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                // The presenter minimum must fit the work area too; a scaled
                // 1280x720 minimum is not enforced on a smaller display.
                presenter.PreferredMinimumWidth = ClampWindowDimension(minimumWidth, minimumWidth, work.Width);
                presenter.PreferredMinimumHeight = ClampWindowDimension(minimumHeight, minimumHeight, work.Height);
                if (placement.Maximized) presenter.Maximize();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Window placement could not be restored: {Message}", ex.Message);
            TryResizeToFallbackPlacement();
        }
    }

    private void TryResizeToFallbackPlacement()
    {
        try
        {
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            var scale = GetRasterizationScale();
            var minimumWidth = (int)Math.Round(MinimumWindowWidth * scale);
            var minimumHeight = (int)Math.Round(MinimumWindowHeight * scale);
            AppWindow.Resize(new SizeInt32(
                ClampWindowDimension(minimumWidth, minimumWidth, work.Width),
                ClampWindowDimension(minimumHeight, minimumHeight, work.Height)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Fallback window sizing failed: {Message}", ex.Message);
        }
    }

    // Pure clamp used for window dimensions: the effective minimum never
    // exceeds the work area, so Math.Clamp can never receive min > max and
    // the window is never forced larger than the work area.
    internal static int ClampWindowDimension(int requested, int requestedMinimum, int workAreaDimension)
    {
        var workArea = Math.Max(0, workAreaDimension);
        var effectiveMinimum = Math.Min(Math.Max(0, requestedMinimum), workArea);
        var effectiveMaximum = Math.Max(1, workArea);
        return Math.Clamp(requested, effectiveMinimum, effectiveMaximum);
    }

    private double GetRasterizationScale()
    {
        try
        {
            if (_shell.XamlRoot is { RasterizationScale: > 0 } xamlRoot)
                return xamlRoot.RasterizationScale;
        }
        catch
        {
            // Fall through to the Win32 DPI.
        }

        try
        {
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            var dpi = GetDpiForWindow(hwnd);
            if (dpi > 0) return dpi / 96.0;
        }
        catch
        {
            // Fall through to the DIP assumption.
        }

        return 1.0;
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        if (_closingStarted) return;
        _closingStarted = true;
        _shell.ShowClosingState();
        try
        {
            // Await the placement save before ShutdownAsync disposes the
            // service provider; the save itself is bounded and non-fatal.
            await SavePlacementAsync();
            await App.ShutdownAsync();
        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    private void CaptureNormalRect()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State != OverlappedPresenterState.Restored)
            return;
        var scale = GetRasterizationScale();
        if (scale <= 0) scale = 1;
        _normalLeft = AppWindow.Position.X;
        _normalTop = AppWindow.Position.Y;
        _normalWidthDip = (int)Math.Round(AppWindow.Size.Width / scale);
        _normalHeightDip = (int)Math.Round(AppWindow.Size.Height / scale);
        _hasNormalRect = _normalWidthDip > 0 && _normalHeightDip > 0;
    }

    private async Task SavePlacementAsync()
    {
        int left, top, width, height;
        bool maximized;
        try
        {
            var presenter = AppWindow.Presenter as OverlappedPresenter;
            var state = presenter?.State;
            maximized = state == OverlappedPresenterState.Maximized;
            if (maximized || state == OverlappedPresenterState.Minimized)
            {
                // PRE-11: AppWindow rect is now the maximized/minimized
                // rect. Persist the last windowed rect instead; when none
                // was captured this session, leave the previously saved
                // rect untouched rather than overwriting it.
                if (!_hasNormalRect) return;
                left = _normalLeft;
                top = _normalTop;
                width = _normalWidthDip;
                height = _normalHeightDip;
            }
            else
            {
                var scale = GetRasterizationScale();
                if (scale <= 0) scale = 1;
                width = (int)Math.Round(AppWindow.Size.Width / scale);
                height = (int)Math.Round(AppWindow.Size.Height / scale);
                left = AppWindow.Position.X;
                top = AppWindow.Position.Y;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Window placement could not be captured for saving: {Message}", ex.Message);
            return;
        }

        // Bounded wait: if the write faults or takes too long, log and let
        // the close continue instead of trapping the user in the app.
        // Deliberately not disposed: a timed-out save may still observe the
        // token after this method returns and closing continues.
        // The Settings getter returns a clone (DOM-02), so placement must
        // be applied via UpdateAsync or it would silently not persist.
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _settings.UpdateAsync(settings =>
            {
                settings.Window.Left = left;
                settings.Window.Top = top;
                settings.Window.Width = width;
                settings.Window.Height = height;
                settings.Window.Maximized = maximized;
            }, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning("Window placement save timed out; closing anyway: {Message}", ex.Message);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("Window placement save was cancelled; closing anyway: {Message}", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Window placement could not be saved; closing anyway: {Message}", ex.Message);
        }
    }
}

using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;
using PixelForge.Domain.Interfaces;
using PixelForge.Presentation.Localization;
using PixelForge.Presentation.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace PixelForge.Presentation.Views;

public sealed partial class AIImagesPage : Page, ILocalizationAwarePage
{
    private sealed class PaintStroke
    {
        // CAI-01: Points are normalized to the displayed source image
        // (0..1 across its Uniform-fit rect); Thickness is a fraction of
        // the displayed image width. Rendering converts back per current
        // rect, so strokes survive window resizes and letterboxing.
        public required List<Point> Points { get; init; }
        public required double Thickness { get; init; }
        public required Polyline Element { get; init; }
    }

    private readonly List<PaintStroke> _paintStrokes = [];
    private PaintStroke? _currentStroke;
    private bool _painting;
    private bool _erasing;
    private uint? _activePointerId;

    public AIImagesViewModel ViewModel { get; }

    public void RefreshLocalization() => ViewModel.RefreshLocalization();

    public AIImagesPage()
    {
        ViewModel = App.Services.GetRequiredService<AIImagesViewModel>();
        InitializeComponent();
        DataContext = ViewModel;

        // Wave 3G hosting contract: the browser view gets its own view model,
        // covers the workspace when AIImagesViewModel.IsBrowserOpen is set
        // (kept in sync below because BrowserHost has its own DataContext),
        // and returns through BackRequested.
        BrowserHost.DataContext = App.Services.GetRequiredService<HfBrowserViewModel>();
        BrowserHost.BackRequested += OnBrowserBackRequested;
        BrowserHost.Visibility = ViewModel.IsBrowserOpen ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceRoot.Visibility = ViewModel.IsBrowserOpen ? Visibility.Collapsed : Visibility.Visible;

        ViewModel.MaskExporter = ExportMaskAsync;
        ViewModel.ClearMaskAction = ClearPaintCanvas;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        LocalizationPageRegistry.Register(this);
    }

    private void OnBrowserBackRequested(object? sender, EventArgs e)
    {
        if (ViewModel.HideBrowserCommand.CanExecute(null))
            ViewModel.HideBrowserCommand.Execute(null);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(AIImagesViewModel.IsBrowserOpen))
        {
            BrowserHost.Visibility = ViewModel.IsBrowserOpen ? Visibility.Visible : Visibility.Collapsed;
            WorkspaceRoot.Visibility = ViewModel.IsBrowserOpen ? Visibility.Collapsed : Visibility.Visible;
        }

        // CAI-02: only an actual source change clears the mask. The ""
        // blanket refresh (language switch / mode switch) must preserve
        // painted work.
        if (e.PropertyName is nameof(AIImagesViewModel.SourceImagePath))
        {
            ClearPaintCanvas();
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            await ViewModel.InitializeAsync(e.Parameter);
            // Editable ComboBox text set before the template applied is
            // lost on load (blank Width/Height/Sampler/Scheduler); re-raise
            // now that the page is loaded so the closed controls display it.
            ViewModel.RaiseEditableComboTexts();
        }
        catch
        {
            // Errors are surfaced by the view model.
        }
    }


    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = LocalizationService.T("Add image");
            e.DragUIOverride.IsContentVisible = true;
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var files = items.Where(i => i.IsOfType(Windows.Storage.StorageItemTypes.File))
                .Select(i => i.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            if (files.Count == 0) return;
            if (ViewModel.IsReferenceMode)
                await ViewModel.AddReferenceImagesAsync(files);
            else if (ViewModel.HasSourceMode)
                ViewModel.SetSourceImagePath(files[0]);
        }
        catch
        {
            // Ignore malformed drag payloads.
        }
    }

    private void OnSourceZoneTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource)) return;
        if (ViewModel.BrowseSourceCommand.CanExecute(null))
            ViewModel.BrowseSourceCommand.Execute(null);
    }

    private void OnReferenceZoneTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource)) return;
        if (ViewModel.BrowseReferenceCommand.CanExecute(null))
            ViewModel.BrowseReferenceCommand.Execute(null);
    }

    private static bool IsInsideButton(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is ButtonBase) return true;
            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void ClearPaintCanvas()
    {
        _paintStrokes.Clear();
        _currentStroke = null;
        _painting = false;
        _erasing = false;
        _activePointerId = null;
        AiInpaintCanvas.Children.Clear();
    }

    // NOTE: stable Windows App SDK (2.6.5 here) does not project InkCanvas or
    // InkToolbar into managed code (they are experimental-only), so the mask
    // surface is a Canvas capturing pointer strokes directly. The view-model
    // contract (MaskExporter / BrushSize / IsEraseMask / ClearMask) is kept
    // identical, so swapping in a real InkCanvas later stays page-local.

    private (int Width, int Height) SourceImagePixels
    {
        get
        {
            var preview = AiSourcePreviewImage.Source as BitmapImage;
            var width = ViewModel.SourcePixelWidth > 0 ? ViewModel.SourcePixelWidth : preview?.PixelWidth ?? 0;
            var height = ViewModel.SourcePixelHeight > 0 ? ViewModel.SourcePixelHeight : preview?.PixelHeight ?? 0;
            return (width, height);
        }
    }

    // CAI-01: the rect the Uniform-stretched preview actually occupies
    // inside the canvas (centered, letterboxed). All painting/export
    // geometry goes through this rect, never the raw canvas size.
    private bool TryGetDisplayedImageRect(out double offsetX, out double offsetY,
        out double displayedWidth, out double displayedHeight)
    {
        offsetX = offsetY = displayedWidth = displayedHeight = 0;
        var containerWidth = AiInpaintCanvas.ActualWidth;
        var containerHeight = AiInpaintCanvas.ActualHeight;
        if (containerWidth <= 0 || containerHeight <= 0) return false;
        var (imageWidth, imageHeight) = SourceImagePixels;
        if (imageWidth <= 0 || imageHeight <= 0) return false;
        var scale = Math.Min(containerWidth / imageWidth, containerHeight / imageHeight);
        displayedWidth = imageWidth * scale;
        displayedHeight = imageHeight * scale;
        offsetX = (containerWidth - displayedWidth) / 2;
        offsetY = (containerHeight - displayedHeight) / 2;
        return displayedWidth > 0 && displayedHeight > 0;
    }

    private Point? ToNormalized(Point canvasPoint)
    {
        if (!TryGetDisplayedImageRect(out var offsetX, out var offsetY, out var displayedWidth, out var displayedHeight))
            return null;
        return new Point(
            Math.Clamp((canvasPoint.X - offsetX) / displayedWidth, 0, 1),
            Math.Clamp((canvasPoint.Y - offsetY) / displayedHeight, 0, 1));
    }

    private void LayoutStroke(PaintStroke stroke)
    {
        if (!TryGetDisplayedImageRect(out var offsetX, out var offsetY, out var displayedWidth, out var displayedHeight))
            return;
        var points = new PointCollection();
        foreach (var point in stroke.Points)
            points.Add(new Point(offsetX + point.X * displayedWidth, offsetY + point.Y * displayedHeight));
        stroke.Element.Points = points;
        stroke.Element.StrokeThickness = Math.Max(1, stroke.Thickness * displayedWidth);
    }

    private void OnInpaintCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        foreach (var stroke in _paintStrokes) LayoutStroke(stroke);
    }

    private void OnInpaintPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_activePointerId is not null) return;
        var point = e.GetCurrentPoint(AiInpaintCanvas);
        if (point.PointerDeviceType == PointerDeviceType.Mouse &&
            !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _activePointerId = e.Pointer.PointerId;
        AiInpaintCanvas.CapturePointer(e.Pointer);
        var normalized = ToNormalized(point.Position);
        if (normalized is null)
        {
            // CAI-01: never paint before the displayed-image rect is known;
            // unmapped strokes would export to the wrong place.
            _activePointerId = null;
            return;
        }
        if (ViewModel.IsEraseMask)
        {
            _erasing = true;
            EraseAt(normalized.Value);
            e.Handled = true;
            return;
        }

        _painting = true;
        TryGetDisplayedImageRect(out _, out _, out var displayedWidth, out _);
        var thickness = Math.Max(1, ViewModel.BrushSize) / Math.Max(1, displayedWidth);
        var element = new Polyline
        {
            Stroke = new SolidColorBrush(Microsoft.UI.Colors.White),
            StrokeThickness = Math.Max(1, ViewModel.BrushSize),
            StrokeLineJoin = PenLineJoin.Round
        };
        _currentStroke = new PaintStroke
        {
            Points = [normalized.Value],
            Thickness = thickness,
            Element = element
        };
        _paintStrokes.Add(_currentStroke);
        AiInpaintCanvas.Children.Add(element);
        LayoutStroke(_currentStroke);
        e.Handled = true;
    }

    private void OnInpaintPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_activePointerId is null || e.Pointer.PointerId != _activePointerId.Value) return;
        var normalized = ToNormalized(e.GetCurrentPoint(AiInpaintCanvas).Position);
        if (normalized is null) return;
        if (_erasing)
        {
            EraseAt(normalized.Value);
            return;
        }

        if (!_painting || _currentStroke is null) return;
        _currentStroke.Points.Add(normalized.Value);
        LayoutStroke(_currentStroke);
    }

    private void OnInpaintPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_activePointerId is null || e.Pointer.PointerId != _activePointerId.Value) return;
        _activePointerId = null;
        _painting = false;
        _erasing = false;
        _currentStroke = null;
    }

    private void EraseAt(Point position)
    {
        // CAI-01: position and radii are in normalized image space here.
        if (!TryGetDisplayedImageRect(out _, out _, out var displayedWidth, out _)) return;
        var radius = Math.Max(2, ViewModel.BrushSize / 2) / Math.Max(1, displayedWidth);
        for (var i = _paintStrokes.Count - 1; i >= 0; i--)
        {
            var stroke = _paintStrokes[i];
            if (!StrokeIntersects(stroke, position, radius + stroke.Thickness / 2)) continue;
            AiInpaintCanvas.Children.Remove(stroke.Element);
            _paintStrokes.RemoveAt(i);
            if (ReferenceEquals(_currentStroke, stroke)) _currentStroke = null;
        }
    }

    private static bool StrokeIntersects(PaintStroke stroke, Point point, double distance)
    {
        if (stroke.Points.Count == 0) return false;
        if (stroke.Points.Count == 1)
            return PointDistance(stroke.Points[0], point) <= distance;
        for (var i = 0; i + 1 < stroke.Points.Count; i++)
        {
            if (PointToSegmentDistance(point, stroke.Points[i], stroke.Points[i + 1]) <= distance)
                return true;
        }

        return false;
    }

    private static double PointDistance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double PointToSegmentDistance(Point point, Point start, Point end)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared <= 0) return PointDistance(point, start);
        var t = Math.Clamp(((point.X - start.X) * dx + (point.Y - start.Y) * dy) / lengthSquared, 0, 1);
        var projection = new Point(start.X + t * dx, start.Y + t * dy);
        return PointDistance(point, projection);
    }

    /// <summary>
    /// Rasterizes the painted strokes into an opaque grayscale PNG (black
    /// background, white strokes) at the source image's exact pixel size.
    /// Strokes are stored normalized to the displayed image rect (CAI-01),
    /// so export is letterbox- and resize-independent. Returns null when
    /// nothing has been painted or the source dimensions are still unknown
    /// (never fabricates a canvas-sized mask). Rasterization runs off the
    /// UI thread.
    /// </summary>
    private async Task<string?> ExportMaskAsync()
    {
        if (_paintStrokes.Count == 0) return null;
        var (targetWidth, targetHeight) = SourceImagePixels;
        if (targetWidth <= 0 || targetHeight <= 0) return null;
        var pixelBytes = (long)targetWidth * targetHeight * 4;
        if (pixelBytes > 600L * 1024 * 1024) return null;

        var snapshot = _paintStrokes
            .Select(stroke => (Points: stroke.Points.ToArray(), stroke.Thickness))
            .ToList();
        var paths = App.Services.GetRequiredService<IAppPaths>();
        return await Task.Run(async () =>
        {
            var pixels = new byte[(int)pixelBytes];
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;

            foreach (var (points, thickness) in snapshot)
            {
                var radius = Math.Max(0.5, thickness * targetWidth / 2);
                if (points.Length == 1)
                {
                    Stamp(pixels, targetWidth, targetHeight,
                        points[0].X * targetWidth, points[0].Y * targetHeight, radius);
                    continue;
                }

                for (var s = 0; s + 1 < points.Length; s++)
                {
                    var x0 = points[s].X * targetWidth;
                    var y0 = points[s].Y * targetHeight;
                    var x1 = points[s + 1].X * targetWidth;
                    var y1 = points[s + 1].Y * targetHeight;
                    var steps = Math.Max(1, (int)Math.Ceiling(
                        Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0)) / Math.Max(1, radius * 0.75)));
                    for (var step = 0; step <= steps; step++)
                    {
                        var t = steps == 0 ? 0 : step / (double)steps;
                        Stamp(pixels, targetWidth, targetHeight, x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, radius);
                    }
                }
            }

            var buffer = CryptographicBuffer.CreateFromByteArray(pixels);
            var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                buffer, BitmapPixelFormat.Bgra8, targetWidth, targetHeight, BitmapAlphaMode.Premultiplied);
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
            stream.Seek(0);

            var png = new byte[stream.Size];
            if (png.Length > 0)
            {
                using var reader = new DataReader(stream.GetInputStreamAt(0));
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(png);
            }

            var directory = Path.Combine(paths.CacheDirectory, "gen-inputs");
            Directory.CreateDirectory(directory);
            var maskPath = Path.Combine(directory, $"mask-{Guid.NewGuid():N}.png");
            await File.WriteAllBytesAsync(maskPath, png);
            return maskPath;
        });
    }

    private static void Stamp(byte[] pixels, int width, int height, double centerX, double centerY, double radius)
    {
        var radiusSquared = radius * radius;
        var minX = Math.Max(0, (int)Math.Floor(centerX - radius));
        var maxX = Math.Min(width - 1, (int)Math.Ceiling(centerX + radius));
        var minY = Math.Max(0, (int)Math.Floor(centerY - radius));
        var maxY = Math.Min(height - 1, (int)Math.Ceiling(centerY + radius));
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var dx = x + 0.5 - centerX;
                var dy = y + 0.5 - centerY;
                if (dx * dx + dy * dy > radiusSquared) continue;
                var offset = (y * width + x) * 4;
                pixels[offset] = 255;
                pixels[offset + 1] = 255;
                pixels[offset + 2] = 255;
                pixels[offset + 3] = 255;
            }
        }
    }
}
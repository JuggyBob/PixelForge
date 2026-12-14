using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Presentation.Localization;
using Windows.Storage.Pickers;

namespace PixelForge.Presentation.Services;

public interface IFilePickerService
{
    Task<IReadOnlyList<string>> PickFilesAsync(MediaCategory category);
    Task<IReadOnlyList<string>> PickFilesAsync(IEnumerable<MediaCategory> categories);
    Task<IReadOnlyList<string>> PickUpscaleImagesAsync();
    Task<string?> PickFolderAsync(string? initialDirectory = null);
    Task<string?> PickModelFileAsync();
    Task<string?> PickFontFileAsync();
    Task<string?> PickJsonSaveFileAsync(string suggestedName);
    Task<string?> PickJsonOpenFileAsync();
    Task<string?> PickTextSaveFileAsync(string suggestedName);
}

public sealed class FilePickerService : IFilePickerService
{
    public async Task<IReadOnlyList<string>> PickFilesAsync(MediaCategory category)
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = category switch
            {
                MediaCategory.Audio => PickerLocationId.MusicLibrary,
                MediaCategory.Video => PickerLocationId.VideosLibrary,
                _ => PickerLocationId.PicturesLibrary
            }
        };
        foreach (var extension in FormatCatalog.GetInputExtensions(category))
        {
            picker.FileTypeFilter.Add(extension);
        }

        if (category == MediaCategory.Unknown)
        {
            foreach (var extension in FormatCatalog.GetInputExtensions(MediaCategory.Image)
                         .Concat(FormatCatalog.GetInputExtensions(MediaCategory.Audio))
                         .Concat(FormatCatalog.GetInputExtensions(MediaCategory.Video)))
                picker.FileTypeFilter.Add(extension);
        }

        if (category == MediaCategory.Audio)
        {
            foreach (var extension in FormatCatalog.GetInputExtensions(MediaCategory.Video))
                picker.FileTypeFilter.Add(extension);
        }

        if (!Initialize(picker)) return [];
        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(IEnumerable<MediaCategory> categories)
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        var extensions = categories
            .Where(c => c != MediaCategory.Unknown)
            .SelectMany(FormatCatalog.GetInputExtensions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (extensions.Count == 0)
            extensions.Add("*");
        foreach (var extension in extensions)
            picker.FileTypeFilter.Add(extension);
        if (!Initialize(picker)) return [];
        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
    }

    public async Task<IReadOnlyList<string>> PickUpscaleImagesAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.Thumbnail,
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        foreach (var extension in FormatCatalog.GetInputExtensions(MediaCategory.Image))
            picker.FileTypeFilter.Add(extension);
        if (!Initialize(picker)) return [];
        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
    }

    // PRE-09: the picker API only accepts known-library locations; map
    // the caller's directory to the nearest known library instead of
    // ignoring the parameter and always opening Pictures.
    private static PickerLocationId MapStartLocation(string? initialDirectory)
    {
        if (string.IsNullOrWhiteSpace(initialDirectory) || !Directory.Exists(initialDirectory))
            return PickerLocationId.PicturesLibrary;
        try
        {
            var full = Path.GetFullPath(initialDirectory);
            (string? Path, PickerLocationId Location)[] known =
            [
                (Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), PickerLocationId.PicturesLibrary),
                (Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), PickerLocationId.DocumentsLibrary),
                (Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), PickerLocationId.MusicLibrary),
                (Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), PickerLocationId.VideosLibrary),
                (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), PickerLocationId.Desktop),
                (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), PickerLocationId.Downloads)
            ];
            foreach (var (knownPath, location) in known)
            {
                if (!string.IsNullOrWhiteSpace(knownPath) &&
                    full.StartsWith(knownPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return location;
            }
        }
        catch { }
        return PickerLocationId.ComputerFolder;
    }

    public async Task<string?> PickFolderAsync(string? initialDirectory = null)
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = MapStartLocation(initialDirectory),
            CommitButtonText = Loc.T("Use this folder")
        };
        picker.FileTypeFilter.Add("*");
        if (!Initialize(picker)) return null;
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public async Task<string?> PickModelFileAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeFilter.Add(".onnx");
        if (!Initialize(picker)) return null;
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public async Task<string?> PickFontFileAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeFilter.Add(".ttf");
        picker.FileTypeFilter.Add(".otf");
        if (!Initialize(picker)) return null;
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public async Task<string?> PickJsonSaveFileAsync(string suggestedName)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedName
        };
        picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
        if (!Initialize(picker)) return null;
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    public async Task<string?> PickTextSaveFileAsync(string suggestedName)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedName
        };
        picker.FileTypeChoices.Add("Text", new List<string> { ".txt" });
        if (!Initialize(picker)) return null;
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    public async Task<string?> PickJsonOpenFileAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".json");
        if (!Initialize(picker)) return null;
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    // PRE-20: returns false when uninitialized (no window yet / closing);
    // every Pick* then returns an empty/null result instead of throwing
    // InvalidOperationException from an unassociated picker.
    private static bool Initialize(object picker)
    {
        var window = App.MainWindow;
        if (window is null) return false;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

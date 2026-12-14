using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using PixelForge.Domain;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.ViewModels;

/// <summary>
/// UI modes of the AI Images page. This mirrors <see cref="GenerationMode"/>
/// and adds <see cref="Upscale"/>, which is not a generation mode: it enqueues
/// a regular AI upscale job through the existing upscaling engine instead of
/// an image-generation job.
/// </summary>
public enum AiImageUiMode
{
    Create = 0,
    Edit = 1,
    Transform = 2,
    Inpaint = 3,
    Extend = 4,
    Upscale = 5,
    Reference = 6
}

/// <summary>Option-row wrapper for one installed sd.cpp image model.</summary>
public sealed class AiImageModelOption : INotifyPropertyChanged
{
    public AiImageModelOption(InstalledSdModel model)
    {
        Model = model;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public InstalledSdModel Model { get; }
    public string Id => Model.Id;
    public string Name => Model.DisplayName;
    public string? Architecture => Model.Architecture;
    public string? LicenseName => Model.LicenseName;
    public string? SourceRepo => Model.SourceRepo;
    public bool IsValid => Model.IsValid;
    public string MainFilePath => Path.Combine(Model.DirectoryPath, Model.MainFileName);
    public long SizeBytes => Model.Files.Sum(f => f.SizeBytes);

    /// <summary>
    /// "{Architecture} · {size} · {license or Unknown license} · {source repo}"
    /// matching the detail-line style of the other model pickers.
    /// </summary>
    public string MetadataDetail
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Architecture)) parts.Add(Architecture);
            parts.Add(SizeBytes > 0 ? LocalizationService.FormatBytes(SizeBytes) : Loc.T("unknown size"));
            parts.Add(!string.IsNullOrWhiteSpace(LicenseName) ? LicenseName : Loc.T("Unknown license"));
            if (!string.IsNullOrWhiteSpace(SourceRepo)) parts.Add(SourceRepo);
            if (!IsValid) parts.Add(Loc.T("needs validation"));
            return string.Join(" \u00b7 ", parts);
        }
    }

    public void RefreshLocalization() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MetadataDetail)));

    public override string ToString() => Name;
}

/// <summary>
/// One row in the preset picker. The built-in "Default" entry is synthetic:
/// it resets fields to the app defaults and is never persisted to settings.
/// </summary>
public sealed class AiPresetOption : INotifyPropertyChanged
{
    public AiPresetOption(string name, GenerationMode mode, string settingsJson, bool isBuiltIn = false)
    {
        Name = name;
        Mode = mode;
        SettingsJson = settingsJson;
        IsBuiltIn = isBuiltIn;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static AiPresetOption Default { get; } = new("Default", GenerationMode.Create, "", isBuiltIn: true);

    public string Name { get; }
    public GenerationMode Mode { get; }
    public string SettingsJson { get; }
    public bool IsBuiltIn { get; }
    public string DisplayName => IsBuiltIn ? Loc.T("Default") : Name;

    public void RefreshLocalization() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));

    public override string ToString() => DisplayName;
}

/// <summary>One reference image in the Reference mode list.</summary>
public sealed class AiReferenceImageItem
{
    public AiReferenceImageItem(string path, Action<AiReferenceImageItem> remove)
    {
        Path = path;
        Preview = AiImagePreview.Create(path);
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public string Path { get; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public BitmapImage? Preview { get; }
    public IRelayCommand RemoveCommand { get; }
}

/// <summary>One generated/upscaled image in the results gallery.</summary>
public sealed class AiGalleryItem : INotifyPropertyChanged
{
    public AiGalleryItem(string path)
    {
        Path = path;
        Preview = AiImagePreview.Create(path);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public BitmapImage? Preview { get; }

    /// <summary>
    /// Mirrors AIImagesViewModel.SelectedGalleryItem so the item template
    /// can draw a full thumbnail outline for the selected gallery entry
    /// (the ListViewItem default template only draws a left accent bar).
    /// </summary>
    public bool IsSelected { get; private set; }

    public void SetSelected(bool selected)
    {
        if (IsSelected == selected) return;
        IsSelected = selected;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
    }
}

internal static class AiImagePreview
{
    public static BitmapImage? Create(string path)
    {
        try
        {
            return File.Exists(path) ? new BitmapImage(new Uri(path)) : null;
        }
        catch
        {
            return null;
        }
    }
}

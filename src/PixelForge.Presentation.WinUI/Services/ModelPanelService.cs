using System.ComponentModel;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.Services;

public enum ModelPanelFilter
{
    All,
    ImageUpscaling,
    VideoUpscaling,
    FrameInterpolation,
    Ocr
}

public sealed record ModelFilterOption(ModelPanelFilter Value, string Label) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string DisplayLabel => LocalizationService.T(Label);
    public void RefreshLocalization() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayLabel)));
    public override string ToString() => DisplayLabel;
}

public interface IModelPanelService
{
    bool IsOpen { get; }
    int OpenGeneration { get; }
    ModelPanelFilter Filter { get; }
    event EventHandler<ModelPanelFilter>? OpenRequested;
    event EventHandler? CloseRequested;
    void Show(ModelPanelFilter filter = ModelPanelFilter.All);
    void Hide();
}

public sealed class ModelPanelService : IModelPanelService
{
    public bool IsOpen { get; private set; }
    // PRE-22: bumped by every Show/Hide so an async open that was hidden
    // (or superseded) while initializing can tell its generation is stale.
    public int OpenGeneration { get; private set; }
    public ModelPanelFilter Filter { get; private set; } = ModelPanelFilter.All;
    public event EventHandler<ModelPanelFilter>? OpenRequested;
    public event EventHandler? CloseRequested;

    public void Show(ModelPanelFilter filter = ModelPanelFilter.All)
    {
        Filter = filter;
        IsOpen = true;
        OpenGeneration++;
        OpenRequested?.Invoke(this, filter);
    }

    public void Hide()
    {
        IsOpen = false;
        OpenGeneration++;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}

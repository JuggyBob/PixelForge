using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using PixelForge.Presentation.Services;
using PixelForge.Presentation.ViewModels;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.Views;

public sealed partial class ModelsPage : Page, ILocalizationAwarePage
{
    public ModelsPage()
    {
        InitializeComponent();
        LocalizationPageRegistry.Register(this);
    }

    public ModelManagerViewModel ViewModel => ManagerView.ViewModel;

    public void RefreshLocalization() => ViewModel.RefreshLocalization();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.SetPanelMode(ModelPanelFilter.All, isPanelMode: false);
        try
        {
            await ViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            // OP-08: initialization failure must not escape async void and
            // take the app down with it.
            System.Diagnostics.Debug.WriteLine($"Models page initialization failed: {ex.Message}");
        }
    }
}

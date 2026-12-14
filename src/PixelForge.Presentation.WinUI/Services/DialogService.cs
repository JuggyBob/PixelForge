using Microsoft.UI.Xaml;
using XamlApplication = Microsoft.UI.Xaml.Application;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Localization;
using PixelForge.Presentation.Views;

namespace PixelForge.Presentation.Services;

public interface IDialogService
{
    Task ShowMessageAsync(string title, string message, string closeText = "OK");
    Task ShowErrorAsync(string title, string message, string? details = null);
    Task<bool> ConfirmAsync(string title, string message, string primaryText = "Continue", string cancelText = "Cancel",
        bool destructive = false);
    Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog);
    Task ShowJobValidationAsync(ValidationResult validation);
    Task<string?> ReviewTextAsync(string title, string guidance, string initialText,
        string primaryText = "Use reviewed text");
    Task ShowTextAsync(string title, string text, string closeText = "Close");
}

public sealed class DialogService : IDialogService
{
    private readonly IThemeService _theme;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _dialogGate = new(1, 1);

    public DialogService(IThemeService theme, IAppLogger logger)
    {
        _theme = theme;
        _logger = logger;
    }

    private static XamlRoot? XamlRoot => App.MainWindow?.Content?.XamlRoot;

    public async Task ShowMessageAsync(string title, string message, string closeText = "OK")
    {
        var dialog = CreateDialog(Loc.T(title), Loc.T(message), Loc.T(closeText));
        await ShowDialogAsync(dialog);
    }

    public async Task ShowErrorAsync(string title, string message, string? details = null)
    {
        var panel = new StackPanel { Spacing = 12, MaxWidth = 640 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.T(message),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14
        });
        if (!string.IsNullOrWhiteSpace(details))
        {
            var detailsBox = new TextBox
            {
                Text = details,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = _theme.ResolveFontFamily("JetBrains Mono"),
                FontSize = 12,
                MinHeight = 120,
                MaxHeight = 260
            };
            panel.Children.Add(new Expander
            {
                Header = Loc.T("Technical details"),
                IsExpanded = false,
                Content = detailsBox
            });
        }

        var dialog = new ContentDialog
        {
            Title = Loc.T(title),
            Content = panel,
            CloseButtonText = Loc.T("Close"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        _theme.ApplyTo(dialog.Content as FrameworkElement ?? panel);
        await ShowDialogAsync(dialog);
    }

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText = "Continue",
        string cancelText = "Cancel", bool destructive = false)
    {
        var dialog = new ContentDialog
        {
            Title = Loc.T(title),
            Content = new TextBlock { Text = Loc.T(message), TextWrapping = TextWrapping.Wrap, MaxWidth = 560 },
            PrimaryButtonText = Loc.T(primaryText),
            CloseButtonText = Loc.T(cancelText),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (destructive) dialog.PrimaryButtonStyle = (Style)XamlApplication.Current.Resources["DangerPrimaryButtonStyle"];
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    public async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        // PRE-19: marshal to the UI thread when called off-thread (or when
        // XamlRoot is not yet usable) instead of silently returning None.
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher is null)
        {
            _logger.LogWarning("Dialog dropped: no main window / UI dispatcher is available ({Title})", dialog.Title);
            return ContentDialogResult.None;
        }

        if (!dispatcher.HasThreadAccess)
        {
            var completion = new TaskCompletionSource<ContentDialogResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatcher.TryEnqueue(async () =>
                {
                    try { completion.TrySetResult(await ShowDialogOnUiAsync(dialog)); }
                    catch (Exception ex) { completion.TrySetException(ex); }
                }))
            {
                _logger.LogWarning("Dialog could not be queued to the UI thread ({Title})", dialog.Title);
                return ContentDialogResult.None;
            }
            return await completion.Task;
        }

        return await ShowDialogOnUiAsync(dialog);
    }

    private async Task<ContentDialogResult> ShowDialogOnUiAsync(ContentDialog dialog)
    {
        if (XamlRoot is null)
        {
            _logger.LogWarning("Dialog dropped: no XamlRoot (window closing or not yet shown) ({Title})", dialog.Title);
            return ContentDialogResult.None;
        }

        var acquired = false;
        try
        {
            // PRE-19: bounded wait - a faulted dialog holding the gate must
            // not queue later dialogs (e.g. error dialogs) indefinitely.
            acquired = await _dialogGate.WaitAsync(TimeSpan.FromSeconds(30));
            if (!acquired)
            {
                _logger.LogWarning("Dialog timed out waiting for the dialog gate ({Title})", dialog.Title);
                return ContentDialogResult.None;
            }
            dialog.XamlRoot = XamlRoot;
            _theme.ApplyTo(dialog.Content as FrameworkElement ?? dialog);
            try
            {
                return await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Dialog could not be shown: {Message}", ex.Message);
                return ContentDialogResult.None;
            }
        }
        finally
        {
            if (acquired)
            {
                try { _dialogGate.Release(); } catch (SemaphoreFullException) { }
            }
        }
    }

    public async Task<string?> ReviewTextAsync(string title, string guidance, string initialText,
        string primaryText = "Use reviewed text")
    {
        var editor = new TextBox
        {
            Text = initialText,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            Tag = "Mono",
            MinHeight = 320,
            MaxHeight = 520,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(editor, ScrollBarVisibility.Disabled);
        var panel = new StackPanel { Spacing = 10, MinWidth = 640, MaxWidth = 860 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.T(guidance),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)XamlApplication.Current.Resources["TextFillColorSecondaryBrush"]
        });
        panel.Children.Add(editor);
        var dialog = new ContentDialog
        {
            Title = Loc.T(title),
            Content = panel,
            PrimaryButtonText = Loc.T(primaryText),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            MinWidth = 680,
            MaxWidth = 900
        };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary ? editor.Text : null;
    }

    public async Task ShowTextAsync(string title, string text, string closeText = "Close")
    {
        var viewer = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            MinHeight = 320,
            MaxHeight = 520,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ScrollViewer.SetVerticalScrollBarVisibility(viewer, ScrollBarVisibility.Auto);
        var dialog = new ContentDialog
        {
            Title = Loc.T(title),
            Content = viewer,
            CloseButtonText = Loc.T(closeText),
            DefaultButton = ContentDialogButton.Close
        };
        await ShowDialogAsync(dialog);
    }

    public async Task ShowJobValidationAsync(ValidationResult validation)
    {        var errors = validation.Errors;
        var warnings = validation.Warnings;
        if (errors.Count == 0 && warnings.Count == 0) return;
        // PRE-05: pass the raw (English/dynamic) messages through; the
        // Show* methods localize exactly once. Pre-translating here made
        // every validation message a double-T.
        if (errors.Count > 0)
        {
            await ShowErrorAsync("This operation needs attention",
                string.Join("\n\n", errors.Select(e => e.Message)));
        }
        else
        {
            await ShowMessageAsync("Review before processing",
                string.Join("\n\n", warnings.Select(w => w.Message)));
        }
    }

    private ContentDialog CreateDialog(string title, string message, string closeText) => new()
    {
        Title = title,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 },
        CloseButtonText = closeText,
        DefaultButton = ContentDialogButton.Close,
        XamlRoot = XamlRoot
    };
}

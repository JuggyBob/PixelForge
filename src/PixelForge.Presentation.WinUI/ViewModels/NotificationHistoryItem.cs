using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media;
using PixelForge.Presentation.Localization;
using PixelForge.Presentation.Services;

namespace PixelForge.Presentation.ViewModels;

// PRE-05/06: the underlying AppNotification is retained and every display
// string is (re)derived from its source/factories exactly once in
// RefreshLocalization. The XAML binds these properties directly with no
// Localize converter, so nothing is translated twice and a language switch
// rebuild/refresh re-localizes from source.
public sealed partial class NotificationHistoryItem : ObservableObject
{
    private readonly AppNotification _notification;
    private readonly bool _hasAction;

    public NotificationHistoryItem(AppNotification notification, Brush accentBrush)
    {
        _notification = notification;
        NotificationId = notification.Id;
        AccentBrush = accentBrush;
        Glyph = notification.Severity switch
        {
            NotificationSeverity.Success => "\uE73E",
            NotificationSeverity.Warning => "\uE7BA",
            NotificationSeverity.Error => "\uE783",
            _ => "\uE946"
        };
        ActionId = notification.ActionId;
        // Runtime-update actions are toast-only: installing from history
        // could duplicate the install, so runtime items expose no action.
        var isRuntimeUpdate = notification.ActionId is not null &&
            (string.Equals(notification.ActionId, "sd-runtime-update", StringComparison.Ordinal) ||
             notification.ActionId.StartsWith("sd-runtime-update:", StringComparison.Ordinal));
        _hasAction = !isRuntimeUpdate && notification.Action is not null &&
            !string.IsNullOrWhiteSpace(notification.ActionLabelSource);
        if (_hasAction)
        {
            var action = notification.Action!;
            ActionCommand = new RelayCommand(() =>
            {
                try { action(); }
                catch { /* History actions must never crash the shell. */ }
            });
        }
        RefreshLocalization();
    }

    public void RefreshLocalization()
    {
        // Title/Message invoke the notification's deferred factory (or a
        // single T of its source) - localized exactly once, here.
        Title = _notification.Title;
        Message = _notification.Message;
        SeverityText = LocalizationService.T(_notification.Severity.ToString());
        TimeText = FormatRelative(_notification.CreatedAt);
        // AccessibleName is composed from already-localized parts; F
        // localizes only its template, so this stays single-localization.
        AccessibleName = LocalizationService.F("{0}: {1}. {2}. {3}",
            SeverityText, Title, Message, TimeText);
        ActionLabel = _hasAction
            ? LocalizationService.T(_notification.ActionLabelSource)
            : null;
        OnPropertyChanged("");
    }

    public Guid NotificationId { get; }
    public string Glyph { get; }
    public Brush AccentBrush { get; }
    public string? ActionId { get; }
    public ICommand? ActionCommand { get; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _severityText = "";
    [ObservableProperty] private string _timeText = "";
    [ObservableProperty] private string _accessibleName = "";
    [ObservableProperty] private string? _actionLabel;

    private static string FormatRelative(DateTimeOffset time)
    {
        var delta = DateTimeOffset.Now - time;
        if (delta.TotalSeconds < 45) return LocalizationService.T("just now");
        if (delta.TotalMinutes < 60) return LocalizationService.P("Relative.MinutesAgo", Math.Max(1, (int)delta.TotalMinutes));
        if (delta.TotalHours < 24) return LocalizationService.P("Relative.HoursAgo", Math.Max(1, (int)delta.TotalHours));
        if (delta.TotalDays < 7) return LocalizationService.P("Relative.DaysAgo", Math.Max(1, (int)delta.TotalDays));
        return LocalizationService.FormatDateTime(time, "g");
    }
}

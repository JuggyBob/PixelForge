using System.Diagnostics;
using Microsoft.UI.Dispatching;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.Services;

public enum NotificationSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record AppNotification(Guid Id, string TitleSource, string MessageSource,
    NotificationSeverity Severity, DateTimeOffset CreatedAt, bool AutoDismiss = true)
{
    // Deferred, localized-once producers (PRE-05): when set, the getter
    // invokes the factory exactly once per access instead of running the
    // returned (already localized) text through T() again. The factory
    // captures primitives at raise time and applies F()/P() with the
    // language current at access time, so a language switch re-localizes
    // cleanly when the shell re-reads Title/Message.
    public Func<string>? TitleFactory { get; init; }
    public Func<string>? MessageFactory { get; init; }
    public string Title => TitleFactory?.Invoke() ?? LocalizationService.T(TitleSource);
    public string Message => MessageFactory?.Invoke() ?? LocalizationService.T(MessageSource);
    public string? ActionLabelSource { get; init; }
    public Action? Action { get; init; }
    public string? ActionId { get; init; }
}

public interface INotificationService
{
    event EventHandler<AppNotification>? NotificationRaised;
    void Notify(string title, string message, NotificationSeverity severity = NotificationSeverity.Info,
        bool autoDismiss = true, string? actionLabel = null, Action? action = null, string? actionId = null,
        Func<string>? titleFactory = null, Func<string>? messageFactory = null);
}

public sealed class NotificationService : INotificationService
{
    private DispatcherQueue? _dispatcher;
    private readonly object _dispatcherGate = new();
    private readonly IAppLogger _logger;

    public NotificationService(IAppLogger logger)
    {
        _logger = logger;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    public event EventHandler<AppNotification>? NotificationRaised;

    // PRE-10: the dispatcher is resolved lazily, never assumed from the
    // constructing thread. Falls back to the main window's queue so a
    // service first touched off the UI thread still works.
    private DispatcherQueue? ResolveDispatcher()
    {
        if (_dispatcher is not null) return _dispatcher;
        lock (_dispatcherGate)
        {
            _dispatcher ??= DispatcherQueue.GetForCurrentThread()
                            ?? App.MainWindow?.DispatcherQueue;
            return _dispatcher;
        }
    }

    public void Notify(string title, string message, NotificationSeverity severity = NotificationSeverity.Info,
        bool autoDismiss = true, string? actionLabel = null, Action? action = null, string? actionId = null,
        Func<string>? titleFactory = null, Func<string>? messageFactory = null)
    {
        var notification = new AppNotification(Guid.NewGuid(), title, message, severity, DateTimeOffset.Now, autoDismiss)
        {
            ActionLabelSource = actionLabel,
            Action = action,
            ActionId = actionId,
            TitleFactory = titleFactory,
            MessageFactory = messageFactory
        };
        var dispatcher = ResolveDispatcher();
        if (dispatcher is null)
        {
            _logger.LogWarning("Notification dropped: no UI dispatcher is available yet ({Title})", title);
            Debug.WriteLine($"Notification dropped (no dispatcher): {title}");
            return;
        }
        if (dispatcher.HasThreadAccess)
            Raise(notification);
        else if (!dispatcher.TryEnqueue(() => Raise(notification)))
            _logger.LogWarning("Notification could not be queued for the UI thread ({Title})", title);
    }

    private void Raise(AppNotification notification)
    {
        try
        {
            NotificationRaised?.Invoke(this, notification);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Notification handler failed: {Message}", ex.Message);
        }
    }
}

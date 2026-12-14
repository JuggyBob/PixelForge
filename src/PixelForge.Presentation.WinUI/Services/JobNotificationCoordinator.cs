using System.Collections.Concurrent;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.Services;

public sealed class JobNotificationCoordinator
{
    private readonly IJobService _jobs;
    private readonly ISettingsService _settings;
    private readonly INotificationService _notifications;
    private readonly IAppLogger _logger;
    private readonly ConcurrentDictionary<Guid, JobState> _lastStates = new();
    private readonly object _startLock = new();
    private bool _started;

    public JobNotificationCoordinator(IJobService jobs, ISettingsService settings,
        INotificationService notifications, IAppLogger logger)
    {
        _jobs = jobs;
        _settings = settings;
        _notifications = notifications;
        _logger = logger;
    }

    public void Start()
    {
        lock (_startLock)
        {
            if (_started) return;
            _started = true;
            _jobs.JobChanged += OnJobChanged;
        }
    }

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        try
        {
            if (!_settings.Settings.General.ShowNotifications) return;
            var job = e.Job;
            if (e.Kind == JobChangeKind.Removed)
            {
                _lastStates.TryRemove(job.Id, out _);
                return;
            }

            // PRE-33: atomic claim - exactly one racing terminal event wins
            // the transition to the new state and is allowed to notify.
            if (!TryClaimState(job.Id, job.State, out var previous)) return;
            if (!job.IsTerminal || previous == job.State) return;
            // PRE-05: capture primitives now; localization (F/P/batch
            // summary) runs inside the notification factories, once per
            // Title/Message access, never pre-baked into the source string.
            var jobTitle = job.Title;
            var completedItems = job.CompletedItems;
            var failedItems = job.FailedItems;
            var batchSummary = job.BatchSummary;
            var jobError = job.Error;

            switch (job.State)
            {
                case JobState.Completed when failedItems > 0:
                    _notifications.Notify("Batch finished with errors", "",
                        NotificationSeverity.Warning,
                        messageFactory: () => LocalizationService.F("{0} · {1}", jobTitle,
                            LocalizationService.LocalizeBatchSummary(batchSummary) is { Length: > 0 } summary
                                ? summary
                                : LocalizationService.P("Count.Failed", failedItems)));
                    break;
                case JobState.Completed:
                    _notifications.Notify("Processing complete", "",
                        NotificationSeverity.Success,
                        messageFactory: () => LocalizationService.F("{0} · {1}", jobTitle,
                            LocalizationService.F("{0} verified.", LocalizationService.P("Count.Item", completedItems))));
                    break;
                case JobState.Failed:
                    _notifications.Notify("Processing failed", "", NotificationSeverity.Error,
                        autoDismiss: false,
                        messageFactory: () => LocalizationService.F("{0} · {1}", jobTitle,
                            jobError ?? LocalizationService.T("Open the queue for details.")));
                    break;
                case JobState.Cancelled:
                    _notifications.Notify("Job cancelled", jobTitle, NotificationSeverity.Warning);
                    break;
                case JobState.Interrupted:
                    _notifications.Notify("Job interrupted", "",
                        NotificationSeverity.Warning,
                        messageFactory: () => LocalizationService.F("{0} — retry it from the queue.", jobTitle));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Job notification failed: {Message}", ex.Message);
        }
    }

    // Returns true when this caller atomically moved the stored state to
    // <paramref name="next"/>; only that caller may notify for the change.
    private bool TryClaimState(Guid id, JobState next, out JobState previous)
    {
        while (true)
        {
            if (!_lastStates.TryGetValue(id, out previous))
            {
                if (_lastStates.TryAdd(id, JobState.Pending))
                    previous = JobState.Pending;
                else
                    continue;
            }

            if (previous == next) return false;
            if (_lastStates.TryUpdate(id, next, previous)) return true;
            // Lost the race: re-read and retry against the winner's state.
        }
    }
}

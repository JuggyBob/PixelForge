using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PixelForge.Domain;
using PixelForge.Domain.Models;
using PixelForge.Presentation.Localization;

namespace PixelForge.Presentation.ViewModels;

public sealed partial class ActiveJobNotificationItem : ObservableObject
{
    private readonly Func<Guid, Task> _cancelJob;
    private bool _cancelRequested;

    // PRE-05/06: English sources are stored on every Update and localized
    // exactly once in RefreshLocalization. The XAML binds the localized
    // properties directly (no Localize converter), and a language switch
    // re-runs RefreshLocalization from these sources - including forcing
    // OnPropertyChanged("") so unchanged-source bindings re-evaluate.
    private string _titleSource = "";
    private string _stateSource = "";
    private string _progressTextSource = "";
    private string _detailSource = "";
    private bool _detailIsBatchSummary;

    public ActiveJobNotificationItem(ProcessingJob job, Func<Guid, Task> cancelJob)
    {
        JobId = job.Id;
        _cancelJob = cancelJob;
        Update(job);
    }

    public Guid JobId { get; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _glyph = "\uE8AB";
    [ObservableProperty] private bool _canCancel;

    public void Update(ProcessingJob job)
    {
        _titleSource = job.Title;
        _stateSource = job.State switch
        {
            JobState.Pending => "Queued",
            JobState.Preparing => "Preparing",
            JobState.Running => "Running",
            _ => job.StateText
        };
        _progressTextSource = job.ProgressText;
        // BatchSummary itself is the English source ("2 completed · 1
        // failed"); it is localized once, in RefreshLocalization.
        if (!string.IsNullOrWhiteSpace(job.BatchSummary))
        {
            _detailSource = job.BatchSummary;
            _detailIsBatchSummary = true;
        }
        else
        {
            _detailSource = job.Error ?? job.OperationText;
            _detailIsBatchSummary = false;
        }
        Progress = job.Progress * 100;
        CanCancel = !_cancelRequested && job.State is JobState.Pending or JobState.Preparing or JobState.Running;
        if (job.IsTerminal) _cancelRequested = false;
        Glyph = job.Operation switch
        {
            OperationKind.ImageConvert => "\uE91B",
            OperationKind.AudioConvert => "\uE8D6",
            OperationKind.VideoConvert => "\uE714",
            OperationKind.UpscaleAi or OperationKind.UpscaleTraditional => "\uE71E",
            OperationKind.VideoUpscale => "\uE8B2",
            OperationKind.OcrDocument => "\uE8A5",
            _ => "\uE8AB"
        };
        RefreshLocalization();
    }

    public void RefreshLocalization()
    {
        Title = LocalizationService.T(_titleSource);
        StateText = LocalizationService.T(_stateSource);
        ProgressText = LocalizationService.T(_progressTextSource);
        Detail = _detailIsBatchSummary
            ? LocalizationService.LocalizeBatchSummary(_detailSource)
            : LocalizationService.T(_detailSource);
        OnPropertyChanged("");
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (!CanCancel || _cancelRequested) return;
        _cancelRequested = true;
        CanCancel = false;
        try
        {
            await _cancelJob(JobId);
        }
        catch
        {
            _cancelRequested = false;
            CanCancel = true;
        }
    }
}

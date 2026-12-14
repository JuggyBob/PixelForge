using PixelForge.Domain.Models;

namespace PixelForge.Domain.Interfaces;

public sealed class JobValidationException : Exception
{
    public ValidationResult Validation { get; }
    public JobValidationException(ValidationResult validation)
        : base(validation.Summary)
    {
        Validation = validation;
    }
}

public sealed class JobChangedEventArgs : EventArgs
{
    /// <summary>DOM-02: live job object (or a snapshot, if the publisher so chooses) — consumers must not assume isolation; see IJobService liveness contract. Snapshot under lock(job) before retaining.</summary>
    public required ProcessingJob Job { get; init; }
    public JobChangeKind Kind { get; init; }
}

/// <summary>Persisted by NAME in JSON: member names and ordinals are a persistence contract — never rename/reorder/insert; append only and extend the DomainCoreCompatibilityTests snapshot.</summary>
public enum JobChangeKind
{
    Added = 0,
    Updated = 1,
    Removed = 2,
    Cleared = 3
}

public interface IJobService
{
    /// <summary>
    /// DOM-02 liveness contract: LIVE job objects owned by the service, not
    /// snapshots. Workers mutate job/item fields (including Items) under
    /// lock(job); readers must either hold lock(job) while enumerating or
    /// copy via ProcessingJob.Snapshot()/JobItem.Snapshot() under that lock.
    /// Enumerating Items unlocked races worker mutation.
    /// </summary>
    IReadOnlyList<ProcessingJob> Jobs { get; }
    bool IsStarted { get; }
    event EventHandler<JobChangedEventArgs>? JobChanged;
    event EventHandler? QueueChanged;

    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task<ValidationResult> ValidateAsync(JobRequest request, CancellationToken cancellationToken = default);
    Task<ProcessingJob> EnqueueAsync(JobRequest request, CancellationToken cancellationToken = default);
    /// <summary>DOM-02: returns the LIVE job (see <see cref="Jobs"/> liveness contract); snapshot via ProcessingJob.Snapshot() under lock(job) before cross-thread use.</summary>
    ProcessingJob? GetJob(Guid jobId);
    Task CancelAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task CancelItemAsync(Guid jobId, Guid itemId, CancellationToken cancellationToken = default);
    Task RetryAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task RemovePendingAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task RemoveItemAsync(Guid jobId, Guid itemId, CancellationToken cancellationToken = default);
    Task ClearCompletedAsync(CancellationToken cancellationToken = default);
    Task ClearFailedAsync(CancellationToken cancellationToken = default);
    Task ClearTerminalAsync(CancellationToken cancellationToken = default);
    Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken = default);
    Task RequestOpenOutputAsync(Guid jobId, CancellationToken cancellationToken = default);
}

public interface IModelManager
{
    string ModelDirectory { get; }
    IReadOnlyList<ModelDescriptor> AvailableModels { get; }
    IReadOnlyList<InstalledModel> InstalledModels { get; }
    event EventHandler? ModelsChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task RefreshAsync(CancellationToken cancellationToken = default);
    InstalledModel? GetInstalled(string modelId);
    ModelDescriptor? GetDescriptor(string modelId);
    Task<ModelDownloadResult> DownloadAsync(string modelId, IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task<ModelDownloadResult> InstallFromFileAsync(string filePath, string? modelId = null,
        CancellationToken cancellationToken = default);
    Task DiscardPartialAsync(string modelId, CancellationToken cancellationToken = default);
    bool HasPartialDownload(string modelId);
    Task<bool> RemoveAsync(string modelId, CancellationToken cancellationToken = default);
    Task<InstalledModel?> ValidateAsync(string modelId, CancellationToken cancellationToken = default);
    Task<string?> ResolveModelPathAsync(string modelId, CancellationToken cancellationToken = default);
    Task SetModelDirectoryAsync(string directory, CancellationToken cancellationToken = default);
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default);
    Task<ProcessResult> RunStreamingAsync(ProcessRequest request,
        Action<string>? onStdOut, Action<string>? onStdErr, CancellationToken cancellationToken = default);
    bool IsProcessRunning(int processId);
    void KillProcessTree(int processId);
}

public sealed record ProcessRequest
{
    public required string FileName { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
    public TimeSpan? Timeout { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    public int MaxCapturedLines { get; init; } = 400;
    public bool CaptureOutput { get; init; } = true;
    public string? StandardInput { get; init; }
}

public sealed record ProcessResult
{
    public required int ExitCode { get; init; }
    public string StandardOutput { get; init; } = "";
    public string StandardError { get; init; } = "";
    public required TimeSpan Duration { get; init; }
    public bool WasCancelled { get; init; }
    public bool TimedOut { get; init; }
    public int ProcessId { get; init; }
    public IReadOnlyList<string> StandardOutputLines { get; init; } = [];
    public IReadOnlyList<string> StandardErrorLines { get; init; } = [];
    public bool Succeeded => ExitCode == 0 && !WasCancelled && !TimedOut;
}

public interface IThumbnailService
{
    Task<string?> GetThumbnailPathAsync(string mediaPath, MediaCategory category, int maxSize = 160,
        CancellationToken cancellationToken = default);
    Task ClearCacheAsync(CancellationToken cancellationToken = default);
}

public interface IDiagnosticsService
{
    Task<SystemDiagnostics> BuildAsync(CancellationToken cancellationToken = default);
    Task<string> BuildReportAsync(CancellationToken cancellationToken = default);
    Task<string> BuildReportAsync(SystemDiagnostics diagnostics, CancellationToken cancellationToken = default);
}

public interface IOcrModelManager
{
    string ModelDirectory { get; }
    IReadOnlyList<OcrModelDescriptor> AvailableModels { get; }
    IReadOnlyList<InstalledOcrModel> InstalledModels { get; }
    event EventHandler? ModelsChanged;
    Task InitializeAsync(CancellationToken cancellationToken = default);
    InstalledOcrModel? GetInstalled(string modelId);
    Task<OcrModelDownloadResult> DownloadAsync(string modelId,
        IProgress<OcrModelDownloadProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<InstalledOcrModel?> ValidateAsync(string modelId, CancellationToken cancellationToken = default);
    Task<bool> RemoveAsync(string modelId, CancellationToken cancellationToken = default);
    Task DiscardPartialAsync(string modelId, CancellationToken cancellationToken = default);
    bool HasPartialDownload(string modelId);
    Task<InstalledOcrModel?> ResolveAsync(string modelId, CancellationToken cancellationToken = default);
}

public interface IOcrReviewService
{
    Task<OcrReviewResult> RecognizeAsync(OcrSettings settings,
        IProgress<ProcessingProgress>? progress = null, CancellationToken cancellationToken = default);
}

public sealed record OcrReviewResult
{
    public bool Success { get; init; }
    public string Markdown { get; init; } = "";
    public string Provider { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string RuntimeVersion { get; init; } = "";
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? Error { get; init; }
    public string? ErrorDetails { get; init; }
}


public interface IAppLogger
{
    void Initialize(string logDirectory, string minimumLevel);
    void LogInformation(string message, params object?[] args);
    void LogWarning(string message, params object?[] args);
    void LogError(Exception? exception, string message, params object?[] args);
    void Shutdown();
    string LogDirectory { get; }
}

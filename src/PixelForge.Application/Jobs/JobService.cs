using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PixelForge.Application.Pipelines;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Jobs;

public sealed class JobService : IJobService
{
    private readonly IReadOnlyList<IProcessingEngine> _engines;
    private readonly IJobRepository _jobRepository;
    private readonly IHistoryRepository _historyRepository;
    private readonly IOperationSettingsSerializer _settingsSerializer;
    private readonly ICapabilityRegistry _registry;
    private readonly IModelManager _models;
    private readonly IMediaInspector _inspector;
    private readonly IOutputPathService _outputPaths;
    private readonly IFileNameService _fileNames;
    private readonly ISettingsService _settings;
    private readonly IAppPaths _paths;
    private readonly JobValidator _validator;
    private readonly ILogger<JobService> _logger;

    private readonly object _jobsLock = new();
    private readonly List<ProcessingJob> _jobs = [];
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _jobCancellation = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _itemCancellation = new();
    private readonly ConcurrentDictionary<Guid, Task> _activeTasks = new();
    private readonly object _slotLock = new();
    private CancellationTokenSource _shutdown = new();
    // Serializes this service's repository writes; paired with the
    // per-item sequence in _persistedSequenceByItem so a delayed progress
    // persist can never overwrite a newer terminal write (see
    // PersistItemAsync). Guarded by _persistGate itself.
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private long _persistSequence;
    private readonly Dictionary<Guid, long> _persistedSequenceByItem = [];
    // Guards _persistedSequenceByItem outside _persistGate (eviction).
    private readonly object _persistSequenceLock = new();
    // APP-JOB-23/X-15: progress persists, history writes and history trims
    // are tracked here and awaited (bounded) in StopAsync instead of being
    // lost fire-and-forget on a prompt exit.
    private readonly ConcurrentDictionary<Guid, Task> _trackedBackgroundTasks = new();
    // INFRA-08: data-directory single-instance lock stream (FileShare.None
    // lock file). Held from StartCoreAsync until StopAsync; recovery is
    // skipped (loudly) when another instance holds it.
    private FileStream? _instanceLockStream;
    // APP-JOB-23: in-session retention cap; oldest terminal jobs are
    // evicted beyond this many retained jobs.
    private const int MaxRetainedJobs = 1000;
    private const int MaxPersistedSequenceEntries = 50_000;
    private Task? _dispatcherTask;
    private int _runningCount;
    // Guarded by _slotLock. VideoUpscale jobs are capped at one concurrent
    // job (see WaitForSlotAsync) regardless of MaxConcurrentJobs.
    private int _runningVideoCount;
    // Guarded by _slotLock. Image generation jobs are capped at one
    // concurrent job (see WaitForSlotAsync) regardless of MaxConcurrentJobs,
    // mirroring the video cap: a generation job holds the loaded model and
    // large intermediate buffers in memory.
    private int _runningGenerationCount;
    private bool _started;
    private int _starting;
    private int _slotEpoch;
    private volatile bool _shuttingDown;

    public JobService(IEnumerable<IProcessingEngine> engines, IJobRepository jobRepository,
        IHistoryRepository historyRepository, IOperationSettingsSerializer settingsSerializer,
        ICapabilityRegistry registry, IModelManager models, IMediaInspector inspector,
        IOutputPathService outputPaths, IFileNameService fileNames, ISettingsService settings,
        IAppPaths paths, JobValidator validator, ILogger<JobService> logger)
    {
        _engines = engines.ToList();
        _jobRepository = jobRepository;
        _historyRepository = historyRepository;
        _settingsSerializer = settingsSerializer;
        _registry = registry;
        _models = models;
        _inspector = inspector;
        _outputPaths = outputPaths;
        _fileNames = fileNames;
        _settings = settings;
        _paths = paths;
        _validator = validator;
        _logger = logger;
    }

    public IReadOnlyList<ProcessingJob> Jobs
    {
        get
        {
            lock (_jobsLock) return _jobs.ToList();
        }
    }

    public bool IsStarted => _started;

    // APP-JOB-10 (startup orphan sweep): wired by PipelineRunService's
    // constructor instead of a JobService constructor parameter, because
    // PipelineRunService itself requires IJobService -- a constructor
    // dependency back would be a DI cycle. Null until/unless a
    // PipelineRunService has been constructed over this service; the
    // sweep in StartCoreAsync is then skipped and PipelineRunService's
    // own constructor/explicit sweep covers its lifetime.
    public PipelineRunService? PipelineRunSweepTarget { get; set; }

    public event EventHandler<JobChangedEventArgs>? JobChanged;
    public event EventHandler? QueueChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // APP-JOB-04: serialize concurrent starts; _started is only set at
        // the end of a successful start, so overlapping calls could
        // otherwise initialize twice and launch two dispatchers.
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0) return;
        try
        {
            await StartCoreAsync(cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _starting, 0);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken = default)
    {
        if (_started) return;
        // A previous StopAsync cancelled _shutdown; without recreating it
        // the dispatcher would exit immediately on the cancelled token and
        // no jobs would ever run. The old source is disposed safely: any
        // linked sources from the previous run were already cancelled by
        // StopAsync, and new jobs link to the fresh source below.
        if (_shutdown.IsCancellationRequested)
        {
            var previous = _shutdown;
            _shutdown = new CancellationTokenSource();
            try { previous.Dispose(); } catch { }
        }

        _shuttingDown = false;
        _activeTasks.Clear();
        lock (_slotLock)
        {
            // APP-JOB-04: a previous incarnation may have left slot counters
            // consumed by tasks abandoned at StopAsync timeout. Reset them
            // and bump the epoch so those tasks' completion continuations
            // cannot decrement this incarnation's counts.
            _slotEpoch++;
            _runningCount = 0;
            _runningVideoCount = 0;
            _runningGenerationCount = 0;
        }
        var startupWatch = Stopwatch.StartNew();
        _paths.EnsureCreated();
        await _jobRepository.InitializeAsync(cancellationToken);
        await _historyRepository.InitializeAsync(cancellationToken);
        _logger.LogInformation("Startup: database ready at {Elapsed:0.0} ms", startupWatch.Elapsed.TotalMilliseconds);
        await _registry.InitializeAsync(cancellationToken);
        _logger.LogInformation("Startup: capability registry ready at {Elapsed:0.0} ms", startupWatch.Elapsed.TotalMilliseconds);
        await _models.InitializeAsync(cancellationToken);
        _logger.LogInformation("Startup: model index ready at {Elapsed:0.0} ms", startupWatch.Elapsed.TotalMilliseconds);

        // INFRA-08: single-instance lock for the data directory, taken
        // BEFORE recovery (this StartAsynclevel also covers the CLI host,
        // which starts jobs through here). Without the lock, recovery would
        // flip a live second instance's Pending/Running jobs to
        // Interrupted, so it is skipped - fail-open with a loud log: the
        // second instance starts, but never touches the live one's rows.
        if (TryAcquireInstanceLock())
        {
            var recovered = await _jobRepository.RecoverInterruptedAsync(cancellationToken);
            if (recovered > 0) _logger.LogWarning("Recovered {Count} interrupted jobs", recovered);
        }
        else
        {
            _logger.LogError(
                "Another PixelForge instance appears to be using data directory {DataDirectory}; skipping interrupted-job recovery so its live jobs are not flipped to Interrupted",
                _paths.RootDirectory);
        }

        var recent = await _jobRepository.GetRecentAsync(200, cancellationToken);
        lock (_jobsLock)
        {
            _jobs.Clear();
            _jobs.AddRange(recent);
        }

        // APP-JOB-10: sweep pipeline intermediate trees orphaned by a
        // previous process (only in-process FinishAsync deletes them),
        // after job recovery. Best-effort: the sweep spares directories
        // owned by live in-memory runs and never throws; guard anyway so
        // startup can never fail here.
        try { PipelineRunSweepTarget?.SweepOrphanedRunDirectories(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Pipeline orphan sweep failed during startup"); }

        TrimHistoryInBackground();
        _dispatcherTask = Task.Run(() => DispatcherLoopAsync(_shutdown.Token), CancellationToken.None);
        _started = true;
        _logger.LogInformation("Job service started with {Count} jobs loaded", recent.Count);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_started)
        {
            ReleaseInstanceLock();
            return;
        }
        _shuttingDown = true;
        _started = false;

        var pendingIds = Jobs.Where(j => j.State is JobState.Pending or JobState.Preparing or JobState.Running)
            .Select(j => j.Id).ToList();
        foreach (var id in pendingIds)
        {
            if (_jobCancellation.TryGetValue(id, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        try { _shutdown.Cancel(); } catch { }

        foreach (var job in Jobs.Where(j => j.State is JobState.Pending))
        {
            job.State = JobState.Interrupted;
            job.CompletedAt = DateTimeOffset.Now;
            job.Error ??= "The application closed before this job started.";
            foreach (var item in job.Items.Where(i => i.State is JobItemState.Pending or JobItemState.Running))
            {
                item.State = JobItemState.Cancelled;
                item.CompletedAt = DateTimeOffset.Now;
                item.Message = "Interrupted by application shutdown";
            }

            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
        }

        try
        {
            if (_dispatcherTask is not null)
                await _dispatcherTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch
        {
            // Ignore shutdown timing issues.
        }

        try
        {
            var tasks = _activeTasks.Values.ToArray();
            if (tasks.Length > 0)
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Some jobs did not stop within the shutdown timeout");
        }

        // APP-JOB-23/X-15: await tracked progress/history writes (bounded)
        // so just-completed items are not lost on a prompt exit.
        try
        {
            var tracked = _trackedBackgroundTasks.Values.ToArray();
            if (tracked.Length > 0)
                await Task.WhenAll(tracked).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Some background persist/history tasks did not finish within the shutdown timeout");
        }

        ReleaseInstanceLock();

        foreach (var cts in _jobCancellation.Values)
        {
            try { cts.Dispose(); } catch { }
        }

        foreach (var cts in _itemCancellation.Values)
        {
            try { cts.Dispose(); } catch { }
        }

        _jobCancellation.Clear();
        _itemCancellation.Clear();
        _logger.LogInformation("Job service stopped");
    }

    public async Task<ValidationResult> ValidateAsync(JobRequest request, CancellationToken cancellationToken = default)
    {
        if (!_registry.IsInitialized) await _registry.InitializeAsync(cancellationToken);
        if (!_started) await _models.InitializeAsync(cancellationToken);
        return await _validator.ValidateAsync(request, cancellationToken);
    }

    public async Task<ProcessingJob> EnqueueAsync(JobRequest request, CancellationToken cancellationToken = default)
    {
        if (!_started)
            throw new InvalidOperationException("The processing queue has not been started.");

        var validation = await ValidateAsync(request, cancellationToken);
        if (!validation.IsValid)
            throw new JobValidationException(validation);

        var settings = request.Settings.Clone();
        settings.OutputDirectory = Path.GetFullPath(settings.OutputDirectory);
        var job = new ProcessingJob
        {
            Operation = request.Operation,
            Title = string.IsNullOrWhiteSpace(request.Title) ? BuildTitle(request) : request.Title,
            State = JobState.Pending,
            Settings = settings,
            EngineId = string.IsNullOrWhiteSpace(request.EngineId) ? GetEngineId(request.Operation) : request.EngineId,
            OutputDirectory = settings.OutputDirectory,
            SourcePath = request.SourcePath,
            PreserveRelativePaths = request.PreserveRelativePaths,
            BatchSummary = request.BatchSummary,
            PipelineId = request.PipelineId,
            PipelineName = request.PipelineName,
            PipelineStep = request.PipelineStep,
            PipelineStepCount = request.PipelineStepCount
        };

        var sort = 0;
        if (request.Operation == OperationKind.OcrDocument)
        {
            var input = request.Inputs[0];
            var file = new FileInfo(input.Path);
            job.Items.Add(new JobItem
            {
                JobId = job.Id,
                InputPath = Path.GetFullPath(input.Path),
                FileName = request.Settings is OcrSettings ocr ? ocr.DocumentName : Path.GetFileName(input.Path),
                RelativeDirectory = input.RelativeDirectory,
                PreferredOutputName = input.PreferredOutputName,
                InputBytes = file.Exists ? file.Length : 0,
                InputInfo = input.Info,
                IsBatchChild = false,
                SortOrder = 0
            });
        }
        else
        {
            foreach (var input in request.Inputs)
            {
                var isDirectoryInput = Directory.Exists(input.Path);
                var file = isDirectoryInput ? null : new FileInfo(input.Path);
                job.Items.Add(new JobItem
                {
                    JobId = job.Id,
                    InputPath = Path.GetFullPath(input.Path),
                    FileName = Path.GetFileName(input.Path),
                    RelativeDirectory = input.RelativeDirectory,
                    PreferredOutputName = input.PreferredOutputName,
                    InputBytes = file is { Exists: true } ? file.Length : 0,
                    InputInfo = input.Info,
                    IsBatchChild = request.Inputs.Count > 1,
                    SortOrder = sort++
                });
            }
        }

        lock (_jobsLock) _jobs.Add(job);
        TrimTerminalJobs();
        await TrySaveJobAsync(job);
        RaiseJobChanged(job, JobChangeKind.Added);
        RaiseQueueChanged();

        _queue.Writer.TryWrite(job.Id);
        _logger.LogInformation("Enqueued job {JobId} ({Operation}) with {Items} item(s)", job.Id, job.Operation, job.Items.Count);
        // APP-JOB-07: deliberately return the LIVE job here, unlike
        // JobChanged payloads (snapshots). Established callers poll the
        // returned instance for State/IsTerminal/Items (existing tests
        // do), and GetJob/Jobs have the same live semantics JobService
        // itself relies on internally; returning a snapshot would freeze
        // those observers at Pending. SnapshotJob is for event/persist
        // copies only.
        return job;
    }

    public ProcessingJob? GetJob(Guid jobId)
    {
        lock (_jobsLock) return _jobs.FirstOrDefault(j => j.Id == jobId);
    }

    public async Task CancelAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = GetJob(jobId);
        if (job is null || job.IsTerminal) return;

        if (_jobCancellation.TryGetValue(jobId, out var cts))
        {
            foreach (var item in job.Items.Where(i => i.State is JobItemState.Pending or JobItemState.Running))
            {
                item.Message = "Cancelling…";
            }

            RaiseJobChanged(job, JobChangeKind.Updated);
            RaiseQueueChanged();
            try { cts.Cancel(); } catch { }
            _logger.LogInformation("Cancellation requested for job {JobId}", jobId);
            return;
        }

        // The job has not started yet.
        job.State = JobState.Cancelled;
        job.CompletedAt = DateTimeOffset.Now;
        job.Error = "Cancelled before processing started.";
        foreach (var item in job.Items.Where(i => i.State == JobItemState.Pending))
        {
            item.State = JobItemState.Cancelled;
            item.CompletedAt = DateTimeOffset.Now;
            item.Message = "Cancelled before processing started";
        }

        await TrySaveJobAsync(job);
        RaiseJobChanged(job, JobChangeKind.Updated);
        RaiseQueueChanged();
    }

    public async Task CancelItemAsync(Guid jobId, Guid itemId, CancellationToken cancellationToken = default)
    {
        var job = GetJob(jobId);
        if (job is null) return;
        JobItem? item;
        lock (job) item = job.Items.FirstOrDefault(i => i.Id == itemId);
        if (item is null) return;

        if (item.State == JobItemState.Running)
        {
            if (_itemCancellation.TryGetValue(itemId, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
            return;
        }

        if (item.State != JobItemState.Pending) return;
        item.State = JobItemState.Cancelled;
        item.Progress = 1;
        item.CompletedAt = DateTimeOffset.Now;
        item.Message = "Cancelled by the user";
        if (job.State == JobState.Pending &&
            !job.Items.Any(i => i.State is JobItemState.Pending or JobItemState.Running))
        {
            job.State = JobState.Cancelled;
            job.CompletedAt = DateTimeOffset.Now;
            job.Error = "All items were cancelled.";
        }

        await TrySaveJobAsync(job);
        RaiseJobChanged(job, JobChangeKind.Updated);
        RaiseQueueChanged();
    }

    public async Task RemoveItemAsync(Guid jobId, Guid itemId, CancellationToken cancellationToken = default)
    {
        var job = GetJob(jobId);
        if (job is null) return;
        JobItem? item;
        lock (job) item = job.Items.FirstOrDefault(i => i.Id == itemId);
        if (item is null) return;

        if (job.State == JobState.Pending)
        {
            bool removeJob;
            lock (job)
            {
                job.Items.Remove(item);
                removeJob = job.Items.Count == 0;
            }

            if (removeJob)
            {
                await RemovePendingAsync(jobId, cancellationToken);
                return;
            }

            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
            RaiseQueueChanged();
            return;
        }

        if (item.State is JobItemState.Pending or JobItemState.Running)
        {
            // Once a batch is running, keep the child in the list but cancel it
            // safely. Siblings continue to process.
            await CancelItemAsync(jobId, itemId, cancellationToken);
            return;
        }

        if (!job.IsTerminal) return;
        lock (job) job.Items.Remove(item);
        await TrySaveJobAsync(job);
        RaiseJobChanged(job, JobChangeKind.Updated);
        RaiseQueueChanged();
    }

    public async Task RetryAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = GetJob(jobId);
        if (job is null || !job.CanRetry) return;

        var retryable = job.Items.Where(i => i.State is JobItemState.Failed or JobItemState.Cancelled).ToList();
        if (retryable.Count == 0)
        {
            job.Error = "There are no failed items to retry.";
            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
            return;
        }

        foreach (var item in retryable)
        {
            item.State = JobItemState.Pending;
            item.Progress = 0;
            item.Error = null;
            item.ErrorDetails = null;
            item.SkipReason = null;
            item.Message = null;
            item.StartedAt = null;
            item.CompletedAt = null;
            item.Duration = null;
            item.OutputPath = null;
            item.OutputBytes = null;
            item.OutputInfo = null;
            item.VerificationSummary = null;
            item.Warnings = [];
        }

        job.State = JobState.Pending;
        job.StartedAt = null;
        job.CompletedAt = null;
        job.Error = null;
        job.ErrorDetails = null;
        job.BatchSummary = null;

        await TrySaveJobAsync(job);
        RaiseJobChanged(job, JobChangeKind.Updated);
        if (job.State == JobState.Pending) _queue.Writer.TryWrite(job.Id);
        RaiseQueueChanged();
    }

    public async Task RemovePendingAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        ProcessingJob? job;
        lock (_jobsLock) job = _jobs.FirstOrDefault(j => j.Id == jobId);
        if (job is null || job.State != JobState.Pending) return;

        job.State = JobState.Cancelled;
        job.CompletedAt = DateTimeOffset.Now;
        // APP-JOB-09: serialize deletes with saves through the persist gate
        // so an in-flight save cannot resurrect the deleted row afterwards.
        await _persistGate.WaitAsync(cancellationToken);
        try { await _jobRepository.DeleteAsync(job.Id, cancellationToken); }
        finally { _persistGate.Release(); }
        lock (_jobsLock) _jobs.Remove(job);
        RemovePersistedSequences(job);
        RaiseJobChanged(job, JobChangeKind.Removed);
        RaiseQueueChanged();
    }

    public async Task ClearCompletedAsync(CancellationToken cancellationToken = default) =>
        await ClearStatesAsync([JobState.Completed], cancellationToken);

    public async Task ClearFailedAsync(CancellationToken cancellationToken = default) =>
        await ClearStatesAsync([JobState.Failed], cancellationToken);

    public async Task ClearTerminalAsync(CancellationToken cancellationToken = default) =>
        await ClearStatesAsync([JobState.Completed, JobState.Failed, JobState.Cancelled, JobState.Interrupted], cancellationToken);

    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        // INFRA-08: recovery outside the instance lock (direct callers) is
        // refused for the same reason StartCoreAsync qualifies it.
        if (_instanceLockStream is null)
        {
            _logger.LogError("Refusing interrupted-job recovery: this instance does not hold the data-directory lock (another instance may be live on {DataDirectory})", _paths.RootDirectory);
            return 0;
        }

        return await _jobRepository.RecoverInterruptedAsync(cancellationToken);
    }

    // INFRA-08: exclusive lock-file lease on the data directory. Returns
    // false (fail-open, loud) when another process/instance holds it.
    private bool TryAcquireInstanceLock()
    {
        if (_instanceLockStream is not null) return true;
        var lockPath = Path.Combine(_paths.RootDirectory, ".pixelforge-instance.lock");
        try
        {
            Directory.CreateDirectory(_paths.RootDirectory);
            _instanceLockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not acquire the data-directory instance lock at {LockPath}; another instance may be running", lockPath);
            return false;
        }
    }

    private void ReleaseInstanceLock()
    {
        try { _instanceLockStream?.Dispose(); } catch { }
        _instanceLockStream = null;
    }

    // APP-JOB-23/X-15: track a background persist/history task so StopAsync
    // can await it (bounded); faults are observed and logged here.
    private void TrackBackgroundTask(Task task)
    {
        var id = Guid.NewGuid();
        _trackedBackgroundTasks[id] = task;
        _ = task.ContinueWith(completed =>
        {
            _trackedBackgroundTasks.TryRemove(id, out _);
            if (completed.IsFaulted)
                _logger.LogWarning(completed.Exception, "A background persist/history task failed");
        }, TaskScheduler.Default);
    }

    // APP-JOB-23: evict oldest terminal jobs (and their persist sequences)
    // beyond the in-session retention cap. Never evicts non-terminal jobs.
    private void TrimTerminalJobs()
    {
        List<ProcessingJob> evicted = [];
        lock (_jobsLock)
        {
            while (_jobs.Count > MaxRetainedJobs)
            {
                var oldest = _jobs.FirstOrDefault(j => j.IsTerminal);
                if (oldest is null) break;
                _jobs.Remove(oldest);
                evicted.Add(oldest);
            }
        }

        foreach (var job in evicted) RemovePersistedSequences(job);
        if (evicted.Count > 0)
            _logger.LogDebug("Evicted {Count} oldest terminal job(s) from the in-session job list", evicted.Count);
    }

    private void RemovePersistedSequences(ProcessingJob job)
    {
        lock (_persistSequenceLock)
        {
            foreach (var item in job.Items) _persistedSequenceByItem.Remove(item.Id);
        }
    }

    public Task RequestOpenOutputAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = GetJob(jobId);
        var path = job?.OutputDirectory;
        if (string.IsNullOrWhiteSpace(path)) return Task.CompletedTask;
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open output directory {Path}", path);
        }

        return Task.CompletedTask;
    }

    private async Task ClearStatesAsync(IReadOnlyCollection<JobState> states, CancellationToken cancellationToken)
    {
        // APP-JOB-09: same persist-gate serialization as RemovePendingAsync.
        await _persistGate.WaitAsync(cancellationToken);
        try { await _jobRepository.DeleteByStatesAsync(states, cancellationToken); }
        finally { _persistGate.Release(); }
        List<ProcessingJob> removed;
        lock (_jobsLock)
        {
            removed = _jobs.Where(j => states.Contains(j.State)).ToList();
            foreach (var job in removed) _jobs.Remove(job);
        }

        foreach (var job in removed)
        {
            RemovePersistedSequences(job);
            RaiseJobChanged(job, JobChangeKind.Removed);
        }
        RaiseQueueChanged();
    }

    // APP-JOB-05: supervise the dispatch loop. A faulting dispatcher
    // previously died permanently (_started stayed true while EnqueueAsync
    // kept accepting work nobody drained until restart). Restart it instead.
    private async Task DispatcherLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await DispatchLoopCoreAsync(cancellationToken);
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The job dispatcher faulted; restarting it");
                try { await Task.Delay(250, cancellationToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task DispatchLoopCoreAsync(CancellationToken cancellationToken)
    {
        // APP-JOB-03: jobs whose slot (video/generation cap or general
        // concurrency) is busy are deferred in order instead of blocking
        // the reader loop, so later quick jobs are not head-of-line stuck
        // behind a job waiting for its slot.
        var deferred = new List<Guid>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                while (_queue.Reader.TryRead(out var queuedId))
                    deferred.Add(queuedId);

                if (deferred.Count == 0)
                {
                    if (!await _queue.Reader.WaitToReadAsync(cancellationToken)) break;
                    continue;
                }

                var progressed = false;
                for (var i = 0; i < deferred.Count; i++)
                {
                    var jobId = deferred[i];
                    var job = GetJob(jobId);
                    if (job is null || job.State != JobState.Pending)
                    {
                        deferred.RemoveAt(i);
                        i--;
                        progressed = true;
                        continue;
                    }

                    if (!TryReserveSlot(job.Operation, out var epoch)) continue;
                    deferred.RemoveAt(i);
                    i--;
                    progressed = true;
                    var isVideoUpscale = job.Operation == OperationKind.VideoUpscale;
                    var isGeneration = job.Operation == OperationKind.GenerateImage;
                    var task = Task.Run(() => RunJobGuardedAsync(jobId), CancellationToken.None);
                    _activeTasks[jobId] = task;
                    _ = task.ContinueWith(t =>
                    {
                        _activeTasks.TryRemove(jobId, out _);
                        lock (_slotLock)
                        {
                            // APP-JOB-04: completions from a previous
                            // incarnation (epoch mismatch) must not adjust
                            // this incarnation's counters.
                            if (epoch == _slotEpoch)
                            {
                                _runningCount = Math.Max(0, _runningCount - 1);
                                if (isVideoUpscale) _runningVideoCount = Math.Max(0, _runningVideoCount - 1);
                                if (isGeneration) _runningGenerationCount = Math.Max(0, _runningGenerationCount - 1);
                            }
                            Monitor.PulseAll(_slotLock);
                        }
                    }, TaskScheduler.Default);
                }

                if (!progressed)
                {
                    // Everything deferred is slot-blocked: wait briefly for
                    // a completion pulse (new arrivals are drained at loop top).
                    lock (_slotLock)
                    {
                        Monitor.Wait(_slotLock, 250);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private bool TryReserveSlot(OperationKind operation, out int epoch)
    {
        lock (_slotLock)
        {
            epoch = _slotEpoch;
            var max = Math.Clamp(_settings.Settings.Processing.MaxConcurrentJobs, 1, 8);
            var isVideoUpscale = operation == OperationKind.VideoUpscale;
            var isGeneration = operation == OperationKind.GenerateImage;
            if (isVideoUpscale && _runningVideoCount >= 1) return false;
            if (isGeneration && _runningGenerationCount >= 1) return false;
            if (_runningCount >= max) return false;
            _runningCount++;
            if (isVideoUpscale) _runningVideoCount++;
            if (isGeneration) _runningGenerationCount++;
            return true;
        }
    }

    // APP-JOB-06: terminal state describes the items/outputs, not merely
    // whether a cancel raced the finish line. Failures stay Failed,
    // fully-completed work stays Completed, and unfinished items are
    // finalized as cancelled only when cancellation actually cut work short.
    private void ApplyTerminalState(ProcessingJob job, bool cancellationRequested)
    {
        void CancelUnfinished(string message)
        {
            foreach (var item in job.Items.Where(i => i.State is JobItemState.Pending or JobItemState.Running))
            {
                item.State = JobItemState.Cancelled;
                item.Progress = 1;
                item.CompletedAt ??= DateTimeOffset.Now;
                item.Message = message;
            }
        }

        var hasUnfinished = job.Items.Any(i => i.State is JobItemState.Pending or JobItemState.Running);
        if (job.FailedItems > 0)
        {
            if (cancellationRequested && hasUnfinished)
                CancelUnfinished(_shuttingDown ? "Interrupted by application shutdown" : "Cancelled by the user.");
            job.State = JobState.Failed;
            job.Error = $"{job.FailedItems} of {job.TotalItems} item(s) failed.";
            job.BatchSummary = BuildBatchSummary(job);
            return;
        }

        if (cancellationRequested && hasUnfinished)
        {
            job.State = _shuttingDown ? JobState.Interrupted : JobState.Cancelled;
            job.Error = _shuttingDown
                ? "The application closed before the job completed."
                : "Cancelled by the user.";
            CancelUnfinished(job.Error);
            return;
        }

        if (job.CompletedItems == 0 && job.SkippedItems == 0 &&
            job.CancelledItems == job.TotalItems && job.TotalItems > 0)
        {
            job.State = JobState.Cancelled;
            job.Error = "All items were cancelled.";
            job.BatchSummary = BuildBatchSummary(job);
            return;
        }

        job.State = JobState.Completed;
        job.BatchSummary = BuildBatchSummary(job);
    }

    private async Task RunJobGuardedAsync(Guid jobId)
    {
        var job = GetJob(jobId);
        if (job is null) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _jobCancellation[jobId] = cts;
        var started = Stopwatch.StartNew();
        try
        {
            // Close the race between the dispatcher's Pending check and CTS
            // registration: a CancelAsync call in that window marks the job
            // cancelled without a token to signal.
            if (cts.IsCancellationRequested || job.State != JobState.Pending)
            {
                job.State = _shuttingDown ? JobState.Interrupted : JobState.Cancelled;
                job.CompletedAt = DateTimeOffset.Now;
                if (_shuttingDown)
                    job.Error = "The application closed before the job completed.";
                else if (string.IsNullOrEmpty(job.Error))
                    job.Error = "Cancelled by the user.";
                foreach (var item in job.Items.Where(i => i.State is JobItemState.Pending or JobItemState.Running))
                {
                    item.State = JobItemState.Cancelled;
                    item.Progress = 1;
                    item.CompletedAt ??= DateTimeOffset.Now;
                    item.Message = job.Error;
                }

                await TrySaveJobAsync(job);
                RaiseJobChanged(job, JobChangeKind.Updated);
                RaiseQueueChanged();
                return;
            }

            job.State = JobState.Preparing;
            job.StartedAt = DateTimeOffset.Now;
            job.Error = null;
            job.ErrorDetails = null;
            await TrySaveJobAsync(job);
            cts.Token.ThrowIfCancellationRequested();
            RaiseJobChanged(job, JobChangeKind.Updated);
            RaiseQueueChanged();

            var engine = _engines.FirstOrDefault(e => string.Equals(e.Id, job.EngineId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Processing engine {job.EngineId} is not registered.");

            List<JobItem> items;
            lock (job)
            {
                items = job.Items.OrderBy(i => i.SortOrder)
                    .Where(i => i.State == JobItemState.Pending)
                    .ToList();
            }

            if (items.Count == 0)
            {
                job.State = JobState.Cancelled;
                job.CompletedAt = DateTimeOffset.Now;
                job.Error = "No items remained in the queue.";
                await TrySaveJobAsync(job);
                RaiseJobChanged(job, JobChangeKind.Updated);
                RaiseQueueChanged();
                return;
            }

            // AI upscaling is inference-bound. Running two items at once lets
            // one item decode/encode on the CPU while the other uses the GPU;
            // the upscaling engine still serializes access to the DirectML
            // session, so this does not create competing GPU workloads.
            var parallelism = job.Operation == OperationKind.UpscaleAi ? 2 : 1;
            if (job.Operation == OperationKind.UpscaleAi &&
                int.TryParse(Environment.GetEnvironmentVariable("PIXELFORGE_AI_ITEM_PARALLELISM"), out var requested))
                parallelism = Math.Clamp(requested, 1, 2);
            if (parallelism == 1)
            {
                foreach (var item in items)
                {
                    if (cts.IsCancellationRequested) break;
                    using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    _itemCancellation[item.Id] = itemCts;
                    try
                    {
                        await ProcessItemAsync(job, item, engine, itemCts.Token, cts.Token);
                    }
                    finally
                    {
                        _itemCancellation.TryRemove(item.Id, out _);
                    }
                }
            }
            else
            {
                using var itemGate = new SemaphoreSlim(parallelism, parallelism);
                var tasks = items.Select(async item =>
                {
                    await itemGate.WaitAsync(cts.Token);
                    using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    _itemCancellation[item.Id] = itemCts;
                    try
                    {
                        if (!cts.IsCancellationRequested && item.State == JobItemState.Pending)
                            await ProcessItemAsync(job, item, engine, itemCts.Token, cts.Token);
                    }
                    finally
                    {
                        _itemCancellation.TryRemove(item.Id, out _);
                        itemGate.Release();
                    }
                });
                await Task.WhenAll(tasks);
            }

            started.Stop();
            job.CompletedAt = DateTimeOffset.Now;
            ApplyTerminalState(job, cts.IsCancellationRequested);

            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
            RaiseQueueChanged();
            _logger.LogInformation("Job {JobId} {State} in {Duration:0.0}s: {Summary}",
                job.Id, job.State, started.Elapsed.TotalSeconds, job.BatchSummary ?? job.Error ?? "done");
        }
        catch (OperationCanceledException)
        {
            job.CompletedAt = DateTimeOffset.Now;
            // APP-JOB-06: derive terminal state from item outcomes so a
            // cancel racing the finish line cannot relabel a completed or
            // partially-failed job as simply Cancelled.
            ApplyTerminalState(job, cancellationRequested: true);

            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
            RaiseQueueChanged();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job {JobId} failed unexpectedly", jobId);
            job.State = JobState.Failed;
            job.CompletedAt = DateTimeOffset.Now;
            job.Error = "The job failed unexpectedly. See the log for technical details.";
            job.ErrorDetails = ex.ToString();
            foreach (var item in job.Items.Where(i => i.State is JobItemState.Pending or JobItemState.Running))
            {
                item.State = JobItemState.Failed;
                item.Error = job.Error;
                item.ErrorDetails = ex.ToString();
                item.CompletedAt ??= DateTimeOffset.Now;
            }
            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
            RaiseQueueChanged();
        }
        finally
        {
            started.Stop();
            _jobCancellation.TryRemove(jobId, out _);
            if (_settings.Settings.Processing.CleanupTempOnExit) CleanupJobTempFiles(job);
            if (_settings.Settings.Storage.SaveJobHistory) TrimHistoryInBackground();
            // APP-JOB-23: bound in-session growth - terminal jobs (and their
            // persist sequences) are evicted oldest-first beyond the cap.
            TrimTerminalJobs();
        }
    }

    private async Task ProcessItemAsync(ProcessingJob job, JobItem item, IProcessingEngine engine,
        CancellationToken cancellationToken, CancellationToken jobToken)
    {
        item.State = JobItemState.Running;
        item.Progress = 0;
        item.StartedAt = DateTimeOffset.Now;
        item.CompletedAt = null;
        item.Error = null;
        item.ErrorDetails = null;
        item.AdditionalOutputPaths.Clear();
        item.Message = "Preparing…";
        item.Attempt++;
        RaiseJobChanged(job, JobChangeKind.Updated);

        var itemStopwatch = Stopwatch.StartNew();
        string? tempPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isDirectoryOutput = job.Settings is ArchiveConversionSettings { Action: ArchiveAction.Extract };
            var resolution = ResolveOutputFormat(job, item);
            if (resolution.Error is not null)
                throw new InvalidOperationException(resolution.Error);
            cancellationToken.ThrowIfCancellationRequested();
            var outputFormatId = resolution.FormatId
                ?? throw new InvalidOperationException("The output format could not be resolved.");
            var outputExtension = isDirectoryOutput
                ? ""
                : resolution.Extension ?? throw new InvalidOperationException("The output extension could not be resolved.");

            // Same-as-input-folder (UseInputFolderAsOutput): resolved per
            // item so a batch spanning folders puts each output beside its
            // own input. Falls back to job.OutputDirectory when the flag is
            // off, when the input is not an existing file (e.g. a directory
            // input), or for generation placeholders (*.gen.txt / gen-inputs
            // cache files) whose directory is app-internal, not user input.
            var effectiveOutputDirectory = ResolveEffectiveOutputDirectory(job, item, out var sameFolderApplied);

            string finalPath;
            if (isDirectoryOutput)
            {
                var suffix = _fileNames.BuildDefaultSuffix(job.Settings);
                var baseName = _fileNames.SanitizeFileName(Path.GetFileNameWithoutExtension(
                    item.PreferredOutputName ?? item.InputPath)) + suffix;
                var parent = effectiveOutputDirectory;
                // Same-folder wins for the root: the output sits beside the
                // input file itself, so a preserved relative subpath must
                // not be re-appended underneath it.
                if (!sameFolderApplied && !string.IsNullOrWhiteSpace(item.RelativeDirectory))
                {
                    var invalid = Path.GetInvalidFileNameChars();
                    var parts = item.RelativeDirectory
                        .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                        .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                        .Where(part => part is not "." and not "..")
                        .Select(part => new string(part
                            .Where(ch => ch >= 32 && Array.IndexOf(invalid, ch) < 0).ToArray()).Trim())
                        .Where(part => part.Length > 0)
                        .ToArray();
                    if (parts.Length > 0)
                        parent = Path.Combine(effectiveOutputDirectory, Path.Combine(parts));
                }

                if (!_outputPaths.IsPathInside(parent, effectiveOutputDirectory))
                    parent = effectiveOutputDirectory;

                var desired = Path.Combine(parent, baseName);
                if (!_outputPaths.IsPathInside(desired, effectiveOutputDirectory))
                    desired = Path.Combine(effectiveOutputDirectory, baseName);
                string? directoryNote = null;
                if (job.Settings.CollisionPolicy == CollisionPolicy.Skip && Directory.Exists(desired))
                {
                    item.State = JobItemState.Skipped;
                    item.Progress = 1;
                    item.SkipReason = "The output folder already exists.";
                    item.Message = item.SkipReason;
                    item.CompletedAt = DateTimeOffset.Now;
                    item.Duration = itemStopwatch.Elapsed;
                    await TrySaveJobAsync(job);
                    RaiseJobChanged(job, JobChangeKind.Updated);
                    return;
                }

                finalPath = EnsureUniqueDirectory(desired);
                if (job.Settings.CollisionPolicy == CollisionPolicy.Overwrite)
                    directoryNote = "Existing folders are never deleted; a unique folder name was used.";
                if (!string.IsNullOrWhiteSpace(directoryNote)) item.Message = directoryNote;
            }
            else
            {
                if (job.Operation == OperationKind.OcrDocument && job.Settings is OcrSettings ocr)
                {
                    var documentName = string.IsNullOrWhiteSpace(ocr.DocumentName)
                        ? item.PreferredOutputName ?? Path.GetFileNameWithoutExtension(item.InputPath)
                        : ocr.DocumentName;
                    var baseName = _fileNames.SanitizeFileName(documentName);
                    finalPath = Path.Combine(effectiveOutputDirectory, baseName + ".docx");
                }
                else
                {
                    // Same-folder wins for the root directory: pass no
                    // relative subpath so the output is not nested under a
                    // re-appended RelativeDirectory; filename, suffix and
                    // collision semantics are unchanged.
                    finalPath = _outputPaths.BuildOutputPath(item.InputPath, effectiveOutputDirectory, outputExtension,
                        _fileNames.BuildDefaultSuffix(job.Settings), sameFolderApplied ? null : item.RelativeDirectory, job.Settings.CollisionPolicy,
                        out var adjustmentNote, item.PreferredOutputName);
                    if (!string.IsNullOrWhiteSpace(adjustmentNote)) item.Message = adjustmentNote;
                }

                // Explicit source-collision guard: BuildOutputPath already
                // uniquifies when the desired path equals the input (its
                // PathsEqual check runs before the collision switch), but
                // the OCR branch bypasses BuildOutputPath. Never resolve to
                // the source path itself, whatever the collision policy.
                if (PathsEqualLexical(finalPath, item.InputPath))
                    finalPath = _outputPaths.EnsureUniquePath(finalPath);

                if (job.Settings.CollisionPolicy == CollisionPolicy.Skip && File.Exists(finalPath))
                {
                    item.State = JobItemState.Skipped;
                    item.Progress = 1;
                    item.SkipReason = "The output file already exists.";
                    item.Message = item.SkipReason;
                    item.CompletedAt = DateTimeOffset.Now;
                    item.Duration = itemStopwatch.Elapsed;
                    await TrySaveJobAsync(job);
                    RaiseJobChanged(job, JobChangeKind.Updated);
                    return;
                }
            }

            var outputDirectory = Path.GetDirectoryName(finalPath)
                ?? throw new InvalidOperationException("The output path has no directory.");
            Directory.CreateDirectory(outputDirectory);
            tempPath = isDirectoryOutput ? BuildTempDirectoryPath(outputDirectory, item.Id) : BuildTempPath(finalPath, item.Id);
            item.TempPath = tempPath;

            var request = new ProcessingRequest
            {
                JobId = job.Id,
                ItemId = item.Id,
                Operation = job.Operation,
                Settings = job.Settings,
                InputPath = item.InputPath,
                TempOutputPath = tempPath,
                OutputFormatId = outputFormatId,
                TempDirectory = outputDirectory,
                InputInfo = item.InputInfo,
                RelativeDirectory = item.RelativeDirectory
            };

            var lastUiUpdate = 0L;
            var lastPersist = 0L;
            var progress = new InlineProgress<ProcessingProgress>(p =>
            {
                if (p.Fraction >= 0) item.Progress = Math.Clamp(p.Fraction, 0, 0.999);
                if (!string.IsNullOrWhiteSpace(p.Message)) item.Message = p.Message;
                if (!string.IsNullOrWhiteSpace(p.PreviewImageBase64)) item.PreviewBase64 = p.PreviewImageBase64;
                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref lastUiUpdate) > 120)
                {
                    Interlocked.Exchange(ref lastUiUpdate, now);
                    RaiseJobChanged(job, JobChangeKind.Updated);
                }

                if (now - Interlocked.Read(ref lastPersist) > 2000)
                {
                    Interlocked.Exchange(ref lastPersist, now);
                    TrackBackgroundTask(PersistItemAsync(job, item));
                }
            });

            cancellationToken.ThrowIfCancellationRequested();
            job.State = JobState.Running;
            item.Message = "Processing…";
            RaiseJobChanged(job, JobChangeKind.Updated);
            RaiseQueueChanged();
            var result = await engine.ProcessAsync(request, progress, cancellationToken);

            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            if (!result.Success)
            {
                item.State = JobItemState.Failed;
                item.Error = result.Error ?? "The engine reported a failure.";
                item.ErrorDetails = result.ErrorDetails ?? result.EngineLog;
                item.ErrorCategory = result.ErrorCategory;
                item.EngineLog = result.EngineLog;
                item.RequestedProvider = result.RequestedProvider;
                item.ActualProvider = result.ActualProvider;
                item.FallbackReason = result.FallbackReason;
                item.RuntimeVersion = result.RuntimeVersion;
                item.ModelId = result.ModelId;
                item.CompletedAt = DateTimeOffset.Now;
                item.Progress = 1;
                item.Message = "Failed";
                item.Duration = itemStopwatch.Elapsed;
                itemStopwatch.Stop();
                CleanupTemp(tempPath);
                AddHistory(job, item, JobItemState.Failed);
                await TrySaveJobAsync(job);
                RaiseJobChanged(job, JobChangeKind.Updated);
                return;
            }

            if (isDirectoryOutput)
            {
                if (!Directory.Exists(tempPath) ||
                    !Directory.EnumerateFiles(tempPath, "*", SearchOption.AllDirectories).Any())
                {
                    item.State = JobItemState.Failed;
                    item.Error = "The engine finished but produced no extracted files.";
                    item.CompletedAt = DateTimeOffset.Now;
                    item.Progress = 1;
                    item.Message = "Failed";
                    item.Duration = itemStopwatch.Elapsed;
                    itemStopwatch.Stop();
                    CleanupTemp(tempPath);
                    AddHistory(job, item, JobItemState.Failed);
                    await TrySaveJobAsync(job);
                    RaiseJobChanged(job, JobChangeKind.Updated);
                    return;
                }
            }
            else if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
            {
                item.State = JobItemState.Failed;
                item.Error = "The engine finished but produced no output file.";
                item.CompletedAt = DateTimeOffset.Now;
                item.Progress = 1;
                item.Message = "Failed";
                item.Duration = itemStopwatch.Elapsed;
                itemStopwatch.Stop();
                CleanupTemp(tempPath);
                AddHistory(job, item, JobItemState.Failed);
                await TrySaveJobAsync(job);
                RaiseJobChanged(job, JobChangeKind.Updated);
                return;
            }

            item.Message = "Verifying output…";
            var verification = result.Verification ?? await engine.VerifyOutputAsync(request, tempPath, cancellationToken);
            var outputCategory = job.Operation switch
            {
                OperationKind.AudioConvert or OperationKind.AudioProcess => MediaCategory.Audio,
                OperationKind.VideoConvert => MediaCategory.Video,
                OperationKind.VideoUpscale => MediaCategory.Video,
                OperationKind.DocumentConvert => MediaCategory.Document,
                OperationKind.OcrDocument => MediaCategory.Document,
                OperationKind.EbookConvert => MediaCategory.Ebook,
                OperationKind.ArchiveConvert => MediaCategory.Archive,
                OperationKind.VideoProcess when job.Settings is VideoToolSettings { Tool: VideoToolOperation.Thumbnail } => MediaCategory.Image,
                OperationKind.VideoProcess when job.Settings is VideoToolSettings { Tool: VideoToolOperation.ExtractAudio } => MediaCategory.Audio,
                OperationKind.VideoProcess when job.Settings is VideoToolSettings { Tool: VideoToolOperation.Subtitles, SubtitleMode: SubtitleToolMode.Extract or SubtitleToolMode.Convert } => MediaCategory.Document,
                OperationKind.VideoProcess => MediaCategory.Video,
                OperationKind.GenerateImage => MediaCategory.Image,
                _ => MediaCategory.Image
            };
            MediaInfo inspected;
            if (isDirectoryOutput)
                inspected = result.OutputInfo ?? verification.ActualInfo
                    ?? throw new InvalidOperationException("The extraction engine did not describe its folder output.");
            else if (job.Operation == OperationKind.VideoProcess &&
                     job.Settings is VideoToolSettings { Tool: VideoToolOperation.Subtitles, SubtitleMode: SubtitleToolMode.Extract or SubtitleToolMode.Convert } &&
                     result.OutputInfo is not null)
                inspected = result.OutputInfo;
            else
                inspected = await _inspector.InspectAsync(tempPath, outputCategory, cancellationToken);
            var verificationOk = verification.IsValid && inspected.IsReadable &&
                                 (!isDirectoryOutput || Directory.Exists(tempPath));
            if (!verificationOk)
            {
                item.State = JobItemState.Failed;
                item.Error = verification.IsValid
                    ? $"The output could not be reopened: {inspected.Error}"
                    : verification.Summary;
                item.ErrorDetails = verification.Details;
                item.CompletedAt = DateTimeOffset.Now;
                item.Progress = 1;
                item.Message = "Verification failed";
                item.Duration = itemStopwatch.Elapsed;
                itemStopwatch.Stop();
                CleanupTemp(tempPath);
                AddHistory(job, item, JobItemState.Failed);
                await TrySaveJobAsync(job);
                RaiseJobChanged(job, JobChangeKind.Updated);
                return;
            }

            if (isDirectoryOutput)
            {
                if (Directory.Exists(finalPath) || File.Exists(finalPath))
                {
                    if (job.Settings.CollisionPolicy == CollisionPolicy.Skip)
                    {
                        item.State = JobItemState.Skipped;
                        item.Progress = 1;
                        item.SkipReason = "The output folder appeared while the job was running.";
                        item.Message = item.SkipReason;
                        item.CompletedAt = DateTimeOffset.Now;
                        item.Duration = itemStopwatch.Elapsed;
                        itemStopwatch.Stop();
                        CleanupTemp(tempPath);
                        await TrySaveJobAsync(job);
                        RaiseJobChanged(job, JobChangeKind.Updated);
                        return;
                    }

                    finalPath = EnsureUniqueDirectory(finalPath);
                }

                Directory.Move(tempPath, finalPath);
            }
            else
            {
                // Commit-time source guard: the resolved path was already
                // uniquified against the input at compute time, but a file
                // appearing during processing (or the OCR bypass above)
                // must not let an Overwrite-policy File.Move land on the
                // source path itself. Uniquify instead of overwriting.
                if (PathsEqualLexical(finalPath, item.InputPath))
                    finalPath = _outputPaths.EnsureUniquePath(finalPath);

                if (File.Exists(finalPath))
                {
                    if (job.Settings.CollisionPolicy == CollisionPolicy.Skip)
                    {
                        item.State = JobItemState.Skipped;
                        item.Progress = 1;
                        item.SkipReason = "The output file appeared while the job was running.";
                        item.Message = item.SkipReason;
                        item.CompletedAt = DateTimeOffset.Now;
                        item.Duration = itemStopwatch.Elapsed;
                        itemStopwatch.Stop();
                        CleanupTemp(tempPath);
                        await TrySaveJobAsync(job);
                        RaiseJobChanged(job, JobChangeKind.Updated);
                        return;
                    }

                    if (job.Settings.CollisionPolicy == CollisionPolicy.UniqueName)
                    {
                        finalPath = _outputPaths.EnsureUniquePath(finalPath);
                    }
                }

                File.Move(tempPath, finalPath, overwrite: job.Settings.CollisionPolicy == CollisionPolicy.Overwrite);
            }

            var additionalWarnings = new List<string>();
            foreach (var additional in result.AdditionalOutputPaths)
            {
                if (!File.Exists(additional)) continue;
                var extension = Path.GetExtension(additional);
                var desired = Path.ChangeExtension(finalPath, extension);
                if (File.Exists(desired) && job.Settings.CollisionPolicy != CollisionPolicy.Overwrite)
                    desired = _outputPaths.EnsureUniquePath(desired);
                if (PathsEqualLexical(desired, item.InputPath))
                    desired = _outputPaths.EnsureUniquePath(desired);
                try
                {
                    File.Move(additional, desired, overwrite: job.Settings.CollisionPolicy == CollisionPolicy.Overwrite);
                    item.AdditionalOutputPaths.Add(desired);
                    additionalWarnings.Add("Also generated: " + desired);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not commit additional output {Path}", additional);
                    additionalWarnings.Add("An additional output could not be saved: " + ex.Message);
                    CleanupTemp(additional);
                }
            }

            tempPath = null;
            item.TempPath = null;
            itemStopwatch.Stop();

            var outputBytes = isDirectoryOutput ? DirectoryBytes(finalPath) : new FileInfo(finalPath).Length;
            // Hide generated files everywhere: central honoring so every
            // workspace that sets HideOutputFiles hides its outputs,
            // regardless of which engine produced them.
            if (job.Settings.HideOutputFiles)
            {
                foreach (var outputPath in new[] { finalPath }.Concat(item.AdditionalOutputPaths))
                {
                    try { File.SetAttributes(outputPath, File.GetAttributes(outputPath) | FileAttributes.Hidden); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Could not hide output {Path}", outputPath); }
                }
            }

            item.State = JobItemState.Completed;
            item.Progress = 1;
            item.OutputPath = finalPath;
            item.OutputBytes = outputBytes;
            item.OutputInfo = inspected with
            {
                FilePath = finalPath,
                FileName = Path.GetFileName(finalPath),
                FileSizeBytes = outputBytes
            };
            item.OutputFormatId = outputFormatId;
            item.VerificationSummary = verification.Summary;
            item.Warnings = result.Warnings.Concat(additionalWarnings).ToList();
            item.EngineLog = result.EngineLog;
            item.RequestedProvider = result.RequestedProvider;
            item.ActualProvider = result.ActualProvider;
            item.FallbackReason = result.FallbackReason;
            item.RuntimeVersion = result.RuntimeVersion;
            item.ModelId = result.ModelId;
            item.CompletedAt = DateTimeOffset.Now;
            item.Duration = itemStopwatch.Elapsed;
            item.Message = "Done";
            AddHistory(job, item, JobItemState.Completed);
            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
        }
        catch (OperationCanceledException)
        {
            itemStopwatch.Stop();
            item.State = JobItemState.Cancelled;
            item.Progress = 1;
            item.Message = _shuttingDown
                ? "Interrupted by application shutdown"
                : jobToken.IsCancellationRequested ? "Cancelled by the user" : "Cancelled";
            item.CompletedAt = DateTimeOffset.Now;
            item.Duration = itemStopwatch.Elapsed;
            CleanupTemp(tempPath);
            AddHistory(job, item, JobItemState.Cancelled);
            await TrySaveItemQuietAsync(job, item);
            RaiseJobChanged(job, JobChangeKind.Updated);
            if (jobToken.IsCancellationRequested) throw;
        }
        catch (Exception ex)
        {
            itemStopwatch.Stop();
            _logger.LogError(ex, "Item {Item} ({File}) failed in job {JobId}", item.Id, item.FileName, job.Id);
            item.State = JobItemState.Failed;
            item.Progress = 1;
            item.Error = ex.Message;
            item.ErrorDetails = ex.ToString();
            item.Message = "Failed";
            item.CompletedAt = DateTimeOffset.Now;
            item.Duration = itemStopwatch.Elapsed;
            CleanupTemp(tempPath);
            AddHistory(job, item, JobItemState.Failed);
            await TrySaveJobAsync(job);
            RaiseJobChanged(job, JobChangeKind.Updated);
        }
    }

    private (string? FormatId, string? Extension, string? Error) ResolveOutputFormat(ProcessingJob job, JobItem item)
    {
        switch (job.Settings)
        {
            case ImageConversionSettings image:
            {
                var format = _registry.FindFormat(image.OutputFormatId, MediaCategory.Image);
                return format is null || !format.CanWrite
                    ? (null, null, $"The selected image format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case ImageGenerationSettings generation:
            {
                var format = _registry.FindFormat(generation.OutputFormatId, MediaCategory.Image);
                return format is null || !format.CanWrite
                    ? (null, null, "The selected image format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case AudioConversionSettings audio:
            {
                var format = _registry.FindFormat(audio.OutputFormatId, MediaCategory.Audio);
                return format is null || !format.CanWrite
                    ? (null, null, $"The selected audio format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case VideoConversionSettings video:
            {
                var format = _registry.FindFormat(video.ContainerFormatId, MediaCategory.Video);
                return format is null || !format.CanWrite
                    ? (null, null, $"The selected video container is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case VideoUpscaleSettings videoUpscale:
            {
                var format = _registry.FindFormat(videoUpscale.ContainerFormatId, MediaCategory.Video);
                return format is null || !format.CanWrite
                    ? (null, null, "The selected video container is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case OcrSettings:
                return ("docx", ".docx", null);
            case UpscaleSettings upscale:
            {
                if (!string.Equals(upscale.OutputFormatId, FormatIds.Auto, StringComparison.OrdinalIgnoreCase))
                {
                    var chosen = _registry.FindFormat(upscale.OutputFormatId, MediaCategory.Image);
                    return chosen is null || !chosen.CanWrite
                        ? (null, null, "The selected output image format is not available.")
                        : (chosen.Id, chosen.NormalizedExtension, null);
                }

                var actual = item.InputInfo?.FormatId;
                var format = actual is null ? null : _registry.FindFormat(actual, MediaCategory.Image);
                if (format is { CanWrite: true }) return (format.Id, format.NormalizedExtension, null);
                return ("png", ".png", null);
            }
            case DocumentConversionSettings document:
            {
                var format = _registry.FindFormat(document.OutputFormatId, MediaCategory.Document);
                return format is null || !format.CanWrite
                    ? (null, null, "The selected document format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case EbookConversionSettings ebook:
            {
                var format = _registry.FindFormat(ebook.OutputFormatId, MediaCategory.Ebook);
                return format is null || !format.CanWrite
                    ? (null, null, "The selected e-book format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case ArchiveConversionSettings archive:
            {
                if (archive.Action == ArchiveAction.Extract)
                    return ("folder", "", null);
                var format = _registry.FindFormat(archive.OutputFormatId, MediaCategory.Archive);
                return format is null || !format.CanWrite
                    ? (null, null, "The selected archive format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case AudioToolSettings audioTool:
            {
                var format = _registry.FindFormat(audioTool.OutputFormatId, MediaCategory.Audio);
                return format is null || !format.CanWrite
                    ? (null, null, "The selected audio output format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case ImageToolSettings imageTool:
            {
                var format = _registry.FindFormat(imageTool.OutputFormatId, MediaCategory.Image);
                return format is null || !format.CanWrite
                    ? (null, null, "The selected image output format is not available.")
                    : (format.Id, format.NormalizedExtension, null);
            }
            case VideoToolSettings videoTool:
            {
                if (videoTool.Tool == VideoToolOperation.Thumbnail)
                {
                    var format = _registry.FindFormat(videoTool.ThumbnailFormatId, MediaCategory.Image);
                    return format is null || !format.CanWrite
                        ? (null, null, "The selected thumbnail format is not available.")
                        : (format.Id, format.NormalizedExtension, null);
                }
                if (videoTool.Tool == VideoToolOperation.ExtractAudio)
                {
                    var format = _registry.FindFormat(videoTool.ExtractAudioFormatId, MediaCategory.Audio);
                    return format is null || !format.CanWrite
                        ? (null, null, "The selected audio extraction format is not available.")
                        : (format.Id, format.NormalizedExtension, null);
                }
                if (videoTool.Tool == VideoToolOperation.Subtitles && videoTool.SubtitleMode is SubtitleToolMode.Extract or SubtitleToolMode.Convert)
                {
                    // APP-JOB-17: whitelist (mirrors JobValidator + the
                    // FFmpegTools engine) - never mint arbitrary extensions
                    // from hand-edited settings; fall back to SRT.
                    var subtitleId = (videoTool.SubtitleFormatId ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
                    if (subtitleId is not ("srt" or "vtt" or "ass")) subtitleId = "srt";
                    return (subtitleId, "." + subtitleId, null);
                }
                var container = videoTool.Tool == VideoToolOperation.Gif
                    ? "gif"
                    : videoTool.ContainerFormatId;
                var videoFormat = _registry.FindFormat(container, MediaCategory.Video);
                return videoFormat is null || !videoFormat.CanWrite
                    ? (null, null, "The selected video container is not available.")
                    : (videoFormat.Id, videoFormat.NormalizedExtension, null);
            }
            default:
                return (null, null, "Unsupported job settings.");
        }
    }

    private static string BuildTempPath(string finalPath, Guid itemId)
    {
        var directory = Path.GetDirectoryName(finalPath) ?? Path.GetTempPath();
        var extension = Path.GetExtension(finalPath);
        return Path.Combine(directory, $".pixelforge-{itemId:N}{extension}");
    }

    private static string BuildTempDirectoryPath(string outputDirectory, Guid itemId) =>
        Path.Combine(outputDirectory, $".pixelforge-{itemId:N}.tmp");

    // Same-as-input-folder resolution (see ProcessItemAsync call site).
    // Applies the flag per item only when the item is a real, existing file
    // that is not an AI-generation placeholder: placeholders live in the
    // app cache (file name ending .gen.txt or a gen-inputs folder segment,
    // as used by AI Images / pipeline source steps) and their directory is
    // app-internal, so those fall back to job.OutputDirectory. Directory
    // inputs and missing files also fall back.
    private static string ResolveEffectiveOutputDirectory(ProcessingJob job, JobItem item, out bool sameFolderApplied)
    {
        sameFolderApplied = false;
        if (!job.Settings.UseInputFolderAsOutput) return job.OutputDirectory;
        if (string.IsNullOrWhiteSpace(item.InputPath)) return job.OutputDirectory;

        string fullInput;
        try { fullInput = Path.GetFullPath(item.InputPath); }
        catch { return job.OutputDirectory; }

        var fileName = Path.GetFileName(fullInput);
        if (fileName.EndsWith(".gen.txt", StringComparison.OrdinalIgnoreCase))
            return job.OutputDirectory;

        var directory = Path.GetDirectoryName(fullInput);
        if (string.IsNullOrWhiteSpace(directory)) return job.OutputDirectory;
        if (directory.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => string.Equals(segment, "gen-inputs", StringComparison.OrdinalIgnoreCase)))
            return job.OutputDirectory;

        if (!File.Exists(fullInput)) return job.OutputDirectory;

        sameFolderApplied = true;
        return directory;
    }

    private static bool PathsEqualLexical(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string EnsureUniqueDirectory(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path)) return path;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{path} ({i})";
            if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        }

        throw new InvalidOperationException("Could not find a unique folder name for the extracted archive.");
    }

    private static long DirectoryBytes(string path)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }

        return total;
    }

    private void AddHistory(ProcessingJob job, JobItem item, JobItemState status)
    {
        if (!_settings.Settings.Storage.SaveJobHistory) return;
        try
        {
            var entry = new HistoryEntry
            {
                JobId = job.Id,
                ItemId = item.Id,
                Operation = job.Operation,
                Title = job.Title,
                InputPath = item.InputPath,
                OutputPath = item.OutputPath,
                InputFileName = Path.GetFileName(item.InputPath),
                OutputFileName = item.OutputPath is null ? null : Path.GetFileName(item.OutputPath),
                InputBytes = item.InputBytes,
                OutputBytes = item.OutputBytes,
                FormatId = item.OutputFormatId,
                SettingsJson = _settingsSerializer.Serialize(job.Settings),
                DurationMs = item.Duration?.TotalMilliseconds ?? 0,
                Status = status,
                Error = item.Error ?? item.SkipReason,
                ErrorDetails = item.ErrorDetails,
                ErrorCategory = item.ErrorCategory,
                EngineLog = item.EngineLog,
                WarningsJson = item.Warnings.Count == 0 ? null : JsonSerializer.Serialize(item.Warnings),
                RequestedProvider = item.RequestedProvider,
                ActualProvider = item.ActualProvider,
                FallbackReason = item.FallbackReason,
                RuntimeVersion = item.RuntimeVersion,
                ModelId = item.ModelId,
                CreatedAt = DateTimeOffset.Now,
                VerificationSummary = item.VerificationSummary,
                PipelineId = job.PipelineId,
                PipelineName = job.PipelineName,
                PipelineStep = job.PipelineStep,
                PipelineStepCount = job.PipelineStepCount
            };
            // APP-JOB-23/X-15: tracked so StopAsync awaits history writes.
            TrackBackgroundTask(AddHistoryEntryAsync(entry));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not prepare history entry");
        }
    }

    // Detached snapshot of a live job for event payloads and persistence.
    // APP-JOB-07: this must NEVER fall back to the live job. Worker
    // mutations (AdditionalOutputPaths.Add/Clear, Warnings replacement,
    // progress writes) do not all take lock(job), so copying a live
    // collection mid-mutation could throw, and the old fallback handed
    // the mutating job itself to handlers -- the exact torn-read hazard
    // snapshots exist to prevent. Instead: scalars and the Items list
    // are copied under lock(job) with retries (SafeCopyItemList), each
    // item is copied with per-collection guards (SafeSnapshotItem), and
    // Settings.Clone() failures (list-bearing settings copy lists in
    // Clone) are retried then rebuilt from a shallow clone with
    // safely-copied lists (SafeCloneSettings). Worst case a snapshot is
    // momentarily partial/stale, never live. Callers may already hold
    // lock(job); Monitor is reentrant.
    private ProcessingJob SnapshotJob(ProcessingJob job)
    {
        var settingsClone = SafeCloneSettings(job.Settings);
        ProcessingJob snapshot;
        List<JobItem> liveItems;
        lock (job)
        {
            liveItems = SafeCopyItemList(job);
            snapshot = new ProcessingJob
            {
                Id = job.Id,
                Operation = job.Operation,
                Title = job.Title,
                State = job.State,
                CreatedAt = job.CreatedAt,
                StartedAt = job.StartedAt,
                CompletedAt = job.CompletedAt,
                Settings = settingsClone,
                EngineId = job.EngineId,
                OutputDirectory = job.OutputDirectory,
                Error = job.Error,
                ErrorDetails = job.ErrorDetails,
                SourcePath = job.SourcePath,
                PreserveRelativePaths = job.PreserveRelativePaths,
                PipelineId = job.PipelineId,
                PipelineName = job.PipelineName,
                PipelineStep = job.PipelineStep,
                PipelineStepCount = job.PipelineStepCount,
                BatchSummary = job.BatchSummary
            };
        }

        foreach (var liveItem in liveItems)
        {
            try
            {
                snapshot.Items.Add(SafeSnapshotItem(liveItem));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Snapshot item copy failed for item {ItemId}; using a minimal item copy", liveItem.Id);
                snapshot.Items.Add(new JobItem
                {
                    Id = liveItem.Id,
                    JobId = liveItem.JobId,
                    InputPath = liveItem.InputPath,
                    FileName = liveItem.FileName
                });
            }
        }

        return snapshot;
    }

    // Copy of the live Items list. Caller must hold lock(job); structural
    // changes that respect lock(job) cannot interleave, and the retry /
    // index fallback covers any path that mutates without the lock.
    private static List<JobItem> SafeCopyItemList(ProcessingJob job)
    {
        var items = job.Items;
        if (items is null) return [];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { return items.ToList(); }
            catch (Exception) { /* concurrent mutation: retry, then partial */ }
        }

        var copy = new List<JobItem>();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item is not null) copy.Add(item);
            }
        }
        catch (Exception) { /* return the partial copy */ }
        return copy;
    }

    private static List<string> SafeCopyStrings(IReadOnlyList<string>? source)
    {
        if (source is null) return [];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { return source.ToList(); }
            catch (Exception) { /* concurrent mutation: retry, then partial */ }
        }

        var copy = new List<string>();
        try
        {
            for (var i = 0; i < source.Count; i++)
            {
                var value = source[i];
                if (value is not null) copy.Add(value);
            }
        }
        catch (Exception) { /* return the partial copy */ }
        return copy;
    }

    // item.Snapshot() copies Warnings/AdditionalOutputPaths with plain
    // enumerations that throw when a worker Adds/Clears concurrently.
    // Retry it (mutations are transient), then fall back to a manual
    // field-by-field copy (mirroring JobItem.Snapshot()) whose
    // collections come from SafeCopyStrings.
    private static JobItem SafeSnapshotItem(JobItem item)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { return item.Snapshot(); }
            catch (Exception) { /* retry, then manual copy */ }
        }

        try
        {
            return new JobItem
            {
                Id = item.Id,
                JobId = item.JobId,
                InputPath = item.InputPath,
                FileName = item.FileName,
                RelativeDirectory = item.RelativeDirectory,
                PreferredOutputName = item.PreferredOutputName,
                OutputPath = item.OutputPath,
                TempPath = item.TempPath,
                State = item.State,
                Progress = item.Progress,
                Message = item.Message,
                Error = item.Error,
                ErrorDetails = item.ErrorDetails,
                ErrorCategory = item.ErrorCategory,
                EngineLog = item.EngineLog,
                RequestedProvider = item.RequestedProvider,
                ActualProvider = item.ActualProvider,
                FallbackReason = item.FallbackReason,
                RuntimeVersion = item.RuntimeVersion,
                ModelId = item.ModelId,
                SkipReason = item.SkipReason,
                StartedAt = item.StartedAt,
                CompletedAt = item.CompletedAt,
                Duration = item.Duration,
                InputBytes = item.InputBytes,
                OutputBytes = item.OutputBytes,
                Attempt = item.Attempt,
                InputInfo = SafeCopyInfo(item.InputInfo),
                OutputInfo = SafeCopyInfo(item.OutputInfo),
                OutputFormatId = item.OutputFormatId,
                Warnings = SafeCopyStrings(item.Warnings),
                AdditionalOutputPaths = SafeCopyStrings(item.AdditionalOutputPaths),
                VerificationSummary = item.VerificationSummary,
                IsBatchChild = item.IsBatchChild,
                SortOrder = item.SortOrder
            };
        }
        catch (Exception)
        {
            return new JobItem
            {
                Id = item.Id,
                JobId = item.JobId,
                InputPath = item.InputPath,
                FileName = item.FileName
            };
        }
    }

    // DOM-02: deep copy - the record's Streams list and Tags dictionary are
    // mutable collections that a shallow record copy would share with the
    // live item; snapshot consumers must never observe live mutation.
    private static MediaInfo? SafeCopyInfo(MediaInfo? info)
    {
        if (info is null) return null;
        try
        {
            return info with
            {
                Streams = (info.Streams ?? []).Select(stream => stream with { }).ToList(),
                Tags = info.Tags is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(info.Tags)
            };
        }
        catch
        {
            // Last resort: the scalars-only shallow copy (Streams/Tags may be
            // shared, but a snapshot attempt must never fail the caller).
            try { return info with { }; }
            catch { return info; }
        }
    }

    // Settings.Clone() cannot throw for scalar-only settings (plain
    // MemberwiseClone), but the list-bearing types -- OcrSettings
    // (PagePaths), ImageGenerationSettings (ReferenceImagePaths) and
    // Audio/VideoToolSettings (MergeInputPaths) -- copy lists in Clone,
    // which throws when the source list mutates mid-copy. Retry the
    // clone, then rebuild from a shallow MemberwiseClone (reflection,
    // fallback only) with every string-list property replaced by a
    // SafeCopyStrings copy, then a serializer round-trip. Only if every
    // route fails is the live settings shared in the snapshot (still
    // never the live job/item graph).
    private OperationSettings SafeCloneSettings(OperationSettings? settings)
    {
        if (settings is null) return new ImageConversionSettings();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { return settings.Clone(); }
            catch (Exception) { /* retry, then shallow rebuild */ }
        }

        try
        {
            var shallow = (OperationSettings?)typeof(object)
                .GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.Invoke(settings, null);
            if (shallow is not null)
            {
                ReplaceStringListProperties(shallow, settings);
                return shallow;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Shallow settings clone failed for {Operation}", settings.Operation);
        }

        try
        {
            return _settingsSerializer.Deserialize(settings.Operation, _settingsSerializer.Serialize(settings));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clone settings for {Operation}; sharing the live settings in the snapshot", settings.Operation);
            return settings;
        }
    }

    private static void ReplaceStringListProperties(OperationSettings clone, OperationSettings source)
    {
        foreach (var property in clone.GetType().GetProperties())
        {
            if (!property.CanWrite || property.GetIndexParameters().Length > 0) continue;
            if (property.PropertyType != typeof(List<string>) &&
                property.PropertyType != typeof(IReadOnlyList<string>)) continue;
            try
            {
                var value = property.GetValue(source) as IReadOnlyList<string>;
                property.SetValue(clone, SafeCopyStrings(value));
            }
            catch (Exception) { /* leave the shallow-copied reference */ }
        }
    }

    // Highest persist sequence successfully applied for an item.
    // Callers must hold _persistGate; the dictionary itself is additionally
    // guarded by _persistSequenceLock so eviction can run outside the gate.
    private long PersistedSequence(Guid itemId)
    {
        lock (_persistSequenceLock)
            return _persistedSequenceByItem.TryGetValue(itemId, out var sequence) ? sequence : 0;
    }

    // APP-JOB-23: record a persist sequence, evicting arbitrary old entries
    // past the cap so the map cannot grow for the process lifetime.
    private void SetPersistedSequence(Guid itemId, long sequence)
    {
        lock (_persistSequenceLock)
        {
            _persistedSequenceByItem[itemId] = sequence;
            if (_persistedSequenceByItem.Count > MaxPersistedSequenceEntries)
            {
                foreach (var stale in _persistedSequenceByItem.Keys.Take(1000).ToList())
                    _persistedSequenceByItem.Remove(stale);
            }
        }
    }

    private void AddItemPersistWarning(ProcessingJob job, JobItem item, string message)
    {
        try
        {
            lock (job)
            {
                var warnings = item.Warnings ?? [];
                if (!warnings.Contains(message))
                    item.Warnings = warnings.Concat([message]).ToList();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not record a persistence warning on item {ItemId}", item.Id);
        }
    }

    private void AddJobPersistWarning(ProcessingJob job, string message)
    {
        try
        {
            lock (job)
            {
                foreach (var item in job.Items)
                {
                    var warnings = item.Warnings ?? [];
                    if (!warnings.Contains(message))
                        item.Warnings = warnings.Concat([message]).ToList();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not record a persistence warning on job {JobId}", job.Id);
        }
    }

    // Progress persists are fire-and-forget from the progress callback.
    // The snapshot and sequence are captured synchronously at report time
    // (before the first await), writes are serialized through
    // _persistGate, and a write whose sequence was overtaken by a newer
    // terminal write for the same item is skipped rather than allowed to
    // resurrect Running/partial progress over the terminal state.
    private async Task PersistItemAsync(ProcessingJob job, JobItem item)
    {
        ProcessingJob snapshotJob;
        JobItem snapshotItem;
        try
        {
            lock (job)
            {
                if (item.State is JobItemState.Completed or JobItemState.Failed or
                    JobItemState.Cancelled or JobItemState.Skipped)
                    return;
                snapshotJob = SnapshotJob(job);
                snapshotItem = snapshotJob.Items.FirstOrDefault(i => i.Id == item.Id) ?? SafeSnapshotItem(item);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not snapshot progress for item {ItemId}", item.Id);
            return;
        }

        var sequence = Interlocked.Increment(ref _persistSequence);
        await _persistGate.WaitAsync();
        try
        {
            if (sequence <= PersistedSequence(item.Id))
                return;
            await _jobRepository.SaveItemAsync(snapshotJob, snapshotItem);
            SetPersistedSequence(item.Id, sequence);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist progress for item {ItemId}", item.Id);
            AddItemPersistWarning(job, item,
                "Progress could not be saved; the job will continue and be saved again as it progresses.");
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private async Task TrySaveJobAsync(ProcessingJob job)
    {
        var snapshot = SnapshotJob(job);
        var sequence = Interlocked.Increment(ref _persistSequence);
        await _persistGate.WaitAsync();
        try
        {
            await _jobRepository.SaveAsync(snapshot);
            foreach (var item in snapshot.Items)
            {
                if (sequence > PersistedSequence(item.Id))
                    SetPersistedSequence(item.Id, sequence);
            }
        }
        catch (Exception ex)
        {
            // A failed save is visible: Error log plus a warning on every
            // item (surfaced in the UI and in history). The job is not
            // failed solely because persisting it failed; the next save
            // is another chance to make the database current.
            _logger.LogError(ex, "Could not persist job {JobId}", job.Id);
            AddJobPersistWarning(job,
                "This job's state could not be saved to the database. Recent progress may be lost if the app closes.");
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private async Task TrySaveItemQuietAsync(ProcessingJob job, JobItem item)
    {
        var snapshotJob = SnapshotJob(job);
        var snapshotItem = snapshotJob.Items.FirstOrDefault(i => i.Id == item.Id) ?? SafeSnapshotItem(item);
        var sequence = Interlocked.Increment(ref _persistSequence);
        await _persistGate.WaitAsync();
        try
        {
            await _jobRepository.SaveItemAsync(snapshotJob, snapshotItem);
            if (sequence > PersistedSequence(item.Id))
                SetPersistedSequence(item.Id, sequence);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not persist item {ItemId} of job {JobId}", item.Id, job.Id);
            AddItemPersistWarning(job, item,
                "This item's final state could not be saved to the database.");
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private void RaiseJobChanged(ProcessingJob job, JobChangeKind kind)
    {
        try
        {
            // Event payloads are snapshots, never the live job
            // (SnapshotJob is unfailing per-collection, APP-JOB-07): handlers
            // are often marshalled to the UI thread and read the payload
            // later, while the worker keeps mutating the live object
            // (enumerating its Items concurrently can throw or show torn
            // state). All known consumers key off Job.Id and only read, so
            // a snapshot is indistinguishable to them. Internal state
            // stays live: GetJob/Jobs/Enqueue still return live objects,
            // so paths that re-read Jobs (e.g. UI Refresh) still observe
            // the live items — see the BUG-4 note in the change report.
            var snapshot = SnapshotJob(job);
            JobChanged?.Invoke(this, new JobChangedEventArgs { Job = snapshot, Kind = kind });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A job-changed handler threw an exception");
        }
    }

    private void RaiseQueueChanged()
    {
        try
        {
            QueueChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A queue-changed handler threw an exception");
        }
    }

    private static string BuildBatchSummary(ProcessingJob job)
    {
        var completed = job.CompletedItems;
        var failed = job.FailedItems;
        var skipped = job.SkippedItems;
        var cancelled = job.CancelledItems;
        var parts = new List<string> { $"{completed} completed" };
        if (failed > 0) parts.Add($"{failed} failed");
        if (skipped > 0) parts.Add($"{skipped} skipped");
        if (cancelled > 0) parts.Add($"{cancelled} cancelled");
        return string.Join(" · ", parts);
    }

    private static string BuildTitle(JobRequest request)
    {
        var count = request.Inputs.Count;
        var noun = count == 1 ? "file" : "files";
        return request.Operation switch
        {
            OperationKind.ImageConvert when request.Settings is ImageConversionSettings image =>
                $"Convert {count} image{(count == 1 ? "" : "s")} to {image.OutputFormatId.ToUpperInvariant()}",
            OperationKind.AudioConvert when request.Settings is AudioConversionSettings audio =>
                $"Convert {count} audio {noun} to {audio.OutputFormatId.ToUpperInvariant()}",
            OperationKind.VideoConvert when request.Settings is VideoConversionSettings video =>
                $"Convert {count} video{(count == 1 ? "" : "s")} to {video.ContainerFormatId.ToUpperInvariant()}",
            OperationKind.UpscaleAi when request.Settings is UpscaleSettings upscale =>
                $"AI upscale {count} image{(count == 1 ? "" : "s")} · {upscale.ScaleFactor}×",
            OperationKind.UpscaleTraditional when request.Settings is UpscaleSettings upscale =>
                $"Upscale {count} image{(count == 1 ? "" : "s")} · {upscale.ScaleFactor}×",
            OperationKind.VideoUpscale when request.Settings is VideoUpscaleSettings videoUpscale =>
                $"Video upscale {count} video{(count == 1 ? "" : "s")}" +
                (videoUpscale.EnableSuperResolution ? $" · {videoUpscale.ScaleFactor}×" : "") +
                (videoUpscale.EnableInterpolation ? $" · {videoUpscale.FrameRateMultiplier}× fps" : ""),
            OperationKind.OcrDocument when request.Settings is OcrSettings ocr =>
                $"OCR · {ocr.DocumentName}",
            OperationKind.GenerateImage when request.Settings is ImageGenerationSettings generation =>
                !string.IsNullOrWhiteSpace(generation.Prompt)
                    ? $"Generate image · {ShortPrompt(generation.Prompt)}"
                    : !string.IsNullOrWhiteSpace(generation.ModelId)
                        ? $"Generate image · {generation.ModelId}"
                        : "Generate image",
            _ => $"Process {count} {noun}"
        };
    }

    private static string GetEngineId(OperationKind operation) => operation switch
    {
        OperationKind.ImageConvert => EngineIds.Images,
        OperationKind.AudioConvert or OperationKind.VideoConvert => EngineIds.FFmpeg,
        OperationKind.UpscaleAi or OperationKind.UpscaleTraditional => EngineIds.Upscaling,
        OperationKind.DocumentConvert or OperationKind.EbookConvert => EngineIds.Documents,
        OperationKind.ArchiveConvert => EngineIds.Archives,
        OperationKind.AudioProcess or OperationKind.VideoProcess => EngineIds.FFmpegTools,
        OperationKind.ImageProcess => EngineIds.ImageTools,
        OperationKind.VideoUpscale => EngineIds.VideoUpscaling,
        OperationKind.OcrDocument => EngineIds.Ocr,
        OperationKind.GenerateImage => EngineIds.ImageGeneration,
        _ => ""
    };

    private static string ShortPrompt(string prompt)
    {
        var text = string.Join(" ", prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 48 ? text : text[..48].TrimEnd();
    }

    private void CleanupTemp(string? tempPath)
    {
        if (string.IsNullOrWhiteSpace(tempPath)) return;
        try
        {
            if (Directory.Exists(tempPath) && !_settings.Settings.Processing.KeepTempOnFailure)
                Directory.Delete(tempPath, recursive: true);
            else if (File.Exists(tempPath) && !_settings.Settings.Processing.KeepTempOnFailure)
                File.Delete(tempPath);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not delete temporary file {Path}", tempPath);
        }
    }

    private void CleanupJobTempFiles(ProcessingJob job)
    {
        foreach (var item in job.Items)
        {
            if (item.State is JobItemState.Completed) continue;
            if (!string.IsNullOrWhiteSpace(item.TempPath)) CleanupTemp(item.TempPath);
        }
    }

    private async Task AddHistoryEntryAsync(HistoryEntry entry)
    {
        try
        {
            await _historyRepository.AddAsync(entry);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write history entry");
        }
    }

    private void TrimHistoryInBackground()
    {
        // APP-JOB-23/X-15: tracked so StopAsync can await the trim.
        TrackBackgroundTask(Task.Run(async () =>
        {
            try
            {
                var storage = _settings.Settings.Storage;
                if (storage.HistoryRetentionDays > 0)
                    await _historyRepository.DeleteOlderThanAsync(DateTimeOffset.Now.AddDays(-storage.HistoryRetentionDays));
                await _historyRepository.TrimAsync(storage.MaxHistoryEntries);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "History maintenance failed");
            }
        }));
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _action;
        public InlineProgress(Action<T> action) => _action = action;
        public void Report(T value) => _action(value);
    }
}

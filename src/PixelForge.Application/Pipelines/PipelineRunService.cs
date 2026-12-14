using Microsoft.Extensions.Logging;
using PixelForge.Application.Jobs;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Pipelines;

/// <summary>
/// Chains validated pipeline steps through the existing job queue. Each step is
/// an ordinary job, so validation, concurrency limits, cancellation, temp
/// files, verification, history and restart recovery remain owned by
/// <see cref="IJobService"/>. The coordinator only supplies the next job and
/// carries each committed output into the next step.
/// </summary>
public sealed class PipelineRunService : IPipelineRunService
{
    private sealed class StepOutput
    {
        public int Step { get; init; }
        public required string Path { get; init; }
    }

    private sealed class FileState
    {
        public required string OriginalPath { get; init; }
        public required string CurrentPath { get; set; }
        public string? RelativeDirectory { get; init; }
        public MediaInfo? Info { get; set; }
        public bool Failed { get; set; }
        public bool Skipped { get; set; }
        // Per-step job correlation captured at enqueue (see HandleTerminalJobAsync).
        public Guid? StepItemId { get; set; }
        public string? StepInputPath { get; set; }
        public List<StepOutput> Outputs { get; } = [];
        public List<StepOutput> AdditionalOutputs { get; } = [];
    }

    private sealed class RunState
    {
        public required PipelineRunSnapshot Snapshot { get; init; }
        public required PipelineExecutionPlan Plan { get; init; }
        public required List<FileState> Files { get; init; }
        public required string IntermediateRoot { get; init; }
        public int StepIndex { get; set; }
        public Guid? CurrentJobId { get; set; }
        public List<FileState> CurrentActiveFiles { get; set; } = [];
        public bool CancelRequested { get; set; }
        public bool HandlingTerminal { get; set; }
        public bool EnqueueInProgress { get; set; }
        public bool Finished { get; set; }
    }

    private readonly IJobService _jobs;
    private readonly PipelineValidator _validator;
    private readonly IAppPaths _paths;
    private readonly IFileNameService _fileNames;
    private readonly ISettingsService _settings;
    private readonly ILogger<PipelineRunService> _logger;
    private const int MaxRetainedFinishedRuns = 20;
    private const int MaxUnclaimedTerminalJobs = 128;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, RunState> _runs = [];
    // Terminal jobs reported before a run could claim them by job id (the
    // job id is minted inside IJobService.EnqueueAsync, so a fast job can
    // go terminal before CurrentJobId is assigned). Guarded by _gate.
    private readonly Dictionary<Guid, ProcessingJob> _unclaimedTerminalJobs = [];
    private readonly Queue<Guid> _unclaimedTerminalOrder = [];

    public PipelineRunService(IJobService jobs, PipelineValidator validator, IAppPaths paths,
        IFileNameService fileNames, ISettingsService settings, ILogger<PipelineRunService> logger)
    {
        _jobs = jobs;
        _validator = validator;
        _paths = paths;
        _fileNames = fileNames;
        _settings = settings;
        _logger = logger;
        _jobs.JobChanged += OnJobChanged;
        // APP-JOB-10: register for JobService's post-recovery startup
        // sweep (property injection avoids the IJobService <->
        // PipelineRunService constructor cycle) and sweep now: any
        // Temp/pipelines/<runId> tree already on disk at construction
        // belongs to no live run of this (singleton-registered)
        // instance -- runs can only be created through it -- so it is
        // an orphan from a previous process. Best-effort, never throws.
        if (_jobs is JobService jobService)
            jobService.PipelineRunSweepTarget = this;
        SweepOrphanedRunDirectories();
    }

    public IReadOnlyList<PipelineRunSnapshot> Runs
    {
        get
        {
            lock (_gate)
                return _runs.Values
                    .OrderByDescending(r => r.Snapshot.StartedAt)
                    .Select(r => r.Snapshot.Clone())
                    .ToList();
        }
    }

    public event EventHandler? RunsChanged;

    /// <summary>
    /// APP-JOB-10: delete intermediate run directories under
    /// <c>Temp/pipelines</c> that no live (in-memory) run owns. Pipeline
    /// run state is in-memory only, so a tree left by a previous process
    /// (only the in-process <see cref="FinishAsync"/> deletes it) would
    /// otherwise be orphaned forever. Called from the constructor and,
    /// via <see cref="JobService.PipelineRunSweepTarget"/>, from
    /// JobService startup after job recovery. Best-effort: per-directory
    /// failures are logged and swallowed, and this method never throws
    /// so it is safe on startup paths.
    /// </summary>
    public void SweepOrphanedRunDirectories()
    {
        try
        {
            var root = Path.Combine(_paths.TempDirectory, "pipelines");
            if (!Directory.Exists(root)) return;

            HashSet<string> liveRunIds;
            lock (_gate)
            {
                liveRunIds = _runs.Keys
                    .Select(id => id.ToString("N"))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                try
                {
                    var name = Path.GetFileName(directory.TrimEnd(
                        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrEmpty(name) && liveRunIds.Contains(name)) continue;
                    // Re-check under _gate: a run whose directory was
                    // created moments ago (before its _runs entry) must
                    // not be swept from under its own StartAsync.
                    if (Guid.TryParseExact(name, "N", out var candidateId))
                    {
                        lock (_gate)
                        {
                            if (_runs.ContainsKey(candidateId)) continue;
                        }
                    }

                    Directory.Delete(directory, recursive: true);
                    _logger.LogDebug("Deleted orphaned pipeline run directory {Path}", directory);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not delete orphaned pipeline run directory {Path}", directory);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pipeline orphan sweep failed");
        }
    }


    public async Task<PipelineRunSnapshot> StartAsync(PipelineDefinition pipeline,
        CancellationToken cancellationToken = default)
    {
        // Mint the run id / intermediate root before planning so the
        // intermediate tree can be threaded into BuildPlanAsync as an
        // additional folder-scan exclusion alongside the output directory.
        var runId = Guid.NewGuid();
        var intermediateRoot = Path.Combine(_paths.TempDirectory, "pipelines", runId.ToString("N"));

        var (plan, validation) = await _validator.BuildPlanAsync(pipeline, cancellationToken, intermediateRoot);
        if (plan is null)
            throw new PipelineValidationException(validation);

        // The run snapshot has no warnings channel; surface validation
        // warnings (e.g. folder-scan truncation) in the log at run start.
        foreach (var issue in validation.Issues.Where(i => i.Severity == PipelineIssueSeverity.Warning))
            _logger.LogWarning("Pipeline {Pipeline} validation warning {Code}: {Detail}", pipeline.Name, issue.Code, issue.Detail);

        var output = plan.Output;
        if (string.IsNullOrWhiteSpace(output.Directory))
            throw new PipelineValidationException(PipelineValidationResult.Invalid(
                new PipelineValidationIssue(PipelineIssueSeverity.Error, "OutputDirectoryMissing",
                    pipeline.OutputNode?.Id)));

        var outputDirectory = Path.GetFullPath(output.Directory);
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(intermediateRoot);

        var inputNode = pipeline.InputNode;
        var inputConfig = inputNode?.Input ?? new PipelineInputConfiguration();
        var folderRoot = string.IsNullOrWhiteSpace(inputConfig.FolderPath)
            ? null
            : Path.GetFullPath(inputConfig.FolderPath);
        var files = new List<FileState>();
        if (plan.HasSourceStep)
        {
            // The generation step consumes no real input files: seed one
            // placeholder per requested image so the ordinary 1:1 step
            // machinery (job items, alignment, naming, failure isolation)
            // works unchanged. The engine reads the prompt from settings;
            // the placeholder name drives PreferredOutputName downstream.
            var settings = (ImageGenerationSettings)plan.Steps[0].Settings;
            var count = Math.Clamp(settings.BatchCount, 1, 16);
            var slug = SanitizePromptSlug(settings.Prompt);
            var inputsDirectory = Path.Combine(intermediateRoot, "inputs");
            Directory.CreateDirectory(inputsDirectory);
            for (var i = 1; i <= count; i++)
            {
                var placeholder = Path.Combine(inputsDirectory, $"{slug}-{i:D3}.gen.txt");
                File.WriteAllText(placeholder, "{}");
                files.Add(new FileState
                {
                    OriginalPath = placeholder,
                    CurrentPath = placeholder,
                    RelativeDirectory = null
                });
            }
        }
        else
        {
            foreach (var path in plan.InputPaths)
            {
                string? relativeDirectory = null;
                if (folderRoot is not null)
                {
                    var relative = Path.GetRelativePath(folderRoot, path);
                    var directory = Path.GetDirectoryName(relative);
                    if (!string.IsNullOrWhiteSpace(directory) && directory != ".")
                        relativeDirectory = directory;
                }

                files.Add(new FileState
                {
                    OriginalPath = path,
                    CurrentPath = path,
                    RelativeDirectory = relativeDirectory
                });
            }
        }

        var snapshot = new PipelineRunSnapshot
        {
            Id = runId,
            PipelineId = pipeline.Id,
            PipelineName = pipeline.Name,
            StepCount = plan.Steps.Count,
            TotalFiles = files.Count,
            State = PipelineRunState.Preparing
        };

        var run = new RunState
        {
            Snapshot = snapshot,
            Plan = plan,
            Files = files,
            IntermediateRoot = intermediateRoot
        };

        lock (_gate)
        {
            _runs[runId] = run;
            PruneFinishedRunsLocked();
        }
        RaiseChanged();
        _logger.LogInformation("Pipeline run {RunId} started for {Pipeline} with {Files} file(s)",
            runId, pipeline.Name, files.Count);

        await EnqueueStepAsync(run, 0, cancellationToken);
        return Snapshot(run);
    }

    public async Task CancelAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        RunState? run;
        Guid? currentJob;
        bool enqueueInProgress;
        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out run) || run.Finished) return;
            run.CancelRequested = true;
            run.Snapshot.Message = "Cancelling";
            currentJob = run.CurrentJobId;
            enqueueInProgress = run.EnqueueInProgress;
        }

        RaiseChanged();
        if (currentJob is not null)
        {
            await _jobs.CancelAsync(currentJob.Value, cancellationToken);
            return;
        }

        // A step is currently inside EnqueueAsync and has no job id yet.
        // EnqueueStepAsync re-checks CancelRequested under _gate as soon as
        // the job id is assigned and cancels that job; finishing here would
        // orphan the not-yet-tracked job.
        if (enqueueInProgress)
            return;

        await FinishAsync(run, PipelineRunState.Cancelled);
    }

    private async Task EnqueueStepAsync(RunState run, int stepIndex, CancellationToken cancellationToken)
    {
        bool finished;
        bool cancelRequested;
        lock (_gate)
        {
            finished = run.Finished;
            cancelRequested = run.CancelRequested;
        }
        if (finished) return;
        if (cancelRequested)
        {
            await FinishAsync(run, PipelineRunState.Cancelled);
            return;
        }

        if (stepIndex >= run.Plan.Steps.Count)
        {
            await FinishAsync(run, ResultState(run));
            return;
        }

        var active = run.Files.Where(f => !f.Failed && !f.Skipped).ToList();
        if (active.Count == 0)
        {
            await FinishAsync(run, ResultState(run));
            return;
        }

        var step = run.Plan.Steps[stepIndex];
        var isFinal = stepIndex == run.Plan.Steps.Count - 1;
        // Same-as-input-folder (UseInputFolderAsOutput on the step settings):
        // the flag effectively applies only at the FINAL step. Intermediate
        // steps keep their intermediate directories so chaining is unchanged.
        // For a final step the output goes to the ORIGINAL input folder -
        // the folder-input root when the pipeline input declares one
        // (relative subfolders are then preserved underneath it), otherwise
        // the directory of the first planned input path. Source-step
        // pipelines have no real inputs, so they fall back to the planned
        // output directory.
        string? originalInputFolder = null;
        if (isFinal && (step.Settings.UseInputFolderAsOutput || run.Plan.Output.UseInputFolderAsOutput) && !run.Plan.HasSourceStep)
        {
            var folderPath = run.Plan.Pipeline.InputNode?.Input.FolderPath;
            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                originalInputFolder = Path.GetFullPath(folderPath);
            }
            else if (run.Plan.InputPaths.Count > 0)
            {
                originalInputFolder = Path.GetDirectoryName(Path.GetFullPath(run.Plan.InputPaths[0]));
            }
        }

        string outputDirectory;
        if (isFinal)
        {
            outputDirectory = Path.GetFullPath(originalInputFolder ?? run.Plan.Output.Directory);
            Directory.CreateDirectory(outputDirectory);
        }
        else
        {
            outputDirectory = Path.Combine(run.IntermediateRoot, $"step-{stepIndex + 1:D2}");
            Directory.CreateDirectory(outputDirectory);
        }

        var settings = step.Settings.Clone();
        settings.OutputDirectory = outputDirectory;
        // The flag was consumed above (final step) or is inert (intermediate
        // steps): clear it on the job settings so JobService does not
        // re-resolve per item against the intermediate input files, which
        // would undo the original-folder routing decided here.
        // Output-node flags apply to the final step's job settings.
        if (isFinal && run.Plan.Output.HideOutputFiles)
            settings.HideOutputFiles = true;
        if (isFinal && run.Plan.Output.UseInputFolderAsOutput)
            settings.UseInputFolderAsOutput = true;
        settings.UseInputFolderAsOutput = false;
        settings.CollisionPolicy = isFinal ? run.Plan.Output.CollisionPolicy : CollisionPolicy.UniqueName;
        settings.FileNameSuffix = isFinal ? run.Plan.Output.FileNameSuffix : "";

        // APP-JOB-01: the source generation step already expands BatchCount
        // into one placeholder item per requested image (see StartAsync), so
        // each item must generate exactly one image. Leaving BatchCount at N
        // made the runtime generate N images per item and discard all but one
        // (N x N generations, with duplicate outputs under a fixed seed).
        if (stepIndex == 0 && run.Plan.HasSourceStep && settings is ImageGenerationSettings generation)
            generation.BatchCount = 1;

        if (settings is OcrSettings ocr)
            ocr.PagePaths = [active[0].CurrentPath];

        var inputs = active.Select(file => new JobInput
        {
            Path = file.CurrentPath,
            Info = file.Info,
            RelativeDirectory = run.Plan.Output.PreserveFolderStructure ? file.RelativeDirectory : null,
            PreferredOutputName = Path.GetFileNameWithoutExtension(file.OriginalPath)
        }).ToList();

        var request = new JobRequest
        {
            Operation = step.Action.Operation,
            Title = $"{run.Plan.Pipeline.Name} · {stepIndex + 1}/{run.Plan.Steps.Count}",
            Settings = settings,
            Inputs = inputs,
            PreserveRelativePaths = run.Plan.Output.PreserveFolderStructure,
            BatchSummary = run.Plan.Pipeline.Name,
            PipelineId = run.Plan.Pipeline.Id,
            PipelineName = run.Plan.Pipeline.Name,
            PipelineStep = stepIndex + 1,
            PipelineStepCount = run.Plan.Steps.Count
        };

        bool abortBeforeEnqueue;
        lock (_gate)
        {
            // APP-JOB-12 (pre-enqueue window): a cancel that landed after
            // HandleTerminalJobAsync cleared CurrentJobId but before
            // EnqueueInProgress was set has already run FinishAsync
            // (Finished), or set CancelRequested. Re-checking here,
            // atomically with setting EnqueueInProgress, closes that gap
            // so no job is enqueued for a finished/cancelling run.
            abortBeforeEnqueue = run.Finished || run.CancelRequested;
            if (!abortBeforeEnqueue)
            {
                run.StepIndex = stepIndex;
                run.CurrentActiveFiles = active;
                run.EnqueueInProgress = true;
                foreach (var file in active)
                {
                    file.StepItemId = null;
                    file.StepInputPath = TryGetFullPath(file.CurrentPath);
                }
                run.Snapshot.State = PipelineRunState.Running;
                run.Snapshot.StepIndex = stepIndex + 1;
                run.Snapshot.Message = $"Step {stepIndex + 1}/{run.Plan.Steps.Count}";
            }
        }
        if (abortBeforeEnqueue)
        {
            // FinishAsync is idempotent: a no-op if the cancel already
            // finished the run, otherwise it completes the run as
            // Cancelled so it cannot stick in Running with no tracked job.
            await FinishAsync(run, PipelineRunState.Cancelled);
            return;
        }
        RaiseChanged();

        try
        {
            // The job id is minted inside EnqueueAsync, so it cannot be
            // assigned before this call. A fast job may raise a terminal
            // JobChanged during the await, before CurrentJobId below is set;
            // OnJobChanged buffers such events by job id instead of dropping
            // them. The assignment block drains that buffer and captures the
            // per-file job item ids while still holding _gate, so no
            // terminal handler can run before correlation is in place.
            var job = await _jobs.EnqueueAsync(request, cancellationToken);

            ProcessingJob? terminalJob = null;
            bool finishedOrCancelling;
            lock (_gate)
            {
                // APP-JOB-12: re-check Finished/Cancelling AFTER
                // EnqueueAsync. FinishAsync may have completed during
                // the enqueue await (cancel in the gap before
                // EnqueueInProgress was set, completing via FinishAsync),
                // or CancelAsync may have set CancelRequested while the
                // enqueue was in flight. The old code returned from
                // inside this lock on Finished, orphaning the
                // just-enqueued job: never tracked, never cancelled,
                // able to commit outputs after the run reported
                // Cancelled.
                finishedOrCancelling = run.Finished || run.CancelRequested;
                run.EnqueueInProgress = false;
                if (!finishedOrCancelling)
                {
                    run.CurrentJobId = job.Id;
                    run.Snapshot.JobIds.Add(job.Id);
                    if (TryTakeUnclaimedTerminalLocked(job.Id, out var buffered))
                        terminalJob = buffered;
                    CaptureStepItemIdsLocked(active, terminalJob?.Items ?? job.Items);
                    if (terminalJob is null && job.IsTerminal)
                        terminalJob = job;
                    if (terminalJob is not null)
                        run.HandlingTerminal = true;
                }
            }

            if (finishedOrCancelling)
            {
                // Do not track the job (no CurrentJobId/JobIds entry):
                // cancel it directly so it cannot commit outputs after
                // the run reports Cancelled. If only CancelRequested
                // (not yet Finished), FinishAsync completes the run as
                // Cancelled (idempotent no-op when already Finished) so
                // the run cannot stick in Running with no tracked job.
                _logger.LogWarning(
                    "Pipeline run {RunId} step {Step} job {JobId} finished enqueuing after the run finished/cancelling; cancelling the untracked job",
                    run.Snapshot.Id, stepIndex + 1, job.Id);
                await _jobs.CancelAsync(job.Id, CancellationToken.None);
                await FinishAsync(run, PipelineRunState.Cancelled);
                return;
            }

            _logger.LogInformation("Pipeline run {RunId} queued step {Step}/{Count} as job {JobId}",
                run.Snapshot.Id, stepIndex + 1, run.Plan.Steps.Count, job.Id);
            RaiseChanged();

            var claimedTerminal = terminalJob is not null;
            if (terminalJob is null)
            {
                // Re-check after CurrentJobId is visible: a terminal
                // transition already made is visible on the live job, and a
                // transition after this check raises JobChanged after the
                // assignment, so OnJobChanged finds the run. The terminal
                // claim is won exactly once via HandlingTerminal under _gate:
                // whoever sets it owns handling, the other path stands down.
                var currentJob = TryGetJob(job.Id);
                lock (_gate)
                {
                    ProcessingJob? candidate = null;
                    if (TryTakeUnclaimedTerminalLocked(job.Id, out var buffered))
                        candidate = buffered;
                    else if (currentJob is { IsTerminal: true })
                        candidate = currentJob;
                    if (candidate is not null && !run.Finished && !run.HandlingTerminal &&
                        run.CurrentJobId == job.Id)
                    {
                        run.HandlingTerminal = true;
                        claimedTerminal = true;
                        terminalJob = candidate;
                    }
                }
            }

            if (claimedTerminal && terminalJob is not null)
                await HandleTerminalJobAsync(run, terminalJob);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pipeline run {RunId} could not queue step {Step}", run.Snapshot.Id, stepIndex + 1);
            lock (_gate)
            {
                run.EnqueueInProgress = false;
                run.Snapshot.Message = ex.Message;
                cancelRequested = run.CancelRequested;
            }
            await FinishAsync(run, cancelRequested ? PipelineRunState.Cancelled : PipelineRunState.Failed);
        }
    }

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        var job = e.Job;
        RunState? run;
        lock (_gate)
        {
            run = _runs.Values.FirstOrDefault(r => r.CurrentJobId == job.Id);
            if (run is null)
            {
                // No run has claimed this job id yet (terminal event during
                // EnqueueAsync, before CurrentJobId assignment): buffer it
                // by job id for the assignment block to drain instead of
                // dropping it. Non-terminal progress needs no buffering.
                if (job.IsTerminal)
                    BufferUnclaimedTerminalLocked(job);
                return;
            }
            if (run.Finished) return;

            if (!job.IsTerminal)
            {
                run.Snapshot.Progress = (run.StepIndex + Math.Clamp(job.Progress, 0, 1)) /
                                        Math.Max(1, run.Plan.Steps.Count);
                run.Snapshot.Message = $"Step {run.StepIndex + 1}/{run.Plan.Steps.Count}";
            }
            else
            {
                if (run.HandlingTerminal) return;
                run.HandlingTerminal = true;
            }
        }

        if (!job.IsTerminal)
        {
            RaiseChanged();
            return;
        }

        _ = HandleTerminalJobAsync(run, job);
    }

    // Caller must hold _gate. Bounded FIFO eviction so terminal events for
    // jobs no pipeline ever claims cannot grow without limit.
    private void BufferUnclaimedTerminalLocked(ProcessingJob job)
    {
        if (!_unclaimedTerminalJobs.TryAdd(job.Id, job)) return;
        _unclaimedTerminalOrder.Enqueue(job.Id);
        while (_unclaimedTerminalJobs.Count > MaxUnclaimedTerminalJobs &&
               _unclaimedTerminalOrder.TryDequeue(out var oldest))
        {
            _unclaimedTerminalJobs.Remove(oldest);
        }
    }

    // Caller must hold _gate.
    private bool TryTakeUnclaimedTerminalLocked(Guid jobId, out ProcessingJob job)
    {
        if (_unclaimedTerminalJobs.TryGetValue(jobId, out var buffered))
        {
            _unclaimedTerminalJobs.Remove(jobId);
            job = buffered;
            return true;
        }

        job = null!;
        return false;
    }

    private ProcessingJob? TryGetJob(Guid jobId)
    {
        try { return _jobs.GetJob(jobId); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Pipeline job lookup failed for {JobId}", jobId);
            return null;
        }
    }

    // Caller must hold _gate. Matches enqueued items to active files by the
    // full input path captured before enqueue, consuming each item once so
    // duplicate paths stay in order; ids are then known for terminal time.
    private static void CaptureStepItemIdsLocked(List<FileState> active, IReadOnlyList<JobItem> items)
    {
        var claimed = new HashSet<Guid>();
        foreach (var file in active)
        {
            file.StepItemId = null;
            if (string.IsNullOrWhiteSpace(file.StepInputPath)) continue;
            var match = items.FirstOrDefault(i => !claimed.Contains(i.Id) &&
                                                  PathsEqual(i.InputPath, file.StepInputPath));
            if (match is null) continue;
            claimed.Add(match.Id);
            file.StepItemId = match.Id;
        }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string TryGetFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    // Caller must hold _gate.
    private void PruneFinishedRunsLocked()
    {
        var finished = _runs.Values
            .Where(r => r.Finished)
            .OrderByDescending(r => r.Snapshot.CompletedAt ?? r.Snapshot.StartedAt)
            .ToList();
        foreach (var stale in finished.Skip(MaxRetainedFinishedRuns))
            _runs.Remove(stale.Snapshot.Id);
    }

    private static PipelineRunState ResultState(RunState run) =>
        run.Files.All(f => f.Failed) ? PipelineRunState.Failed
        : run.Files.Any(f => f.Failed) ? PipelineRunState.CompletedWithFailures
        : PipelineRunState.Completed;

    // Aligns terminal job items to the files enqueued for this step by the
    // item id captured at enqueue, then by exact input path. Positional
    // (SortOrder) pairing is only a fallback for files whose correlation
    // ids were unavailable, and is logged; the 1:1 happy path (one item per
    // input, in order) resolves identically under every pass.
    private Dictionary<FileState, JobItem?> AlignItems(RunState run, int stepIndex,
        IReadOnlyList<FileState> active, IReadOnlyList<JobItem> itemsBySortOrder)
    {
        var aligned = new Dictionary<FileState, JobItem?>();
        var claimed = new HashSet<Guid>();
        var itemsById = new Dictionary<Guid, JobItem>();
        foreach (var item in itemsBySortOrder)
            itemsById.TryAdd(item.Id, item);

        foreach (var file in active)
        {
            JobItem? match = null;
            if (file.StepItemId is Guid itemId && itemsById.TryGetValue(itemId, out var byId) &&
                claimed.Add(itemId))
                match = byId;
            else if (!string.IsNullOrWhiteSpace(file.StepInputPath))
            {
                match = itemsBySortOrder.FirstOrDefault(i => !claimed.Contains(i.Id) &&
                                                             PathsEqual(i.InputPath, file.StepInputPath));
                if (match is not null)
                    claimed.Add(match.Id);
            }

            aligned[file] = match;
        }

        var fallbackFiles = 0;
        for (var index = 0; index < active.Count; index++)
        {
            var file = active[index];
            if (aligned[file] is not null) continue;
            if (index >= itemsBySortOrder.Count) continue;
            var candidate = itemsBySortOrder[index];
            if (!claimed.Add(candidate.Id)) continue;
            aligned[file] = candidate;
            fallbackFiles++;
        }

        if (fallbackFiles > 0)
        {
            _logger.LogWarning(
                "Pipeline run {RunId} step {Step}: job item correlation unavailable for {Count} file(s); used positional fallback",
                run.Snapshot.Id, stepIndex + 1, fallbackFiles);
        }
        else if (aligned.Values.Any(i => i is null))
        {
            _logger.LogWarning(
                "Pipeline run {RunId} step {Step}: no matching job item for {Count} file(s)",
                run.Snapshot.Id, stepIndex + 1, aligned.Values.Count(i => i is null));
        }

        return aligned;
    }

    private async Task HandleTerminalJobAsync(RunState run, ProcessingJob job)
    {
        try
        {
            int stepIndex;
            List<FileState> active;
            lock (_gate)
            {
                if (run.Finished) return;
                stepIndex = run.StepIndex;
                active = run.CurrentActiveFiles.ToList();
            }
            var items = job.Items.OrderBy(i => i.SortOrder).ToList();
            var aligned = AlignItems(run, stepIndex, active, items);
            for (var index = 0; index < active.Count; index++)
            {
                var file = active[index];
                var item = aligned.TryGetValue(file, out var alignedItem) ? alignedItem : null;
                if (item is null)
                {
                    file.Failed = true;
                    continue;
                }

                switch (item.State)
                {
                    case JobItemState.Completed when !string.IsNullOrWhiteSpace(item.OutputPath):
                        file.CurrentPath = item.OutputPath!;
                        file.Info = item.OutputInfo;
                        file.Outputs.Add(new StepOutput
                        {
                            Step = stepIndex + 1,
                            Path = item.OutputPath!
                        });
                        foreach (var additional in item.AdditionalOutputPaths)
                        {
                            file.AdditionalOutputs.Add(new StepOutput
                            {
                                Step = stepIndex + 1,
                                Path = additional
                            });
                        }
                        break;
                    case JobItemState.Skipped:
                        file.Skipped = true;
                        break;
                    default:
                        file.Failed = true;
                        break;
                }
            }

            var finishedFiles = run.Files.Count(f => f.Failed || f.Skipped ||
                f.Outputs.Any(o => o.Step == run.Plan.Steps.Count));
            var failedFiles = run.Files.Count(f => f.Failed);
            var skippedFiles = run.Files.Count(f => f.Skipped);
            bool cancelRequested;
            lock (_gate)
            {
                run.Snapshot.FinishedFiles = finishedFiles;
                run.Snapshot.FailedFiles = failedFiles;
                run.Snapshot.SkippedFiles = skippedFiles;
                run.Snapshot.Progress = (stepIndex + 1.0) / Math.Max(1, run.Plan.Steps.Count);
                cancelRequested = run.CancelRequested;
            }

            if (cancelRequested)
            {
                await FinishAsync(run, PipelineRunState.Cancelled);
                return;
            }

            var hasActive = run.Files.Any(f => !f.Failed && !f.Skipped);
            if (!hasActive)
            {
                await FinishAsync(run, ResultState(run));
                return;
            }

            if (stepIndex + 1 >= run.Plan.Steps.Count)
            {
                await FinishAsync(run, ResultState(run));
                return;
            }

            lock (_gate)
            {
                if (run.CurrentJobId == job.Id)
                    run.CurrentJobId = null;
                run.HandlingTerminal = false;
            }

            await EnqueueStepAsync(run, stepIndex + 1, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pipeline run {RunId} failed while advancing", run.Snapshot.Id);
            lock (_gate) run.Snapshot.Message = ex.Message;
            await FinishAsync(run, PipelineRunState.Failed);
        }
    }

    private async Task FinishAsync(RunState run, PipelineRunState state)
    {
        lock (_gate)
        {
            if (run.Finished) return;
            run.Finished = true;
            run.Snapshot.State = state;
            run.Snapshot.Progress = 1;
            run.Snapshot.CompletedAt = DateTimeOffset.Now;
            run.Snapshot.Message = state switch
            {
                PipelineRunState.Completed => "Completed",
                PipelineRunState.CompletedWithFailures => "Completed with failures",
                PipelineRunState.Cancelled => "Cancelled",
                PipelineRunState.Failed => "Failed",
                _ => run.Snapshot.Message
            };
            PruneFinishedRunsLocked();
        }

        var intermediatesCopied = false;
        try
        {
            if (run.Plan.Output.KeepIntermediateFiles)
            {
                await CopyIntermediateFilesAsync(run);
                intermediatesCopied = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not keep intermediate files for pipeline run {RunId}", run.Snapshot.Id);
        }

        var keepForDiagnostics = _settings.Settings.Processing.KeepTempOnFailure &&
                                 state is PipelineRunState.Failed or PipelineRunState.CompletedWithFailures;
        if ((!run.Plan.Output.KeepIntermediateFiles || intermediatesCopied) && !keepForDiagnostics)
        {
            try
            {
                if (Directory.Exists(run.IntermediateRoot))
                    Directory.Delete(run.IntermediateRoot, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not clean pipeline temp folder {Path}", run.IntermediateRoot);
            }
        }

        RaiseChanged();
        _logger.LogInformation("Pipeline run {RunId} finished as {State}", run.Snapshot.Id, state);
    }

    private async Task CopyIntermediateFilesAsync(RunState run)
    {
        var folderName = _fileNames.SanitizeFileName(run.Plan.Pipeline.Name) + " intermediates";
        var root = Path.Combine(run.Plan.Output.Directory, folderName);
        Directory.CreateDirectory(root);
        foreach (var file in run.Files)
        {
            foreach (var output in file.Outputs.Concat(file.AdditionalOutputs))
            {
                if (!File.Exists(output.Path)) continue;
                if (!output.Path.StartsWith(run.IntermediateRoot, StringComparison.OrdinalIgnoreCase)) continue;
                var directory = string.IsNullOrWhiteSpace(file.RelativeDirectory)
                    ? root
                    : Path.Combine(root, file.RelativeDirectory);
                Directory.CreateDirectory(directory);
                var extension = Path.GetExtension(output.Path);
                var name = _fileNames.SanitizeFileName(Path.GetFileNameWithoutExtension(file.OriginalPath))
                           + $"-step-{output.Step:D2}" + extension;
                var destination = Path.Combine(directory, name);
                var counter = 1;
                while (File.Exists(destination))
                    destination = Path.Combine(directory,
                        $"{Path.GetFileNameWithoutExtension(name)} ({counter++}){extension}");
                await Task.Run(() => File.Copy(output.Path, destination), CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Lowercase alnum-and-dash slug (max 24 chars) derived from the prompt;
    /// falls back to "generated" when nothing usable remains.
    /// </summary>
    private static string SanitizePromptSlug(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return "generated";
        var chars = new List<char>();
        foreach (var ch in prompt.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
                chars.Add(ch);
            else if (chars.Count > 0 && chars[^1] != '-')
                chars.Add('-');
            if (chars.Count >= 24) break;
        }

        var slug = new string(chars.Take(24).ToArray()).Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "generated" : slug;
    }

    private PipelineRunSnapshot Snapshot(RunState run)
    {
        lock (_gate) return run.Snapshot.Clone();
    }

    // APP-JOB-07 (residual): a throwing RunsChanged subscriber must not
    // fault StartAsync after the run is registered or fail an otherwise
    // healthy step enqueue; invoke per-handler like JobService does.
    private void RaiseChanged()
    {
        var handlers = RunsChanged;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A RunsChanged subscriber threw; continuing with the remaining subscribers");
            }
        }
    }
}

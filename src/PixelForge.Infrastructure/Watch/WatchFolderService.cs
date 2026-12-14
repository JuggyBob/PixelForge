using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Watch;

/// <summary>
/// Persistent watch folders that enqueue ordinary central-queue jobs. Polling is used
/// deliberately: it behaves consistently across network shares, survives restarts and
/// lets us wait for files to become stable before touching them.
/// </summary>
public sealed class WatchFolderService : IWatchFolderService, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IJobService _jobs;
    private readonly IMediaInspector _inspector;
    private readonly IOutputPathService _outputPaths;
    private readonly IOperationSettingsSerializer _serializer;
    private readonly IAppPaths _paths;
    private readonly ILogger<WatchFolderService> _logger;
    // BUG-1 failed-file retry policy: unchanged content that fails is retried
    // after 30s, doubling per consecutive failure of the same signature
    // (30s, 60s, 120s, 240s) and capped at 5 minutes. A changed signature
    // bypasses the backoff immediately and resets the attempt count, as does
    // clearing state via rule update/delete. Success clears the entry.
    private static readonly TimeSpan FailedRetryBaseDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailedRetryMaxDelay = TimeSpan.FromMinutes(5);
    // BUG-8: pending entries for files no longer enumerated are pruned after
    // this many consecutive scans that do not see them (~6s at 2s polling),
    // unless a job for the same key is queued.
    private const int PendingMissingScansToExpire = 3;
    private const int MaxTrackedStateEntries = 5000;
    // INFRA-14: per-scan file cap and processing chunk size. Enumeration is
    // streamed (never materialized whole) and cancellable between chunks.
    private const int MaxFilesPerScan = 10_000;
    private const int ScanChunkSize = 128;
    // INFRA-13: dead-letter cap. After this many consecutive failures of the
    // SAME content signature, the file is no longer re-queued (no more failed
    // jobs/history every backoff window) until its content signature changes
    // (IsSuppressed drops the failed entry) or the rule is edited/re-enabled
    // (ClearFailedForRulePrefix). Derived from the already-persisted
    // RetryCount, so no state schema change is needed and a persisted
    // dead-letter survives restart.
    private const int MaxFailedAttempts = 20;

    private readonly object _rulesLock = new();
    private readonly List<WatchFolderRule> _rules = [];
    // BUG-2: _stateLock guards ALL watch-state collections (_pending,
    // _processed, _processedThisSession, _queued, _failed) on every thread
    // (scan loop, JobChanged callbacks, rule CRUD, saves). Lock discipline:
    // _rulesLock guards only _rules; no code holds _rulesLock while acquiring
    // _stateLock or vice versa, and neither lock is held while calling
    // JobService, the inspector/serializer, event subscribers, or doing IO
    // (snapshots/clones only). _scanGate serializes scans against rule
    // update/delete; _saveGate serializes state/rule file writes.
    private readonly object _stateLock = new();
    private readonly Dictionary<string, PendingFile> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProcessedFile> _processed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _processedThisSession = new(StringComparer.OrdinalIgnoreCase);
    // INFRA-20: FIFO order for _processedThisSession so the session set is
    // capped/evicting (LRU-style) instead of growing for the process life.
    // Guarded by _stateLock; stale entries (cleared per-rule) are skipped.
    private readonly Queue<string> _processedThisSessionOrder = new();
    // INFRA-06/X-15: terminal-state saves are tracked so StopAsync can await
    // them (bounded) instead of losing them fire-and-forget.
    private readonly object _pendingSavesLock = new();
    private readonly HashSet<Task> _pendingStateSaves = [];
    private readonly Dictionary<Guid, QueuedFile> _queued = new();
    private readonly Dictionary<string, FailedFile> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private Task? _initializeTask;
    private readonly object _initializeLock = new();
    private bool _initialized;
    // INFRA-02: fail-closed latches. When the rules/state file fails to load
    // (corrupt, truncated, transiently locked/read-failed, or any entry
    // skipped), saves refuse to overwrite the only copy until a successful
    // load in a later process. A quarantine copy of unreadable content is
    // kept beside the original (mirrors PipelineFileStore).
    private bool _rulesLoadFailed;
    private bool _stateLoadFailed;
    private bool _disposed;

    public WatchFolderService(IJobService jobs, IMediaInspector inspector, IOutputPathService outputPaths,
        IOperationSettingsSerializer serializer, IAppPaths paths, ILogger<WatchFolderService> logger)
    {
        _jobs = jobs;
        _inspector = inspector;
        _outputPaths = outputPaths;
        _serializer = serializer;
        _paths = paths;
        _logger = logger;
        _jobs.JobChanged += OnJobChanged;
    }

    public IReadOnlyList<WatchFolderRule> Rules
    {
        get
        {
            lock (_rulesLock) return _rules.Select(r => r.Clone()).ToList();
        }
    }

    public event EventHandler? RulesChanged;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_initializeLock)
        {
            if (_initialized)
            {
                // INFRA-05: a faulted/cancelled first attempt previously
                // latched forever (empty rules, no retry this session).
                if (_initializeTask is { IsFaulted: true } or { IsCanceled: true })
                {
                    _initializeTask = null;
                    _initialized = false;
                }
                else return _initializeTask ?? Task.CompletedTask;
            }
            _initialized = true;
            _initializeTask = InitializeCoreAsync(cancellationToken);
            return _initializeTask;
        }
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        _loopCts = new CancellationTokenSource();
        _loopTask = Task.Run(() => LoopAsync(_loopCts.Token), CancellationToken.None);
    }

    public Task<IReadOnlyList<WatchFolderRule>> GetRulesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Rules);

    public async Task<WatchFolderRule> CreateAsync(WatchFolderRule rule, CancellationToken cancellationToken = default)
    {
        ValidateRule(rule);
        rule.Id = rule.Id == Guid.Empty ? Guid.NewGuid() : rule.Id;
        rule.CreatedAt = DateTimeOffset.Now;
        lock (_rulesLock)
        {
            if (_rules.Any(r => r.Id == rule.Id)) throw new InvalidOperationException("A watch rule with this ID already exists.");
            _rules.Add(rule.Clone());
        }

        // INFRA-06: a refused/failed save must surface to the caller, never
        // report success for a session-only change. Roll back the in-memory
        // addition so memory and disk do not diverge silently.
        if (!await SaveRulesAsync(cancellationToken))
        {
            lock (_rulesLock) _rules.RemoveAll(r => r.Id == rule.Id);
            throw new InvalidOperationException(
                "The watch rule could not be saved (the rules file could not be written or is latched after a failed load); it was not created. See the log for details.");
        }
        RaiseChanged();
        return rule.Clone();
    }

    public async Task UpdateAsync(WatchFolderRule rule, CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken);
        var raiseChanged = false;
        try
        {
            ValidateRule(rule);
            var stateCleared = false;
            WatchFolderRule? previousSnapshot = null;
            lock (_rulesLock)
            {
                var index = _rules.FindIndex(r => r.Id == rule.Id);
                if (index < 0) throw new InvalidOperationException("The watch rule was not found.");
                var previous = _rules[index];
                previousSnapshot = previous.Clone();
                _rules[index] = rule.Clone();
                var identityChanged = previous.Operation != rule.Operation ||
                                      !string.Equals(previous.InputDirectory, rule.InputDirectory, StringComparison.OrdinalIgnoreCase) ||
                                      !string.Equals(previous.OutputDirectory, rule.OutputDirectory, StringComparison.OrdinalIgnoreCase);
                if (identityChanged || !rule.IgnorePreviouslyProcessed)
                    stateCleared = true;
            }

            // State locks are released by here; ClearStateForRulePrefix takes
            // _stateLock itself and touches no external code.
            if (stateCleared) ClearStateForRulePrefix(rule.Id.ToString("N") + "|");
            // INFRA-13: any rule edit re-arms dead-lettered files for this
            // rule (clears their persisted failure count), and that clear is
            // persisted below even when no other state was cleared.
            var failedCleared = ClearFailedForRulePrefix(rule.Id.ToString("N") + "|");
            // INFRA-06: surface a refused/failed save to the caller and roll
            // the in-memory rule back, instead of reporting success for a
            // session-only change.
            if (!await SaveRulesAsync(cancellationToken))
            {
                lock (_rulesLock)
                {
                    var index = _rules.FindIndex(r => r.Id == rule.Id);
                    if (index >= 0 && previousSnapshot is not null) _rules[index] = previousSnapshot;
                }
                throw new InvalidOperationException(
                    "The watch rule could not be saved (the rules file could not be written or is latched after a failed load); the change was not applied. See the log for details.");
            }
            if ((stateCleared || failedCleared || !rule.IgnorePreviouslyProcessed) &&
                !await SaveStateAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    "The watch rule was saved, but its watch state could not be saved (the state file could not be written or is latched after a failed load). See the log for details.");
            }
            raiseChanged = true;
        }
        finally
        {
            _scanGate.Release();
        }

        if (raiseChanged) RaiseChanged();
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // BUG-2: take _scanGate exactly like UpdateAsync so deletion cannot
        // enumerate/clear state dictionaries while a scan is mutating them.
        await _scanGate.WaitAsync(cancellationToken);
        var raiseChanged = false;
        try
        {
            List<WatchFolderRule> removed;
            lock (_rulesLock)
            {
                removed = _rules.Where(r => r.Id == id).Select(r => r.Clone()).ToList();
                _rules.RemoveAll(r => r.Id == id);
            }
            ClearStateForRulePrefix(id.ToString("N") + "|");

            // INFRA-06: surface refusal/failure and restore the rule in
            // memory - otherwise a latched delete would resurrect on restart
            // while reporting success this session.
            if (!await SaveRulesAsync(cancellationToken) || !await SaveStateAsync(cancellationToken))
            {
                lock (_rulesLock)
                {
                    foreach (var rule in removed)
                    {
                        if (_rules.All(r => r.Id != rule.Id)) _rules.Add(rule.Clone());
                    }
                }
                throw new InvalidOperationException(
                    "The watch rule could not be deleted on disk (a watch file could not be written or is latched after a failed load); the rule was kept. See the log for details.");
            }
            raiseChanged = true;
        }
        finally
        {
            _scanGate.Release();
        }

        if (raiseChanged) RaiseChanged();
    }

    public async Task SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default)
    {
        bool previousEnabled;
        string? previousError;
        lock (_rulesLock)
        {
            var rule = _rules.FirstOrDefault(r => r.Id == id);
            if (rule is null) throw new InvalidOperationException("The watch rule was not found.");
            previousEnabled = rule.IsEnabled;
            previousError = rule.LastError;
            rule.IsEnabled = enabled;
            if (!enabled) rule.LastError = null;
        }

        // INFRA-13: re-enabling a rule re-arms its dead-lettered files.
        var failedCleared = enabled && ClearFailedForRulePrefix(id.ToString("N") + "|");
        // INFRA-06: surface a refused/failed save and roll back in memory.
        if (!await SaveRulesAsync(cancellationToken) ||
            (failedCleared && !await SaveStateAsync(cancellationToken)))
        {
            lock (_rulesLock)
            {
                var stored = _rules.FirstOrDefault(r => r.Id == id);
                if (stored is not null)
                {
                    stored.IsEnabled = previousEnabled;
                    stored.LastError = previousError;
                }
            }
            throw new InvalidOperationException(
                "The watch rule change could not be saved (a watch file could not be written or is latched after a failed load); the change was not applied. See the log for details.");
        }
        RaiseChanged();
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        try { _loopCts?.Cancel(); } catch { }
        var loopFinished = true;
        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (TimeoutException)
            {
                loopFinished = false;
            }
            catch (OperationCanceledException)
            {
                loopFinished = _loopTask.IsCompleted;
            }
            catch
            {
                loopFinished = _loopTask.IsCompleted;
            }
        }

        // INFRA-14/INFRA-06: never save state while a scan may still be
        // running (it could be mid-mutation); tracked terminal-state saves
        // are awaited (bounded) before the final save when the loop ended.
        if (!loopFinished)
        {
            _logger.LogError(
                "Watch folder loop did not finish within the stop timeout; skipping the final state save so a still-running scan cannot race it (tracked saves may also be pending)");
        }
        else
        {
            await AwaitPendingStateSavesAsync(cancellationToken);
            if (!await SaveStateAsync(cancellationToken))
            {
                _logger.LogError("Watch folder state could not be saved during stop; changes since the last successful save will be re-evaluated on next start");
            }
        }

        if (loopFinished)
        {
            // INFRA-05: allow a later InitializeAsync to actually restart the
            // loop instead of returning the completed task forever.
            lock (_initializeLock)
            {
                _initialized = false;
                _initializeTask = null;
            }
        }
    }

    // INFRA-06/X-15: register a terminal-state save so StopAsync can await
    // it instead of losing it fire-and-forget on a prompt exit.
    private void TrackStateSave()
    {
        var task = SaveStateSafelyAsync();
        lock (_pendingSavesLock) _pendingStateSaves.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (_pendingSavesLock) _pendingStateSaves.Remove(completed);
        }, TaskScheduler.Default);
    }

    private async Task AwaitPendingStateSavesAsync(CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (_pendingSavesLock) pending = [.. _pendingStateSaves];
        if (pending.Length == 0) return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Some tracked watch-state saves did not complete during stop");
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        // BUG-3: a failed tick is logged and the loop continues to the next
        // tick; only cancellation/disposal ends it. PeriodicTimer ticks are
        // not queued up beyond the next one, so a slow/failed scan cannot
        // cause a catch-up burst.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (true)
        {
            bool hasTick;
            try
            {
                hasTick = await timer.WaitForNextTickAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!hasTick) return;
            try
            {
                await ScanAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Watch folder scan failed; will retry on the next tick");
            }
        }
    }

    // INFRA-14: _scanGate is no longer held for a whole scan/enumeration.
    // ScanRuleAsync streams enumeration outside the gate and takes it only
    // around each processing chunk, so Update/Delete/Stop are never blocked
    // behind a full-tree walk. The single loop task still serializes scans.
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        if (!_jobs.IsStarted) return;
        List<WatchFolderRule> rules;
        lock (_rulesLock) rules = _rules.Where(r => r.IsEnabled).Select(r => r.Clone()).ToList();
        foreach (var rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // BUG-3: one misbehaving rule must not abort the whole scan.
            try
            {
                await ScanRuleAsync(rule, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Watch folder scan failed for rule {Rule}; continuing with the next rule", rule.Name);
            }
        }
    }

    private async Task ScanRuleAsync(WatchFolderRule rule, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rule.InputDirectory)) return;
        // INFRA-07: enumeration options skip reparse points *below* the root
        // but not the root itself - re-check the root on every scan so a root
        // swapped for a junction after create/load is never walked.
        try
        {
            if ((File.GetAttributes(rule.InputDirectory) & FileAttributes.ReparsePoint) != 0)
            {
                await SetErrorAsync(rule, "The watched input folder is now a symbolic link or junction; refusing to scan it.", cancellationToken);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SetErrorAsync(rule, "The input folder could not be checked: " + ex.Message, cancellationToken);
            return;
        }

        var extensions = GetInputExtensions(rule).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var acceptsAnyFile = rule.Operation == OperationKind.ArchiveConvert &&
                             rule.Settings is ArchiveConversionSettings { Action: ArchiveAction.Create };
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rulePrefix = rule.Id.ToString("N") + "|";

        // INFRA-14: enumeration streams in chunks outside _scanGate; the gate
        // is taken only around each chunk's processing (never the whole walk),
        // with a per-scan file cap and cancellation checks between chunks.
        async Task ProcessChunkAsync(List<string> chunk)
        {
            if (chunk.Count == 0) return;
            await _scanGate.WaitAsync(cancellationToken);
            try
            {
                foreach (var filePathItem in chunk)
                {
                    // BUG-3: isolate per-file work so one bad file cannot abort the scan.
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var key = ProcessedKey(rule.Id, filePathItem);
                        seenKeys.Add(key);
                        if (!acceptsAnyFile && !extensions.Contains(Path.GetExtension(filePathItem))) continue;
                        if (IsUnderOutput(rule, filePathItem)) continue;
                        if (!TryGetCurrentSignature(filePathItem, out var currentSignature)) continue;
                        // BUG-1 gate, checked BEFORE consuming stability so suppressed
                        // files neither re-arm pending nor get re-enqueued every tick:
                        // a key with a queued/in-flight job, an already-processed
                        // signature, or a failed signature still inside its backoff
                        // window is skipped here. Changed content is never suppressed
                        // by processed/failed entries (signature mismatch), and a
                        // queued key is reconsidered on the tick after its job ends.
                        if (IsSuppressed(key, currentSignature, rule)) continue;
                        if (!IsStable(rule, filePathItem, out var signature)) continue;
                        // Re-check with the authoritative stable signature: state may
                        // have changed (e.g. a JobChanged event) since the pre-check.
                        if (IsSuppressed(key, signature, rule)) continue;
                        await TryProcessAsync(rule, filePathItem, signature, key, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Watch folder could not examine {File}", filePathItem);
                    }
                }
            }
            finally
            {
                _scanGate.Release();
            }
        }

        var chunk = new List<string>(ScanChunkSize);
        var enumerated = 0;
        var capExceeded = false;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = rule.IncludeSubdirectories,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };
        try
        {
            foreach (var enumeratedPath in Directory.EnumerateFiles(rule.InputDirectory, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++enumerated > MaxFilesPerScan)
                {
                    capExceeded = true;
                    _logger.LogWarning("Watch folder {Rule} enumeration exceeded the per-scan cap of {Cap} files; stopping this scan early", rule.Name, MaxFilesPerScan);
                    break;
                }
                chunk.Add(enumeratedPath);
                if (chunk.Count >= ScanChunkSize)
                {
                    await ProcessChunkAsync(chunk);
                    chunk.Clear();
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Enumeration failures are this rule's error only (BUG-3). Process
            // the buffered chunk, surface the error, and skip pruning because
            // the seen set is incomplete.
            try { await ProcessChunkAsync(chunk); }
            catch (OperationCanceledException) { throw; }
            catch { /* per-file work already isolates its own failures */ }
            await SetErrorAsync(rule, "The input folder could not be read: " + ex.Message, cancellationToken);
            return;
        }

        await ProcessChunkAsync(chunk);
        // A capped (partial) enumeration must not prune pending entries for
        // files it never reached.
        if (!capExceeded) PruneStalePending(rulePrefix, seenKeys);
    }

    private async Task TryProcessAsync(WatchFolderRule rule, string path, FileSignature signature, string key,
        CancellationToken cancellationToken)
    {
        var enqueued = false;
        try
        {
            var categoryHint = CategoryHint(rule.Operation, rule.Settings);
            var info = await _inspector.InspectAsync(path, categoryHint, cancellationToken);
            if (!info.IsReadable || !Accepts(rule, info))
            {
                MarkProcessed(key, signature);
                await SetErrorAsync(rule, info.IsReadable
                    ? $"{Path.GetFileName(path)} does not match this rule's input types."
                    : $"{Path.GetFileName(path)}: {info.Error}", cancellationToken);
                return;
            }

            var settings = rule.Settings.Clone();
            settings.OutputDirectory = rule.OutputDirectory;
            // Same-as-input-folder: JobService resolves the output beside
            // the watched file per item when this is set from the rule.
            settings.UseInputFolderAsOutput = rule.UseInputFolderAsOutput;
            settings.CollisionPolicy = CollisionPolicy.UniqueName;
            var relative = Path.GetRelativePath(rule.InputDirectory, Path.GetDirectoryName(path) ?? rule.InputDirectory);
            var request = new JobRequest
            {
                Operation = rule.Operation,
                Title = $"{rule.Name}: {Path.GetFileName(path)}",
                Settings = settings,
                Inputs =
                [
                    new JobInput
                    {
                        Path = path,
                        Info = info,
                        RelativeDirectory = rule.IncludeSubdirectories && relative != "." ? relative : null
                    }
                ],
                PreserveRelativePaths = rule.IncludeSubdirectories
            };
            var validation = await _jobs.ValidateAsync(request, cancellationToken);
            if (!validation.IsValid)
            {
                if (!IsTransientValidation(validation))
                    MarkProcessed(key, signature);
                else
                {
                    MarkFailed(key, signature);
                    TrackStateSave();
                }
                await SetErrorAsync(rule, $"{Path.GetFileName(path)}: {validation.Summary}", cancellationToken);
                return;
            }

            var job = await _jobs.EnqueueAsync(request, cancellationToken);
            lock (_stateLock) _queued[job.Id] = new QueuedFile(key, signature);
            enqueued = true;
            if (job.IsTerminal)
                OnJobChanged(this, new JobChangedEventArgs { Job = job, Kind = JobChangeKind.Updated });
            lock (_rulesLock)
            {
                var stored = _rules.FirstOrDefault(r => r.Id == rule.Id);
                if (stored is not null)
                {
                    stored.LastTriggeredAt = DateTimeOffset.Now;
                    stored.LastError = null;
                }
            }

            _logger.LogInformation("Watch folder {Rule} queued {File} as job {JobId}", rule.Name, path, job.Id);
            await SaveRulesAsync(cancellationToken);
            await SaveStateAsync(cancellationToken);
            RaiseChanged();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // BUG-1: failures before enqueue enter the failed/backoff state
            // instead of retrying every tick. Once enqueued, the job's
            // terminal state is handled by OnJobChanged, so do not mark here.
            if (!enqueued)
            {
                MarkFailed(key, signature);
                TrackStateSave();
            }
            _logger.LogWarning(ex, "Watch folder could not queue {File}", path);
            await SetErrorAsync(rule, ex.Message, cancellationToken);
        }
    }

    private static bool IsTransientValidation(ValidationResult validation) =>
        validation.Issues.Any(issue =>
            issue.Code.Contains("model", StringComparison.OrdinalIgnoreCase) ||
            issue.Code.Contains("runtime", StringComparison.OrdinalIgnoreCase) ||
            issue.Code.Contains("provider", StringComparison.OrdinalIgnoreCase) ||
            issue.Code.Contains("download", StringComparison.OrdinalIgnoreCase) ||
            issue.Code is "video.upscale.scale" or "video.upscale.none" or "engine.unavailable" ||
            (issue.Details?.Contains("not installed", StringComparison.OrdinalIgnoreCase) ?? false));

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        if (e.Kind != JobChangeKind.Updated || !e.Job.IsTerminal) return;
        QueuedFile? queued;
        lock (_stateLock)
        {
            if (!_queued.TryGetValue(e.Job.Id, out queued)) return;
            _queued.Remove(e.Job.Id);
        }

        // No lock is held past this point: MarkProcessed/MarkFailed take
        // _stateLock themselves, and the state save is fire-and-forget
        // outside any lock (BUG-2 deadlock audit).
        if (e.Job.State != JobState.Completed || e.Job.FailedItems > 0 || e.Job.CancelledItems > 0)
        {
            MarkFailed(queued.Key, queued.Signature);
            TrackStateSave();
            return;
        }

        MarkProcessed(queued.Key, queued.Signature);
        TrackStateSave();
    }

    private async Task SaveStateSafelyAsync()
    {
        try
        {
            await SaveStateAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save watch folder state after a job state change");
        }
    }

    private bool IsStable(WatchFolderRule rule, string path, out FileSignature signature)
    {
        signature = default;
        if (!TryGetCurrentSignature(path, out var current)) return false;
        var now = DateTime.UtcNow;
        var key = rule.Id.ToString("N") + "|" + Path.GetFullPath(path);
        lock (_stateLock)
        {
            if (!_pending.TryGetValue(key, out var pending) || !pending.Signature.Equals(current))
            {
                _pending[key] = new PendingFile(current, now);
                return false;
            }

            if (pending.MissingScans != 0) _pending[key] = pending with { MissingScans = 0 };
            if (now - pending.FirstSeen < TimeSpan.FromSeconds(2.5)) return false;
        }

        // Filesystem IO happens outside _stateLock (BUG-2).
        if (!CanOpenExclusive(path)) return false;
        var after = new FileInfo(path);
        // INFRA-20: creation time is part of the signature, so a same-length
        // rewrite with a preserved mtime (new ctime) is not suppressed.
        if (!after.Exists || after.Length != current.Length || after.LastWriteTimeUtc != current.LastWriteUtc ||
            after.CreationTimeUtc != current.CreationTimeUtc) return false;
        lock (_stateLock)
        {
            if (_pending.TryGetValue(key, out var stillPending) && stillPending.Signature.Equals(current))
                _pending.Remove(key);
        }

        signature = current;
        return true;
    }

    private static bool TryGetCurrentSignature(string path, out FileSignature signature)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            signature = default;
            return false;
        }

        // INFRA-20: (Length, LastWrite, Creation) triple - see FileSignature.
        signature = new FileSignature(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
        return true;
    }

    /// <summary>
    /// BUG-1 suppression gate. Returns true when this (key, signature) must not
    /// be queued now: any queued/in-flight job exists for the key; the exact
    /// signature was already processed (respecting IgnorePreviouslyProcessed /
    /// this-session semantics, unchanged); or the exact signature failed and
    /// is still inside its bounded backoff window. A failed entry for a
    /// different signature is superseded by the changed content and removed.
    /// Takes _stateLock briefly; calls no external code.
    /// </summary>
    private bool IsSuppressed(string key, FileSignature signature, WatchFolderRule rule)
    {
        lock (_stateLock)
        {
            foreach (var queued in _queued.Values)
            {
                if (string.Equals(queued.Key, key, StringComparison.OrdinalIgnoreCase)) return true;
            }

            if (_processed.TryGetValue(key, out var processed) && processed.Matches(signature) &&
                (rule.IgnorePreviouslyProcessed || _processedThisSession.Contains(key)))
                return true;

            if (_failed.TryGetValue(key, out var failed))
            {
                if (!failed.Signature.Equals(signature))
                {
                    _failed.Remove(key);
                }
                else if (failed.RetryCount >= MaxFailedAttempts)
                {
                    // INFRA-13 dead-letter: same signature exhausted its
                    // attempts. Suppress indefinitely (past the backoff
                    // window) until the signature changes (handled above)
                    // or the rule is edited/re-enabled (failed entry cleared).
                    return true;
                }
                else if (DateTime.UtcNow < failed.FailedAtUtc + GetFailedRetryDelay(failed.RetryCount))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static TimeSpan GetFailedRetryDelay(int retryCount)
    {
        if (retryCount <= 1) return FailedRetryBaseDelay;
        var ticks = FailedRetryBaseDelay.Ticks << Math.Min(retryCount - 1, 4);
        return ticks >= FailedRetryMaxDelay.Ticks ? FailedRetryMaxDelay : TimeSpan.FromTicks(ticks);
    }

    private void MarkFailed(string key, FileSignature signature)
    {
        var deadLettered = false;
        lock (_stateLock)
        {
            var attempts = _failed.TryGetValue(key, out var previous) && previous.Signature.Equals(signature)
                ? previous.RetryCount + 1
                : 1;
            _failed[key] = new FailedFile(signature, DateTime.UtcNow, attempts);
            // INFRA-13: log exactly once, at the transition into dead-letter.
            deadLettered = attempts == MaxFailedAttempts;
            if (_failed.Count > MaxTrackedStateEntries)
            {
                foreach (var oldest in _failed.OrderBy(entry => entry.Value.FailedAtUtc)
                             .Select(entry => entry.Key)
                             .Take(_failed.Count - MaxTrackedStateEntries).ToList())
                    _failed.Remove(oldest);
            }
        }

        if (deadLettered)
        {
            _logger.LogWarning(
                "Watch file {Key} will not be retried after {Attempts} consecutive failures of the same content; it is dead-lettered until the file content changes or the rule is edited or re-enabled",
                key, MaxFailedAttempts);
        }
    }

    /// <summary>
    /// INFRA-13: clears only the failed/backoff entries for one rule prefix,
    /// re-arming dead-lettered files after a rule edit or re-enable. Returns
    /// true when any entry was removed (so callers persist the clear).
    /// Caller must hold no state/rules lock.
    /// </summary>
    private bool ClearFailedForRulePrefix(string prefix)
    {
        lock (_stateLock)
        {
            var keys = _failed.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var key in keys) _failed.Remove(key);
            return keys.Count > 0;
        }
    }

    /// <summary>
    /// Clears every state bucket for one rule prefix. Caller must hold no
    /// state/rules lock. Queued tracking for the prefix is also dropped so a
    /// late terminal event cannot resurrect state for a deleted/reset rule;
    /// the job itself in JobService is unaffected.
    /// </summary>
    private void ClearStateForRulePrefix(string prefix)
    {
        lock (_stateLock)
        {
            foreach (var key in _pending.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _pending.Remove(key);
            foreach (var key in _processed.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _processed.Remove(key);
            foreach (var key in _failed.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _failed.Remove(key);
            _processedThisSession.RemoveWhere(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            foreach (var jobId in _queued.Where(entry => entry.Value.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                         .Select(entry => entry.Key).ToList())
                _queued.Remove(jobId);
        }
    }

    /// <summary>
    /// BUG-8: expires pending entries whose file was not enumerated in this
    /// scan (i.e. it vanished or became inaccessible) for
    /// PendingMissingScansToExpire consecutive scans, unless a job for the
    /// key is queued. Seen entries have their missing counter reset in
    /// IsStable. Files seen are exactly the enumerated set for this rule.
    /// </summary>
    private void PruneStalePending(string rulePrefix, HashSet<string> seenKeys)
    {
        lock (_stateLock)
        {
            var queuedKeys = new HashSet<string>(
                _queued.Values.Select(queued => queued.Key), StringComparer.OrdinalIgnoreCase);
            var removals = new List<string>();
            var updates = new List<(string Key, PendingFile Entry)>();
            foreach (var (key, pending) in _pending)
            {
                if (!key.StartsWith(rulePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (seenKeys.Contains(key) || queuedKeys.Contains(key)) continue;
                var missing = pending.MissingScans + 1;
                if (missing >= PendingMissingScansToExpire) removals.Add(key);
                else updates.Add((key, pending with { MissingScans = missing }));
            }

            foreach (var key in removals) _pending.Remove(key);
            foreach (var (key, entry) in updates) _pending[key] = entry;
        }
    }

    private static bool CanOpenExclusive(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return stream.Length == new FileInfo(path).Length;
        }
        catch
        {
            return false;
        }
    }

    private bool IsUnderOutput(WatchFolderRule rule, string path)
    {
        // Same-folder rules intentionally write inside the watched tree;
        // excluding the output folder here would suppress every input.
        if (rule.UseInputFolderAsOutput) return false;
        try { return _outputPaths.IsPathInside(path, rule.OutputDirectory); }
        catch { return false; }
    }

    private void MarkProcessed(string key, FileSignature signature)
    {
        lock (_stateLock)
        {
            _processed[key] = new ProcessedFile(signature);
            AddProcessedThisSessionLocked(key);
            _failed.Remove(key);
            if (_processed.Count > MaxTrackedStateEntries)
            {
                foreach (var oldest in _processed.Keys.Take(_processed.Count - MaxTrackedStateEntries).ToList())
                    _processed.Remove(oldest);
            }
        }
    }

    // INFRA-20: FIFO-capped session set (caller holds _stateLock). Keys
    // cleared per-rule leave stale queue entries, skipped on eviction.
    private void AddProcessedThisSessionLocked(string key)
    {
        if (!_processedThisSession.Add(key)) return;
        _processedThisSessionOrder.Enqueue(key);
        while (_processedThisSession.Count > MaxTrackedStateEntries && _processedThisSessionOrder.Count > 0)
        {
            var oldest = _processedThisSessionOrder.Dequeue();
            _processedThisSession.Remove(oldest);
        }
    }

    private async Task SetErrorAsync(WatchFolderRule rule, string error, CancellationToken cancellationToken)
    {
        lock (_rulesLock)
        {
            var stored = _rules.FirstOrDefault(r => r.Id == rule.Id);
            if (stored is not null) stored.LastError = error;
        }

        await SaveRulesAsync(cancellationToken);
        RaiseChanged();
    }

    private static bool Accepts(WatchFolderRule rule, MediaInfo info) => rule.Operation switch
    {
        OperationKind.ImageConvert or OperationKind.UpscaleAi or OperationKind.UpscaleTraditional =>
            info.Category == MediaCategory.Image,
        OperationKind.AudioConvert => info.Category is MediaCategory.Audio or MediaCategory.Video,
        OperationKind.VideoConvert or OperationKind.VideoUpscale => info.Category == MediaCategory.Video,
        OperationKind.DocumentConvert => info.Category is MediaCategory.Document or MediaCategory.Ebook,
        OperationKind.EbookConvert => info.Category is MediaCategory.Document or MediaCategory.Ebook,
        OperationKind.ArchiveConvert => info.Category == MediaCategory.Archive || rule.Settings is ArchiveConversionSettings { Action: ArchiveAction.Create },
        OperationKind.AudioProcess => info.Category is MediaCategory.Audio or MediaCategory.Video,
        OperationKind.ImageProcess => info.Category == MediaCategory.Image,
        OperationKind.VideoProcess => info.Category == MediaCategory.Video,
        _ => false
    };

    private static MediaCategory CategoryHint(OperationKind operation, OperationSettings settings) => operation switch
    {
        OperationKind.ImageConvert or OperationKind.UpscaleAi or OperationKind.UpscaleTraditional => MediaCategory.Image,
        OperationKind.AudioConvert => MediaCategory.Audio,
        OperationKind.VideoConvert or OperationKind.VideoUpscale => MediaCategory.Video,
        OperationKind.DocumentConvert => MediaCategory.Document,
        OperationKind.EbookConvert => MediaCategory.Ebook,
        OperationKind.ArchiveConvert => settings is ArchiveConversionSettings { Action: ArchiveAction.Create }
            ? MediaCategory.Unknown
            : MediaCategory.Archive,
        OperationKind.AudioProcess => MediaCategory.Audio,
        OperationKind.ImageProcess => MediaCategory.Image,
        OperationKind.VideoProcess => MediaCategory.Video,
        _ => MediaCategory.Unknown
    };

    private static IReadOnlyList<string> GetInputExtensions(WatchFolderRule rule) => rule.Operation switch
    {
        OperationKind.DocumentConvert =>
            ContentFormatCatalog.GetInputExtensions(MediaCategory.Document)
                .Concat(ContentFormatCatalog.GetInputExtensions(MediaCategory.Ebook))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        OperationKind.EbookConvert =>
            ContentFormatCatalog.GetInputExtensions(MediaCategory.Ebook)
                .Concat(ContentFormatCatalog.GetInputExtensions(MediaCategory.Document))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        OperationKind.AudioProcess =>
            FormatCatalog.GetInputExtensions(MediaCategory.Audio)
                .Concat(FormatCatalog.GetInputExtensions(MediaCategory.Video))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        _ => FormatCatalog.GetInputExtensions(CategoryHint(rule.Operation, rule.Settings))
    };

    private void ValidateRule(WatchFolderRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.InputDirectory) || !Directory.Exists(rule.InputDirectory))
            throw new InvalidOperationException("Choose an existing input folder.");
        // Same-folder rules do not need a separate output folder picker
        // value; the input folder is the effective destination.
        if (rule.UseInputFolderAsOutput && string.IsNullOrWhiteSpace(rule.OutputDirectory))
            rule.OutputDirectory = rule.InputDirectory;
        if (string.IsNullOrWhiteSpace(rule.OutputDirectory))
            throw new InvalidOperationException("Choose an output folder.");
        var input = Path.GetFullPath(rule.InputDirectory);
        var output = Path.GetFullPath(rule.OutputDirectory);
        if ((File.GetAttributes(input) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The watched input folder cannot be a symbolic link or junction.");
        ValidateRuleRelationship(rule, input, output);
        Directory.CreateDirectory(rule.OutputDirectory);
        if (rule.Settings.Operation != rule.Operation)
            throw new InvalidOperationException("The rule settings do not match the selected operation.");
    }

    /// <summary>
    /// Validation used when loading persisted rules. Rules for temporarily
    /// unavailable drives/folders are kept so they resume when the path
    /// returns; only structural and security invariants are enforced.
    /// </summary>
    private void ValidateLoadedRule(WatchFolderRule rule)
    {
        if (rule.UseInputFolderAsOutput && string.IsNullOrWhiteSpace(rule.OutputDirectory))
            rule.OutputDirectory = rule.InputDirectory;
        if (string.IsNullOrWhiteSpace(rule.InputDirectory) ||
            string.IsNullOrWhiteSpace(rule.OutputDirectory))
            throw new InvalidOperationException("The watch rule is missing a folder.");
        var input = Path.GetFullPath(rule.InputDirectory);
        var output = Path.GetFullPath(rule.OutputDirectory);
        if (Directory.Exists(input) &&
            (File.GetAttributes(input) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The watched input folder cannot be a symbolic link or junction.");
        ValidateRuleRelationship(rule, input, output);
        if (rule.Settings.Operation != rule.Operation)
            throw new InvalidOperationException("The rule settings do not match the selected operation.");
    }

    // INFRA-07: containment uses the canonical (reparse-aware) check, so
    // input/output nested only via a junction alias are still rejected.
    private void ValidateRuleRelationship(WatchFolderRule rule, string input, string output)
    {
        // Same-folder rules intentionally coincide with / nest in the input
        // tree. Loop safety there comes from JobService's source-collision
        // uniquification plus the processed-signature suppression in the
        // scan loop, not from folder separation (which the feature removes
        // by design). Rules without the flag keep the strict separation.
        if (!rule.UseInputFolderAsOutput)
        {
            if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The input and output folders must be different to prevent processing loops.");
            if (_outputPaths.IsPathInside(input, output) || _outputPaths.IsPathInside(output, input))
                throw new InvalidOperationException("Input and output folders must not be nested inside each other.");
        }
        if (string.IsNullOrWhiteSpace(rule.Name)) rule.Name = "Watched folder";
        rule.InputDirectory = input;
        rule.OutputDirectory = output;
    }

    // INFRA-20: rebuild a persisted signature. Pre-ctime state files carry
    // CreationTicks=0; when the file still exists with the persisted
    // length+mtime, its live creation time upgrades the entry in place
    // (no mass reprocessing after upgrade), otherwise the entry simply
    // will not match and the file is re-evaluated once - the safe direction.
    private static FileSignature LoadedSignature(string key, long length, long lastWriteTicks, long creationTicks)
    {
        var lastWrite = new DateTime(lastWriteTicks, DateTimeKind.Utc);
        if (creationTicks > 0 && creationTicks <= DateTime.MaxValue.Ticks)
            return new FileSignature(length, lastWrite, new DateTime(creationTicks, DateTimeKind.Utc));

        var separator = key.IndexOf('|');
        if (separator >= 0)
        {
            var path = key[(separator + 1)..];
            if (TryGetCurrentSignature(path, out var current) &&
                current.Length == length && current.LastWriteUtc == lastWrite)
                return current;
        }

        return new FileSignature(length, lastWrite, default);
    }

    private static string ProcessedKey(Guid ruleId, string path) =>
        ruleId.ToString("N") + "|" + Path.GetFullPath(path);

    // INFRA-02: bounded retry for transient sharing violations (antivirus /
    // cloud-sync holds), mirroring PipelineFileStore/SettingsService.
    private static async Task<string> ReadWatchTextWithRetryAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await File.ReadAllTextAsync(path, cancellationToken);
            }
            catch (Exception ex) when (attempt < 3 && (ex is IOException or UnauthorizedAccessException))
            {
                await Task.Delay(200, cancellationToken);
            }
        }
    }

    private void TryQuarantineWatchCopy(string path, string? content)
    {
        try
        {
            var quarantinePath = path + ".bad-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            if (!string.IsNullOrEmpty(content))
                File.WriteAllText(quarantinePath, content);
            else if (File.Exists(path))
                File.Copy(path, quarantinePath, overwrite: false);
            _logger.LogWarning("A copy of the unreadable watch file at {Path} was kept at {QuarantinePath}", path, quarantinePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not copy the unreadable watch file at {Path} aside", path);
        }
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var rulesPath = RulesPath;
        if (File.Exists(rulesPath))
        {
            string? rulesJson = null;
            try
            {
                rulesJson = await ReadWatchTextWithRetryAsync(rulesPath, cancellationToken);
                var document = JsonSerializer.Deserialize<RulesDocument>(rulesJson, JsonOptions);
                if (document?.Rules is not null)
                {
                    foreach (var persisted in document.Rules)
                    {
                        // Deserialize/validate outside _rulesLock (BUG-2 audit:
                        // no external code under the lock); only the Add inside.
                        try
                        {
                            OperationSettings settings;
                            if (string.IsNullOrWhiteSpace(persisted.SettingsJson))
                            {
                                // Legacy empty payload: defaults, success,
                                // matching Deserialize semantics.
                                settings = _serializer.Deserialize(
                                    persisted.Operation, persisted.SettingsJson ?? string.Empty);
                            }
                            else if (!_serializer.TryDeserializeStrict(
                                         persisted.Operation, persisted.SettingsJson, out var strictSettings)
                                     || strictSettings is null)
                            {
                                // RE-02: syntactically valid but semantically
                                // invalid SettingsJson must not silently become
                                // defaults (and be overwritten on next save).
                                // Throwing lands in the per-rule catch below:
                                // fail-closed latch + quarantine + rule skipped.
                                throw new InvalidOperationException(
                                    $"Watch rule '{persisted.Name}' has invalid persisted settings; refusing to replace them with defaults");
                            }
                            else
                            {
                                settings = strictSettings;
                            }
                            var rule = new WatchFolderRule
                            {
                                Id = persisted.Id,
                                Name = persisted.Name,
                                InputDirectory = persisted.InputDirectory,
                                OutputDirectory = persisted.OutputDirectory,
                                UseInputFolderAsOutput = persisted.UseInputFolderAsOutput,
                                IncludeSubdirectories = persisted.IncludeSubdirectories,
                                IgnorePreviouslyProcessed = persisted.IgnorePreviouslyProcessed,
                                IsEnabled = persisted.IsEnabled,
                                Operation = persisted.Operation,
                                Settings = settings,
                                CreatedAt = persisted.CreatedAt,
                                LastTriggeredAt = persisted.LastTriggeredAt,
                                LastError = persisted.LastError
                            };
                            ValidateLoadedRule(rule);
                            lock (_rulesLock) _rules.Add(rule);
                        }
                        catch (Exception ex)
                        {
                            // INFRA-02: one bad rule must not silently vanish
                            // from the next save: latch fail-closed + quarantine.
                            _rulesLoadFailed = true;
                            TryQuarantineWatchCopy(rulesPath, rulesJson);
                            _logger.LogWarning(ex, "Could not load watch rule {Rule}", persisted.Name);
                        }
                    }
                }
                else
                {
                    _rulesLoadFailed = true;
                    TryQuarantineWatchCopy(rulesPath, rulesJson);
                }
            }
            catch (OperationCanceledException)
            {
                // RE-03: cancellation here skips the state phase entirely;
                // latch state too so a later save can never overwrite a
                // never-loaded (valid) state file with empty state.
                _rulesLoadFailed = true;
                _stateLoadFailed = true;
                throw;
            }
            catch (Exception ex)
            {
                // INFRA-02: never let a later save overwrite a file we could
                // not read: latch fail-closed and keep a quarantine copy.
                _rulesLoadFailed = true;
                TryQuarantineWatchCopy(rulesPath, rulesJson);
                _logger.LogWarning(ex, "Could not load watch folders");
            }
        }

        int loadedRuleCount;
        lock (_rulesLock) loadedRuleCount = _rules.Count;
        _logger.LogInformation("Loaded {Count} watch rules", loadedRuleCount);

        var statePath = StatePath;
        if (File.Exists(statePath))
        {
            string? stateJson = null;
            var strayStateEntries = false;
            try
            {
                stateJson = await ReadWatchTextWithRetryAsync(statePath, cancellationToken);
                var state = JsonSerializer.Deserialize<StateDocument>(stateJson, JsonOptions);
                if (state is not null)
                {
                    lock (_stateLock)
                    {
                        // Additive schema: files written before FailedEntries
                        // existed simply have no failed entries (default []).
                        if (state.Entries is not null)
                        {
                            foreach (var entry in state.Entries)
                            {
                                if (entry is null || string.IsNullOrEmpty(entry.Key) ||
                                    entry.LastWriteTicks < 0 || entry.LastWriteTicks > DateTime.MaxValue.Ticks)
                                {
                                    strayStateEntries = true;
                                    continue;
                                }
                                _processed[entry.Key] = new ProcessedFile(LoadedSignature(entry.Key, entry.Length, entry.LastWriteTicks, entry.CreationTicks));
                            }
                        }

                        if (state.FailedEntries is not null)
                        {
                            foreach (var entry in state.FailedEntries)
                            {
                                if (entry is null || string.IsNullOrEmpty(entry.Key) ||
                                    entry.LastWriteTicks < 0 || entry.LastWriteTicks > DateTime.MaxValue.Ticks ||
                                    entry.FailedAtTicks < 0 || entry.FailedAtTicks > DateTime.MaxValue.Ticks)
                                {
                                    strayStateEntries = true;
                                    continue;
                                }
                                _failed[entry.Key] = new FailedFile(
                                    LoadedSignature(entry.Key, entry.Length, entry.LastWriteTicks, entry.CreationTicks),
                                    new DateTime(entry.FailedAtTicks, DateTimeKind.Utc),
                                    Math.Max(1, entry.RetryCount));
                            }
                        }
                    }

                    if (strayStateEntries)
                    {
                        _stateLoadFailed = true;
                        TryQuarantineWatchCopy(statePath, stateJson);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _stateLoadFailed = true;
                throw;
            }
            catch (Exception ex)
            {
                _stateLoadFailed = true;
                TryQuarantineWatchCopy(statePath, stateJson);
                _logger.LogWarning(ex, "Could not load watch folder state");
            }
        }
    }

    // INFRA-06: saves report success/failure to their callers. CRUD paths
    // (Create/Update/Delete/SetEnabled) check the result, roll back the
    // in-memory change, and throw on failure - a latched refusal or a write
    // error is never silent success. Scan-internal callers may ignore the
    // result (the failure is still logged here). Cancellation is failure,
    // not a swallowed success.
    private async Task<bool> SaveRulesAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            if (_rulesLoadFailed)
            {
                _logger.LogError("Refusing to save watch rules: watch-folders.json failed to load in this process; the original file is left untouched (see any .bad- quarantine copy).");
                return false;
            }

            List<WatchFolderRule> snapshot;
            lock (_rulesLock) snapshot = _rules.Select(rule => rule.Clone()).ToList();
            // The serializer is external code and runs outside _rulesLock
            // (BUG-2 audit); _saveGate is still held here, so snapshot/write
            // ordering against other saves is unchanged.
            var document = new RulesDocument
            {
                Rules = snapshot.Select(rule => new PersistedRule
                {
                    Id = rule.Id,
                    Name = rule.Name,
                    InputDirectory = rule.InputDirectory,
                    OutputDirectory = rule.OutputDirectory,
                    UseInputFolderAsOutput = rule.UseInputFolderAsOutput,
                    IncludeSubdirectories = rule.IncludeSubdirectories,
                    IgnorePreviouslyProcessed = rule.IgnorePreviouslyProcessed,
                    IsEnabled = rule.IsEnabled,
                    Operation = rule.Operation,
                    SettingsJson = _serializer.Serialize(rule.Settings),
                    CreatedAt = rule.CreatedAt,
                    LastTriggeredAt = rule.LastTriggeredAt,
                    LastError = rule.LastError
                }).ToList()
            };

            Directory.CreateDirectory(_paths.RootDirectory);
            var path = RulesPath;
            // INFRA-04: per-save unique temp so concurrent GUI/CLI saves
            // cannot tear each other's writes into one shared temp file.
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await WriteWatchTextFlushedAsync(temp, JsonSerializer.Serialize(document, JsonOptions), cancellationToken);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save watch folders");
            return false;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task<bool> SaveStateAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            if (_stateLoadFailed)
            {
                _logger.LogError("Refusing to save watch state: watch state file failed to load in this process; the original file is left untouched (see any .bad- quarantine copy).");
                return false;
            }

            StateDocument document;
            lock (_stateLock)
            {
                document = new StateDocument
                {
                    Entries = _processed.Select(entry => new StateEntry
                    {
                        Key = entry.Key,
                        Length = entry.Value.Signature.Length,
                        LastWriteTicks = entry.Value.Signature.LastWriteUtc.Ticks,
                        CreationTicks = entry.Value.Signature.CreationTimeUtc.Ticks
                    }).ToList(),
                    // Additive: old readers ignore this property; old files
                    // load with an empty list. See FailedStateEntry.
                    FailedEntries = _failed
                        .OrderBy(entry => entry.Value.FailedAtUtc)
                        .Select(entry => new FailedStateEntry
                        {
                            Key = entry.Key,
                            Length = entry.Value.Signature.Length,
                            LastWriteTicks = entry.Value.Signature.LastWriteUtc.Ticks,
                            CreationTicks = entry.Value.Signature.CreationTimeUtc.Ticks,
                            FailedAtTicks = entry.Value.FailedAtUtc.Ticks,
                            RetryCount = entry.Value.RetryCount
                        }).ToList()
                };
            }

            Directory.CreateDirectory(_paths.RootDirectory);
            var path = StatePath;
            // INFRA-04: per-save unique temp so concurrent GUI/CLI saves
            // cannot tear each other's writes into one shared temp file.
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await WriteWatchTextFlushedAsync(temp, JsonSerializer.Serialize(document, JsonOptions), cancellationToken);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save watch folder state");
            return false;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    // INFRA-12: flush to disk before the atomic move, so an acknowledged
    // watch save survives power loss (mirrors Settings/Pipeline stores).
    private static async Task WriteWatchTextFlushedAsync(string path, string content, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        await stream.WriteAsync(bytes, cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    // BUG-3: subscribers are invoked one by one, never under a lock, so a
    // throwing subscriber neither kills the watch loop nor prevents the
    // remaining subscribers from running. Call sites must not hold
    // _rulesLock/_stateLock (and Update/Delete raise after _scanGate).
    private void RaiseChanged()
    {
        var handlers = RulesChanged;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A RulesChanged subscriber threw; continuing with the remaining subscribers");
            }
        }
    }

    private string RulesPath => Path.Combine(_paths.RootDirectory, "watch-folders.json");
    private string StatePath => Path.Combine(_paths.RootDirectory, "watch-folders-state.json");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _jobs.JobChanged -= OnJobChanged;
        try { _loopCts?.Cancel(); } catch { }
        _loopCts?.Dispose();
        _scanGate.Dispose();
        _saveGate.Dispose();
    }

    // INFRA-20: creation time joins length+mtime so same-length/same-mtime
    // replacements (timestamp-preserving copies) are detected as changed.
    private readonly record struct FileSignature(long Length, DateTime LastWriteUtc, DateTime CreationTimeUtc);
    private sealed record PendingFile(FileSignature Signature, DateTime FirstSeen, int MissingScans = 0);
    private sealed record QueuedFile(string Key, FileSignature Signature);
    private sealed record FailedFile(FileSignature Signature, DateTime FailedAtUtc, int RetryCount);
    private sealed record ProcessedFile(FileSignature Signature)
    {
        public bool Matches(FileSignature signature) => Signature.Equals(signature);
    }

    private sealed class RulesDocument
    {
        public List<PersistedRule> Rules { get; set; } = [];
    }

    private sealed class PersistedRule
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string InputDirectory { get; set; } = "";
        public string OutputDirectory { get; set; } = "";
        // Additive: absent in files written before same-folder support,
        // deserializing those yields false (the previous behavior).
        public bool UseInputFolderAsOutput { get; set; }
        public bool IncludeSubdirectories { get; set; }
        public bool IgnorePreviouslyProcessed { get; set; } = true;
        public bool IsEnabled { get; set; }
        public OperationKind Operation { get; set; }
        public string SettingsJson { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? LastTriggeredAt { get; set; }
        public string? LastError { get; set; }
    }

    private sealed class StateDocument
    {
        public List<StateEntry> Entries { get; set; } = [];
        // Additive (BUG-1): absent in state files written before failed-file
        // tracking; deserializing such a file yields the default empty list,
        // and older builds simply ignore the property when reading new files.
        public List<FailedStateEntry> FailedEntries { get; set; } = [];
    }

    private sealed class StateEntry
    {
        public string Key { get; set; } = "";
        public long Length { get; set; }
        public long LastWriteTicks { get; set; }
        // INFRA-20: additive; absent (0) in pre-ctime state files - see
        // the legacy upgrade in LoadAsync.
        public long CreationTicks { get; set; }
    }

    private sealed class FailedStateEntry
    {
        public string Key { get; set; } = "";
        public long Length { get; set; }
        public long LastWriteTicks { get; set; }
        // INFRA-20: additive ctime, as in StateEntry.
        public long CreationTicks { get; set; }
        public long FailedAtTicks { get; set; }
        public int RetryCount { get; set; }
    }
}

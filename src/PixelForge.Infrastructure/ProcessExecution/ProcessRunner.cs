using System.Buffers;
using System.Diagnostics;
using System.Text;
using PixelForge.Domain.Interfaces;

namespace PixelForge.Infrastructure.ProcessExecution;

public sealed class ProcessRunner : IProcessRunner
{
    // Suppress OS loader error dialogs (e.g. missing-DLL "system error"
    // boxes from native engine binaries) for processes started on this
    // thread: failures must surface as process results, never as modal
    // dialogs stealing focus from the user. Threadpool threads keep the
    // mode for their lifetime, which is exactly what we want here.
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetThreadErrorMode(uint mode, out uint previousMode);

    private const uint SemFailCriticalErrors = 0x0001;
    private const uint SemNoOpenFileErrorBox = 0x8000;

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default) =>
        await RunStreamingAsync(request, null, null, cancellationToken);

    public async Task<ProcessResult> RunStreamingAsync(ProcessRequest request,
        Action<string>? onStdOut, Action<string>? onStdErr, CancellationToken cancellationToken = default) =>
        await RunStreamingCoreAsync(request, onStdOut, onStdErr, request.CaptureOutput, cancellationToken);

    /// <summary>
    /// Runs a process streaming each output line to the callbacks without retaining captured
    /// output (the returned result's output text/lines are empty). Existing
    /// <see cref="RunAsync"/>/<see cref="RunStreamingAsync"/> behavior is unchanged: they still
    /// honor <see cref="ProcessRequest.CaptureOutput"/> (default true) and
    /// <see cref="ProcessRequest.MaxCapturedLines"/>. A callback that must stop the process
    /// early should cancel <paramref name="cancellationToken"/>; callback exceptions are
    /// swallowed so a faulty progress consumer cannot take down process execution.
    /// </summary>
    public async Task<ProcessResult> RunStreamingUncapturedAsync(ProcessRequest request,
        Action<string>? onStdOut, Action<string>? onStdErr, CancellationToken cancellationToken = default) =>
        await RunStreamingCoreAsync(request, onStdOut, onStdErr, captureOutput: false, cancellationToken);

    private async Task<ProcessResult> RunStreamingCoreAsync(ProcessRequest request,
        Action<string>? onStdOut, Action<string>? onStdErr, bool captureOutput, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!File.Exists(request.FileName))
        {
            throw new FileNotFoundException($"The executable was not found: {request.FileName}", request.FileName);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = request.WorkingDirectory ?? Path.GetDirectoryName(request.FileName) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = request.StandardInput is not null,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in request.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (request.Environment is not null)
        {
            foreach (var (key, value) in request.Environment)
                startInfo.Environment[key] = value;
        }

        // INFRA-19: construct every fallible thing (timeout CTS, linked
        // sources, capture buffers) and validate the Timeout range BEFORE
        // Start(), so a bad Timeout throws here instead of orphaning an
        // already-running child.
        if (request.Timeout is { } requestedTimeout &&
            ((requestedTimeout < TimeSpan.Zero && requestedTimeout != Timeout.InfiniteTimeSpan) ||
             requestedTimeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1)))
        {
            throw new ArgumentOutOfRangeException(nameof(request.Timeout), requestedTimeout,
                "Timeout must be infinite, zero, or a positive duration below ~49.7 days.");
        }

        using var timeoutCts = request.Timeout is { } timeout
            ? new CancellationTokenSource(timeout)
            : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        // INFRA-15: readers run under their own linked source so they can be
        // cancelled (and their streams disposed) once the run returns.
        using var readerCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
        var readerGate = new ReaderCallbackGate();

        // Uncaptured runs feed callbacks line-by-line but retain nothing, so memory
        // stays bounded regardless of how much the process writes (one line at a time).
        var stdoutLines = captureOutput ? new BoundedLineBuffer(request.MaxCapturedLines) : BoundedLineBuffer.Discarding;
        var stderrLines = captureOutput ? new BoundedLineBuffer(request.MaxCapturedLines) : BoundedLineBuffer.Discarding;

        SetThreadErrorMode(SemFailCriticalErrors | SemNoOpenFileErrorBox, out _);

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var started = Stopwatch.StartNew();
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Could not start {Path.GetFileName(request.FileName)}.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start {Path.GetFileName(request.FileName)}: {ex.Message}", ex);
        }

        var stdoutTask = ReadStreamAsync(process.StandardOutput, stdoutLines, onStdOut, readerCts.Token, readerGate);
        var stderrTask = ReadStreamAsync(process.StandardError, stderrLines, onStdErr, readerCts.Token, readerGate);

        var stdinTimedOut = false;
        if (request.StandardInput is not null)
        {
            // BUG-4: the stdin write must participate in the same timeout/cancellation
            // as the wait below. Passing linkedCts.Token alone is not relied on (a pipe
            // write already in progress may ignore it), so race the write against the
            // linked token: on timeout/cancel, kill the tree exactly as the
            // WaitForExitAsync path does, which also unblocks the abandoned write.
            // The process is disposed at method exit, closing stdin after a kill;
            // a graceful Close() is only done on the successful-write path.
            try
            {
                var writeTask = process.StandardInput.WriteAsync(request.StandardInput.AsMemory(), linkedCts.Token);
                var timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, linkedCts.Token);
                if (await Task.WhenAny(writeTask, timeoutTask) == writeTask)
                {
                    await writeTask;
                    process.StandardInput.Close();
                }
                else
                {
                    stdinTimedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
                    TryKill(process);
                    // Observe any eventual write fault so it cannot surface as an
                    // unobserved-task exception; the kill above unblocks the pipe.
                    _ = writeTask.ContinueWith(completed => { _ = completed.Exception; }, TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
            }
            catch
            {
                // The process may have exited before consuming input.
            }
        }

        var timedOut = stdinTimedOut;
        var wasCancelled = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            wasCancelled = cancellationToken.IsCancellationRequested;
            TryKill(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Ignore; the process may already be gone.
            }
        }

        // INFRA-15: once the process has exited (or been killed and
        // re-waited), readers get a short grace to drain buffered pipe data,
        // then callbacks are gated off, the reader streams are cancelled/
        // disposed, and any still-running reader (e.g. a grandchild holding
        // the pipe open) is abandoned with its faults observed - it can no
        // longer invoke callbacks after this method returns.
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Drain grace elapsed or a reader faulted; handled below.
        }

        readerGate.Open = false;
        try { readerCts.Cancel(); } catch { }
        try { process.StandardOutput.Dispose(); } catch { }
        try { process.StandardError.Dispose(); } catch { }
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            _ = stdoutTask.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
            _ = stderrTask.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
        }

        // INFRA-15: verify the kill actually landed before the Process is
        // disposed at method exit; a tree that ignored the first kill gets
        // one more attempt plus a bounded re-wait.
        try
        {
            if (!process.HasExited)
            {
                TryKill(process);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch
        {
            // Ignore; exit code below reports -1 for an unobservable exit.
        }

        started.Stop();
        var exitCode = -1;
        try
        {
            if (process.HasExited) exitCode = process.ExitCode;
        }
        catch
        {
            // Ignore inaccessible exit code.
        }

        return new ProcessResult
        {
            ExitCode = exitCode,
            StandardOutput = stdoutLines.ToString(),
            StandardError = stderrLines.ToString(),
            StandardOutputLines = stdoutLines.Lines,
            StandardErrorLines = stderrLines.Lines,
            Duration = started.Elapsed,
            WasCancelled = wasCancelled,
            TimedOut = timedOut,
            ProcessId = process.Id
        };
    }

    // INFRA-25: bare-PID identity is not safe (PIDs are reused and there is
    // no start-time/handle validation). Zero production callers exist; the
    // methods remain only because IProcessRunner (Domain) still declares
    // them - removal is a Domain-interface HANDOFF. Do not add new callers.
    [Obsolete("Bare-PID process identity is unsafe (PID reuse); use the ProcessResult/handle from RunAsync instead.")]
    public bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    [Obsolete("Bare-PID process identity is unsafe (PID reuse); use the ProcessResult/handle from RunAsync instead.")]
    public void KillProcessTree(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may have already exited.
        }
    }

    // BUG-5: a single line is never retained beyond this many characters of
    // original content (plus a short truncation marker). Reading is chunked
    // (see below) so the cap is enforced while reading, not after a whole
    // unbounded line has already been allocated by ReadLineAsync.
    private const int MaxLineChars = BoundedLineBuffer.MaxCharsPerLine;

    // INFRA-15: shared callback gate for both readers. Set to false the
    // moment the owning Run* call begins returning; EmitLine then never
    // invokes a consumer callback again, even if this reader task is still
    // draining a pipe held open by a grandchild.
    private sealed class ReaderCallbackGate
    {
        public volatile bool Open = true;
    }

    private static async Task ReadStreamAsync(StreamReader reader, BoundedLineBuffer buffer,
        Action<string>? callback, CancellationToken cancellationToken, ReaderCallbackGate gate)
    {
        // Chunked line reader with the same terminator semantics as
        // StreamReader.ReadLine (CR, LF and CRLF all end a line) and the
        // same tail retention in BoundedLineBuffer, but memory per line is
        // capped: once MaxLineChars characters of a line are held, further
        // characters up to the terminator are counted and discarded, and the
        // emitted line ends with a marker stating how many were discarded.
        var chunk = ArrayPool<char>.Shared.Rent(4096);
        var line = new StringBuilder(Math.Min(MaxLineChars, 1024));
        var overflowChars = 0L;
        var skipNextLf = false;
        try
        {
            void EmitLine()
            {
                string text;
                if (overflowChars == 0)
                {
                    text = line.ToString();
                }
                else
                {
                    var marker = $"… [truncated {overflowChars} chars]";
                    var prefix = line.ToString();
                    var room = MaxLineChars - marker.Length;
                    if (prefix.Length > room) prefix = prefix[..room];
                    // Do not split a surrogate pair when trimming to fit the marker.
                    if (prefix.Length > 0 && char.IsHighSurrogate(prefix[^1])) prefix = prefix[..^1];
                    text = prefix + marker;
                }

                line.Clear();
                overflowChars = 0;
                buffer.Add(text);
                // INFRA-15: no callbacks after the owning call is returning.
                if (!gate.Open || cancellationToken.IsCancellationRequested) return;
                try
                {
                    callback?.Invoke(text);
                }
                catch
                {
                    // A callback failure must not take down process execution.
                }
            }

            while (true)
            {
                int read;
                try
                {
                    read = await reader.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (read == 0) break;
                for (var i = 0; i < read; i++)
                {
                    var ch = chunk[i];
                    if (skipNextLf)
                    {
                        skipNextLf = false;
                        if (ch == '\n') continue;
                    }

                    if (ch == '\r')
                    {
                        EmitLine();
                        skipNextLf = true;
                    }
                    else if (ch == '\n')
                    {
                        EmitLine();
                    }
                    else if (line.Length < MaxLineChars)
                    {
                        line.Append(ch);
                    }
                    else
                    {
                        overflowChars++;
                    }
                }
            }

            // EOF: emit a final unterminated line only if content (or an
            // over-long segment) is pending, matching ReadLineAsync: a stream
            // ending exactly at a terminator yields no extra empty line.
            if (line.Length > 0 || overflowChars > 0) EmitLine();
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chunk);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore.
        }
    }

    private sealed class BoundedLineBuffer
    {
        // Shared discarding instance: stateless when _maxLines is 0 (Add is a
        // no-op), so concurrent stdout/stderr readers may safely share it.
        public static readonly BoundedLineBuffer Discarding = new(0);

        // BUG-5: cap on retained characters per line (64 Ki chars). The
        // chunked reader enforces this while reading; Add re-enforces it
        // defensively so total retained output stays bounded by
        // maxLines * MaxCharsPerLine (plus short markers) in all paths.
        public const int MaxCharsPerLine = 64 * 1024;

        // INFRA-16: infrastructure ceilings. Captured lines are clamped to
        // 10k regardless of the caller's request (this automatically bounds
        // e.g. FFprobe's 200k-line request), and total retained characters
        // per stream are capped so line-count x line-length can never grow
        // without bound.
        public const int MaxCapturedLinesCeiling = 10_000;
        public const int MaxTotalChars = 4 * 1024 * 1024;

        private readonly int _maxLines;
        private readonly Queue<string> _queue = new();
        private long _truncatedLines;
        private long _retainedChars;

        public BoundedLineBuffer(int maxLines)
        {
            // 0 is the explicit discard mode used by uncaptured streaming;
            // captured buffers keep the historical minimum of 10 lines and
            // are clamped to the infrastructure ceiling (INFRA-16).
            _maxLines = maxLines == 0 ? 0 : Math.Clamp(maxLines, 10, MaxCapturedLinesCeiling);
        }

        // Count of lines truncated by Add's defensive cap. Incremental
        // truncation during reading is counted in the emitted marker text
        // (discarded-char count); ProcessResult has no field for either, and
        // adding one would change the domain contract, so neither surfaces.
        public long TruncatedLines
        {
            get { lock (_queue) return _truncatedLines; }
        }

        public void Add(string line)
        {
            if (_maxLines == 0) return;
            lock (_queue)
            {
                if (line.Length > MaxCharsPerLine)
                {
                    _truncatedLines++;
                    line = line[..MaxCharsPerLine];
                    if (line.Length > 0 && char.IsHighSurrogate(line[^1])) line = line[..^1];
                }

                _queue.Enqueue(line);
                _retainedChars += line.Length;
                while (_queue.Count > _maxLines)
                {
                    _retainedChars -= _queue.Dequeue().Length;
                }

                // INFRA-16: total-char budget - drop oldest lines until the
                // retained text fits, keeping at least the newest line.
                while (_queue.Count > 1 && _retainedChars > MaxTotalChars)
                {
                    _retainedChars -= _queue.Dequeue().Length;
                }
            }
        }

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_queue) return _queue.ToList();
            }
        }

        public override string ToString()
        {
            lock (_queue) return string.Join(Environment.NewLine, _queue);
        }
    }
}

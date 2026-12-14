using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Interfaces;

namespace PixelForge.Infrastructure.Logging;

public sealed class FileLogger : IAppLogger, ILoggerProvider, IDisposable
{
    private readonly Channel<LogEntry> _channel;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _writerTask;
    private readonly object _stateLock = new();
    // Serializes sequence assignment + enqueue so writer-side sequence gaps
    // accurately reflect DropOldest losses (see WriteLoopAsync).
    private readonly object _enqueueLock = new();
    private const int ChannelCapacity = 20_000;
    // INFRA-17: size-based rotation (the date roll alone let a runaway
    // logger fill the disk within a day). The live file is capped at
    // MaxLogFileSizeBytes; on rotation it shifts to .1.log, .2.log, ... up
    // to MaxRotatedBackupsPerDay retained backups for that day (the oldest
    // is deleted), then a fresh live file is opened. CleanupOldLogs already
    // matches these names (pixelforge-*.log).
    private const long MaxLogFileSizeBytes = 10 * 1024 * 1024;
    private const int MaxRotatedBackupsPerDay = 5;
    private long _nextSequence;
    private volatile LogLevel _minimumLevel = LogLevel.Information;
    private string _logDirectory;
    private bool _disposed;

    /// <summary>
    /// X-14: when true (the default), absolute paths in log lines and
    /// exception text are reduced to their file-name leaf before writing,
    /// so a log attached to a bug report does not leak the user profile
    /// or full media paths. Set PIXELFORGE_LOG_FULL_PATHS=1 (or this
    /// property) to keep full local paths for debugging.
    /// </summary>
    public bool RedactPaths { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("PIXELFORGE_LOG_FULL_PATHS"), "1", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Environment.GetEnvironmentVariable("PIXELFORGE_LOG_FULL_PATHS"), "true", StringComparison.OrdinalIgnoreCase);

    public FileLogger(string logDirectory)
    {
        _logDirectory = logDirectory;
        Directory.CreateDirectory(_logDirectory);
        _channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    public string LogDirectory => _logDirectory;

    public void Initialize(string logDirectory, string minimumLevel)
    {
        lock (_stateLock)
        {
            _logDirectory = logDirectory;
            Directory.CreateDirectory(_logDirectory);
        }

        SetMinimumLevel(minimumLevel);
        CleanupOldLogs();
    }

    public void SetMinimumLevel(string level)
    {
        _minimumLevel = Enum.TryParse<LogLevel>(level, ignoreCase: true, out var parsed)
            ? parsed
            : LogLevel.Information;
    }

    public ILogger CreateLogger(string categoryName) => new CategoryLogger(this, categoryName);

    public void LogInformation(string message, params object?[] args) =>
        Write(LogLevel.Information, "PixelForge", message, args, null);

    public void LogWarning(string message, params object?[] args) =>
        Write(LogLevel.Warning, "PixelForge", message, args, null);

    public void LogError(Exception? exception, string message, params object?[] args) =>
        Write(LogLevel.Error, "PixelForge", message, args, exception);

    internal bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _minimumLevel;

    internal void Write(LogLevel level, string category, string message, object?[] args, Exception? exception)
    {
        if (!IsEnabled(level)) return;
        var text = args.Length > 0 ? SafeFormat(message, args) : message;
        lock (_enqueueLock)
        {
            var sequence = ++_nextSequence;
            var entry = new LogEntry(DateTimeOffset.Now, level, category, text, exception, sequence);
            _channel.Writer.TryWrite(entry);
        }
    }

    private static string SafeFormat(string message, object?[] args)
    {
        try
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, message, args);
        }
        catch
        {
            return message;
        }
    }

    // Live log file deliberately keeps full paths and exception stacks for
    // local debugging (B10 decision); only the shareable diagnostics report
    // is redacted (see SystemDiagnosticsService.RedactReport, report only).
    private async Task WriteLoopAsync()
    {
        StreamWriter? writer = null;
        DateOnly? currentDate = null;
        string? writerDirectory = null;

        long currentFileBytes = 0;
        long expectedSequence = 1;
        // INFRA-17: entries lost to writer faults since the last successful
        // reopen; reported in the best-effort recovery marker so the loss is
        // visible instead of silent.
        long droppedDueToWriterFaults = 0;
        try
        {
            await foreach (var entry in _channel.Reader.ReadAllAsync(_shutdown.Token))
            {
                var date = DateOnly.FromDateTime(entry.Timestamp.LocalDateTime);
                var logDirectory = _logDirectory;
                var line = MaybeRedact($"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{LevelText(entry.Level)}] {entry.Category}: {entry.Message}");
                var exceptionText = entry.Exception is null ? null : MaybeRedact(entry.Exception.ToString());
                var entryBytes = System.Text.Encoding.UTF8.GetByteCount(line) + 2
                    + (exceptionText is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(exceptionText) + 2);
                try
                {
                    // B12: also roll when Initialize changed the directory, not
                    // only on date change, or the open writer keeps the old path.
                    if (writer is null || currentDate != date
                        || !string.Equals(writerDirectory, logDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        writer?.Dispose();
                        var path = Path.Combine(logDirectory, $"pixelforge-{date:yyyyMMdd}.log");
                        writer = OpenLogWriter(path, out currentFileBytes);

                        currentDate = date;
                        writerDirectory = logDirectory;
                    }

                    // INFRA-17: size rotation. Checked before writing so the
                    // live file does not grow past the cap by a whole entry
                    // per check; a single oversized entry to an empty file is
                    // still written whole and rotated before the next entry.
                    if (currentFileBytes > 0 && currentFileBytes + entryBytes > MaxLogFileSizeBytes)
                    {
                        writer.Dispose();
                        writer = null;
                        RotateLogFiles(logDirectory, date);
                        var path = Path.Combine(logDirectory, $"pixelforge-{date:yyyyMMdd}.log");
                        writer = OpenLogWriter(path, out currentFileBytes);

                        currentDate = date;
                        writerDirectory = logDirectory;
                    }

                    // B11: a sequence gap means DropOldest discarded entries
                    // while the bounded channel was full. Emit one warning per
                    // gap (when surviving entries resume), before this entry.
                    if (entry.Sequence > expectedSequence)
                    {
                        var dropped = entry.Sequence - expectedSequence;
                        var marker = $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [WRN] {nameof(FileLogger)}: Dropped {dropped:N0} log entries because the log channel was full ({ChannelCapacity:N0} entries).";
                        try
                        {
                            await writer.WriteLineAsync(MaybeRedact(marker));
                            currentFileBytes += System.Text.Encoding.UTF8.GetByteCount(marker) + 2;
                        }
                        catch
                        {
                            // Warning is best-effort; the entry below is still attempted.
                        }
                    }

                    if (entry.Sequence >= expectedSequence)
                        expectedSequence = entry.Sequence + 1;

                    await writer.WriteLineAsync(line);
                    currentFileBytes += System.Text.Encoding.UTF8.GetByteCount(line) + 2;
                    if (exceptionText is not null)
                    {
                        await writer.WriteLineAsync(exceptionText);
                        currentFileBytes += System.Text.Encoding.UTF8.GetByteCount(exceptionText) + 2;
                    }
                }
                catch (Exception ex)
                {
                    // INFRA-17: file logging must never crash the application,
                    // but a faulted writer must not be kept silently eating
                    // entries until the next date/directory roll. Drop this
                    // entry, attempt to reopen the writer exactly once, and
                    // leave a best-effort marker carrying the drop count. If
                    // the reopen also fails the writer stays null, so the
                    // next entry retries the open (and still counts its loss).
                    droppedDueToWriterFaults++;
                    var dropped = droppedDueToWriterFaults;
                    try { writer?.Dispose(); } catch { }
                    writer = null;
                    try
                    {
                        var path = Path.Combine(logDirectory, $"pixelforge-{date:yyyyMMdd}.log");
                        writer = OpenLogWriter(path, out currentFileBytes);

                        currentDate = date;
                        writerDirectory = logDirectory;
                        var marker = $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} [WRN] {nameof(FileLogger)}: Log writer fault recovered after dropping {dropped:N0} {(dropped == 1 ? "entry" : "entries")} due to write faults. Last error: {ex.Message}";
                        await writer.WriteLineAsync(MaybeRedact(marker));
                        currentFileBytes += System.Text.Encoding.UTF8.GetByteCount(marker) + 2;
                        droppedDueToWriterFaults = 0;
                    }
                    catch
                    {
                        try { writer?.Dispose(); } catch { }
                        writer = null;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        finally
        {
            try
            {
                writer?.Dispose();
            }
            catch
            {
                // Ignore.
            }
        }
    }

    private static StreamWriter OpenLogWriter(string path, out long existingBytes)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        existingBytes = File.Exists(path) ? new FileInfo(path).Length : 0;
        return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            System.Text.Encoding.UTF8)
        {
            AutoFlush = true
        };
    }

    // INFRA-17: shift today's files main -> .1 -> .2 -> ... retaining at
    // most MaxRotatedBackupsPerDay backups; the oldest backup is deleted.
    private static void RotateLogFiles(string logDirectory, DateOnly date)
    {
        var baseName = $"pixelforge-{date:yyyyMMdd}";
        var oldest = Path.Combine(logDirectory, $"{baseName}.{MaxRotatedBackupsPerDay}.log");
        if (File.Exists(oldest)) File.Delete(oldest);
        for (var i = MaxRotatedBackupsPerDay - 1; i >= 1; i--)
        {
            var source = Path.Combine(logDirectory, $"{baseName}.{i}.log");
            var destination = Path.Combine(logDirectory, $"{baseName}.{i + 1}.log");
            if (File.Exists(source)) File.Move(source, destination, overwrite: true);
        }

        var main = Path.Combine(logDirectory, $"{baseName}.log");
        if (File.Exists(main))
            File.Move(main, Path.Combine(logDirectory, $"{baseName}.1.log"), overwrite: true);
    }
    // X-14: absolute Windows/UNC paths collapse to their leaf name.
    // Trailing punctuation is preserved so sentence/log structure stays
    // readable (e.g. "...File.cs:line 12" keeps its ":line" suffix via
    // the leaf, and a trailing comma stays a comma).
    private string MaybeRedact(string text)
    {
        if (!RedactPaths || string.IsNullOrEmpty(text)) return text;
        var redacted = Regex.Replace(text, @"[A-Za-z]:\\[^\s""'<>|]+", match => LeafName(match.Value));
        redacted = Regex.Replace(redacted, @"\\\\[^\s""'<>|]+", match => LeafName(match.Value));
        return redacted;
    }

    private static string LeafName(string path)
    {
        var suffix = "";
        var end = path.Length;
        while (end > 0 && ",;:)".IndexOf(path[end - 1]) >= 0 && !path[..end].EndsWith(".cs:line", StringComparison.Ordinal))
        {
            // Keep a trailing ":line N" style suffix attached to the leaf:
            // only strip sentence punctuation that cannot be part of a
            // file name or its :line suffix.
            if (path[end - 1] == ':') break;
            suffix = path[end - 1] + suffix;
            end--;
        }

        var trimmed = path[..end];
        var leaf = trimmed;
        var cut = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        if (cut >= 0 && cut < trimmed.Length - 1) leaf = trimmed[(cut + 1)..];
        return leaf + suffix;
    }

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "???"
    };

    private void CleanupOldLogs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-14);
            foreach (var file in Directory.EnumerateFiles(_logDirectory, "pixelforge-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    public void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Writer.TryComplete();
        try
        {
            // B11: drain first. Completing the channel lets the writer flush
            // already-queued entries without the shutdown token cancelling
            // enumeration mid-drain and losing final lines. Only if the drain
            // exceeds the bound (e.g. stuck IO) do we cancel, then wait a
            // bounded final interval. Shutdown therefore remains bounded
            // (normally it returns as soon as the queue is drained).
            if (!_writerTask.Wait(TimeSpan.FromSeconds(5)))
            {
                _shutdown.Cancel();
                _writerTask.Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch
        {
            // Ignore.
        }
    }

    public void Dispose()
    {
        Shutdown();
        _shutdown.Dispose();
    }

    private sealed record LogEntry(DateTimeOffset Timestamp, LogLevel Level, string Category, string Message, Exception? Exception, long Sequence);

    private sealed class CategoryLogger : ILogger
    {
        private readonly FileLogger _owner;
        private readonly string _category;

        public CategoryLogger(FileLogger owner, string category)
        {
            _owner = owner;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => _owner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            _owner.Write(logLevel, _category, formatter(state, exception), [], exception);
        }
    }
}

using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Persistence;

public sealed class HistoryRepository : IHistoryRepository
{
    // v3 (from v2): CreatedAt values rewritten to UTC-normalized round-trip text
    // (one-time migration in Initialize) + IX_History_JobId_ItemId index for import.
    private const int CurrentSchemaVersion = 3;
    private const int MaxImportEntries = 100_000;

    private readonly SqliteDatabase _database;
    private readonly ILogger<HistoryRepository> _logger;
    private readonly object _initializationLock = new();
    private Task? _initializationTask;

    public HistoryRepository(SqliteDatabase database, ILogger<HistoryRepository> logger)
    {
        _database = database;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Task task;
        lock (_initializationLock)
        {
            // Single-flight: concurrent callers share the in-flight initialization task.
            task = _initializationTask ??= InitializeCoreAsync();
        }

        try
        {
            await task.WaitAsync(cancellationToken);
        }
        catch
        {
            // B3: never cache a faulted/cancelled initialization task for the process
            // lifetime. Clear it (only if it is still the cached one) so the next call
            // retries, then surface the original exception to this caller. Cancelling
            // this caller's WaitAsync does not fault the underlying task, so a caller-
            // token cancellation alone does not clear the cache.
            if (task.IsFaulted || task.IsCanceled)
            {
                lock (_initializationLock)
                {
                    if (ReferenceEquals(_initializationTask, task))
                        _initializationTask = null;
                }
            }

            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        await _database.InitializeAsync(CancellationToken.None);
        var normalizedCreatedAtRows = 0;
        await _database.WriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS History (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    JobId TEXT NOT NULL,
                    ItemId TEXT NOT NULL,
                    Operation INTEGER NOT NULL,
                    Title TEXT NOT NULL,
                    InputPath TEXT NULL,
                    OutputPath TEXT NULL,
                    InputFileName TEXT NULL,
                    OutputFileName TEXT NULL,
                    InputBytes INTEGER NOT NULL DEFAULT 0,
                    OutputBytes INTEGER NULL,
                    FormatId TEXT NULL,
                    SettingsJson TEXT NULL,
                    DurationMs REAL NOT NULL DEFAULT 0,
                    Status INTEGER NOT NULL,
                    Error TEXT NULL,
                    ErrorDetails TEXT NULL,
                    ErrorCategory TEXT NULL,
                    EngineLog TEXT NULL,
                    WarningsJson TEXT NULL,
                    RequestedProvider TEXT NULL,
                    ActualProvider TEXT NULL,
                    FallbackReason TEXT NULL,
                    RuntimeVersion TEXT NULL,
                    ModelId TEXT NULL,
                    CreatedAt TEXT NOT NULL,
                    VerificationSummary TEXT NULL,
                    PipelineId TEXT NULL,
                    PipelineName TEXT NULL,
                    PipelineStep INTEGER NOT NULL DEFAULT 0,
                    PipelineStepCount INTEGER NOT NULL DEFAULT 0
                );
                """;
            await command.ExecuteNonQueryAsync(CancellationToken.None);

            foreach (var (name, definition) in new[]
                     {
                         ("ErrorDetails", "TEXT NULL"),
                         ("ErrorCategory", "TEXT NULL"),
                         ("EngineLog", "TEXT NULL"),
                         ("WarningsJson", "TEXT NULL"),
                         ("RequestedProvider", "TEXT NULL"),
                         ("ActualProvider", "TEXT NULL"),
                         ("FallbackReason", "TEXT NULL"),
                         ("RuntimeVersion", "TEXT NULL"),
                         ("ModelId", "TEXT NULL"),
                         ("PipelineId", "TEXT NULL"),
                         ("PipelineName", "TEXT NULL"),
                         ("PipelineStep", "INTEGER NOT NULL DEFAULT 0"),
                         ("PipelineStepCount", "INTEGER NOT NULL DEFAULT 0")
                     })
                await EnsureColumnAsync(connection, transaction, name, definition, CancellationToken.None);

            // INFRA-18: one identity rule for (JobId, ItemId): keep the
            // earliest row, drop later duplicates (AddAsync previously
            // inserted unconditionally while Import deduped), then enforce
            // it with a unique index so racing writers cannot re-duplicate.
            await using (var dedupe = connection.CreateCommand())
            {
                dedupe.Transaction = transaction;
                dedupe.CommandText = """
                    DELETE FROM History
                    WHERE Id NOT IN (SELECT MIN(Id) FROM History GROUP BY JobId, ItemId);
                    DROP INDEX IF EXISTS IX_History_JobId_ItemId;
                    """;
                await dedupe.ExecuteNonQueryAsync(CancellationToken.None);
            }

            await using var indexes = connection.CreateCommand();
            indexes.Transaction = transaction;
            indexes.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_History_CreatedAt ON History(CreatedAt DESC);
                CREATE INDEX IF NOT EXISTS IX_History_Operation ON History(Operation);
                CREATE INDEX IF NOT EXISTS IX_History_FileName ON History(InputFileName);
                CREATE INDEX IF NOT EXISTS IX_History_Status ON History(Status);
                CREATE INDEX IF NOT EXISTS IX_History_FormatId ON History(FormatId);
                CREATE INDEX IF NOT EXISTS IX_History_ModelId ON History(ModelId);
                CREATE UNIQUE INDEX IF NOT EXISTS UX_History_JobId_ItemId ON History(JobId, ItemId);
                """;
            await indexes.ExecuteNonQueryAsync(CancellationToken.None);

            // B5 migration (schema v2 -> v3), additive and one-time, inside this same
            // transaction: rewrite stored CreatedAt text to UTC-normalized round-trip
            // form so lexical TEXT ordering/comparison in SQL becomes chronological.
            // Existing rows parse with their original offset (DateTimeOffset.TryParse
            // handles both offset-bearing and UTC forms); unparseable rows are left
            // untouched. Gated on user_version so it runs once; a downgrade to older
            // code (which resets user_version to 2) simply re-runs it as a no-op for
            // already-UTC rows. A failure rolls back the whole initialization.
            var userVersion = 0;
            await using (var versionCommand = connection.CreateCommand())
            {
                versionCommand.Transaction = transaction;
                versionCommand.CommandText = "PRAGMA user_version;";
                userVersion = Convert.ToInt32(
                    await versionCommand.ExecuteScalarAsync(CancellationToken.None), CultureInfo.InvariantCulture);
            }

            if (userVersion < CurrentSchemaVersion)
            {
                var rewrites = new List<(long Id, string CreatedAt)>();
                await using (var read = connection.CreateCommand())
                {
                    read.Transaction = transaction;
                    read.CommandText = "SELECT Id, CreatedAt FROM History;";
                    await using var reader = await read.ExecuteReaderAsync(CancellationToken.None);
                    while (await reader.ReadAsync(CancellationToken.None))
                    {
                        var id = reader.GetInt64(0);
                        var stored = reader.IsDBNull(1) ? null : reader.GetString(1);
                        if (stored is not null
                            && DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind, out var parsed))
                        {
                            var normalized = parsed.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                            if (!string.Equals(normalized, stored, StringComparison.Ordinal))
                                rewrites.Add((id, normalized));
                        }
                    }
                }

                foreach (var (id, normalized) in rewrites)
                {
                    await using var update = connection.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = "UPDATE History SET CreatedAt = $created WHERE Id = $id;";
                    update.Parameters.AddWithValue("$created", normalized);
                    update.Parameters.AddWithValue("$id", id);
                    await update.ExecuteNonQueryAsync(CancellationToken.None);
                }

                normalizedCreatedAtRows = rewrites.Count;

                await using var setVersion = connection.CreateCommand();
                setVersion.Transaction = transaction;
                // CurrentSchemaVersion is a compile-time int constant; safe to inline.
                setVersion.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
                await setVersion.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }, CancellationToken.None);
        if (normalizedCreatedAtRows > 0)
            _logger.LogInformation(
                "History schema migration to {Schema} normalized {Count} CreatedAt values to UTC",
                CurrentSchemaVersion, normalizedCreatedAtRows);
        _logger.LogInformation("History database initialized at schema {Schema}", CurrentSchemaVersion);
    }

    public async Task<long> AddAsync(HistoryEntry entry, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return await _database.WriteAsync(async (connection, transaction) =>
        {
            // INFRA-18: upsert-ignore on (JobId, ItemId) - re-recording the
            // same item (e.g. a retry attempt) returns the existing row id
            // instead of duplicating, matching Import's identity rule.
            var inserted = await InsertAsync(connection, transaction, entry, cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = inserted
                ? "SELECT last_insert_rowid();"
                : "SELECT Id FROM History WHERE JobId=$jobId AND ItemId=$itemId;";
            if (!inserted)
            {
                command.Parameters.AddWithValue("$jobId", entry.JobId.ToString("D"));
                command.Parameters.AddWithValue("$itemId", entry.ItemId.ToString("D"));
            }
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<HistoryEntry>> GetRecentAsync(int limit = 200, string? search = null,
        OperationKind? operation = null, CancellationToken cancellationToken = default) =>
        await QueryAsync(new HistoryQuery { Limit = limit, Search = search, Operation = operation }, cancellationToken);

    public async Task<IReadOnlyList<HistoryEntry>> QueryAsync(HistoryQuery query,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var limit = Math.Clamp(query.Limit, 1, MaxImportEntries);
        return await _database.ReadAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            var conditions = new List<string>();
            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                conditions.Add("""
                    (Title LIKE $search ESCAPE '\' OR InputFileName LIKE $search ESCAPE '\' OR OutputFileName LIKE $search ESCAPE '\' OR
                     InputPath LIKE $search ESCAPE '\' OR Error LIKE $search ESCAPE '\' OR ErrorDetails LIKE $search ESCAPE '\' OR
                     ModelId LIKE $search ESCAPE '\' OR RequestedProvider LIKE $search ESCAPE '\' OR ActualProvider LIKE $search ESCAPE '\')
                    """);
                command.Parameters.AddWithValue("$search", $"%{EscapeLike(query.Search.Trim())}%");
            }

            if (query.Operation is not null)
            {
                conditions.Add("Operation=$operation");
                command.Parameters.AddWithValue("$operation", (int)query.Operation.Value);
            }

            if (query.Status is not null)
            {
                conditions.Add("Status=$status");
                command.Parameters.AddWithValue("$status", (int)query.Status.Value);
            }

            if (!string.IsNullOrWhiteSpace(query.FormatId))
            {
                conditions.Add("FormatId=$formatId");
                command.Parameters.AddWithValue("$formatId", query.FormatId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(query.ModelId))
            {
                conditions.Add("ModelId LIKE $modelId ESCAPE '\'");
                command.Parameters.AddWithValue("$modelId", $"%{EscapeLike(query.ModelId.Trim())}%");
            }

            if (!string.IsNullOrWhiteSpace(query.Provider))
            {
                conditions.Add("(RequestedProvider LIKE $provider ESCAPE '\' OR ActualProvider LIKE $provider ESCAPE '\')");
                command.Parameters.AddWithValue("$provider", $"%{EscapeLike(query.Provider.Trim())}%");
            }

            if (query.From is not null)
            {
                conditions.Add("CreatedAt >= $from");
                command.Parameters.AddWithValue("$from", query.From.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            }

            if (query.To is not null)
            {
                conditions.Add("CreatedAt <= $to");
                command.Parameters.AddWithValue("$to", query.To.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            }

            var where = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
            command.CommandText = $"SELECT * FROM History {where} ORDER BY CreatedAt DESC, Id DESC LIMIT $limit";
            command.Parameters.AddWithValue("$limit", limit);
            var entries = new List<HistoryEntry>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // INFRA-18: per-row isolation - one corrupt row (bad Guid,
                // unexpected type) is logged and skipped, never failing
                // the whole query/export; the row stays in the database.
                try
                {
                    entries.Add(ReadEntry(reader));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Skipping unreadable history row; database row preserved");
                }
            }
            return (IReadOnlyList<HistoryEntry>)entries;
        }, cancellationToken);
    }

    public async Task<HistoryExportDocument> ExportAsync(HistoryQuery query, string appVersion,
        CancellationToken cancellationToken = default)
    {
        var entries = await QueryAsync(query with { Limit = Math.Clamp(query.Limit, 1, MaxImportEntries) }, cancellationToken);
        return new HistoryExportDocument
        {
            SchemaVersion = 1,
            AppVersion = appVersion,
            ExportedAt = DateTimeOffset.Now,
            Entries = entries
        };
    }

    public async Task<HistoryImportResult> ImportAsync(HistoryExportDocument document,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        if (document.SchemaVersion != 1)
            return new HistoryImportResult
            {
                Invalid = document.Entries.Count,
                Warnings = [$"Unsupported history schema version {document.SchemaVersion}. Expected 1."]
            };

        if (document.Entries.Count > MaxImportEntries)
            return new HistoryImportResult
            {
                Invalid = document.Entries.Count,
                Warnings = [$"Import contains {document.Entries.Count} records; the maximum is {MaxImportEntries}."]
            };

        return await _database.WriteAsync(async (connection, transaction) =>
        {
            // B7: load existing (JobId, ItemId) keys once for the whole import
            // instead of an unindexed COUNT(*) per row (O(n^2) at 100k rows).
            // Keys inserted below are added to the set, so duplicates within the
            // import file itself are also skipped, as before. The additive
            // IX_History_JobId_ItemId index created in Initialize additionally
            // bounds any other (JobId, ItemId) lookups.
            var existingKeys = new HashSet<(string JobId, string ItemId)>();
            await using (var loadKeys = connection.CreateCommand())
            {
                loadKeys.Transaction = transaction;
                loadKeys.CommandText = "SELECT JobId, ItemId FROM History;";
                await using var reader = await loadKeys.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    try
                    {
                        if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                            existingKeys.Add((reader.GetString(0), reader.GetString(1)));
                    }
                    catch (Exception ex)
                    {
                        // INFRA-18: one malformed key row must not abort the import.
                        _logger.LogWarning(ex, "Skipping unreadable history key row during import");
                    }
                }
            }

            var imported = 0;
            var skipped = 0;
            var invalid = 0;
            var warnings = new List<string>();
            foreach (var entry in document.Entries)
            {
                var error = ValidateImportEntry(entry);
                if (error is not null)
                {
                    invalid++;
                    if (warnings.Count < 20) warnings.Add(error);
                    continue;
                }

                var key = (entry.JobId.ToString("D"), entry.ItemId.ToString("D"));
                if (!existingKeys.Add(key))
                {
                    skipped++;
                    continue;
                }

                await InsertAsync(connection, transaction, entry, cancellationToken);
                imported++;
            }

            return new HistoryImportResult
            {
                Imported = imported,
                Skipped = skipped,
                Invalid = invalid,
                Warnings = warnings
            };
        }, cancellationToken);
    }

    public async Task<HistoryEntry?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return await _database.ReadAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM History WHERE Id=$id";
            command.Parameters.AddWithValue("$id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            try
            {
                return ReadEntry(reader);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "History row {HistoryId} could not be read; treating as missing", id);
                return null;
            }
        }, cancellationToken);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await _database.WriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM History";
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }, cancellationToken);
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return await _database.WriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM History WHERE CreatedAt < $cutoff";
            command.Parameters.AddWithValue("$cutoff", cutoff.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<int> TrimAsync(int maxEntries, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        maxEntries = Math.Max(1, maxEntries);
        return await _database.WriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM History
                WHERE Id NOT IN (SELECT Id FROM History ORDER BY CreatedAt DESC, Id DESC LIMIT $max)
                """;
            command.Parameters.AddWithValue("$max", maxEntries);
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return await _database.ReadAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM History";
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }, cancellationToken);
    }

    private static async Task EnsureColumnAsync(SqliteConnection connection, SqliteTransaction transaction,
        string name, string definition, CancellationToken cancellationToken)
    {
        var exists = false;
        await using (var info = connection.CreateCommand())
        {
            info.Transaction = transaction;
            info.CommandText = "PRAGMA table_info(History);";
            await using var reader = await info.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (exists) return;
        await using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = $"ALTER TABLE History ADD COLUMN {name} {definition};";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    // INFRA-18: INSERT OR IGNORE against UX_History_JobId_ItemId; returns
    // true when a row was actually inserted (false = duplicate ignored).
    private static async Task<bool> InsertAsync(SqliteConnection connection, SqliteTransaction transaction,
        HistoryEntry entry, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO History (JobId, ItemId, Operation, Title, InputPath, OutputPath, InputFileName,
                OutputFileName, InputBytes, OutputBytes, FormatId, SettingsJson, DurationMs, Status, Error,
                ErrorDetails, ErrorCategory, EngineLog, WarningsJson, RequestedProvider, ActualProvider,
                FallbackReason, RuntimeVersion, ModelId, CreatedAt, VerificationSummary,
                PipelineId, PipelineName, PipelineStep, PipelineStepCount)
            VALUES ($jobId, $itemId, $operation, $title, $input, $output, $inputName, $outputName,
                $inputBytes, $outputBytes, $format, $settings, $duration, $status, $error, $errorDetails,
                $errorCategory, $engineLog, $warnings, $requestedProvider, $actualProvider, $fallback,
                $runtime, $model, $created, $verification,
                $pipelineId, $pipelineName, $pipelineStep, $pipelineStepCount);
            """;
        command.Parameters.AddWithValue("$jobId", entry.JobId.ToString("D"));
        command.Parameters.AddWithValue("$itemId", entry.ItemId.ToString("D"));
        command.Parameters.AddWithValue("$operation", (int)entry.Operation);
        command.Parameters.AddWithValue("$title", entry.Title);
        command.Parameters.AddWithValue("$input", (object?)entry.InputPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$output", (object?)entry.OutputPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$inputName", (object?)entry.InputFileName ?? DBNull.Value);
        command.Parameters.AddWithValue("$outputName", (object?)entry.OutputFileName ?? DBNull.Value);
        command.Parameters.AddWithValue("$inputBytes", entry.InputBytes);
        command.Parameters.AddWithValue("$outputBytes", (object?)entry.OutputBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$format", (object?)entry.FormatId ?? DBNull.Value);
        command.Parameters.AddWithValue("$settings", (object?)entry.SettingsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$duration", entry.DurationMs);
        command.Parameters.AddWithValue("$status", (int)entry.Status);
        command.Parameters.AddWithValue("$error", (object?)entry.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$errorDetails", (object?)entry.ErrorDetails ?? DBNull.Value);
        command.Parameters.AddWithValue("$errorCategory", (object?)entry.ErrorCategory ?? DBNull.Value);
        command.Parameters.AddWithValue("$engineLog", (object?)entry.EngineLog ?? DBNull.Value);
        command.Parameters.AddWithValue("$warnings", (object?)entry.WarningsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$requestedProvider", (object?)entry.RequestedProvider ?? DBNull.Value);
        command.Parameters.AddWithValue("$actualProvider", (object?)entry.ActualProvider ?? DBNull.Value);
        command.Parameters.AddWithValue("$fallback", (object?)entry.FallbackReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$runtime", (object?)entry.RuntimeVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$model", (object?)entry.ModelId ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", entry.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$verification", (object?)entry.VerificationSummary ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipelineId", (object?)entry.PipelineId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipelineName", (object?)entry.PipelineName ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipelineStep", entry.PipelineStep);
        command.Parameters.AddWithValue("$pipelineStepCount", entry.PipelineStepCount);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    // INFRA-18: escape LIKE wildcards in user search text so '%'/'_'/'\'
    // are matched literally (paired with ESCAPE '\' in the LIKE clauses).
    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    // X-01: imported history must never name a shell-executable/script file
    // as an input/output: the UI "open output" sink shells the recorded path,
    // so a crafted import re-arms code execution on a later click. Mirrors
    // SafeFileOpen's denylist in the presentation layer.
    private static readonly HashSet<string> UnsafeImportExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".lnk", ".msi", ".msp",
        ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".jar",
        ".dll", ".sys", ".drv", ".ocx", ".cpl", ".inf", ".reg", ".scf", ".gadget",
        ".url", ".application", ".jnlp", ".sct", ".website"
    };

    private static bool IsUnsafeImportedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Contains("://", StringComparison.Ordinal)) return true;
        if (!Path.IsPathFullyQualified(path)) return true;
        if (path.IndexOf(':', 2) >= 0) return true; // drive colon only; no NTFS streams
        // R-01: Win32 strips trailing dots/spaces, so judge the effective
        // extension ("payload.exe." is an executable to the shell).
        var effective = path.Trim().TrimEnd('.', ' ');
        return UnsafeImportExtensions.Contains(Path.GetExtension(effective));
    }

    private static string? ValidateImportEntry(HistoryEntry entry)
    {
        if (entry.JobId == Guid.Empty || entry.ItemId == Guid.Empty) return "Record has an empty job or item id.";
        if (string.IsNullOrWhiteSpace(entry.Title)) return "Record has no title.";
        if (!Enum.IsDefined(entry.Operation)) return "Record has an invalid operation.";
        if (!Enum.IsDefined(entry.Status)) return "Record has an invalid status.";
        if (entry.CreatedAt == DateTimeOffset.MinValue) return "Record has no creation date.";
        if (entry.Title.Length > 4096) return "Record title is too long.";
        if (entry.InputPath?.Length > 32768 || entry.OutputPath?.Length > 32768) return "Record path is too long.";
        if (IsUnsafeImportedPath(entry.InputPath) || IsUnsafeImportedPath(entry.OutputPath))
            return "Record path is unsafe.";
        if (entry.ErrorDetails?.Length > 200_000 || entry.EngineLog?.Length > 200_000) return "Record diagnostic text is too long.";
        if (entry.WarningsJson?.Length > 1_000_000) return "Record warnings are too large.";
        return null;
    }

    private static HistoryEntry ReadEntry(SqliteDataReader reader)
    {
        return new HistoryEntry
        {
            Id = reader.GetInt64(reader.GetOrdinal("Id")),
            JobId = Guid.Parse(reader.GetString(reader.GetOrdinal("JobId"))),
            ItemId = Guid.Parse(reader.GetString(reader.GetOrdinal("ItemId"))),
            Operation = (OperationKind)reader.GetInt32(reader.GetOrdinal("Operation")),
            Title = reader.GetString(reader.GetOrdinal("Title")),
            InputPath = GetNullableString(reader, "InputPath"),
            OutputPath = GetNullableString(reader, "OutputPath"),
            InputFileName = GetNullableString(reader, "InputFileName"),
            OutputFileName = GetNullableString(reader, "OutputFileName"),
            InputBytes = reader.GetInt64(reader.GetOrdinal("InputBytes")),
            OutputBytes = reader.IsDBNull(reader.GetOrdinal("OutputBytes")) ? null : reader.GetInt64(reader.GetOrdinal("OutputBytes")),
            FormatId = GetNullableString(reader, "FormatId"),
            SettingsJson = GetNullableString(reader, "SettingsJson"),
            DurationMs = reader.GetDouble(reader.GetOrdinal("DurationMs")),
            Status = (JobItemState)reader.GetInt32(reader.GetOrdinal("Status")),
            Error = GetNullableString(reader, "Error"),
            ErrorDetails = GetNullableString(reader, "ErrorDetails"),
            ErrorCategory = GetNullableString(reader, "ErrorCategory"),
            EngineLog = GetNullableString(reader, "EngineLog"),
            WarningsJson = GetNullableString(reader, "WarningsJson"),
            RequestedProvider = GetNullableString(reader, "RequestedProvider"),
            ActualProvider = GetNullableString(reader, "ActualProvider"),
            FallbackReason = GetNullableString(reader, "FallbackReason"),
            RuntimeVersion = GetNullableString(reader, "RuntimeVersion"),
            ModelId = GetNullableString(reader, "ModelId"),
            CreatedAt = DateTimeOffset.TryParse(GetNullableString(reader, "CreatedAt"), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var d) ? d : DateTimeOffset.MinValue,
            VerificationSummary = GetNullableString(reader, "VerificationSummary"),
            PipelineId = Guid.TryParse(GetNullableString(reader, "PipelineId"), out var pipelineId)
                ? pipelineId
                : null,
            PipelineName = GetNullableString(reader, "PipelineName"),
            PipelineStep = reader.IsDBNull(reader.GetOrdinal("PipelineStep"))
                ? 0
                : reader.GetInt32(reader.GetOrdinal("PipelineStep")),
            PipelineStepCount = reader.IsDBNull(reader.GetOrdinal("PipelineStepCount"))
                ? 0
                : reader.GetInt32(reader.GetOrdinal("PipelineStepCount"))
        };
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}

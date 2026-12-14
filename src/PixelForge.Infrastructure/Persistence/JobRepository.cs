using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Persistence;

public sealed class JobRepository : IJobRepository
{
    // Mirrors OperationSettingsSerializer.JsonOptions; keep in sync with
    // OperationSettingsSerializer.Deserialize (see CanDecodeSettings).
    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SqliteDatabase _database;
    private readonly IOperationSettingsSerializer _settingsSerializer;
    private readonly ILogger<JobRepository> _logger;

    public JobRepository(SqliteDatabase database, IOperationSettingsSerializer settingsSerializer,
        ILogger<JobRepository> logger)
    {
        _database = database;
        _settingsSerializer = settingsSerializer;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _database.InitializeAsync(cancellationToken);
        await _database.WriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS Jobs (
                    Id TEXT PRIMARY KEY,
                    Operation INTEGER NOT NULL,
                    Title TEXT NOT NULL,
                    State INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    StartedAt TEXT NULL,
                    CompletedAt TEXT NULL,
                    SettingsJson TEXT NOT NULL,
                    EngineId TEXT NULL,
                    OutputDirectory TEXT NOT NULL,
                    Error TEXT NULL,
                    ErrorDetails TEXT NULL,
                    SourcePath TEXT NULL,
                    PreserveRelativePaths INTEGER NOT NULL DEFAULT 0,
                    BatchSummary TEXT NULL,
                    PipelineId TEXT NULL,
                    PipelineName TEXT NULL,
                    PipelineStep INTEGER NOT NULL DEFAULT 0,
                    PipelineStepCount INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS JobItems (
                    Id TEXT PRIMARY KEY,
                    JobId TEXT NOT NULL,
                    InputPath TEXT NOT NULL,
                    FileName TEXT NOT NULL,
                    RelativeDirectory TEXT NULL,
                    PreferredOutputName TEXT NULL,
                    OutputPath TEXT NULL,
                    TempPath TEXT NULL,
                    State INTEGER NOT NULL,
                    Progress REAL NOT NULL,
                    Message TEXT NULL,
                    Error TEXT NULL,
                    ErrorDetails TEXT NULL,
                    ErrorCategory TEXT NULL,
                    EngineLog TEXT NULL,
                    RequestedProvider TEXT NULL,
                    ActualProvider TEXT NULL,
                    FallbackReason TEXT NULL,
                    RuntimeVersion TEXT NULL,
                    ModelId TEXT NULL,
                    SkipReason TEXT NULL,
                    StartedAt TEXT NULL,
                    CompletedAt TEXT NULL,
                    DurationMs REAL NULL,
                    InputBytes INTEGER NOT NULL,
                    OutputBytes INTEGER NULL,
                    Attempt INTEGER NOT NULL,
                    InputInfoJson TEXT NULL,
                    OutputInfoJson TEXT NULL,
                    OutputFormatId TEXT NULL,
                    AdditionalOutputPathsJson TEXT NULL,
                    WarningsJson TEXT NULL,
                    VerificationSummary TEXT NULL,
                    IsBatchChild INTEGER NOT NULL,
                    SortOrder INTEGER NOT NULL,
                    FOREIGN KEY(JobId) REFERENCES Jobs(Id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS IX_Jobs_CreatedAt ON Jobs(CreatedAt DESC);
                CREATE INDEX IF NOT EXISTS IX_Jobs_State ON Jobs(State);
                CREATE INDEX IF NOT EXISTS IX_JobItems_JobId ON JobItems(JobId, SortOrder);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            foreach (var (name, definition) in new[]
                     {
                         ("ErrorCategory", "TEXT NULL"),
                         ("EngineLog", "TEXT NULL"),
                         ("RequestedProvider", "TEXT NULL"),
                         ("ActualProvider", "TEXT NULL"),
                         ("FallbackReason", "TEXT NULL"),
                         ("RuntimeVersion", "TEXT NULL"),
                         ("ModelId", "TEXT NULL"),
                         ("PreferredOutputName", "TEXT NULL"),
                         ("AdditionalOutputPathsJson", "TEXT NULL")
                     })
                await EnsureItemColumnAsync(connection, transaction, name, definition, cancellationToken);

            foreach (var (name, definition) in new[]
                     {
                         ("PipelineId", "TEXT NULL"),
                         ("PipelineName", "TEXT NULL"),
                         ("PipelineStep", "INTEGER NOT NULL DEFAULT 0"),
                         ("PipelineStepCount", "INTEGER NOT NULL DEFAULT 0")
                     })
                await EnsureColumnAsync(connection, transaction, "Jobs", name, definition, cancellationToken);
        }, cancellationToken);
    }

    private static Task EnsureItemColumnAsync(SqliteConnection connection, SqliteTransaction transaction,
        string name, string definition, CancellationToken cancellationToken) =>
        EnsureColumnAsync(connection, transaction, "JobItems", name, definition, cancellationToken);

    private static async Task EnsureColumnAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, string name, string definition, CancellationToken cancellationToken)
    {
        var exists = false;
        await using (var info = connection.CreateCommand())
        {
            info.Transaction = transaction;
            info.CommandText = $"PRAGMA table_info({table});";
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
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {name} {definition};";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveAsync(ProcessingJob job, CancellationToken cancellationToken = default)
    {
        await _database.WriteAsync(async (connection, transaction) =>
        {
            await UpsertJobAsync(connection, transaction, job, cancellationToken);
            // INFRA-03: reconcile removed items in the same transaction.
            // SaveAsync is the full-job save (single-item updates go through
            // SaveItemAsync): any persisted item no longer on the job was
            // removed by the user, and its row must be deleted here or it
            // resurrects after restart (a removed pending item would then
            // be processed despite having been deleted).
            var currentIds = job.Items.Select(item => item.Id).ToHashSet();
            var persistedIds = new List<Guid>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT Id FROM JobItems WHERE JobId=$jobId";
                select.Parameters.AddWithValue("$jobId", job.Id.ToString("D"));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    persistedIds.Add(Guid.Parse(reader.GetString(0)));
            }

            foreach (var removedId in persistedIds)
            {
                if (currentIds.Contains(removedId)) continue;
                await using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM JobItems WHERE Id=$id AND JobId=$jobId";
                delete.Parameters.AddWithValue("$id", removedId.ToString("D"));
                delete.Parameters.AddWithValue("$jobId", job.Id.ToString("D"));
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var item in job.Items)
                await UpsertItemAsync(connection, transaction, item, cancellationToken);
        }, cancellationToken);
    }

    public async Task SaveItemAsync(ProcessingJob job, JobItem item, CancellationToken cancellationToken = default)
    {
        await _database.WriteAsync(async (connection, transaction) =>
        {
            await UpsertJobAsync(connection, transaction, job, cancellationToken);
            await UpsertItemAsync(connection, transaction, item, cancellationToken);
        }, cancellationToken);
    }

    public async Task<ProcessingJob?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // INFRA-10: both selects run in one read transaction (consistent snapshot).
        return await _database.ReadTransactionAsync(async (connection, transaction) =>
        {
            ProcessingJob? job = null;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT * FROM Jobs WHERE Id=$id";
                command.Parameters.AddWithValue("$id", id.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                    job = TryReadJob(reader);
            }

            if (job is null) return null;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT * FROM JobItems WHERE JobId=$id ORDER BY SortOrder, FileName";
                command.Parameters.AddWithValue("$id", id.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    try
                    {
                        job.Items.Add(ReadItem(reader));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Skipping unreadable job item row for job {JobId}; database row preserved", id);
                    }
                }
            }

            return job;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<ProcessingJob>> GetRecentAsync(int limit = 100,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        // INFRA-10: one read transaction spans the Jobs and JobItems selects.
        return await _database.ReadTransactionAsync(async (connection, transaction) =>
        {
            var jobs = new List<ProcessingJob>();
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT * FROM Jobs ORDER BY CreatedAt DESC LIMIT $limit";
                command.Parameters.AddWithValue("$limit", limit);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    // B6: one undecodable job must not fail loading the whole queue.
                    if (TryReadJob(reader) is { } loadedJob)
                        jobs.Add(loadedJob);
                }
            }

            if (jobs.Count == 0) return jobs;
            var byId = jobs.ToDictionary(j => j.Id);
            var placeholders = string.Join(",", byId.Keys.Select((_, i) => "$p" + i));
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = $"SELECT * FROM JobItems WHERE JobId IN ({placeholders}) ORDER BY SortOrder, FileName";
                var index = 0;
                foreach (var id in byId.Keys)
                    command.Parameters.AddWithValue("$p" + index++, id.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    JobItem item;
                    try
                    {
                        item = ReadItem(reader);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Skipping unreadable job item row; database row preserved");
                        continue;
                    }

                    if (byId.TryGetValue(item.JobId, out var job)) job.Items.Add(item);
                }
            }

            return jobs;
        }, cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _database.WriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM Jobs WHERE Id=$id";
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task DeleteTerminalAsync(CancellationToken cancellationToken = default) =>
        await DeleteByStatesAsync([JobState.Completed, JobState.Failed, JobState.Cancelled, JobState.Interrupted], cancellationToken);

    public async Task<int> DeleteByStatesAsync(IReadOnlyCollection<JobState> states,
        CancellationToken cancellationToken = default)
    {
        if (states.Count == 0) return 0;
        return await _database.WriteAsync(async (connection, transaction) =>
        {
            var stateValues = string.Join(",", states.Select(s => ((int)s).ToString(CultureInfo.InvariantCulture)));
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM Jobs WHERE State IN ({stateValues})";
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
        var count = await _database.WriteAsync(async (connection, transaction) =>
        {
            await using var itemCommand = connection.CreateCommand();
            itemCommand.Transaction = transaction;
            itemCommand.CommandText = """
                UPDATE JobItems
                SET State=$cancelled, Progress=1.0, CompletedAt=$now,
                    Message='Interrupted by application shutdown', Error='The application closed before this item completed.'
                WHERE State IN ($pending, $running)
                """;
            itemCommand.Parameters.AddWithValue("$cancelled", (int)JobItemState.Cancelled);
            itemCommand.Parameters.AddWithValue("$pending", (int)JobItemState.Pending);
            itemCommand.Parameters.AddWithValue("$running", (int)JobItemState.Running);
            itemCommand.Parameters.AddWithValue("$now", now);
            await itemCommand.ExecuteNonQueryAsync(cancellationToken);

            await using var jobCommand = connection.CreateCommand();
            jobCommand.Transaction = transaction;
            jobCommand.CommandText = """
                UPDATE Jobs
                SET State=$interrupted, CompletedAt=$now,
                    Error=COALESCE(Error, 'The application closed before this job completed.')
                WHERE State IN ($pending, $preparing, $running)
                """;
            jobCommand.Parameters.AddWithValue("$interrupted", (int)JobState.Interrupted);
            jobCommand.Parameters.AddWithValue("$pending", (int)JobState.Pending);
            jobCommand.Parameters.AddWithValue("$preparing", (int)JobState.Preparing);
            jobCommand.Parameters.AddWithValue("$running", (int)JobState.Running);
            jobCommand.Parameters.AddWithValue("$now", now);
            var affected = await jobCommand.ExecuteNonQueryAsync(cancellationToken);
            return affected;
        }, cancellationToken);

        if (count > 0) _logger.LogWarning("Recovered {Count} interrupted jobs", count);
        return count;
    }

    private async Task UpsertJobAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProcessingJob job, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Jobs (Id, Operation, Title, State, CreatedAt, StartedAt, CompletedAt, SettingsJson,
                EngineId, OutputDirectory, Error, ErrorDetails, SourcePath, PreserveRelativePaths, BatchSummary,
                PipelineId, PipelineName, PipelineStep, PipelineStepCount)
            VALUES ($id, $operation, $title, $state, $created, $started, $completed, $settings,
                $engine, $output, $error, $details, $source, $preserve, $batch,
                $pipelineId, $pipelineName, $pipelineStep, $pipelineStepCount)
            ON CONFLICT(Id) DO UPDATE SET
                State=excluded.State,
                StartedAt=excluded.StartedAt,
                CompletedAt=excluded.CompletedAt,
                SettingsJson=excluded.SettingsJson,
                EngineId=excluded.EngineId,
                OutputDirectory=excluded.OutputDirectory,
                Error=excluded.Error,
                ErrorDetails=excluded.ErrorDetails,
                BatchSummary=excluded.BatchSummary,
                PipelineId=excluded.PipelineId,
                PipelineName=excluded.PipelineName,
                PipelineStep=excluded.PipelineStep,
                PipelineStepCount=excluded.PipelineStepCount
            """;
        command.Parameters.AddWithValue("$id", job.Id.ToString("D"));
        command.Parameters.AddWithValue("$operation", (int)job.Operation);
        command.Parameters.AddWithValue("$title", job.Title);
        command.Parameters.AddWithValue("$state", (int)job.State);
        command.Parameters.AddWithValue("$created", job.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$started", (object?)job.StartedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$completed", (object?)job.CompletedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$settings", _settingsSerializer.Serialize(job.Settings));
        command.Parameters.AddWithValue("$engine", (object?)job.EngineId ?? DBNull.Value);
        command.Parameters.AddWithValue("$output", job.OutputDirectory ?? "");
        command.Parameters.AddWithValue("$error", (object?)job.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$details", (object?)job.ErrorDetails ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", (object?)job.SourcePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$preserve", job.PreserveRelativePaths ? 1 : 0);
        command.Parameters.AddWithValue("$batch", (object?)job.BatchSummary ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipelineId", (object?)job.PipelineId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipelineName", (object?)job.PipelineName ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipelineStep", job.PipelineStep);
        command.Parameters.AddWithValue("$pipelineStepCount", job.PipelineStepCount);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertItemAsync(SqliteConnection connection, SqliteTransaction transaction,
        JobItem item, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO JobItems (Id, JobId, InputPath, FileName, RelativeDirectory, PreferredOutputName,
                OutputPath, TempPath, State, Progress, Message, Error, ErrorDetails, ErrorCategory, EngineLog,
                RequestedProvider, ActualProvider, FallbackReason, RuntimeVersion, ModelId, SkipReason, StartedAt,
                CompletedAt, DurationMs, InputBytes, OutputBytes, Attempt, InputInfoJson, OutputInfoJson,
                OutputFormatId, AdditionalOutputPathsJson, WarningsJson, VerificationSummary, IsBatchChild, SortOrder)
            VALUES ($id, $jobId, $input, $fileName, $relative, $preferred, $output, $temp, $state, $progress,
                $message, $error, $details, $errorCategory, $engineLog, $requestedProvider, $actualProvider,
                $fallback, $runtime, $model, $skip, $started, $completed, $duration, $inputBytes, $outputBytes,
                $attempt, $inputInfo, $outputInfo, $format, $additional, $warnings, $verification, $batchChild, $sort)
            ON CONFLICT(Id) DO UPDATE SET
                OutputPath=excluded.OutputPath,
                TempPath=excluded.TempPath,
                State=excluded.State,
                Progress=excluded.Progress,
                Message=excluded.Message,
                Error=excluded.Error,
                ErrorDetails=excluded.ErrorDetails,
                ErrorCategory=excluded.ErrorCategory,
                EngineLog=excluded.EngineLog,
                RequestedProvider=excluded.RequestedProvider,
                ActualProvider=excluded.ActualProvider,
                FallbackReason=excluded.FallbackReason,
                RuntimeVersion=excluded.RuntimeVersion,
                ModelId=excluded.ModelId,
                SkipReason=excluded.SkipReason,
                StartedAt=excluded.StartedAt,
                CompletedAt=excluded.CompletedAt,
                DurationMs=excluded.DurationMs,
                OutputBytes=excluded.OutputBytes,
                Attempt=excluded.Attempt,
                InputInfoJson=excluded.InputInfoJson,
                OutputInfoJson=excluded.OutputInfoJson,
                OutputFormatId=excluded.OutputFormatId,
                AdditionalOutputPathsJson=excluded.AdditionalOutputPathsJson,
                WarningsJson=excluded.WarningsJson,
                VerificationSummary=excluded.VerificationSummary
            """;
        command.Parameters.AddWithValue("$id", item.Id.ToString("D"));
        command.Parameters.AddWithValue("$jobId", item.JobId.ToString("D"));
        command.Parameters.AddWithValue("$input", item.InputPath);
        command.Parameters.AddWithValue("$fileName", item.FileName);
        command.Parameters.AddWithValue("$relative", (object?)item.RelativeDirectory ?? DBNull.Value);
        command.Parameters.AddWithValue("$preferred", (object?)item.PreferredOutputName ?? DBNull.Value);
        command.Parameters.AddWithValue("$output", (object?)item.OutputPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$temp", (object?)item.TempPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", (int)item.State);
        command.Parameters.AddWithValue("$progress", item.Progress);
        command.Parameters.AddWithValue("$message", (object?)item.Message ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)item.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$details", (object?)item.ErrorDetails ?? DBNull.Value);
        command.Parameters.AddWithValue("$errorCategory", (object?)item.ErrorCategory ?? DBNull.Value);
        command.Parameters.AddWithValue("$engineLog", (object?)item.EngineLog ?? DBNull.Value);
        command.Parameters.AddWithValue("$requestedProvider", (object?)item.RequestedProvider ?? DBNull.Value);
        command.Parameters.AddWithValue("$actualProvider", (object?)item.ActualProvider ?? DBNull.Value);
        command.Parameters.AddWithValue("$fallback", (object?)item.FallbackReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$runtime", (object?)item.RuntimeVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$model", (object?)item.ModelId ?? DBNull.Value);
        command.Parameters.AddWithValue("$skip", (object?)item.SkipReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$started", (object?)item.StartedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$completed", (object?)item.CompletedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$duration", (object?)item.Duration?.TotalMilliseconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$inputBytes", item.InputBytes);
        command.Parameters.AddWithValue("$outputBytes", (object?)item.OutputBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$attempt", item.Attempt);
        command.Parameters.AddWithValue("$inputInfo", (object?)PersistenceJson.Serialize(item.InputInfo) ?? DBNull.Value);
        command.Parameters.AddWithValue("$outputInfo", (object?)PersistenceJson.Serialize(item.OutputInfo) ?? DBNull.Value);
        command.Parameters.AddWithValue("$format", (object?)item.OutputFormatId ?? DBNull.Value);
        command.Parameters.AddWithValue("$additional",
            (object?)PersistenceJson.Serialize(item.AdditionalOutputPaths) ?? DBNull.Value);
        command.Parameters.AddWithValue("$warnings", (object?)PersistenceJson.Serialize(item.Warnings) ?? DBNull.Value);
        command.Parameters.AddWithValue("$verification", (object?)item.VerificationSummary ?? DBNull.Value);
        command.Parameters.AddWithValue("$batchChild", item.IsBatchChild ? 1 : 0);
        command.Parameters.AddWithValue("$sort", item.SortOrder);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // B6 (docs 10 B6 / 02 B6-B7 boundary): per-job resilience on load. Returns null --
    // job skipped/quarantined with a logged warning, its Jobs/JobItems rows preserved
    // (never deleted here, so a newer version can read them later) -- when the stored
    // OperationKind is unknown/newer, when SettingsJson cannot be decoded for its kind,
    // or when the row otherwise cannot be materialized. GetRecentAsync therefore loads
    // every other job instead of failing the whole queue. Skipping (rather than
    // default-kind substitution via UnknownOperationSettings) is the safe choice:
    // historical settings of an unknown kind must not be silently reinterpreted.
    // Undefined JobState/JobItemState values alone do not quarantine a job: they do
    // not throw and carry no settings to reinterpret.
    private ProcessingJob? TryReadJob(SqliteDataReader reader)
    {
        Guid jobId;
        OperationKind operation;
        string settingsJson;
        try
        {
            jobId = Guid.Parse(reader.GetString(reader.GetOrdinal("Id")));
            operation = (OperationKind)reader.GetInt32(reader.GetOrdinal("Operation"));
            settingsJson = reader.GetString(reader.GetOrdinal("SettingsJson"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Skipping job row with unreadable Id/Operation/SettingsJson; database row preserved");
            return null;
        }

        if (!Enum.IsDefined(operation))
        {
            _logger.LogWarning(
                "Skipping job {JobId} with unknown OperationKind {Operation}; database row preserved for a newer version",
                jobId, (int)operation);
            return null;
        }

        if (!CanDecodeSettings(operation, settingsJson))
        {
            _logger.LogWarning(
                "Skipping job {JobId} whose {Operation} settings cannot be decoded; database row preserved",
                jobId, operation);
            return null;
        }

        try
        {
            return new ProcessingJob
            {
                Id = jobId,
                Operation = operation,
                Title = reader.GetString(reader.GetOrdinal("Title")),
                State = (JobState)reader.GetInt32(reader.GetOrdinal("State")),
                CreatedAt = ParseDate(reader, "CreatedAt") ?? DateTimeOffset.Now,
                StartedAt = ParseDate(reader, "StartedAt"),
                CompletedAt = ParseDate(reader, "CompletedAt"),
                Settings = _settingsSerializer.Deserialize(operation, settingsJson),
                EngineId = GetNullableString(reader, "EngineId"),
                OutputDirectory = reader.GetString(reader.GetOrdinal("OutputDirectory")),
                Error = GetNullableString(reader, "Error"),
                ErrorDetails = GetNullableString(reader, "ErrorDetails"),
                SourcePath = GetNullableString(reader, "SourcePath"),
                PreserveRelativePaths = reader.GetInt32(reader.GetOrdinal("PreserveRelativePaths")) != 0,
                BatchSummary = GetNullableString(reader, "BatchSummary"),
                PipelineId = GetNullableGuid(reader, "PipelineId"),
                PipelineName = GetNullableString(reader, "PipelineName"),
                PipelineStep = reader.IsDBNull(reader.GetOrdinal("PipelineStep"))
                    ? 0
                    : reader.GetInt32(reader.GetOrdinal("PipelineStep")),
                PipelineStepCount = reader.IsDBNull(reader.GetOrdinal("PipelineStepCount"))
                    ? 0
                    : reader.GetInt32(reader.GetOrdinal("PipelineStepCount"))
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Skipping job {JobId} that could not be read; database row preserved", jobId);
            return null;
        }
    }

    // OperationSettingsSerializer intentionally falls back to defaults on JsonException
    // (its public contract for non-repository callers) and has no logger, so on the
    // load path it cannot surface corrupt settings. Strictly decode here first:
    // undecodable settings quarantine the job above instead of silently substituting
    // defaults for a valid kind. Blank/null JSON stays decodable (serializer maps it
    // to defaults legitimately) and a JSON "null" literal decodes to null -> defaults.
    // Keep this switch + SettingsJsonOptions in sync with
    // OperationSettingsSerializer.Deserialize.
    private static bool CanDecodeSettings(OperationKind operation, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return true;

        try
        {
            OperationSettings? decoded = operation switch
            {
                OperationKind.ImageConvert => JsonSerializer.Deserialize<ImageConversionSettings>(json, SettingsJsonOptions),
                OperationKind.AudioConvert => JsonSerializer.Deserialize<AudioConversionSettings>(json, SettingsJsonOptions),
                OperationKind.VideoConvert => JsonSerializer.Deserialize<VideoConversionSettings>(json, SettingsJsonOptions),
                OperationKind.UpscaleTraditional or OperationKind.UpscaleAi =>
                    JsonSerializer.Deserialize<UpscaleSettings>(json, SettingsJsonOptions),
                OperationKind.VideoUpscale => JsonSerializer.Deserialize<VideoUpscaleSettings>(json, SettingsJsonOptions),
                OperationKind.OcrDocument => JsonSerializer.Deserialize<OcrSettings>(json, SettingsJsonOptions),
                OperationKind.GenerateImage => JsonSerializer.Deserialize<ImageGenerationSettings>(json, SettingsJsonOptions),
                OperationKind.DocumentConvert => JsonSerializer.Deserialize<DocumentConversionSettings>(json, SettingsJsonOptions),
                OperationKind.EbookConvert => JsonSerializer.Deserialize<EbookConversionSettings>(json, SettingsJsonOptions),
                OperationKind.ArchiveConvert => JsonSerializer.Deserialize<ArchiveConversionSettings>(json, SettingsJsonOptions),
                OperationKind.AudioProcess => JsonSerializer.Deserialize<AudioToolSettings>(json, SettingsJsonOptions),
                OperationKind.ImageProcess => JsonSerializer.Deserialize<ImageToolSettings>(json, SettingsJsonOptions),
                OperationKind.VideoProcess => JsonSerializer.Deserialize<VideoToolSettings>(json, SettingsJsonOptions),
                // INFRA-26: default arm is NOT decodable. A future OperationKind
                // added to the enum without updating this switch (and the
                // serializer - DOM slice owns that half) must be quarantined
                // as unknown, never silently reinterpreted as defaults.
                _ => throw new InvalidOperationException($"No settings decoder for OperationKind.{operation}")
            };
            _ = decoded;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Guid? GetNullableGuid(SqliteDataReader reader, string column)
    {
        var value = GetNullableString(reader, column);
        return Guid.TryParse(value, out var id) ? id : null;
    }

    // Instance (not static) so corrupt JSON columns can be logged via this
    // repository's logger through PersistenceJson's optional onError hook (B19);
    // the corrupt-column fallback itself (null/empty) is unchanged.
    private JobItem ReadItem(SqliteDataReader reader)
    {
        var state = (JobItemState)reader.GetInt32(reader.GetOrdinal("State"));
        var itemId = Guid.Parse(reader.GetString(reader.GetOrdinal("Id")));
        var jobId = Guid.Parse(reader.GetString(reader.GetOrdinal("JobId")));
        var inputInfoJson = GetNullableString(reader, "InputInfoJson");
        var outputInfoJson = GetNullableString(reader, "OutputInfoJson");
        var additionalOutputPathsJson = GetNullableString(reader, "AdditionalOutputPathsJson");
        var warningsJson = GetNullableString(reader, "WarningsJson");
        return new JobItem
        {
            Id = itemId,
            JobId = jobId,
            InputPath = reader.GetString(reader.GetOrdinal("InputPath")),
            FileName = reader.GetString(reader.GetOrdinal("FileName")),
            RelativeDirectory = GetNullableString(reader, "RelativeDirectory"),
            PreferredOutputName = GetNullableString(reader, "PreferredOutputName"),
            OutputPath = GetNullableString(reader, "OutputPath"),
            TempPath = GetNullableString(reader, "TempPath"),
            State = state,
            Progress = reader.GetDouble(reader.GetOrdinal("Progress")),
            Message = GetNullableString(reader, "Message"),
            Error = GetNullableString(reader, "Error"),
            ErrorDetails = GetNullableString(reader, "ErrorDetails"),
            ErrorCategory = GetNullableString(reader, "ErrorCategory"),
            EngineLog = GetNullableString(reader, "EngineLog"),
            RequestedProvider = GetNullableString(reader, "RequestedProvider"),
            ActualProvider = GetNullableString(reader, "ActualProvider"),
            FallbackReason = GetNullableString(reader, "FallbackReason"),
            RuntimeVersion = GetNullableString(reader, "RuntimeVersion"),
            ModelId = GetNullableString(reader, "ModelId"),
            SkipReason = GetNullableString(reader, "SkipReason"),
            StartedAt = ParseDate(reader, "StartedAt"),
            CompletedAt = ParseDate(reader, "CompletedAt"),
            Duration = reader.IsDBNull(reader.GetOrdinal("DurationMs"))
                ? null
                : TimeSpan.FromMilliseconds(reader.GetDouble(reader.GetOrdinal("DurationMs"))),
            InputBytes = reader.GetInt64(reader.GetOrdinal("InputBytes")),
            OutputBytes = reader.IsDBNull(reader.GetOrdinal("OutputBytes"))
                ? null
                : reader.GetInt64(reader.GetOrdinal("OutputBytes")),
            Attempt = reader.GetInt32(reader.GetOrdinal("Attempt")),
            InputInfo = PersistenceJson.Deserialize<MediaInfo>(inputInfoJson,
                ex => _logger.LogWarning(ex, "Corrupt InputInfoJson for job item {ItemId}; treating as unavailable", itemId)),
            OutputInfo = PersistenceJson.Deserialize<MediaInfo>(outputInfoJson,
                ex => _logger.LogWarning(ex, "Corrupt OutputInfoJson for job item {ItemId}; treating as unavailable", itemId)),
            OutputFormatId = GetNullableString(reader, "OutputFormatId"),
            AdditionalOutputPaths = PersistenceJson.Deserialize<List<string>>(additionalOutputPathsJson,
                ex => _logger.LogWarning(ex, "Corrupt AdditionalOutputPathsJson for job item {ItemId}; treating as empty", itemId)) ?? [],
            Warnings = PersistenceJson.Deserialize<List<string>>(warningsJson,
                ex => _logger.LogWarning(ex, "Corrupt WarningsJson for job item {ItemId}; treating as empty", itemId)) ?? [],
            VerificationSummary = GetNullableString(reader, "VerificationSummary"),
            IsBatchChild = reader.GetInt32(reader.GetOrdinal("IsBatchChild")) != 0,
            SortOrder = reader.GetInt32(reader.GetOrdinal("SortOrder"))
        };
    }

    private static DateTimeOffset? ParseDate(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        if (reader.IsDBNull(ordinal)) return null;
        return DateTimeOffset.TryParse(reader.GetString(ordinal), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}

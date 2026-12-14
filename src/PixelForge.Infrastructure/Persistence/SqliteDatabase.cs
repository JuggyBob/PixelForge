using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Interfaces;

namespace PixelForge.Infrastructure.Persistence;

public sealed class SqliteDatabase
{
    private readonly string _databasePath;
    private readonly ILogger<SqliteDatabase> _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string _connectionString;

    public SqliteDatabase(IAppPaths paths, ILogger<SqliteDatabase> logger)
    {
        _databasePath = paths.DatabaseFile;
        _logger = logger;
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 10
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        async Task ApplyPragmasAsync()
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;
                PRAGMA busy_timeout=10000;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            await ApplyPragmasAsync();
        }
        catch (SqliteException ex) when (IsCorruptDatabaseError(ex))
        {
            // INFRA-09: a truncated/header-corrupt database previously made
            // Jobs+History unavailable until the user deleted it manually.
            // Quarantine a copy (preserved for manual recovery) and start
            // fresh so the app stays usable.
            var quarantine = _databasePath + ".bad-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            try
            {
                if (File.Exists(_databasePath)) File.Copy(_databasePath, quarantine, overwrite: false);
                foreach (var sidecar in new[] { _databasePath + "-wal", _databasePath + "-shm" })
                {
                    if (File.Exists(sidecar)) File.Move(sidecar, sidecar + ".bad", overwrite: true);
                }
                if (File.Exists(_databasePath)) File.Delete(_databasePath);
            }
            catch (Exception quarantineEx)
            {
                _logger.LogError(quarantineEx, "Could not quarantine corrupt database at {Path}", _databasePath);
                throw;
            }

            _logger.LogError(ex, "SQLite database at {Path} is corrupt; quarantined to {Quarantine} and recreated empty", _databasePath, quarantine);
            await ApplyPragmasAsync();
        }
        _logger.LogInformation("SQLite database ready at {Path}", _databasePath);
    }

    private static bool IsCorruptDatabaseError(SqliteException ex) =>
        ex.SqliteErrorCode is 11 or 26 ||
        ex.Message.Contains("not a database", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("database disk image is malformed", StringComparison.OrdinalIgnoreCase);

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=10000;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    public async Task<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await action(connection);
    }

    // INFRA-10: snapshot read. All statements in one unit of work run under
    // a single deferred read transaction, so multi-select reads observe one
    // consistent database snapshot instead of interleaving with a writer
    // committing between selects.
    public async Task<T> ReadTransactionAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await action(connection, (SqliteTransaction)transaction);
        await transaction.RollbackAsync(CancellationToken.None);
        return result;
    }

    public async Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                var result = await action(connection, (SqliteTransaction)transaction);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task WriteAsync(Func<SqliteConnection, SqliteTransaction, Task> action,
        CancellationToken cancellationToken = default)
    {
        await WriteAsync(async (connection, transaction) =>
        {
            await action(connection, transaction);
            return true;
        }, cancellationToken);
    }
}

internal static class PersistenceJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string? Serialize<T>(T? value) =>
        value is null ? null : JsonSerializer.Serialize(value, Options);

    // B19 (docs 10 B19): swallow-all -> default is preserved because callers depend
    // on corrupt columns degrading to null/empty instead of failing a load. This
    // static helper has no logger (and none is invented via DI here); the optional
    // onError hook lets a caller that owns a logger (JobRepository) surface the
    // corruption as a warning without changing the return value.
    public static T? Deserialize<T>(string? json, Action<Exception>? onError = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (Exception ex)
        {
            try
            {
                onError?.Invoke(ex);
            }
            catch
            {
                // A failing log hook must never change the corrupt-column fallback.
            }

            return default;
        }
    }
}

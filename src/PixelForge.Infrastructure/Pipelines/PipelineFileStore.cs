using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Pipelines;

/// <summary>
/// Versioned, atomic JSON storage for saved pipeline definitions. Pipelines
/// live beside settings.json rather than in the SQLite job database so a
/// pipeline can be exported, backed up or edited without touching history.
/// </summary>
public sealed class PipelineFileStore : IPipelineStore
{
    private sealed class PipelineStoreDocument
    {
        public int SchemaVersion { get; set; } = PipelineDefinition.CurrentSchemaVersion;
        public List<PipelineDefinition> Pipelines { get; set; } = [];
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly IAppPaths _paths;
    private readonly ILogger<PipelineFileStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Last-known-good document and last quarantine-copy identity. Both are
    // only ever touched under _gate (every load/save path holds it), so they
    // need no lock of their own. The cache is handed out (cloned) only for
    // pure reads after a transient IO failure; it is never used as the basis
    // for a mutation, so a stale cache can never overwrite the file.
    private PipelineStoreDocument? _lastKnownDocument;
    private string? _lastQuarantineSignature;
    private string? _lastQuarantinePath;

    public PipelineFileStore(IAppPaths paths, ILogger<PipelineFileStore> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public string StorePath => Path.Combine(_paths.RootDirectory, "pipelines.json");

    public async Task<IReadOnlyList<PipelineDefinition>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await LoadCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(PipelineDefinition pipeline, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var document = await LoadDocumentAsync(cancellationToken, forMutation: true);
            // INFRA-24: mirror SettingsService - preserve a .newer-backup and
            // log before clamping a future schema down to this build's shape.
            if (pipeline.SchemaVersion > PipelineDefinition.CurrentSchemaVersion)
            {
                TryPreserveNewerBackup();
                _logger.LogWarning(
                    "Pipeline {PipelineId} has schema version {StoredVersion} newer than supported {SupportedVersion}; clamping it on save (original preserved as .newer-backup)",
                    pipeline.Id, pipeline.SchemaVersion, PipelineDefinition.CurrentSchemaVersion);
            }
            pipeline.SchemaVersion = Math.Min(pipeline.SchemaVersion, PipelineDefinition.CurrentSchemaVersion);
            if (pipeline.SchemaVersion <= 0) pipeline.SchemaVersion = PipelineDefinition.CurrentSchemaVersion;
            if (pipeline.Id == Guid.Empty) pipeline.Id = Guid.NewGuid();
            if (pipeline.CreatedAt == default) pipeline.CreatedAt = DateTimeOffset.Now;
            pipeline.ModifiedAt = DateTimeOffset.Now;

            var index = document.Pipelines.FindIndex(p => p.Id == pipeline.Id);
            if (index >= 0) document.Pipelines[index] = pipeline.Clone();
            else document.Pipelines.Add(pipeline.Clone());

            await SaveDocumentAsync(document, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(Guid pipelineId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var document = await LoadDocumentAsync(cancellationToken, forMutation: true);
            document.Pipelines.RemoveAll(p => p.Id == pipelineId);
            await SaveDocumentAsync(document, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAllAsync(IReadOnlyCollection<PipelineDefinition> pipelines,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var document = await LoadDocumentAsync(cancellationToken, forMutation: true);
            foreach (var pipeline in pipelines.Where(p => p.SchemaVersion > PipelineDefinition.CurrentSchemaVersion))
            {
                TryPreserveNewerBackup();
                _logger.LogWarning(
                    "Pipeline {PipelineId} has schema version {StoredVersion} newer than supported {SupportedVersion}; clamping it on save (original preserved as .newer-backup)",
                    pipeline.Id, pipeline.SchemaVersion, PipelineDefinition.CurrentSchemaVersion);
                pipeline.SchemaVersion = PipelineDefinition.CurrentSchemaVersion;
            }
            var ids = pipelines.Select(p => p.Id).ToHashSet();
            document.Pipelines.RemoveAll(p => ids.Contains(p.Id));
            document.Pipelines.AddRange(pipelines.Select(p => p.Clone()));
            await SaveDocumentAsync(document, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<PipelineDefinition>> LoadCoreAsync(CancellationToken cancellationToken)
    {
        var document = await LoadDocumentAsync(cancellationToken, forMutation: false);
        return document.Pipelines;
    }

    /// <summary>
    /// Loads and normalizes the store (schema v1 normalization preserved).
    /// BUG-6 failure handling splits two cases:
    /// - Transient IO (lock/sharing/unauthorized, after bounded retries mirroring
    ///   SettingsService): the file is left completely untouched. Pure reads
    ///   (<paramref name="forMutation"/> = false) return the last-known document
    ///   when one exists, otherwise the IO exception propagates; mutations always
    ///   throw, so a save can never overwrite a good library with an empty or
    ///   stale document.
    /// - Parse failure (content read OK, JSON invalid): a quarantine COPY is kept
    ///   aside and the original is never moved. Only after that copy succeeds may
    ///   an empty document be used; a mutation then proceeds from empty and its
    ///   atomic save replaces the corrupt file while the copy remains. If copying
    ///   fails, mutations throw rather than destroy the only copy.
    /// Cancellation is never swallowed into an empty document.
    /// </summary>
    private async Task<PipelineStoreDocument> LoadDocumentAsync(CancellationToken cancellationToken, bool forMutation)
    {
        if (!File.Exists(StorePath)) return new PipelineStoreDocument();

        string json;
        try
        {
            json = await ReadStoreTextWithRetryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(StorePath)) return new PipelineStoreDocument();
            _logger.LogWarning(ex, "Pipeline store at {Path} could not be read after retries; leaving the file untouched", StorePath);
            if (!forMutation && _lastKnownDocument is not null) return CloneDocument(_lastKnownDocument);
            throw;
        }

        PipelineStoreDocument document;
        try
        {
            document = JsonSerializer.Deserialize<PipelineStoreDocument>(json, JsonOptions)
                       ?? new PipelineStoreDocument();
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Pipeline store at {Path} contains invalid JSON", StorePath);
            if (!TryQuarantineCopy(json, out var badPath))
            {
                _logger.LogWarning("Pipeline store at {Path} is invalid and could not be copied aside; leaving the file untouched", StorePath);
                if (!forMutation && _lastKnownDocument is not null) return CloneDocument(_lastKnownDocument);
                throw new InvalidOperationException(
                    "The pipeline store is invalid and could not be copied aside; refusing to overwrite the only copy.", ex);
            }

            _logger.LogWarning(
                "A copy of the invalid pipeline store was kept at {Path}; the original is left in place until a successful save replaces it",
                badPath);
            return new PipelineStoreDocument();
        }

        document.SchemaVersion = document.SchemaVersion <= 0
            ? PipelineDefinition.CurrentSchemaVersion
            : document.SchemaVersion;
        document.Pipelines ??= [];
        document.Pipelines.RemoveAll(p => p is null);

        foreach (var pipeline in document.Pipelines)
        {
            if (pipeline.Id == Guid.Empty) pipeline.Id = Guid.NewGuid();
            if (pipeline.CreatedAt == default) pipeline.CreatedAt = DateTimeOffset.Now;
            if (pipeline.ModifiedAt == default) pipeline.ModifiedAt = pipeline.CreatedAt;
            if (pipeline.SchemaVersion <= 0) pipeline.SchemaVersion = document.SchemaVersion;
            pipeline.Nodes ??= [];
            pipeline.Nodes.RemoveAll(n => n is null);
            pipeline.Connections ??= [];
            foreach (var node in pipeline.Nodes)
            {
                node.Id ??= Guid.NewGuid().ToString("N");
                node.Input ??= new PipelineInputConfiguration();
                node.Output ??= new PipelineOutputConfiguration();
                node.Input.Paths ??= [];
            }
        }

        RememberLastKnown(document);
        return document;
    }

    private async Task SaveDocumentAsync(PipelineStoreDocument document, CancellationToken cancellationToken)
    {
        _paths.EnsureCreated();
        // INFRA-24: a future document version loaded verbatim must not be
        // silently rewritten at that future version with current-shape
        // content: back up, log, and clamp the document version too.
        if (document.SchemaVersion > PipelineDefinition.CurrentSchemaVersion)
        {
            TryPreserveNewerBackup();
            _logger.LogWarning(
                "Pipeline store schema version {StoredVersion} is newer than supported {SupportedVersion}; clamping it on save (original preserved as .newer-backup)",
                document.SchemaVersion, PipelineDefinition.CurrentSchemaVersion);
            document.SchemaVersion = PipelineDefinition.CurrentSchemaVersion;
        }
        // INFRA-04: per-save unique temp (GUI+CLI may save concurrently); a
        // fixed ".tmp" name lets two processes tear each other's writes.
        var temp = StorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var json = JsonSerializer.Serialize(document, JsonOptions);
        try
        {
            // INFRA-12: flush to disk before the atomic move.
            await using (var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(json), cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, StorePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
        }
        // Cache only after the atomic move succeeded, so last-known always
        // reflects a document that is actually on disk.
        RememberLastKnown(document);
    }

    // INFRA-24: mirror SettingsService.TryPreserveNewerSettingsBackup.
    // Caller holds _gate. Best-effort, but always logged.
    private void TryPreserveNewerBackup()
    {
        if (!File.Exists(StorePath)) return;
        var backupPath = StorePath + ".newer-backup";
        try
        {
            File.Copy(StorePath, backupPath, overwrite: true);
            _logger.LogWarning("Preserved newer-schema pipeline store at {Path} before saving with supported schema {SupportedVersion}",
                backupPath, PipelineDefinition.CurrentSchemaVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex,
                "Newer-schema pipeline store could not be preserved at {Path}; the save will proceed and may drop unknown fields",
                backupPath);
        }
    }

    private async Task<string> ReadStoreTextWithRetryAsync(CancellationToken cancellationToken)
    {
        // Bounded retry for transient sharing violations (antivirus scans,
        // cloud-sync holds), mirroring SettingsService.ReadSettingsTextWithRetryAsync.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await File.ReadAllTextAsync(StorePath, cancellationToken);
            }
            catch (Exception ex) when (attempt < MaxReadAttempts && (ex is IOException or UnauthorizedAccessException))
            {
                await Task.Delay(ReadRetryDelay * attempt, cancellationToken);
            }
        }
    }

    private void RememberLastKnown(PipelineStoreDocument document) =>
        _lastKnownDocument = CloneDocument(document);

    private static PipelineStoreDocument CloneDocument(PipelineStoreDocument source) => new()
    {
        SchemaVersion = source.SchemaVersion,
        Pipelines = source.Pipelines.Select(p => p.Clone()).ToList()
    };

    /// <summary>
    /// Copies (never moves) the unreadable store aside. Returns false only when
    /// neither the file copy nor writing the already-read content succeeded.
    /// Re-copying the identical file version (same length + write time as the
    /// last successful copy) is skipped, so repeated loads of a corrupt file do
    /// not accumulate copies. Caller must hold _gate.
    /// </summary>
    private bool TryQuarantineCopy(string json, out string badPath)
    {
        var signature = GetStoreSignature();
        if (signature is not null &&
            string.Equals(signature, _lastQuarantineSignature, StringComparison.Ordinal) &&
            _lastQuarantinePath is not null)
        {
            badPath = _lastQuarantinePath;
            return true;
        }

        badPath = StorePath + $".bad-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}";
        try
        {
            File.Copy(StorePath, badPath, overwrite: false);
            _lastQuarantineSignature = signature;
            _lastQuarantinePath = badPath;
            return true;
        }
        catch (Exception copyEx)
        {
            _logger.LogWarning(copyEx, "Could not copy invalid pipeline store to {Path}; writing the content that failed to parse instead", badPath);
        }

        var fallbackPath = badPath + $"-{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(fallbackPath, json);
            badPath = fallbackPath;
            _lastQuarantineSignature = signature;
            _lastQuarantinePath = badPath;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write a quarantine copy of the invalid pipeline store to {Path}", fallbackPath);
            return false;
        }
    }

    private string? GetStoreSignature()
    {
        try
        {
            var info = new FileInfo(StorePath);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : null;
        }
        catch
        {
            return null;
        }
    }
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Settings;

public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

    // B1: supported schema is the AppSettings CLR default (currently 2). Bump
    // the CLR default and this dispatch together when a migration is added.
    private static readonly int SupportedSchemaVersion = new AppSettings().SchemaVersion;

    private readonly IAppPaths _paths;
    private readonly ILogger<SettingsService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AppSettings _settings = new();
    private bool _preserveNewerVersionOnNextSave;

    public SettingsService(IAppPaths paths, ILogger<SettingsService> logger)
    {
        _paths = paths;
        _logger = logger;
    }

    // DOM-02/INFRA-11: callers get a deep clone, never the live object, so
    // external mutation cannot race a concurrent save's serialization or
    // claim values that were never persisted. Mutations must go through
    // UpdateAsync/SaveAsync (UI call sites that mutate this snapshot and
    // expect it to stick are a HANDOFF to the presentation slice).
    public AppSettings Settings => _settings.Clone();
    public string SettingsPath => _paths.SettingsFile;

    public event EventHandler<AppSettings>? SettingsChanged;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _preserveNewerVersionOnNextSave = false;
            _paths.EnsureCreated();
            if (!File.Exists(_paths.SettingsFile))
            {
                // INFRA-11: persist first, swap the live reference only after
                // the save succeeds. A failed save leaves the previous
                // in-memory settings (and SettingsChanged) untouched, so
                // memory never claims values that are not on disk.
                var defaults = CreateDefaults();
                try
                {
                    await SaveCoreAsync(defaults, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Initial settings could not be saved to {Path}; in-memory settings unchanged", _paths.SettingsFile);
                    throw;
                }
                _settings = defaults;
                return;
            }

            string? json = null;
            try
            {
                json = await ReadSettingsTextWithRetryAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Transient read failure (file lock/sharing violation, antivirus
                // scan, disk error): the file may be perfectly valid, so never
                // move or overwrite it. Fall back to defaults in memory only; a
                // later explicit save persists whatever is current at that time.
                _logger.LogWarning(ex, "Settings file at {Path} could not be read after retries; using defaults in memory and leaving the file untouched", _paths.SettingsFile);
                _settings = CreateDefaults();
            }

            if (json is not null)
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    var normalized = Normalize(loaded ?? CreateDefaults());
                    if (loaded is not null)
                    {
                        // B1 minimal version dispatch. An absent SchemaVersion
                        // deserializes to the CLR default (= Supported), so shipped
                        // 2.0.0 files without a dispatch are treated as current and
                        // no migration runs on them. Explicit older versions only
                        // get Normalize (above) plus a stamp to Supported, persisted
                        // on the next save; there are no per-version steps yet.
                        // Newer versions load known fields with the same repair,
                        // and the next save preserves the original file first.
                        if (normalized.SchemaVersion > SupportedSchemaVersion)
                        {
                            _preserveNewerVersionOnNextSave = true;
                            _logger.LogWarning(
                                "Settings schema version {StoredVersion} is newer than supported version {SupportedVersion}; known fields will be loaded and the original file preserved as .newer-backup before the next save",
                                normalized.SchemaVersion, SupportedSchemaVersion);
                        }
                        else if (normalized.SchemaVersion < SupportedSchemaVersion)
                        {
                            var storedVersion = normalized.SchemaVersion;
                            normalized.SchemaVersion = SupportedSchemaVersion;
                            _logger.LogInformation(
                                "Settings schema version {StoredVersion} is older than supported version {SupportedVersion}; it will be stamped as current on the next save",
                                storedVersion, SupportedSchemaVersion);
                        }
                    }

                    _settings = normalized;
                    _logger.LogInformation("Settings loaded from {Path}", _paths.SettingsFile);
                }
                catch (JsonException ex)
                {
                    // Only content that WAS read successfully but does not parse is
                    // corruption. Copy it aside (never move, so the only copy is
                    // never lost); the original is replaced only by the atomic
                    // save below, and only if that copy succeeded.
                    var defaults = CreateDefaults();
                    if (TryQuarantineCopy(json, out var badPath))
                    {
                        _logger.LogWarning(ex, "Settings file was invalid; a copy was kept at {Path} and defaults will be saved", badPath);
                        // INFRA-11: only swap to the defaults after they are
                        // actually persisted; on failure the previous
                        // in-memory settings stay live and the error surfaces.
                        try
                        {
                            await SaveCoreAsync(defaults, cancellationToken);
                        }
                        catch (Exception saveEx)
                        {
                            _logger.LogError(saveEx, "Default settings could not be saved to {Path} after quarantine; in-memory settings unchanged", _paths.SettingsFile);
                            throw;
                        }
                        _settings = defaults;
                    }
                    else
                    {
                        _settings = defaults;
                        _logger.LogWarning(ex, "Settings file was invalid and could not be copied aside; using defaults in memory and leaving the file untouched");
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, _settings.Clone());
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _paths.EnsureCreated();
            // INFRA-11: serialize a snapshot and swap it in only after the
            // save succeeds. A failed save logs, rethrows, keeps the
            // previous live settings, and does not fire SettingsChanged.
            var snapshot = _settings.Clone();
            try
            {
                await SaveCoreAsync(snapshot, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Settings could not be saved to {Path}; in-memory settings unchanged", _paths.SettingsFile);
                throw;
            }
            _settings = snapshot;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, _settings.Clone());
    }

    public async Task UpdateAsync(Action<AppSettings> update, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var candidate = _settings.Clone();
            update(candidate);
            var normalized = Normalize(candidate);
            _paths.EnsureCreated();
            // INFRA-11: transactional update. The candidate becomes the live
            // settings only after it is persisted; on failure the previous
            // settings stay live, the error is logged and rethrown, and
            // SettingsChanged (below the gate) is never reached.
            try
            {
                await SaveCoreAsync(normalized, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Settings update could not be saved to {Path}; in-memory settings unchanged", _paths.SettingsFile);
                throw;
            }
            _settings = normalized;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, _settings.Clone());
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var defaults = CreateDefaults();
            _paths.EnsureCreated();
            // INFRA-11: same transactional rule as UpdateAsync - swap only
            // after a successful save; log and rethrow on failure.
            try
            {
                await SaveCoreAsync(defaults, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Settings reset could not be saved to {Path}; in-memory settings unchanged", _paths.SettingsFile);
                throw;
            }
            _settings = defaults;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, _settings.Clone());
    }

    // INFRA-11: saves the given candidate (never the live _settings), so a
    // failure cannot leave memory claiming values that are not on disk.
    // Callers swap _settings to the candidate only when this completes.
    private async Task SaveCoreAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var preserveNewerVersion = _preserveNewerVersionOnNextSave;
        if (preserveNewerVersion)
        {
            TryPreserveNewerSettingsBackup();
        }

        // Persist the schema this build understands. For a newer file this runs
        // only after the backup attempt above, so the saved file does not claim
        // a newer schema for content limited to known fields.
        settings.SchemaVersion = SupportedSchemaVersion;
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        // Unique temp per save in the same directory, so the rename stays on one
        // volume and is atomic: concurrent CLI/GUI saves never write into each
        // other's temp file. Cross-process semantics are last-writer-wins for the
        // whole file (no merging, no lockfile); same-process saves remain
        // serialized by _gate in the callers above.
        var temp = _paths.SettingsFile + $".{Guid.NewGuid():N}.tmp";
        var moved = false;
        try
        {
            await using (var stream = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(json), cancellationToken);
                // INFRA-12: flush through the OS buffer to disk before the
                // atomic move, so an acknowledged save survives power loss.
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _paths.SettingsFile, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                // Best-effort removal of only this save's temp. (A process killed
                // mid-save may still orphan one; such files are never read back.)
                try { File.Delete(temp); }
                catch { /* Nothing safe to do; an orphan .tmp file is inert. */ }
            }
        }

        // Only a completed save consumes the newer-version preservation:
        // a failed save leaves the flag set so the retry still backs the
        // original file up before overwriting it.
        if (preserveNewerVersion) _preserveNewerVersionOnNextSave = false;
    }

    private void TryPreserveNewerSettingsBackup()
    {
        if (!File.Exists(_paths.SettingsFile)) return;
        var backupPath = _paths.SettingsFile + ".newer-backup";
        try
        {
            File.Copy(_paths.SettingsFile, backupPath, overwrite: true);
            _logger.LogWarning(
                "Preserved newer-schema settings file at {Path} before saving with supported schema {SupportedVersion}",
                backupPath, SupportedSchemaVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the save proceeds, but unknown fields from the newer
            // file may be lost in the overwritten settings. Logged, not silent.
            _logger.LogWarning(ex,
                "Newer-schema settings file could not be preserved at {Path}; the save will proceed and may drop unknown fields",
                backupPath);
        }
    }

    private async Task<string> ReadSettingsTextWithRetryAsync(CancellationToken cancellationToken)
    {
        // Bounded retry for transient sharing violations (antivirus scans, or
        // another process briefly holding the file open).
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await File.ReadAllTextAsync(_paths.SettingsFile, cancellationToken);
            }
            catch (Exception ex) when (attempt < MaxReadAttempts && (ex is IOException or UnauthorizedAccessException))
            {
                await Task.Delay(ReadRetryDelay * attempt, cancellationToken);
            }
        }
    }

    private bool TryQuarantineCopy(string json, out string badPath)
    {
        badPath = _paths.SettingsFile + $".bad-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}";
        try
        {
            File.Copy(_paths.SettingsFile, badPath, overwrite: false);
            return true;
        }
        catch (Exception copyEx)
        {
            _logger.LogWarning(copyEx, "Could not copy invalid settings file to {Path}; writing the content that failed to parse instead", badPath);
        }

        var fallbackPath = badPath + $"-{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(fallbackPath, json);
            badPath = fallbackPath;
            return true;
        }
        catch (Exception writeEx)
        {
            _logger.LogWarning(writeEx, "Could not write invalid settings content to {Path}", fallbackPath);
            badPath = fallbackPath;
            return false;
        }
    }

    private AppSettings CreateDefaults()
    {
        var settings = new AppSettings();
        settings.General.DefaultOutputDirectory = _paths.DefaultOutputDirectory;
        settings.Upscaler.DefaultOutputDirectory = _paths.DefaultUpscaleOutputDirectory;
        settings.Upscaler.ModelDirectory = _paths.DefaultModelDirectory;
        settings.StableDiffusion.ModelDirectory = _paths.DefaultModelDirectory;
        settings.StableDiffusion.DefaultOutputDirectory = Path.Combine(_paths.DefaultOutputDirectory, "AI Images");
        settings.VideoUpscaler.DefaultOutputDirectory = Path.Combine(_paths.DefaultOutputDirectory, "Video Upscaled");
        settings.Processing.TempDirectory = _paths.TempDirectory;
        return settings;
    }

    private AppSettings Normalize(AppSettings settings)
    {
        // A hand-edited/corrupt file may carry explicit JSON nulls for whole
        // sections; restore empty sections so the repairs below (and consumers)
        // never dereference null. Their defaults are then repaired like any
        // other missing values.
        settings.General ??= new GeneralSettings();
        settings.Converter ??= new ConverterDefaults();
        settings.Upscaler ??= new UpscalerDefaults();
        settings.VideoUpscaler ??= new VideoUpscalerDefaults();
        settings.Ocr ??= new OcrDefaults();
        settings.StableDiffusion ??= new StableDiffusionSettings();
        settings.Processing ??= new ProcessingSettings();
        settings.Storage ??= new StorageSettings();
        settings.Updates ??= new UpdateSettings();
        settings.Window ??= new WindowPlacement();
        settings.General.DefaultOutputDirectory = NormalizeDirectory(settings.General.DefaultOutputDirectory, _paths.DefaultOutputDirectory);
        settings.Upscaler.DefaultOutputDirectory = NormalizeDirectory(settings.Upscaler.DefaultOutputDirectory, _paths.DefaultUpscaleOutputDirectory);
        settings.Upscaler.ModelDirectory = NormalizeDirectory(settings.Upscaler.ModelDirectory, _paths.DefaultModelDirectory);
        settings.StableDiffusion.ModelDirectory = NormalizeDirectory(settings.StableDiffusion.ModelDirectory, _paths.DefaultModelDirectory);
        settings.StableDiffusion.DefaultOutputDirectory = NormalizeDirectory(settings.StableDiffusion.DefaultOutputDirectory,
            Path.Combine(_paths.DefaultOutputDirectory, "AI Images"));
        settings.StableDiffusion.Presets ??= [];
        settings.VideoUpscaler.DefaultOutputDirectory = NormalizeDirectory(settings.VideoUpscaler.DefaultOutputDirectory,
            Path.Combine(_paths.DefaultOutputDirectory, "Video Upscaled"));
        settings.VideoUpscaler.FrameRateMultiplier = settings.VideoUpscaler.FrameRateMultiplier is 2 or 3 or 4
            ? settings.VideoUpscaler.FrameRateMultiplier
            : 2;
        settings.VideoUpscaler.VideoBitrateKbps = Math.Clamp(settings.VideoUpscaler.VideoBitrateKbps, 100, 200_000);
        if (string.IsNullOrWhiteSpace(settings.VideoUpscaler.FileNameSuffix))
            settings.VideoUpscaler.FileNameSuffix = "_upscaled";
        var formatDirectories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings.Converter.FormatOutputDirectories
                     ?? new Dictionary<string, string>())
        {
            var id = key?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(value)) continue;
            try { formatDirectories[id] = Path.GetFullPath(value); }
            catch (Exception ex)
            {
                // INFRA-24: never drop a stored redirect silently.
                _logger.LogWarning(ex,
                    "Stored output directory for format {FormatId} ({Path}) is invalid and was dropped; falling back to the general destination",
                    id, value);
            }
        }
        settings.Converter.FormatOutputDirectories = formatDirectories;
        settings.Ocr.DefaultOutputDirectory = NormalizeDirectory(settings.Ocr.DefaultOutputDirectory,
            Path.Combine(_paths.DefaultOutputDirectory, "OCR"));
        settings.Ocr.ExecutionProvider = settings.Ocr.ExecutionProvider is
            ExecutionProviderKind.Auto or ExecutionProviderKind.Cpu or ExecutionProviderKind.DirectML or ExecutionProviderKind.Vulkan
            ? settings.Ocr.ExecutionProvider
            : ExecutionProviderKind.Auto;
        settings.Processing.TempDirectory = NormalizeDirectory(settings.Processing.TempDirectory, _paths.TempDirectory);

        // Repair null/whitespace values that explicit JSON nulls (or hand edits)
        // may have propagated into non-nullable string settings; consumers assume
        // these are never null. Defaults below are the AppSettings CLR defaults;
        // empty-string defaults stay empty (they are sentinels, e.g.
        // Language = "" means "detect on first launch").
        settings.General.Language = RepairString(settings.General.Language, "");
        settings.General.LastPage = RepairString(settings.General.LastPage, "Home");
        settings.Converter.ImageFormatId = RepairString(settings.Converter.ImageFormatId, "png");
        settings.Converter.AudioFormatId = RepairString(settings.Converter.AudioFormatId, "mp3");
        settings.Converter.VideoContainerId = RepairString(settings.Converter.VideoContainerId, "mp4");
        settings.Converter.VideoCodecId = RepairString(settings.Converter.VideoCodecId, "h264");
        settings.Converter.VideoAudioCodecId = RepairString(settings.Converter.VideoAudioCodecId, "aac");
        settings.Upscaler.ModelId = RepairString(settings.Upscaler.ModelId, "realesrgan-x4plus");
        settings.Upscaler.OutputFormatId = RepairString(settings.Upscaler.OutputFormatId, FormatIds.Auto);
        settings.Upscaler.FileNameSuffix = RepairString(settings.Upscaler.FileNameSuffix, "");
        settings.VideoUpscaler.ImageModelId = RepairString(settings.VideoUpscaler.ImageModelId, "realesrgan-x4plus");
        settings.VideoUpscaler.InterpolationModelId = RepairString(settings.VideoUpscaler.InterpolationModelId, "rife-4.25-lite");
        settings.Ocr.ModelId = RepairString(settings.Ocr.ModelId, "ppocrv6-small");
        settings.StableDiffusion.RuntimeBackendPreference = RepairString(settings.StableDiffusion.RuntimeBackendPreference, "Auto");
        settings.StableDiffusion.LastNotifiedSdRuntimeTag = RepairString(settings.StableDiffusion.LastNotifiedSdRuntimeTag, "");
        settings.Processing.LogLevel = RepairLogLevel(settings.Processing.LogLevel);

        if (string.IsNullOrWhiteSpace(settings.General.FontFamily))
            settings.General.FontFamily = "Segoe UI Variable Text";
        if (string.IsNullOrWhiteSpace(settings.General.MonoFontFamily))
            settings.General.MonoFontFamily = "JetBrains Mono";
        if (string.IsNullOrWhiteSpace(settings.General.AccentColorHex))
            settings.General.AccentColorHex = "#D2693A";

        settings.General.FontScale = Math.Clamp(settings.General.FontScale, 0.85, 1.35);
        settings.Processing.MaxConcurrentJobs = Math.Clamp(settings.Processing.MaxConcurrentJobs, 1, 8);
        settings.Processing.GpuConcurrency = Math.Clamp(settings.Processing.GpuConcurrency, 1, 2);
        settings.Storage.MaxHistoryEntries = Math.Clamp(settings.Storage.MaxHistoryEntries, 100, 100_000);
        settings.Storage.HistoryRetentionDays = Math.Clamp(settings.Storage.HistoryRetentionDays, 0, 3650);
        settings.Window.Width = Math.Clamp(settings.Window.Width, 1080, 10000);
        settings.Window.Height = Math.Clamp(settings.Window.Height, 700, 10000);
        settings.Window.SidebarWidth = Math.Clamp(settings.Window.SidebarWidth, 240, 400);
        return settings;
    }

    private static string RepairString(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string RepairLogLevel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Information";
        foreach (var level in new[] { "Trace", "Debug", "Information", "Warning", "Error", "Critical", "None" })
        {
            if (string.Equals(value, level, StringComparison.OrdinalIgnoreCase))
                return level;
        }

        return "Information";
    }

    // INFRA-24: every repair is logged - a hand-edited or drive-remapped
    // settings file must never silently redirect outputs.
    private string NormalizeDirectory(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            _logger.LogWarning("A stored directory setting was empty; replacing it with the default {Fallback}", fallback);
            return fallback;
        }

        try
        {
            var full = Path.GetFullPath(value);
            if (!Path.IsPathFullyQualified(value))
            {
                _logger.LogWarning(
                    "Stored directory setting {Path} is relative; re-anchoring it against the current directory to {FullPath}",
                    value, full);
            }

            return full;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Stored directory setting {Path} is invalid; replacing it with the default {Fallback}",
                value, fallback);
            return fallback;
        }
    }
}

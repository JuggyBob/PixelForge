using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Models;

public sealed class OcrModelManager : IOcrModelManager
{
    private readonly IAppPaths _paths;
    private readonly ILlamaCppRuntimeManager _llamaRuntime;
    private readonly ILogger<OcrModelManager> _logger;
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private readonly object _initializationLock = new();
    private readonly List<InstalledOcrModel> _installed = [];
    // Models accepted at startup on size evidence only; their catalog
    // SHA-256 hashes have not been checked in this process yet. Guarded by _lock.
    private readonly HashSet<string> _unverifiedModels = new(StringComparer.OrdinalIgnoreCase);
    // SDR-10 residual: no size+mtime fingerprint fast path - every
    // resolve re-hashes all files in full (in parallel), so a same-size
    // swap with a restored mtime is always detected.
    private Task? _initializationTask;
    private bool _initialized;

    public OcrModelManager(IAppPaths paths, ILlamaCppRuntimeManager llamaRuntime,
        ILogger<OcrModelManager> logger)
    {
        _paths = paths;
        _llamaRuntime = llamaRuntime;
        _logger = logger;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("PixelForge/1.1 (+local desktop OCR)");
    }

    public string ModelDirectory => Path.Combine(_paths.RootDirectory, "models", "ocr");
    public IReadOnlyList<OcrModelDescriptor> AvailableModels => OcrModelCatalog.All;

    public IReadOnlyList<InstalledOcrModel> InstalledModels
    {
        get
        {
            lock (_lock) return _installed.OrderBy(m => m.Descriptor.SortOrder).ToList();
        }
    }

    public event EventHandler? ModelsChanged;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return Task.CompletedTask;
        lock (_initializationLock)
        {
            if (_initialized) return Task.CompletedTask;
            return _initializationTask ??= InitializeCoreAsync();
        }
    }

    private async Task InitializeCoreAsync()
    {
        try
        {
            // SDR-20: sweep stale ".{id}.download" staging directories and
            // reconcile transactional .backup copies (restore a
            // hash-valid backup when the destination is missing, delete
            // the stale backup when it exists).
            SweepStaleDownloadStaging();
            await RestoreModelBackupsAsync();

            var models = new List<InstalledOcrModel>();
            var unverified = new List<string>();
            foreach (var descriptor in OcrModelCatalog.All)
            {
                var directory = Path.Combine(ModelDirectory, descriptor.Id);
                if (descriptor.Backend == OcrBackendKind.LlamaCpp)
                {
                    if (descriptor.MainModel is null || descriptor.MmprojModel is null) continue;
                    var main = Path.Combine(directory, descriptor.MainModel.FileName);
                    var mmproj = Path.Combine(directory, descriptor.MmprojModel.FileName);
                    if (!File.Exists(main) || !File.Exists(mmproj)) continue;
                    var valid = new FileInfo(main).Length == descriptor.MainModel.SizeBytes &&
                                new FileInfo(mmproj).Length == descriptor.MmprojModel.SizeBytes;
                    if (valid) unverified.Add(descriptor.Id);
                    models.Add(new InstalledOcrModel
                    {
                        Descriptor = descriptor,
                        DirectoryPath = directory,
                        ActualBytes = new FileInfo(main).Length + new FileInfo(mmproj).Length,
                        InstalledAt = Directory.GetCreationTimeUtc(directory),
                        IsValid = valid,
                        ValidationError = valid ? null : "The installed GGUF files do not match the expected sizes. Download the model again."
                    });
                    continue;
                }

                var detector = Path.Combine(directory, descriptor.DetectorFileName);
                var recognizer = Path.Combine(directory, descriptor.RecognizerFileName);
                var dictionary = Path.Combine(directory, descriptor.DictionaryFileName);
                if (!File.Exists(detector) || !File.Exists(recognizer) || !File.Exists(dictionary)) continue;

                var ppValid = new FileInfo(detector).Length == descriptor.Detector.SizeBytes &&
                              new FileInfo(recognizer).Length == descriptor.Recognizer.SizeBytes;
                if (ppValid) unverified.Add(descriptor.Id);
                models.Add(new InstalledOcrModel
                {
                    Descriptor = descriptor,
                    DirectoryPath = directory,
                    ActualBytes = new FileInfo(detector).Length + new FileInfo(recognizer).Length + new FileInfo(dictionary).Length,
                    InstalledAt = Directory.GetCreationTimeUtc(directory),
                    IsValid = ppValid,
                    ValidationError = ppValid ? null : "The installed OCR files do not match the expected sizes. Download the model again."
                });
            }

            lock (_lock)
            {
                _installed.Clear();
                _installed.AddRange(models);
                _unverifiedModels.Clear();
                foreach (var id in unverified) _unverifiedModels.Add(id);
            }

            _initialized = true;
            ModelsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            lock (_initializationLock) _initializationTask = null;
        }
    }

    private void SweepStaleDownloadStaging()
    {
        try
        {
            if (!Directory.Exists(ModelDirectory)) return;
            foreach (var directory in Directory.GetDirectories(ModelDirectory))
            {
                var name = Path.GetFileName(directory);
                if (!name.StartsWith(".", StringComparison.Ordinal) ||
                    !name.EndsWith(".download", StringComparison.OrdinalIgnoreCase))
                    continue;
                _logger.LogInformation("Sweeping stale OCR model download staging directory {Path}", directory);
                try { Directory.Delete(directory, recursive: true); } catch { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not sweep stale OCR download staging under {Directory}", ModelDirectory);
        }
    }

    private async Task RestoreModelBackupsAsync()
    {
        foreach (var descriptor in OcrModelCatalog.All)
        {
            var destination = Path.Combine(ModelDirectory, descriptor.Id);
            var backup = destination + ".backup";
            if (!Directory.Exists(backup)) continue;
            if (Directory.Exists(destination))
            {
                _logger.LogInformation("Sweeping stale OCR model backup {Path}", backup);
                try { Directory.Delete(backup, recursive: true); } catch { }
                continue;
            }

            try
            {
                await VerifyInstalledFilesAsync(descriptor, backup, CancellationToken.None);
                Directory.Move(backup, destination);
                _logger.LogWarning("Restored OCR model backup {Backup} to {Destination} after an interrupted install", backup, destination);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "OCR model backup {Backup} was not restored: it does not match the catalog hashes for {Model}",
                    backup, descriptor.Id);
            }
        }
    }

    public InstalledOcrModel? GetInstalled(string modelId)
    {
        lock (_lock)
            return _installed.FirstOrDefault(m => string.Equals(m.Descriptor.Id, modelId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<OcrModelDownloadResult> DownloadAsync(string modelId,
        IProgress<OcrModelDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var descriptor = OcrModelCatalog.Find(modelId);
        if (descriptor is null) return new OcrModelDownloadResult { Success = false, Error = "Unknown OCR model." };
        var existing = GetInstalled(modelId);
        if (existing is { IsValid: true })
        {
            // SDR-10 residual: always re-prove the catalog hashes here; no
            // fingerprint reuse. SDR-15: hand back the freshly re-read
            // entry only, never a stale snapshot.
            try
            {
                await VerifyInstalledFilesAsync(existing.Descriptor, existing.DirectoryPath, cancellationToken);
                lock (_lock) _unverifiedModels.Remove(modelId);
                var fresh = GetInstalled(modelId);
                if (fresh is { IsValid: true })
                    return new OcrModelDownloadResult { Success = true, Model = fresh };
                _logger.LogWarning("OCR model {Model} entry disappeared or became invalid after verification; downloading again", modelId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Existing OCR model {Model} failed integrity verification; downloading again", modelId);
                MarkInvalid(existing, ex.Message);
            }
        }
        if (descriptor.Backend == OcrBackendKind.LlamaCpp)
            return await DownloadLlamaCppAsync(descriptor, progress, cancellationToken);

        await _gate.WaitAsync(cancellationToken);
        var tempFiles = new List<string>();
        var preservePartial = false;
        try
        {
            Directory.CreateDirectory(ModelDirectory);
            var directory = Path.Combine(ModelDirectory, descriptor.Id);
            var staging = Path.Combine(ModelDirectory, $".{descriptor.Id}.download");
            Directory.CreateDirectory(staging);

            var total = descriptor.TotalSizeBytes;
            long completed = 0;
            foreach (var file in new[] { descriptor.Detector, descriptor.Recognizer })
            {
                var temp = Path.Combine(staging, file.FileName);
                tempFiles.Add(temp);
                var fileProgress = new Progress<long>(received => progress?.Report(new OcrModelDownloadProgress
                {
                    ModelId = descriptor.Id,
                    Stage = $"Downloading {file.FileName}",
                    BytesReceived = completed + received,
                    TotalBytes = total
                }));
                var result = await DownloadFileAsync(file, temp, progress is null ? null : fileProgress, cancellationToken);
                if (!result.Success)
                    return new OcrModelDownloadResult { Success = false, Error = result.Error, Details = result.Details };
                completed += file.SizeBytes;
                progress?.Report(new OcrModelDownloadProgress
                {
                    ModelId = descriptor.Id,
                    Stage = $"Downloaded {file.FileName}",
                    BytesReceived = completed,
                    TotalBytes = total
                });
                await VerifyFileAsync(temp, file, cancellationToken);
            }

            // SDR-13: try each candidate source in order, but only a copy
            // whose size+SHA-256 match the catalog pin is accepted; a
            // mismatching candidate is discarded and the next one tried.
            // If no candidate verifies, the install fails.
            var dictionaryDestination = Path.Combine(staging, descriptor.DictionaryFileName);
            var dictionaryInstalled = false;
            foreach (var dictionarySource in FindDictionarySources(descriptor.DictionaryFileName))
            {
                try
                {
                    File.Copy(dictionarySource, dictionaryDestination, overwrite: true);
                    await VerifyDictionaryAsync(staging, descriptor, cancellationToken);
                    dictionaryInstalled = true;
                    break;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "OCR dictionary candidate {Path} failed verification; trying the next source", dictionarySource);
                }
            }

            if (!dictionaryInstalled)
                return new OcrModelDownloadResult
                {
                    Success = false,
                    Error = "The OCR dictionary resource is missing from the PixelForge installation or failed its SHA-256 verification.",
                    Details = descriptor.DictionaryFileName
                };

            progress?.Report(new OcrModelDownloadProgress
            {
                ModelId = descriptor.Id,
                Stage = "Validating ONNX models",
                BytesReceived = total,
                TotalBytes = total
            });
            ValidateOnnxFiles(staging, descriptor);

            InstallDirectoryTransactional(staging, directory);
            tempFiles.Clear();

            var installed = new InstalledOcrModel
            {
                Descriptor = descriptor,
                DirectoryPath = directory,
                ActualBytes = new FileInfo(Path.Combine(directory, descriptor.DetectorFileName)).Length +
                              new FileInfo(Path.Combine(directory, descriptor.RecognizerFileName)).Length +
                              new FileInfo(Path.Combine(directory, descriptor.DictionaryFileName)).Length,
                InstalledAt = DateTimeOffset.Now,
                IsValid = true
            };
            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
                _installed.Add(installed);
                _unverifiedModels.Remove(descriptor.Id);
            }

            ModelsChanged?.Invoke(this, EventArgs.Empty);
            progress?.Report(new OcrModelDownloadProgress
            {
                ModelId = descriptor.Id,
                Stage = "Installed",
                BytesReceived = total,
                TotalBytes = total
            });
            _logger.LogInformation("Installed OCR model {Model} ({Bytes:N0} bytes)", descriptor.Id, installed.ActualBytes);
            return new OcrModelDownloadResult { Success = true, Model = installed };
        }
        catch (OperationCanceledException)
        {
            preservePartial = true;
            return new OcrModelDownloadResult { Success = false, Error = "The OCR model download was cancelled." };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR model download failed for {Model}", modelId);
            return new OcrModelDownloadResult
            {
                Success = false,
                Error = "The OCR model download failed. Check your connection and try again.",
                Details = ex.Message
            };
        }
        finally
        {
            if (!preservePartial)
            {
                foreach (var temp in tempFiles)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }

                try
                {
                    var staging = Path.Combine(ModelDirectory, $".{descriptor.Id}.download");
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                }
                catch { }
            }
            _gate.Release();
        }
    }

    public async Task<InstalledOcrModel?> ValidateAsync(string modelId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var descriptor = OcrModelCatalog.Find(modelId);
        if (descriptor is null) return null;
        var directory = Path.Combine(ModelDirectory, descriptor.Id);
        if (!Directory.Exists(directory)) return null;
        if (descriptor.Backend == OcrBackendKind.LlamaCpp)
            return await ValidateLlamaCppAsync(descriptor, directory, cancellationToken);

        try
        {
            await VerifyFileAsync(Path.Combine(directory, descriptor.DetectorFileName), descriptor.Detector, cancellationToken);
            await VerifyFileAsync(Path.Combine(directory, descriptor.RecognizerFileName), descriptor.Recognizer, cancellationToken);
            await VerifyDictionaryAsync(directory, descriptor, cancellationToken);
            ValidateOnnxFiles(directory, descriptor);
            var model = new InstalledOcrModel
            {
                Descriptor = descriptor,
                DirectoryPath = directory,
                ActualBytes = new FileInfo(Path.Combine(directory, descriptor.DetectorFileName)).Length +
                              new FileInfo(Path.Combine(directory, descriptor.RecognizerFileName)).Length +
                              new FileInfo(Path.Combine(directory, descriptor.DictionaryFileName)).Length,
                InstalledAt = Directory.GetCreationTimeUtc(directory),
                IsValid = true
            };
            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, modelId, StringComparison.OrdinalIgnoreCase));
                _installed.Add(model);
                _unverifiedModels.Remove(modelId);
            }

            ModelsChanged?.Invoke(this, EventArgs.Empty);
            return model;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OCR model validation failed for {Model}", modelId);
            var invalid = new InstalledOcrModel
            {
                Descriptor = descriptor,
                DirectoryPath = directory,
                ActualBytes = 0,
                InstalledAt = Directory.GetCreationTimeUtc(directory),
                IsValid = false,
                ValidationError = ex.Message
            };
            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, modelId, StringComparison.OrdinalIgnoreCase));
                _installed.Add(invalid);
            }

            ModelsChanged?.Invoke(this, EventArgs.Empty);
            return invalid;
        }
    }

    public async Task<bool> RemoveAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var descriptor = OcrModelCatalog.Find(modelId);
        if (descriptor is null) return false;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.Combine(ModelDirectory, descriptor.Id);
            if (Directory.Exists(directory))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not remove OCR model directory {Path}", directory);
                    return false;
                }
            }

            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, modelId, StringComparison.OrdinalIgnoreCase));
                _unverifiedModels.Remove(modelId);
            }
            ModelsChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // SDR-16: take the download gate so a discard never deletes the
    // staging directory out from under an active gated download.
    public async Task DiscardPartialAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var descriptor = OcrModelCatalog.Find(modelId);
        if (descriptor is null) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var staging = Path.Combine(ModelDirectory, $".{descriptor.Id}.download");
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool HasPartialDownload(string modelId)
    {
        var descriptor = OcrModelCatalog.Find(modelId);
        if (descriptor is null) return false;
        var staging = Path.Combine(ModelDirectory, $".{descriptor.Id}.download");
        if (!Directory.Exists(staging)) return false;
        try
        {
            return Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .Any(path => new FileInfo(path).Length > 0);
        }
        catch
        {
            return false;
        }
    }

    public async Task<InstalledOcrModel?> ResolveAsync(string modelId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var model = GetInstalled(modelId);
        if (model is not { IsValid: true }) return null;
        var present = model.Descriptor.Backend == OcrBackendKind.LlamaCpp
            ? File.Exists(model.MainModelPath) && File.Exists(model.MmprojPath)
            : File.Exists(model.DetectorPath) && File.Exists(model.RecognizerPath) && File.Exists(model.DictionaryPath);
        if (!present) return null;

        // SDR-10 residual: EVERY resolve re-proves every catalog file by
        // full SHA-256 (hashed in parallel across files); there is no
        // fingerprint/size-only reuse of an earlier proof in this process.
        // A same-size tamper is marked invalid here (the entry stays listed
        // so the UI offers repair/re-download). SDR-15: the freshly
        // re-read entry is returned, or null when it is gone/invalid -
        // never the stale pre-verification snapshot.
        try
        {
            await VerifyInstalledFilesAsync(model.Descriptor, model.DirectoryPath, cancellationToken);
            lock (_lock) _unverifiedModels.Remove(modelId);
            var fresh = GetInstalled(modelId);
            return fresh is { IsValid: true } ? fresh : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OCR model {Model} failed SHA-256 verification on resolve", modelId);
            MarkInvalid(model, ex.Message);
            return null;
        }
    }

    private void MarkInvalid(InstalledOcrModel existing, string error)
    {
        var invalid = new InstalledOcrModel
        {
            Descriptor = existing.Descriptor,
            DirectoryPath = existing.DirectoryPath,
            ActualBytes = existing.ActualBytes,
            InstalledAt = existing.InstalledAt,
            IsValid = false,
            ValidationError = error
        };
        lock (_lock)
        {
            _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, existing.Descriptor.Id, StringComparison.OrdinalIgnoreCase));
            _installed.Add(invalid);
            _unverifiedModels.Remove(existing.Descriptor.Id);
        }

        ModelsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static async Task VerifyDictionaryAsync(string directory, OcrModelDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        // SDR-13: the dictionary is pinned by size+SHA-256 in
        // OcrModelCatalog (the descriptor itself carries only the file
        // name), so it is hash-verified like the detector/recognizer. A
        // swapped dictionary would silently remap recognition output.
        // Unpinned descriptors fall back to present-and-non-empty.
        var dictionary = Path.Combine(directory, descriptor.DictionaryFileName);
        var pinned = OcrModelCatalog.DictionaryFor(descriptor);
        if (pinned is not null)
        {
            await VerifyFileAsync(dictionary, pinned, cancellationToken);
            return;
        }

        if (!File.Exists(dictionary) || new FileInfo(dictionary).Length == 0)
            throw new InvalidDataException("The OCR dictionary file is missing or empty.");
    }

     private static async Task VerifyInstalledFilesAsync(OcrModelDescriptor descriptor, string directory,
        CancellationToken cancellationToken)
    {
        // SDR-10 residual: full SHA-256 rehash of every catalog file on
        // every call, hashed in parallel across files (each file gets its
        // own stream/hash via the shared parallel hasher). Size checks run
        // first in recorded order, then hash mismatches are reported in
        // recorded order, preserving the serial verifier's first-failure
        // semantics.
        var expectedFiles = new List<(string Path, OcrModelFile File)>();
        if (descriptor.Backend == OcrBackendKind.LlamaCpp)
        {
            if (descriptor.MainModel is null || descriptor.MmprojModel is null)
                throw new InvalidDataException("The GGUF model file manifest is incomplete.");
            expectedFiles.Add((Path.Combine(directory, descriptor.MainModel.FileName), descriptor.MainModel));
            expectedFiles.Add((Path.Combine(directory, descriptor.MmprojModel.FileName), descriptor.MmprojModel));
        }
        else
        {
            expectedFiles.Add((Path.Combine(directory, descriptor.DetectorFileName), descriptor.Detector));
            expectedFiles.Add((Path.Combine(directory, descriptor.RecognizerFileName), descriptor.Recognizer));
        }

        foreach (var (path, file) in expectedFiles)
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException("The OCR model file is missing.", path);
            if (info.Length != file.SizeBytes)
                throw new InvalidDataException($"The OCR model file has an unexpected size: {info.Length:N0} bytes.");
        }

        var hashes = await SdImageModelManager.ComputeSha256ParallelAsync(
            expectedFiles.Select(f => f.Path).ToArray(), cancellationToken);
        for (var i = 0; i < expectedFiles.Count; i++)
        {
            if (!string.Equals(hashes[i], expectedFiles[i].File.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The OCR model file failed its SHA-256 integrity check.");
        }

        if (descriptor.Backend == OcrBackendKind.LlamaCpp)
        {
            EnsureGguf(directory, descriptor.MainModel!.FileName);
            EnsureGguf(directory, descriptor.MmprojModel!.FileName);
        }
        else
        {
            await VerifyDictionaryAsync(directory, descriptor, cancellationToken);
        }
    }

    private async Task<OcrModelDownloadResult> DownloadLlamaCppAsync(OcrModelDescriptor descriptor,
        IProgress<OcrModelDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        if (descriptor.MainModel is null || descriptor.MmprojModel is null)
            return new OcrModelDownloadResult { Success = false, Error = "The GGUF model file manifest is incomplete." };

        await _gate.WaitAsync(cancellationToken);
        var tempFiles = new List<string>();
        var preservePartial = false;
        try
        {
            var runtimeId = descriptor.RuntimeId ?? LlamaCppRuntimeCatalog.Vulkan.Id;
            if (_llamaRuntime.GetInstalled(runtimeId) is null)
            {
                progress?.Report(new OcrModelDownloadProgress
                {
                    ModelId = descriptor.Id,
                    Stage = "Installing llama.cpp runtime",
                    BytesReceived = 0,
                    TotalBytes = 1
                });
                var runtimeProgress = progress is null
                    ? null
                    : new Progress<LlamaCppDownloadProgress>(update => progress.Report(new OcrModelDownloadProgress
                    {
                        ModelId = descriptor.Id,
                        Stage = "Installing llama.cpp runtime · " + update.Stage,
                        BytesReceived = update.BytesReceived,
                        TotalBytes = update.TotalBytes
                    }));
                var runtimeResult = await _llamaRuntime.DownloadAsync(runtimeId, runtimeProgress, cancellationToken);
                if (!runtimeResult.Success)
                    return new OcrModelDownloadResult
                    {
                        Success = false,
                        Error = "The llama.cpp runtime could not be installed.",
                        Details = runtimeResult.Error + "\n" + runtimeResult.Details
                    };
            }

            Directory.CreateDirectory(ModelDirectory);
            var directory = Path.Combine(ModelDirectory, descriptor.Id);
            var staging = Path.Combine(ModelDirectory, $".{descriptor.Id}.download");
            Directory.CreateDirectory(staging);

            var total = descriptor.TotalSizeBytes;
            long completed = 0;
            foreach (var file in new[] { descriptor.MainModel, descriptor.MmprojModel })
            {
                var temp = Path.Combine(staging, file.FileName);
                tempFiles.Add(temp);
                var fileProgress = new Progress<long>(received => progress?.Report(new OcrModelDownloadProgress
                {
                    ModelId = descriptor.Id,
                    Stage = $"Downloading {file.FileName}",
                    BytesReceived = completed + received,
                    TotalBytes = total
                }));
                var result = await DownloadFileAsync(file, temp, progress is null ? null : fileProgress, cancellationToken);
                if (!result.Success)
                    return new OcrModelDownloadResult { Success = false, Error = result.Error, Details = result.Details };
                completed += file.SizeBytes;
                await VerifyFileAsync(temp, file, cancellationToken);
            }

            EnsureGguf(staging, descriptor.MainModel.FileName);
            EnsureGguf(staging, descriptor.MmprojModel.FileName);

            progress?.Report(new OcrModelDownloadProgress
            {
                ModelId = descriptor.Id,
                Stage = "Installing",
                BytesReceived = total,
                TotalBytes = total
            });
            InstallDirectoryTransactional(staging, directory);
            tempFiles.Clear();

            var installed = new InstalledOcrModel
            {
                Descriptor = descriptor,
                DirectoryPath = directory,
                ActualBytes = new FileInfo(Path.Combine(directory, descriptor.MainModel.FileName)).Length +
                              new FileInfo(Path.Combine(directory, descriptor.MmprojModel.FileName)).Length,
                InstalledAt = DateTimeOffset.Now,
                IsValid = true
            };
            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
                _installed.Add(installed);
                _unverifiedModels.Remove(descriptor.Id);
            }
            ModelsChanged?.Invoke(this, EventArgs.Empty);
            return new OcrModelDownloadResult { Success = true, Model = installed };
        }
        catch (OperationCanceledException)
        {
            preservePartial = true;
            return new OcrModelDownloadResult { Success = false, Error = "The OCR model download was cancelled." };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Advanced OCR model download failed for {Model}", descriptor.Id);
            return new OcrModelDownloadResult
            {
                Success = false,
                Error = "The advanced OCR model download failed. Check your connection and try again.",
                Details = ex.Message
            };
        }
        finally
        {
            if (!preservePartial)
            {
                foreach (var temp in tempFiles)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
                try
                {
                    var staging = Path.Combine(ModelDirectory, $".{descriptor.Id}.download");
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                }
                catch { }
            }
            _gate.Release();
        }
    }

    private async Task<InstalledOcrModel?> ValidateLlamaCppAsync(OcrModelDescriptor descriptor, string directory,
        CancellationToken cancellationToken)
    {
        if (descriptor.MainModel is null || descriptor.MmprojModel is null)
            return null;
        if (_llamaRuntime.GetInstalled(descriptor.RuntimeId ?? LlamaCppRuntimeCatalog.Vulkan.Id) is null)
        {
            var missingRuntime = new InstalledOcrModel
            {
                Descriptor = descriptor,
                DirectoryPath = directory,
                ActualBytes = 0,
                InstalledAt = Directory.GetCreationTimeUtc(directory),
                IsValid = false,
                ValidationError = "The llama.cpp runtime is not installed. Install the OCR model again to prepare it."
            };
            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
                _installed.Add(missingRuntime);
            }
            ModelsChanged?.Invoke(this, EventArgs.Empty);
            return missingRuntime;
        }
        try
        {
            var main = Path.Combine(directory, descriptor.MainModel.FileName);
            var mmproj = Path.Combine(directory, descriptor.MmprojModel.FileName);
            await VerifyFileAsync(main, descriptor.MainModel, cancellationToken);
            await VerifyFileAsync(mmproj, descriptor.MmprojModel, cancellationToken);
            EnsureGguf(directory, descriptor.MainModel.FileName);
            EnsureGguf(directory, descriptor.MmprojModel.FileName);
            var model = new InstalledOcrModel
            {
                Descriptor = descriptor,
                DirectoryPath = directory,
                ActualBytes = new FileInfo(main).Length + new FileInfo(mmproj).Length,
                InstalledAt = Directory.GetCreationTimeUtc(directory),
                IsValid = true
            };
            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
                _installed.Add(model);
                // SDR-15: a successful validate proves the catalog hashes,
                // so the model is no longer pending verification.
                _unverifiedModels.Remove(descriptor.Id);
            }
            ModelsChanged?.Invoke(this, EventArgs.Empty);
            return model;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Advanced OCR model validation failed for {Model}", descriptor.Id);
            var invalid = new InstalledOcrModel
            {
                Descriptor = descriptor,
                DirectoryPath = directory,
                ActualBytes = 0,
                InstalledAt = Directory.GetCreationTimeUtc(directory),
                IsValid = false,
                ValidationError = ex.Message
            };
            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
                _installed.Add(invalid);
            }
            ModelsChanged?.Invoke(this, EventArgs.Empty);
            return invalid;
        }
    }

    private static void EnsureGguf(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        using var stream = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        if (stream.Read(magic) != 4 || magic[0] != (byte)'G' || magic[1] != (byte)'G' ||
            magic[2] != (byte)'U' || magic[3] != (byte)'F')
            throw new InvalidDataException($"The file {fileName} is not a GGUF model.");
    }

    private async Task<(bool Success, string? Error, string? Details)> DownloadFileAsync(OcrModelFile file,
        string destination, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        try
        {
            await ResumableDownloader.DownloadAsync(_httpClient, file.DownloadUrl, destination, file.SizeBytes,
                (received, _) => progress?.Report(received), cancellationToken);
            return (true, null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message, file.DownloadUrl);
        }
    }

    private static void InstallDirectoryTransactional(string staging, string destination)
    {
        var backup = destination + ".backup";
        if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
        if (Directory.Exists(destination)) Directory.Move(destination, backup);
        try
        {
            Directory.Move(staging, destination);
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
        }
        catch
        {
            try
            {
                if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
                if (Directory.Exists(backup)) Directory.Move(backup, destination);
            }
            catch
            {
                // Keep the original error; a leftover backup remains recoverable.
            }

            throw;
        }
    }

    private static async Task VerifyFileAsync(string path, OcrModelFile file, CancellationToken cancellationToken)    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The OCR model file is missing.", path);
        if (info.Length != file.SizeBytes)
            throw new InvalidDataException($"The OCR model file has an unexpected size: {info.Length:N0} bytes.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024,
            useAsync: true);
        using var sha = SHA256.Create();
        var hash = Convert.ToHexString(await sha.ComputeHashAsync(stream, cancellationToken));
        if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The OCR model file failed its SHA-256 integrity check.");
    }

    private static void ValidateOnnxFiles(string directory, OcrModelDescriptor descriptor)
    {
        // ONNX Runtime is linked by the OCR engine. The engine performs the full
        // graph check when it opens the models; here we guard against truncated
        // files before exposing the installation as valid.
        foreach (var file in new[] { descriptor.DetectorFileName, descriptor.RecognizerFileName, descriptor.DictionaryFileName })
        {
            var path = Path.Combine(directory, file);
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                throw new InvalidDataException($"The OCR model file {file} is missing.");
        }
    }

    private static IReadOnlyList<string> FindDictionarySources(string fileName)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ocr", fileName),
            Path.Combine(AppContext.BaseDirectory, "Assets", "OCR", fileName),
            Path.Combine(AppContext.BaseDirectory, fileName)
        };
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && current is not null; i++, current = current.Parent)
        {
            candidates.Add(Path.Combine(current.FullName, "src", "PixelForge.Engines.OCR", "Resources", fileName));
            candidates.Add(Path.Combine(current.FullName, "third_party", "ocr", fileName));
        }

        return candidates.Where(File.Exists).ToList();
    }
}

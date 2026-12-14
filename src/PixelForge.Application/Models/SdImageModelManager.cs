using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PixelForge.Application.HuggingFace;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Models;

/// <summary>
/// Tracks Stable Diffusion image models installed under the configured SD
/// model directory: a persisted index (sd-models.json) records each file's
/// size and SHA-256 at install time (pinned from the Hugging Face LFS digest
/// when available, otherwise hashed after download). Startup scanning is
/// size-only and provisional; the first ResolveModelAsync in a process
/// proves every file by full SHA-256 before an entry is handed out. Loose
/// .safetensors/.gguf files dropped into the directory root are discovered
/// as provisional entries with an empty recorded hash, which Resolve fills in.
/// </summary>
public sealed class SdImageModelManager : ISdImageModelManager
{
    private const string IndexFileName = "sd-models.json";

    /// <summary>Minimum size for a file to be treated as a main diffusion checkpoint
    /// during folder import (keeps LoRAs/VAEs/encoders out of the model list).</summary>
    private const long MinImportMainFileBytes = 512L * 1024 * 1024;

    private static readonly JsonSerializerOptions IndexJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IAppPaths _paths;
    private readonly ISettingsService _settings;
    private readonly IHuggingFaceService _huggingFace;
    private readonly ILogger<SdImageModelManager> _logger;
    private readonly HttpClient _httpClient;
    private readonly object _lock = new();
    private readonly object _initializationLock = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly SemaphoreSlim _resolveGate = new(1, 1);
    private readonly List<InstalledSdModel> _installed = [];
    // Entries accepted at scan on size evidence only; their recorded hashes
    // have not been proven against the bytes in this process yet. Guarded by _lock.
    private readonly HashSet<string> _unverified = new(StringComparer.OrdinalIgnoreCase);
    // Entries whose bytes were SHA-256-verified by ResolveModelAsync itself
    // in this process. Guarded by _lock; cleared on reload/install/remove.
    private readonly HashSet<string> _verified = new(StringComparer.OrdinalIgnoreCase);
    // Size+mtime fingerprints of files whose SHA-256 was proven in this
    // process; a matching stat skips the full re-read on later resolves
    // (re-hashing an ~12GB bundle before every generation dominated
    // launch latency, especially on cold caches). Accepted residual: a
    // same-size swap with restored mtime inside one session goes
    // unnoticed until restart/reload. Guarded by _lock.
    private readonly Dictionary<string, (long Size, long MtimeTicks)> _fingerprints = new(StringComparer.OrdinalIgnoreCase);
    // SDR-17: set when sd-models.json was corrupt and quarantined; saves
    // are suppressed until RebuildIndexAsync. Guarded by _lock.
    private bool _indexSaveSuppressed;
    private Task? _initializationTask;
    private bool _initialized;
    private string _modelDirectory = "";

    public SdImageModelManager(IAppPaths paths, ISettingsService settings,
        IHuggingFaceService huggingFace, ILogger<SdImageModelManager> logger)
        : this(paths, settings, huggingFace, logger, CreateDefaultHttpClient())
    {
    }

    internal SdImageModelManager(IAppPaths paths, ISettingsService settings,
        IHuggingFaceService huggingFace, ILogger<SdImageModelManager> logger, HttpClient httpClient)
    {
        _paths = paths;
        _settings = settings;
        _huggingFace = huggingFace;
        _logger = logger;
        _httpClient = httpClient;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PixelForge/1.1 (+local desktop AI images)");
        return client;
    }

    public string ModelDirectory
    {
        get
        {
            lock (_lock)
            {
                // Before InitializeAsync runs, resolve on the fly from the
                // current settings so callers never see an empty path. The
                // cached field is only set once initialization fixes it.
                return string.IsNullOrWhiteSpace(_modelDirectory)
                    ? ResolveModelDirectory()
                    : _modelDirectory;
            }
        }
    }

    public IReadOnlyList<InstalledSdModel> InstalledModels
    {
        get
        {
            lock (_lock) return _installed.ToList();
        }
    }

    public event EventHandler? ModelsChanged;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return Task.CompletedTask;
        lock (_initializationLock)
        {
            if (_initialized) return Task.CompletedTask;
            return _initializationTask ??= InitializeCoreAsync(cancellationToken);
        }
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            lock (_lock) _modelDirectory = ResolveModelDirectory();
            await ReloadAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            lock (_initializationLock) _initializationTask = null;
        }
    }

    public InstalledSdModel? GetInstalled(string id)
    {
        lock (_lock)
            return _installed.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<InstalledSdModel?> ResolveModelAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var entry = GetInstalled(id);
        if (entry is not { IsValid: true }) return null;

        await _resolveGate.WaitAsync(cancellationToken);
        try
        {
            entry = GetInstalled(id);
            if (entry is not { IsValid: true }) return null;
            // SDR-10 residual: no fingerprint reuse - the parallel full
            // rehash below runs on every resolve.

            var files = EffectiveFiles(entry);
            if (files.Count == 0)
                return await MarkInvalidAsync(entry, "The installed model has no recorded files.", cancellationToken);

            var updatedFiles = new List<SdModelFile>(files);
            var recordedHash = false;
            // Multi-file bundles (e.g. a Z-Image GGUF plus its ~8GB encoder
            // and VAE, ~12GB total) are stat-checked and hashed concurrently:
            // each file gets its own stream/SHA-256 instance, results are
            // collected by index, and the decisions below still run in
            // recorded file order so the first failure wins exactly as the
            // old serial loop reported it. Hashing separate files is
            // disk/throughput-bound, so overlapping the reads shortens the
            // first resolve (which used to block AI Images navigation for
            // ~2 minutes on the Z-Image bundle). The whole resolve stays
            // under _resolveGate; single-file models keep the serial path.
            var checks = await CheckFilesForResolveAsync(entry, files, cancellationToken);
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                var check = checks[i];
                switch (check.Failure)
                {
                    case ResolveFileFailure.Missing:
                        return await MarkInvalidAsync(entry, $"The installed model file {file.FileName} is missing.", cancellationToken);
                    case ResolveFileFailure.SizeMismatch:
                        return await MarkInvalidAsync(entry, $"The installed model file {file.FileName} has an unexpected size.", cancellationToken);
                    case ResolveFileFailure.Empty:
                        return await MarkInvalidAsync(entry, $"The installed model file {file.FileName} is empty.", cancellationToken);
                    case ResolveFileFailure.ReadError:
                        _logger.LogWarning(check.Error, "Could not read SD model file {Path} for verification", check.Path);
                        return await MarkInvalidAsync(entry, $"The installed model file {file.FileName} could not be read.", cancellationToken);
                }

                var actualHash = check.ActualHash!;
                var actualLength = check.ActualLength;
                if (!string.IsNullOrWhiteSpace(file.Sha256) &&
                    !string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return await MarkInvalidAsync(entry,
                        $"The installed model file {file.FileName} failed its SHA-256 integrity check.", cancellationToken);
                }

                if (string.IsNullOrWhiteSpace(file.Sha256))
                {
                    updatedFiles[i] = file with { Sha256 = actualHash, SizeBytes = actualLength };
                    recordedHash = true;
                }
            }

            if (recordedHash)
            {
                entry = entry with { Files = updatedFiles };
                lock (_lock) ReplaceLocked(entry);
                await SaveIndexAsync(cancellationToken);
            }

            lock (_lock)
            {
                _verified.Add(entry.Id);
                _unverified.Remove(entry.Id);
            }

            return entry;
        }
        finally
        {
            _resolveGate.Release();
        }
    }

    public async Task<SdImageInstallResult> InstallFromHuggingFaceAsync(HfInstallRequest req,
        IProgress<SdImageDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        if (req is null || string.IsNullOrWhiteSpace(req.RepoId) || string.IsNullOrWhiteSpace(req.FileName))
            return new SdImageInstallResult { Success = false, Error = "Choose a Hugging Face repository and model file first." };
        if (!HuggingFaceService.HasSafePathSegments(req.RepoId) || !HuggingFaceService.HasSafePathSegments(req.FileName))
            return new SdImageInstallResult { Success = false, Error = "The repository or file path contains unsafe segments and was not downloaded." };

        var requestedFileName = Path.GetFileName(req.FileName.Trim()) ?? req.FileName.Trim();
        var fileBase = Path.GetFileNameWithoutExtension(requestedFileName);
        var id = $"{Sanitize(req.RepoId)}__{Sanitize(string.IsNullOrWhiteSpace(fileBase) ? "model" : fileBase)}";

        await _gate.WaitAsync(cancellationToken);
        var preservePartial = false;
        string? stagingDir = null;
        try
        {
            var modelDirectory = ModelDirectory;
            Directory.CreateDirectory(modelDirectory);

            HfModelDetail? detail = null;
            try
            {
                detail = await _huggingFace.GetDetailAsync(req.RepoId, includeReadme: false, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Detail is best-effort: gated or unreachable repositories
                // fall back to the request fields and hash-after-download.
                _logger.LogWarning(ex, "Hugging Face detail lookup failed for {Repo}; using request fields", req.RepoId);
            }

            if (detail is not null &&
                !string.Equals(detail.RepoId, req.RepoId, StringComparison.OrdinalIgnoreCase))
            {
                // SDR-03: never install bytes described by a different
                // repository than the one recorded as the source.
                _logger.LogWarning("Hugging Face detail was for {DetailRepo}, not requested {Repo}; ignoring detail", detail.RepoId, req.RepoId);
                detail = null;
            }

            HfModelFile? file = null;
            if (detail is not null)
            {
                // SDR-12: exact rfilename match only - a same-named file in
                // another repo directory must never be substituted.
                file = detail.Files.FirstOrDefault(f =>
                    string.Equals(f.FileName, req.FileName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (file is null)
                {
                    return new SdImageInstallResult
                    {
                        Success = false,
                        Error = $"File '{req.FileName}' was not found in repository '{req.RepoId}'."
                    };
                }
            }

            var fileNameOnly = Path.GetFileName(file?.FileName ?? requestedFileName) ?? requestedFileName;
            // SDR-03: only a pinned (request) or detail-provided hash may
            // canonise an install. Hash-after-download trust (recording
            // whatever bytes arrived as the canonical hash) is refused:
            // without a verifiable expected hash the install fails closed.
            var expectedSize = req.ExpectedSizeBytes ?? file?.SizeBytes ?? 0;
            var expectedSha = req.ExpectedSha256 ?? file?.Sha256;
            if (string.IsNullOrWhiteSpace(expectedSha))
            {
                return new SdImageInstallResult
                {
                    Success = false,
                    Error = "The model file's expected SHA-256 could not be determined, so the download was refused instead of trusting whatever bytes arrived. Check your connection and try again."
                };
            }
            if (!fileNameOnly.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) &&
                !fileNameOnly.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
                !fileNameOnly.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase))
            {
                return new SdImageInstallResult
                {
                    Success = false,
                    Error = "The selected file is not a diffusion model file (.safetensors, .gguf, or .ckpt). It was not installed."
                };
            }
            // SDR-12: build the URL from the REQUEST repo/file, never the
            // mutable detail's DownloadUrl (which is derived from the
            // response repo and could point anywhere a spoofed detail says).
            var downloadUrl = HuggingFaceService.BuildResolveUrl(req.RepoId, file?.FileName ?? req.FileName);
            var displayName = !string.IsNullOrWhiteSpace(req.DisplayName)
                ? req.DisplayName
                : detail?.Name ?? fileBase;
            var licenseName = req.LicenseName ?? detail?.LicenseName;

            stagingDir = Path.Combine(modelDirectory, $".{id}.download");
            Directory.CreateDirectory(stagingDir);
            var stagingFile = Path.Combine(stagingDir, fileNameOnly);

            _logger.LogInformation("Downloading SD model {Model} ({File}) from Hugging Face repo {Repo}",
                id, fileNameOnly, req.RepoId);
            progress?.Report(new SdImageDownloadProgress
            {
                ModelId = id, FileName = fileNameOnly, BytesReceived = 0,
                TotalBytes = expectedSize, Stage = "Downloading"
            });

            await ResumableDownloader.DownloadAsync(_httpClient, downloadUrl, stagingFile, expectedSize,
                (received, total) => progress?.Report(new SdImageDownloadProgress
                {
                    ModelId = id, FileName = fileNameOnly, BytesReceived = received,
                    TotalBytes = total > 0 ? total : expectedSize, Stage = "Downloading"
                }), cancellationToken);

            progress?.Report(new SdImageDownloadProgress
            {
                ModelId = id, FileName = fileNameOnly, BytesReceived = expectedSize,
                TotalBytes = expectedSize, Stage = "Verifying"
            });

            var actualSize = new FileInfo(stagingFile).Length;
            if (expectedSize > 0 && actualSize != expectedSize)
            {
                return new SdImageInstallResult
                {
                    Success = false,
                    Error = "The downloaded model has an unexpected file size. It was not installed.",
                    Details = $"Expected {expectedSize:N0} bytes, received {actualSize:N0}."
                };
            }

            var actualSha = await ComputeSha256Async(stagingFile, cancellationToken);
            if (!string.IsNullOrWhiteSpace(expectedSha) &&
                !string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                return new SdImageInstallResult
                {
                    Success = false,
                    Error = "The downloaded model failed its SHA-256 integrity check. It was not installed.",
                    Details = $"Expected {expectedSha}\nActual   {actualSha}"
                };
            }

            progress?.Report(new SdImageDownloadProgress
            {
                ModelId = id, FileName = fileNameOnly, BytesReceived = actualSize,
                TotalBytes = actualSize, Stage = "Installing"
            });

            var finalDir = Path.Combine(modelDirectory, id);
            InstallDirectoryTransactional(stagingDir, finalDir);

            var installed = new InstalledSdModel
            {
                Id = id,
                DisplayName = displayName,
                SourceRepo = req.RepoId,
                LicenseName = licenseName,
                DirectoryPath = finalDir,
                MainFileName = fileNameOnly,
                Files =
                [
                    new SdModelFile
                    {
                        RelativePath = fileNameOnly,
                        FileName = fileNameOnly,
                        SizeBytes = actualSize,
                        Sha256 = actualSha
                    }
                ],
                IsValid = true,
                InstalledAt = DateTimeOffset.Now,
                Architecture = fileNameOnly.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? "GGUF" : null
            };

            lock (_lock)
            {
                ReplaceLocked(installed);
                _verified.Add(id);
                _unverified.Remove(id);
            }

            await SaveIndexAsync(cancellationToken);
            ModelsChanged?.Invoke(this, EventArgs.Empty);
            _logger.LogInformation("Installed SD model {Model} ({Bytes:N0} bytes)", id, actualSize);
            progress?.Report(new SdImageDownloadProgress
            {
                ModelId = id, FileName = fileNameOnly, BytesReceived = actualSize,
                TotalBytes = actualSize, Stage = "Installed"
            });
            return new SdImageInstallResult { Success = true, Model = installed };
        }
        catch (OperationCanceledException)
        {
            // Staging (including the resume metadata written by
            // ResumableDownloader) is preserved so a retry can resume.
            preservePartial = true;
            return new SdImageInstallResult { Success = false, Error = "The model download was cancelled." };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SD model download failed for {Repo} file {File}", req.RepoId, req.FileName);
            return new SdImageInstallResult
            {
                Success = false,
                Error = "The model download failed. Check your connection and try again.",
                Details = ex.Message
            };
        }
        finally
        {
            if (!preservePartial && stagingDir is not null)
            {
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            }

            _gate.Release();
        }
    }


    public async Task<SdFolderImportResult> ImportFolderAsync(string folderPath,
        IProgress<SdImageImportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var errors = new List<string>();
        SdFolderImportResult Empty(int discovered = 0, int imported = 0, int skipped = 0, int bundles = 0,
            IReadOnlyList<InstalledSdModel>? models = null) => new()
        {
            FolderPath = folderPath ?? "",
            DiscoveredCount = discovered,
            ImportedCount = imported,
            SkippedExistingCount = skipped,
            BundleCount = bundles,
            Models = models ?? [],
            Errors = errors
        };

        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            errors.Add("The folder does not exist.");
            return Empty();
        }

        var fullRoot = Path.GetFullPath(folderPath);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            progress?.Report(new SdImageImportProgress
            {
                Stage = SdImageImportStage.Scanning, FilesScanned = 0, TotalFiles = 0, ModelsImported = 0
            });

            List<string> candidates;
            try
            {
                candidates = Directory.EnumerateFiles(fullRoot, "*.*", SearchOption.AllDirectories)
                    .Where(f => IsImportableModelExtension(f) && !IsComponentPath(f, fullRoot))
                    .Where(f => new FileInfo(f).Length >= MinImportMainFileBytes)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not scan folder {Folder} for SD models", fullRoot);
                errors.Add(ex.Message);
                return Empty();
            }

            var imported = new List<InstalledSdModel>();
            var skipped = 0;
            var bundles = 0;
            HashSet<string> knownPaths;
            lock (_lock)
            {
                knownPaths = new HashSet<string>(
                    _installed.SelectMany(e => EffectiveFiles(e).Select(f => Path.GetFullPath(FullPathFor(e, f)))),
                    StringComparer.OrdinalIgnoreCase);
            }

            for (var i = 0; i < candidates.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = candidates[i];
                progress?.Report(new SdImageImportProgress
                {
                    Stage = SdImageImportStage.Importing,
                    FilesScanned = i + 1,
                    TotalFiles = candidates.Count,
                    ModelsImported = imported.Count,
                    CurrentFileName = Path.GetFileName(candidate)
                });
                var fullCandidate = Path.GetFullPath(candidate);
                if (knownPaths.Contains(fullCandidate))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    var directory = Path.GetDirectoryName(fullCandidate)!;
                    var fileName = Path.GetFileName(fullCandidate);
                    var files = new List<SdModelFile>
                    {
                        new()
                        {
                            RelativePath = fileName,
                            FileName = fileName,
                            SizeBytes = new FileInfo(fullCandidate).Length,
                            Sha256 = ""
                        }
                    };
                    var bundleFiles = FindBundleComponents(fullCandidate);
                    files.AddRange(bundleFiles);
                    if (bundleFiles.Count > 0) bundles++;

                    var baseId = MakeImportId(fullCandidate);
                    var id = baseId;
                    lock (_lock)
                    {
                        var suffix = 2;
                        while (_installed.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))
                            id = $"{baseId}-{suffix++}";
                    }

                    var entry = new InstalledSdModel
                    {
                        Id = id,
                        DisplayName = Path.GetFileNameWithoutExtension(fileName),
                        SourceRepo = null,
                        LicenseName = null,
                        DirectoryPath = directory,
                        MainFileName = fileName,
                        Files = files,
                        IsValid = true,
                        ValidationError = null,
                        InstalledAt = SafeCreationTime(fullCandidate),
                        Architecture = fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? "GGUF" : null,
                        IsExternal = true
                    };
                    lock (_lock)
                    {
                        _installed.Add(entry);
                        _unverified.Add(id);
                    }
                    knownPaths.Add(fullCandidate);
                    foreach (var bundleFile in bundleFiles)
                        knownPaths.Add(Path.GetFullPath(FullPathFor(entry, bundleFile)));
                    imported.Add(entry);
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(candidate)}: {ex.Message}");
                }
            }

            await SaveIndexAsync(cancellationToken);
            ModelsChanged?.Invoke(this, EventArgs.Empty);
            progress?.Report(new SdImageImportProgress
            {
                Stage = SdImageImportStage.Done,
                FilesScanned = candidates.Count,
                TotalFiles = candidates.Count,
                ModelsImported = imported.Count
            });
            return Empty(candidates.Count, imported.Count, skipped, bundles, imported);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsImportableModelExtension(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".safetensors", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".gguf", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ckpt", StringComparison.OrdinalIgnoreCase);
    }

    // SDR-21: component detection considers only the path RELATIVE to the
    // scan root (plus the file name) - a user folder literally named
    // "clip" above the scan root must not classify every model under it as
    // a component, and absolute-path substrings must not leak in.
    private static bool IsComponentPath(string fullPath, string scanRoot)
    {
        string relative;
        try
        {
            relative = Path.GetRelativePath(Path.GetFullPath(scanRoot), Path.GetFullPath(fullPath));
        }
        catch
        {
            relative = Path.GetFileName(fullPath);
        }

        // Outside the scan root (or a bare filename): directory segments
        // carry no evidence, only the file-name rules below apply.
        if (!relative.StartsWith("..", StringComparison.Ordinal))
        {
            var segments = relative.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
            // All segments except the file name itself.
            for (var k = 0; k < segments.Length - 1; k++)
            {
                if (segments[k].Equals("vae", StringComparison.OrdinalIgnoreCase) ||
                    segments[k].Equals("text_encoders", StringComparison.OrdinalIgnoreCase) ||
                    segments[k].Equals("clip", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        var name = Path.GetFileNameWithoutExtension(fullPath).ToLowerInvariant();
        return name == "ae" ||
               name.Contains("text_encoder") || name.Contains("text-encoder") ||
               name.Contains("t5xxl") || name.Contains("_t5") || name.StartsWith("t5") ||
               name.Contains("clip_l") || name.Contains("clip_g") || name.Contains("clip-l") || name.Contains("clip-g") ||
               name.Contains("vae");
    }

    // SDR-21: bundle components bind ONLY from the model's own subtree:
    // sibling folders of the model's directory (../vae, ../text_encoders,
    // ../clip - the ComfyUI layout) first, then the model's own directory.
    // The user's scan root is never searched, so importing a multi-model
    // tree cannot attach one model's VAE/encoder to another model's GGUF.
    // Selection is deterministic (sibling roots first, file name order);
    // multiple candidates are logged, and a pick made from the model's own
    // folder because no sibling component exists is logged as a fallback.
    private List<SdModelFile> FindBundleComponents(string mainFilePath)
    {
        try
        {
            var ext = Path.GetExtension(mainFilePath);
            var candidateDir = Path.GetDirectoryName(mainFilePath)!;
            var isGguf = ext.Equals(".gguf", StringComparison.OrdinalIgnoreCase);
            var inDiffusionModels = string.Equals(
                Path.GetFileName(candidateDir), "diffusion_models", StringComparison.OrdinalIgnoreCase);
            if (!isGguf && !inDiffusionModels) return [];

            var parent = Path.GetDirectoryName(candidateDir);
            var siblingRoots = string.IsNullOrWhiteSpace(parent) ? [] : new List<string> { parent };
            var roots = new List<string>();
            roots.AddRange(siblingRoots);
            roots.Add(candidateDir);

            var vaeCandidates = new List<string>();
            var encoderCandidates = new List<string>();
            foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                vaeCandidates.AddRange(ModelFilesInFolder(Path.Combine(root, "vae"), mainFilePath));
                foreach (var encoderDir in new[] { "text_encoders", "clip" })
                    encoderCandidates.AddRange(ModelFilesInFolder(Path.Combine(root, encoderDir), mainFilePath));
            }

            var components = new List<string>();
            string? vaePath = vaeCandidates.FirstOrDefault();
            if (vaePath is not null)
            {
                components.Add(vaePath);
                if (vaeCandidates.Count > 1)
                    _logger.LogWarning(
                        "Multiple VAE candidates for SD model {Model}; deterministically binding {Chosen} (sibling ../vae preferred, then file-name order). Candidates: {Candidates}",
                        Path.GetFileName(mainFilePath), vaePath, string.Join(", ", vaeCandidates.Select(Path.GetFileName)));
                else if (siblingRoots.Count == 0 || !vaeCandidates.Any(p => IsInFolder(p, Path.Combine(siblingRoots[0], "vae"))))
                    _logger.LogInformation(
                        "SD model {Model} VAE {Chosen} was chosen by fallback from the model's own folder (no sibling ../vae candidate)",
                        Path.GetFileName(mainFilePath), vaePath);
            }

            var encoderPaths = encoderCandidates.Take(4).ToList();
            if (encoderPaths.Count > 0)
            {
                components.AddRange(encoderPaths);
                if (encoderCandidates.Count > encoderPaths.Count)
                    _logger.LogWarning(
                        "Multiple encoder candidates for SD model {Model}; binding the first {Bound} in deterministic order. Candidates: {Candidates}",
                        Path.GetFileName(mainFilePath), encoderPaths.Count, string.Join(", ", encoderCandidates.Select(Path.GetFileName)));
                else if (siblingRoots.Count > 0 &&
                         !encoderPaths.Any(p => siblingRoots.Any(r =>
                             IsInFolder(p, Path.Combine(r, "text_encoders")) ||
                             IsInFolder(p, Path.Combine(r, "clip")))))
                    _logger.LogInformation(
                        "SD model {Model} encoder(s) were chosen by fallback from the model's own folder (no sibling ../text_encoders or ../clip candidate)",
                        Path.GetFileName(mainFilePath));
            }

            return components.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => new SdModelFile
            {
                RelativePath = Path.GetRelativePath(candidateDir, p),
                FileName = Path.GetFileName(p),
                SizeBytes = new FileInfo(p).Length,
                Sha256 = ""
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look for SD bundle components next to {Model}", Path.GetFileName(mainFilePath));
            return [];
        }
    }

    private static bool IsInFolder(string filePath, string folder)
    {
        var fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullFile = Path.GetFullPath(filePath);
        return fullFile.StartsWith(fullFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> ModelFilesInFolder(string folder, string excludeFilePath)
    {
        if (!Directory.Exists(folder)) return [];
        var exclude = Path.GetFullPath(excludeFilePath);
        return Directory.EnumerateFiles(folder)
            .Where(IsImportableModelExtension)
            .Where(f => !string.Equals(Path.GetFullPath(f), exclude, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string MakeImportId(string fullPath)
    {
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fullPath)))[..8].ToLowerInvariant();
        return $"{Sanitize(Path.GetFileNameWithoutExtension(fullPath))}-{hash}";
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var entry = GetInstalled(id);
        if (entry is null) return;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            entry = GetInstalled(id);
            if (entry is null) return;

            var modelDirectory = Path.GetFullPath(ModelDirectory);
            var directory = DirectoryPathFor(entry);
            try
            {
                if (entry.IsExternal)
                {
                    // Imported in place from a user folder: unregister only,
                    // never delete the user's files.
                }
                else if (Directory.Exists(directory))
                {
                    var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var root = modelDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var isOwnFolder = full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    if (isOwnFolder && (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0)
                    {
                        Directory.Delete(full, recursive: true);
                    }
                    else if (isOwnFolder)
                    {
                        // SDR-04: a junction at the model folder must not
                        // redirect the recursive delete outside the root.
                        _logger.LogWarning("Skipping recursive delete of reparse-point SD model folder {Path}", full);
                    }
                    else
                    {
                        // Loose root-level model: delete only its recorded
                        // files, never the shared model directory.
                        foreach (var file in EffectiveFiles(entry))
                        {
                            var path = FullPathFor(entry, file);
                            if (File.Exists(path)) File.Delete(path);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove SD model {Model} at {Path}", id, directory);
                return;
            }

            lock (_lock)
            {
                _installed.RemoveAll(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                _verified.Remove(id);
                _unverified.Remove(id);
            }

            await SaveIndexAsync(cancellationToken);
            ModelsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetModelDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Choose a model folder.", nameof(path));
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(full);
        await _settings.UpdateAsync(s => s.StableDiffusion.ModelDirectory = full, cancellationToken);
        lock (_lock) _modelDirectory = full;
        await ReloadAsync(cancellationToken);
        _initialized = true;
    }

    // -- Scanning / index ---------------------------------------------------

    // SDR-04: entries persisted before IsExternal existed deserialize it as
    // false; re-derive it from location so a legacy folder import can never
    // delete the user's files on remove. Anything whose directory is not
    // strictly inside the model root is external by definition.
    private InstalledSdModel NormalizeLoadedEntry(InstalledSdModel entry)
    {
        if (entry.IsExternal) return entry;
        var directory = string.IsNullOrWhiteSpace(entry.DirectoryPath)
            ? DirectoryPathFor(entry)
            : entry.DirectoryPath;
        string full;
        try { full = Path.GetFullPath(directory); }
        catch { return entry with { IsExternal = true }; }
        var root = Path.GetFullPath(ModelDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var inside = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return inside ? entry : entry with { IsExternal = true };
    }

    // Entries imported before the SDR-21 subtree-only binding persisted
    // components resolved from the whole scan root (e.g. a ComfyUI-layout
    // diffusion model bound to a foreign root VAE/encoder, which sd.cpp
    // then refuses to load). Re-resolve external entries against their
    // own subtree on load; a non-empty fresh resolution replaces the
    // recorded component set. Managed (downloaded) bundles and empty
    // resolutions are left untouched.
    private InstalledSdModel RebindExternalBundleComponents(InstalledSdModel entry)
    {
        if (!entry.IsExternal) return entry;
        try
        {
            var mainPath = Path.GetFullPath(FullPathFor(entry, new SdModelFile
            {
                RelativePath = entry.MainFileName,
                FileName = Path.GetFileName(entry.MainFileName),
                SizeBytes = 0,
                Sha256 = ""
            }));
            if (!File.Exists(mainPath)) return entry;
            var fresh = FindBundleComponents(mainPath);
            if (fresh.Count == 0) return entry;

            var current = EffectiveFiles(entry);
            var mainFile = current.FirstOrDefault(f =>
                               string.Equals(f.FileName, entry.MainFileName, StringComparison.OrdinalIgnoreCase))
                           ?? current.FirstOrDefault();
            if (mainFile is null) return entry;

            var rebound = new List<SdModelFile> { mainFile };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { mainPath };
            foreach (var component in fresh)
            {
                var full = Path.GetFullPath(FullPathFor(entry, component));
                if (seen.Add(full)) rebound.Add(component);
            }

            var currentPaths = current.Select(f => Path.GetFullPath(FullPathFor(entry, f)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var reboundPaths = rebound.Select(f => Path.GetFullPath(FullPathFor(entry, f)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (currentPaths.SetEquals(reboundPaths)) return entry;

            _logger.LogWarning(
                "Rebound SD bundle components for {Model}: [{Old}] -> [{New}] (recorded components no longer match the model's own subtree)",
                entry.MainFileName,
                string.Join(", ", current.Select(f => f.FileName)),
                string.Join(", ", rebound.Select(f => f.FileName)));
            return entry with { Files = rebound };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not rebind SD bundle components for {Model}", entry.MainFileName);
            return entry;
        }
    }

    private async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await _reloadGate.WaitAsync(cancellationToken);
        try
        {
            string modelDirectory;
            lock (_lock) modelDirectory = _modelDirectory;
            Directory.CreateDirectory(modelDirectory);
            SweepStaleDownloadStaging(modelDirectory);
            lock (_lock)
            {
                _verified.Clear();
                _fingerprints.Clear();
            }

            var index = await LoadIndexAsync(cancellationToken);
            await RestoreModelBackupsAsync(index, cancellationToken);
            var scanned = new List<InstalledSdModel>();
            var unverified = new List<string>();

            foreach (var entry in index)
            {
                if (scanned.Any(m => string.Equals(m.Id, entry.Id, StringComparison.OrdinalIgnoreCase))) continue;
                var checkedEntry = CheckEntry(RebindExternalBundleComponents(NormalizeLoadedEntry(entry)), out var sizeOk);
                scanned.Add(checkedEntry);
                if (sizeOk) unverified.Add(checkedEntry.Id);
            }

            // Discover loose root-level model files the index does not know.
            var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in scanned)
            {
                foreach (var file in EffectiveFiles(entry)) knownPaths.Add(Path.GetFullPath(FullPathFor(entry, file)));
            }

            var looseChanged = false;
            foreach (var path in EnumerateLooseFiles(modelDirectory))
            {
                if (knownPaths.Contains(Path.GetFullPath(path))) continue;
                var fileName = Path.GetFileName(path);
                var length = new FileInfo(path).Length;
                var baseId = Sanitize(Path.GetFileNameWithoutExtension(fileName));
                var looseId = baseId;
                var suffix = 2;
                while (scanned.Any(m => string.Equals(m.Id, looseId, StringComparison.OrdinalIgnoreCase)))
                    looseId = $"{baseId}-{suffix++}";

                var valid = length > 0;
                scanned.Add(new InstalledSdModel
                {
                    Id = looseId,
                    DisplayName = Path.GetFileNameWithoutExtension(fileName),
                    SourceRepo = null,
                    LicenseName = null,
                    DirectoryPath = modelDirectory,
                    MainFileName = fileName,
                    Files =
                    [
                        new SdModelFile
                        {
                            RelativePath = fileName,
                            FileName = fileName,
                            SizeBytes = length,
                            Sha256 = ""
                        }
                    ],
                    IsValid = valid,
                    ValidationError = valid ? null : "The model file is empty.",
                    InstalledAt = SafeCreationTime(path),
                    Architecture = fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? "GGUF" : null
                });
                if (valid) unverified.Add(looseId);
                looseChanged = true;
            }

            var changed = looseChanged || scanned.Count != index.Count ||
                          scanned.Any(m => index.All(i =>
                              !string.Equals(i.Id, m.Id, StringComparison.OrdinalIgnoreCase) ||
                              !SameEntry(i, m)));

            lock (_lock)
            {
                _installed.Clear();
                _installed.AddRange(scanned);
                _unverified.Clear();
                foreach (var id in unverified) _unverified.Add(id);
            }

            if (changed) await SaveIndexAsync(cancellationToken);
            ModelsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    private InstalledSdModel CheckEntry(InstalledSdModel entry, out bool sizeOk)
    {
        var files = EffectiveFiles(entry);
        if (files.Count == 0)
        {
            sizeOk = false;
            return entry with
            {
                IsValid = false,
                ValidationError = "The installed model has no recorded files."
            };
        }

        sizeOk = true;
        string? error = null;
        foreach (var file in files)
        {
            var path = FullPathFor(entry, file);
            if (!File.Exists(path))
            {
                sizeOk = false;
                error = $"The installed model file {file.FileName} is missing.";
                break;
            }

            var length = new FileInfo(path).Length;
            if (length == 0 || (file.SizeBytes > 0 && length != file.SizeBytes))
            {
                sizeOk = false;
                error = $"The installed model file {file.FileName} has an unexpected size.";
                break;
            }
        }

        // Provisional: a same-size tampered file still reads valid here;
        // ResolveModelAsync proves the recorded hash on first use.
        return entry with
        {
            IsValid = sizeOk,
            ValidationError = sizeOk ? null : error
        };
    }

    // SDR-20: sweep ".{id}.download" staging directories left by a killed
    // install. Reload runs under _reloadGate at startup (and on directory
    // change); no install staging is exempted, matching the runtime
    // managers' .extract sweep.
    private void SweepStaleDownloadStaging(string modelDirectory)
    {
        try
        {
            foreach (var directory in Directory.GetDirectories(modelDirectory))
            {
                var name = Path.GetFileName(directory);
                if (!name.StartsWith(".", StringComparison.Ordinal) ||
                    !name.EndsWith(".download", StringComparison.OrdinalIgnoreCase))
                    continue;
                _logger.LogInformation("Sweeping stale SD model download staging directory {Path}", directory);
                try { Directory.Delete(directory, recursive: true); } catch { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not sweep stale SD model download staging in {Directory}", modelDirectory);
        }
    }

    // SDR-20: restore a valid .backup when an app-managed model's
    // destination is missing (crash between the transactional moves), and
    // sweep stale .backup copies when the destination exists. Validity =
    // every effective file present in the backup with matching size and,
    // where a hash was recorded, matching SHA-256. External (folder-
    // imported) entries are never moved or deleted here.
    private async Task RestoreModelBackupsAsync(IReadOnlyList<InstalledSdModel> index, CancellationToken cancellationToken)
    {
        foreach (var rawEntry in index)
        {
            var entry = NormalizeLoadedEntry(rawEntry);
            if (entry.IsExternal) continue;
            var destination = DirectoryPathFor(entry);
            var backup = destination + ".backup";
            if (!Directory.Exists(backup)) continue;
            if (Directory.Exists(destination))
            {
                _logger.LogInformation("Sweeping stale SD model backup {Path}", backup);
                try { Directory.Delete(backup, recursive: true); } catch { }
                continue;
            }

            var valid = true;
            foreach (var file in EffectiveFiles(entry))
            {
                var relative = string.IsNullOrWhiteSpace(file.RelativePath) ? file.FileName : file.RelativePath;
                relative = relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(relative)) relative = Path.GetFileName(relative);
                var backupFile = Path.GetFullPath(Path.Combine(backup, relative));
                // A backup file must stay inside the backup directory.
                var backupRoot = Path.GetFullPath(backup).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!backupFile.StartsWith(backupRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(backupFile, backupRoot, StringComparison.OrdinalIgnoreCase))
                {
                    valid = false;
                    break;
                }
                if (!File.Exists(backupFile)) { valid = false; break; }
                var length = new FileInfo(backupFile).Length;
                if (file.SizeBytes > 0 && length != file.SizeBytes) { valid = false; break; }
                if (!string.IsNullOrWhiteSpace(file.Sha256))
                {
                    var hash = await ComputeSha256Async(backupFile, cancellationToken);
                    if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase)) { valid = false; break; }
                }
            }

            if (!valid || EffectiveFiles(entry).Count == 0)
            {
                _logger.LogWarning(
                    "SD model backup {Backup} was not restored: it does not match the recorded files for model {Model}",
                    backup, entry.Id);
                continue;
            }

            Directory.Move(backup, destination);
            _logger.LogWarning("Restored SD model backup {Backup} to {Destination} after an interrupted install", backup, destination);
        }
    }

    private async Task<List<InstalledSdModel>> LoadIndexAsync(CancellationToken cancellationToken)
    {
        string modelDirectory;
        lock (_lock) modelDirectory = _modelDirectory;
        var path = Path.Combine(modelDirectory, IndexFileName);
        if (!File.Exists(path)) return [];
        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            return JsonSerializer.Deserialize<List<InstalledSdModel>>(json, IndexJson) ?? [];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // SDR-17: a corrupt index used to degrade to [] and the next
            // save silently overwrote it, unregistering every
            // subdirectory-installed model. Quarantine the file, warn the
            // user (log), and suppress saves until an explicit rebuild.
            var quarantined = QuarantineCorruptIndex(path);
            lock (_lock) _indexSaveSuppressed = true;
            _logger.LogWarning(ex,
                "The SD model index {Path} is corrupt and was quarantined to {Quarantined}. Rebuilding the SD model index from disk; subdirectory-installed models may need to be re-imported after the rebuild.",
                path, quarantined ?? "<quarantine failed>");
            _ = RebuildAfterQuarantineAsync();
            return [];
        }
    }

    // SDR-17 follow-up: without any UI affordance, suppressed saves would
    // degrade every launch to a full rescan. The corrupt file is already
    // preserved as .bad-<timestamp>, so rebuild automatically (the rescan
    // only re-discovers on-disk models; nothing else is mutated).
    private async Task RebuildAfterQuarantineAsync()
    {
        try { await RebuildIndexAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Automatic SD model index rebuild after quarantine failed"); }
    }

    private string? QuarantineCorruptIndex(string indexPath)
    {
        try
        {
            var stamp = DateTimeOffset.Now.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture);
            var quarantinePath = indexPath + ".bad-" + stamp;
            File.Move(indexPath, quarantinePath, overwrite: false);
            return quarantinePath;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not quarantine corrupt SD model index {Path}", indexPath);
            return null;
        }
    }

    /// <summary>SDR-17: explicit user-confirmed rebuild after a corrupt
    /// index was quarantined. Clears the save suppression and rescans the
    /// model directory, writing a fresh index. Models that lived only in
    /// the quarantined index (subdirectory installs) are not recreated by
    /// the root scan; re-import their folders if needed.</summary>
    public async Task RebuildIndexAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        lock (_lock) _indexSaveSuppressed = false;
        await ReloadAsync(cancellationToken);
        // ReloadAsync only saves when the scan changed something; force the
        // fresh index out so a rebuild is observable on disk.
        await SaveIndexAsync(cancellationToken);
    }

    private async Task SaveIndexAsync(CancellationToken cancellationToken)
    {
        // SDR-17: never overwrite a quarantined corrupt index implicitly.
        lock (_lock)
        {
            if (_indexSaveSuppressed)
            {
                _logger.LogWarning("Not saving the SD model index because the previous index was corrupt and quarantined. Rebuild the index explicitly (RebuildIndexAsync) to resume saving.");
                return;
            }
        }

        await _indexGate.WaitAsync(cancellationToken);
        try
        {
            string modelDirectory;
            List<InstalledSdModel> snapshot;
            lock (_lock)
            {
                modelDirectory = _modelDirectory;
                snapshot = _installed.ToList();
            }

            var path = Path.Combine(modelDirectory, IndexFileName);
            var temp = path + ".tmp";
            var json = JsonSerializer.Serialize(snapshot, IndexJson);
            await File.WriteAllTextAsync(temp, json, cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save the SD model index");
        }
        finally
        {
            _indexGate.Release();
        }
    }

    private async Task<InstalledSdModel?> MarkInvalidAsync(InstalledSdModel entry, string error,
        CancellationToken cancellationToken)
    {
        var invalid = entry with { IsValid = false, ValidationError = error };
        lock (_lock)
        {
            ReplaceLocked(invalid);
            _verified.Remove(entry.Id);
            _unverified.Remove(entry.Id);
        }

        await SaveIndexAsync(cancellationToken);
        ModelsChanged?.Invoke(this, EventArgs.Empty);
        return null;
    }

    // -- Helpers -------------------------------------------------------------

    private string ResolveModelDirectory()
    {
        string? configured = null;
        try
        {
            configured = _settings.Settings?.StableDiffusion?.ModelDirectory;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the configured SD model directory");
        }

        if (!string.IsNullOrWhiteSpace(configured))
        {
            try { return Path.GetFullPath(configured); }
            catch { return configured; }
        }

        return Path.Combine(_paths.DefaultModelDirectory, "stable-diffusion");
    }

    private static IEnumerable<string> EnumerateLooseFiles(string modelDirectory)
    {
        foreach (var pattern in new[] { "*.safetensors", "*.gguf" })
        {
            string[] files;
            try { files = Directory.GetFiles(modelDirectory, pattern); }
            catch { continue; }
            foreach (var file in files) yield return file;
        }
    }

    private string DirectoryPathFor(InstalledSdModel entry) =>
        string.IsNullOrWhiteSpace(entry.DirectoryPath)
            ? Path.Combine(ModelDirectory, SafeIdSegment(entry.Id))
            : entry.DirectoryPath;

    // SDR-04: a persisted Id must never traverse out of the model root via
    // the fallback combine above.
    private static string SafeIdSegment(string? id)
    {
        var segment = Path.GetFileName(id ?? "");
        return string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ? "model" : segment;
    }

    private string FullPathFor(InstalledSdModel entry, SdModelFile file)
    {
        var relative = string.IsNullOrWhiteSpace(file.RelativePath) ? file.FileName : file.RelativePath;
        if (string.IsNullOrWhiteSpace(relative)) relative = entry.MainFileName;
        relative = relative.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relative)) relative = Path.GetFileName(relative);
        var combined = Path.GetFullPath(Path.Combine(DirectoryPathFor(entry), relative));
        if (!entry.IsExternal)
        {
            // SDR-04: app-managed (non-external) files must stay inside the
            // model root; clamp a traversal RelativePath back to its file
            // name. External (folder-imported) entries legitimately use
            // "../vae/..." bundle relatives against the user's own layout
            // and are never deleted by RemoveAsync.
            var root = Path.GetFullPath(ModelDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!combined.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(combined.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(DirectoryPathFor(entry), Path.GetFileName(relative));
            }
        }
        return combined;
    }

    private static IReadOnlyList<SdModelFile> EffectiveFiles(InstalledSdModel entry)
    {
        if (entry.Files is { Count: > 0 }) return entry.Files;
        if (!string.IsNullOrWhiteSpace(entry.MainFileName))
        {
            return
            [
                new SdModelFile
                {
                    RelativePath = entry.MainFileName,
                    FileName = Path.GetFileName(entry.MainFileName),
                    SizeBytes = 0,
                    Sha256 = ""
                }
            ];
        }

        return [];
    }

    private void ReplaceLocked(InstalledSdModel entry)
    {
        _installed.RemoveAll(m => string.Equals(m.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
        _installed.Add(entry);
    }

    private static bool SameEntry(InstalledSdModel a, InstalledSdModel b)
    {
        if (a.IsValid != b.IsValid) return false;
        if (!string.Equals(a.ValidationError, b.ValidationError, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.DirectoryPath, b.DirectoryPath, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(a.MainFileName, b.MainFileName, StringComparison.OrdinalIgnoreCase)) return false;
        var aFiles = a.Files ?? [];
        var bFiles = b.Files ?? [];
        if (aFiles.Count != bFiles.Count) return false;
        for (var i = 0; i < aFiles.Count; i++)
        {
            if (aFiles[i].SizeBytes != bFiles[i].SizeBytes) return false;
            if (!string.Equals(aFiles[i].Sha256, bFiles[i].Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(aFiles[i].RelativePath, bFiles[i].RelativePath, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    private static DateTimeOffset SafeCreationTime(string path)
    {
        try { return File.GetCreationTime(path); }
        catch { return DateTimeOffset.Now; }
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

     internal static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            256 * 1024, useAsync: true);
        using var sha = SHA256.Create();
        return Convert.ToHexString(await sha.ComputeHashAsync(stream, cancellationToken));
    }

    /// <summary>
    /// Hashes several independent files concurrently (each with its own
    /// stream and SHA-256 instance) and returns the hashes in input order.
    /// A single path keeps the plain serial path. Throws on the first read
    /// failure like the serial loop; ResolveModelAsync uses
    /// CheckFilesForResolveAsync below when it needs per-file outcomes
    /// instead of an exception.
    /// </summary>
    internal static async Task<string[]> ComputeSha256ParallelAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
            return [];
        if (paths.Count == 1)
            return [await ComputeSha256Async(paths[0], cancellationToken)];

        var results = new string[paths.Count];
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4),
            CancellationToken = cancellationToken
        };
        await Parallel.ForEachAsync(
            Enumerable.Range(0, paths.Count), options,
            async (index, ct) => { results[index] = await ComputeSha256Async(paths[index], ct); });
        return results;
    }

    private enum ResolveFileFailure
    {
        None,
        Missing,
        SizeMismatch,
        Empty,
        ReadError
    }

    private sealed record ResolveFileCheck(
        ResolveFileFailure Failure, string Path, long ActualLength, string? ActualHash, Exception? Error);

    /// <summary>
    /// Per-file stat + hash for ResolveModelAsync, run concurrently across
    /// files. Each index writes only its own slot, and the caller applies
    /// the results in recorded order, so precedence (missing before size
    /// before empty before read-error before hash-mismatch, first file
    /// first) is identical to the former serial loop. OperationCanceled
    /// is never captured as a read error: it propagates.
    /// </summary>
    private async Task<ResolveFileCheck[]> CheckFilesForResolveAsync(
        InstalledSdModel entry, IReadOnlyList<SdModelFile> files, CancellationToken cancellationToken)
    {
        var checks = new ResolveFileCheck[files.Count];
        if (files.Count == 1)
        {
            checks[0] = await CheckFileForResolveAsync(entry, files[0], cancellationToken);
            return checks;
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4),
            CancellationToken = cancellationToken
        };
        await Parallel.ForEachAsync(
            Enumerable.Range(0, files.Count), options,
            async (index, ct) =>
            {
                checks[index] = await CheckFileForResolveAsync(entry, files[index], ct);
            });
        return checks;
    }

    private async Task<ResolveFileCheck> CheckFileForResolveAsync(
        InstalledSdModel entry, SdModelFile file, CancellationToken cancellationToken)
    {
        var path = FullPathFor(entry, file);
        if (!File.Exists(path))
            return new ResolveFileCheck(ResolveFileFailure.Missing, path, 0, null, null);
        var actualLength = new FileInfo(path).Length;
        if (file.SizeBytes > 0 && actualLength != file.SizeBytes)
            return new ResolveFileCheck(ResolveFileFailure.SizeMismatch, path, actualLength, null, null);
        if (actualLength == 0)
            return new ResolveFileCheck(ResolveFileFailure.Empty, path, actualLength, null, null);

        var mtimeTicks = File.GetLastWriteTimeUtc(path).Ticks;
        if (!string.IsNullOrWhiteSpace(file.Sha256))
        {
            lock (_lock)
            {
                if (_fingerprints.TryGetValue(path, out var fp) &&
                    fp.Size == actualLength && fp.MtimeTicks == mtimeTicks)
                    return new ResolveFileCheck(ResolveFileFailure.None, path, actualLength, file.Sha256, null);
            }
        }

        try
        {
            var actualHash = await ComputeSha256Async(path, cancellationToken);
            lock (_lock) _fingerprints[path] = (actualLength, mtimeTicks);
            return new ResolveFileCheck(ResolveFileFailure.None, path, actualLength, actualHash, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ResolveFileCheck(ResolveFileFailure.ReadError, path, actualLength, null, ex);
        }
    }

    /// <summary>
    /// Log-safe id segment: letters, digits, '-' and '_' survive; everything
    /// else (including '/' from repo ids and '.' from file names) becomes '-',
    /// runs of '-' collapse, and the result is trimmed. Empty becomes "model".
    /// </summary>
    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "model";
        var builder = new StringBuilder(value.Length);
        var previousDash = false;
        foreach (var c in value.Trim())
        {
            var allowed = char.IsLetterOrDigit(c) || c == '-' || c == '_';
            var ch = allowed ? c : '-';
            if (ch == '-')
            {
                if (previousDash) continue;
                previousDash = true;
            }
            else
            {
                previousDash = false;
            }

            builder.Append(ch);
        }

        var result = builder.ToString().Trim('-', '.', ' ');
        return result.Length == 0 ? "model" : result;
    }
}
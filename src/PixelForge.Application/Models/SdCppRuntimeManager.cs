using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Models;

/// <summary>
/// Downloads, verifies and tracks prebuilt stable-diffusion.cpp runtimes.
/// Mirrors the llama.cpp runtime manager flow (resumable download, size +
/// SHA-256 verification, safe extraction, smoke test, integrity manifest,
/// transactional install) and additionally supports a second overlay package
/// (CUDA runtime DLLs) extracted over the main package. The installed index
/// (<c>installed-sdcpp-runtimes.json</c>) stores the full descriptor plus the
/// install time so dynamically built update descriptors survive restarts.
/// </summary>
public sealed class SdCppRuntimeManager : ISdCppRuntimeManager
{
    private sealed record IndexEntry(SdCppRuntimeDescriptor Descriptor, DateTimeOffset InstalledAt);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        IgnoreReadOnlyProperties = true
    };

    private readonly IAppPaths _paths;
    private readonly IProcessRunner _processRunner;
    private readonly IGpuMemoryService _gpuMemoryService;
    private readonly ISettingsService _settings;
    private readonly ILogger<SdCppRuntimeManager> _logger;
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object _lock = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<InstalledSdCppRuntime> _installed = [];
    private string? _gpuVendor;
    private bool _initialized;
    // SDR-17: set when the persisted index was corrupt (and quarantined);
    // SaveIndexAsync refuses to overwrite while this is set until the user
    // confirms a rebuild via RebuildIndexAsync. Guarded by _lock.
    private bool _indexSaveSuppressed;

    public SdCppRuntimeManager(IAppPaths paths, IProcessRunner processRunner,
        IGpuMemoryService gpuMemoryService, ISettingsService settings,
        ILogger<SdCppRuntimeManager> logger)
    {
        _paths = paths;
        _processRunner = processRunner;
        _gpuMemoryService = gpuMemoryService;
        _settings = settings;
        _logger = logger;
        RuntimeDirectory = Path.Combine(paths.RootDirectory, "runtimes", "stable-diffusion");
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("PixelForge/1.1 (+local desktop AI images)");
    }

    public string RuntimeDirectory { get; }

    /// <summary>GPU vendor string cached by <see cref="InitializeAsync"/>
    /// ("NVIDIA"/"AMD"/"Intel"/"Unknown"), or null before initialization.
    /// Exposed so the update service can order alternative backends by
    /// vendor without re-querying DXGI synchronously.</summary>
    public string? GpuVendor => _gpuVendor;
    public IReadOnlyList<SdCppRuntimeDescriptor> AvailableRuntimes => SdCppRuntimeCatalog.All;
    public IReadOnlyList<InstalledSdCppRuntime> InstalledRuntimes
    {
        get
        {
            lock (_lock) return _installed.ToList();
        }
    }

    public event EventHandler? RuntimesChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized) return;
            Directory.CreateDirectory(RuntimeDirectory);
            await ReconcileRuntimeDirectoryAsync(cancellationToken);

            // Presence + integrity-manifest inspection only: never execute
            // an installed binary from InitializeAsync. Descriptors come
            // from the persisted index first (dynamic update installs carry
            // a newer descriptor than the pinned catalog), then the catalog.
            var index = await LoadIndexAsync(cancellationToken);
            var descriptors = new List<SdCppRuntimeDescriptor>();
            foreach (var entry in index)
            {
                if (descriptors.All(d => !string.Equals(d.Id, entry.Descriptor.Id, StringComparison.OrdinalIgnoreCase)))
                    descriptors.Add(entry.Descriptor);
            }
            foreach (var descriptor in SdCppRuntimeCatalog.All)
            {
                if (descriptors.All(d => !string.Equals(d.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase)))
                    descriptors.Add(descriptor);
            }

            var installed = new List<InstalledSdCppRuntime>();
            foreach (var descriptor in descriptors)
            {
                var entry = index.FirstOrDefault(i =>
                    string.Equals(i.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
                var runtime = await InspectAsync(descriptor, entry, cancellationToken);
                if (runtime is not null) installed.Add(runtime);
            }

            lock (_lock)
            {
                _installed.Clear();
                _installed.AddRange(installed);
            }

            // Cache the GPU vendor now (InitializeAsync is async); the
            // synchronous GetInstalled() selection cannot query DXGI itself.
            try
            {
                var gpu = await _gpuMemoryService.GetAsync(cancellationToken);
                _gpuVendor = gpu.Vendor;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not determine the GPU vendor for sd.cpp backend selection");
                _gpuVendor = null;
            }

            _initialized = true;
            RuntimesChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    public InstalledSdCppRuntime? GetInstalled(string id)
    {
        lock (_lock)
            return _installed.FirstOrDefault(r =>
                string.Equals(r.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase) && r.IsValid);
    }

    public InstalledSdCppRuntime? GetInstalled()
    {
        List<InstalledSdCppRuntime> valid;
        lock (_lock)
            valid = _installed.Where(r => r.IsValid).ToList();
        if (valid.Count == 0) return null;

        var selectedId = GpuBackendSelector.SelectPreferred(
            _gpuVendor, ReadBackendPreference(), valid.Select(r => r.Descriptor.Id));
        if (selectedId is not null)
        {
            var selected = valid.FirstOrDefault(r =>
                string.Equals(r.Descriptor.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            if (selected is not null) return selected;
        }

        // Selector found nothing (for example only a backend that cannot
        // run on the detected vendor is installed, but the user installed
        // it explicitly): any valid runtime is better than none. Selection
        // normally follows GpuBackendSelector.PreferenceOrder - explicit
        // user preference first, then the vendor chain (AMD picks ROCm
        // over Vulkan, NVIDIA picks CUDA 12 over Vulkan, CPU last).
        return valid[0];
    }

    public string? GetInstalledVersionTag() => GetInstalled()?.Descriptor.Version;

    public async Task<SdCppRuntimeDownloadResult> DownloadAsync(string id,
        IProgress<SdCppRuntimeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var descriptor = SdCppRuntimeCatalog.Find(id);
        if (descriptor is null)
            return new SdCppRuntimeDownloadResult { Success = false, Error = "Unknown stable-diffusion.cpp runtime." };
        return await DownloadAsync(descriptor, progress, cancellationToken);
    }

    public async Task<SdCppRuntimeDownloadResult> DownloadAsync(SdCppRuntimeDescriptor descriptor,
        IProgress<SdCppRuntimeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // SDR-02: never download/extract/smoke-execute from an unvalidated
        // descriptor (index- or update-derived), whatever its URL/hash claim.
        if (!IsDescriptorSafe(descriptor, out var descriptorError))
        {
            return new SdCppRuntimeDownloadResult
            {
                Success = false,
                Error = "The stable-diffusion.cpp runtime descriptor failed safety validation and was not downloaded.",
                Details = descriptorError
            };
        }
        await _gate.WaitAsync(cancellationToken);
        string? tempZip = null;
        string? tempOverlayZip = null;
        string? tempExtract = null;
        var preservePartial = false;
        try
        {
            Directory.CreateDirectory(RuntimeDirectory);
            tempZip = Path.Combine(RuntimeDirectory, descriptor.InstallDirectoryName + ".download.zip");
            tempExtract = Path.Combine(RuntimeDirectory, descriptor.InstallDirectoryName + ".extract");
            if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, recursive: true);

            try
            {
                await DownloadAndVerifyAsync(descriptor.DownloadUrl, descriptor.FileSizeBytes,
                    descriptor.Sha256, tempZip, descriptor.Id, progress, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return DownloadError(ex, descriptor);
            }
            progress?.Report(new SdCppRuntimeProgress
            {
                RuntimeId = descriptor.Id,
                BytesReceived = descriptor.FileSizeBytes,
                TotalBytes = descriptor.FileSizeBytes,
                Stage = "Extracting"
            });
            Directory.CreateDirectory(tempExtract);
            await Task.Run(() => SafeExtractZip(tempZip, tempExtract), cancellationToken);

            // CUDA builds ship their runtime DLLs as a separate overlay
            // package; extract it over the main package before any smoke
            // test (the executables cannot even load without the DLLs).
            if (!string.IsNullOrWhiteSpace(descriptor.OverlayDownloadUrl))
            {
                tempOverlayZip = Path.Combine(RuntimeDirectory, descriptor.InstallDirectoryName + ".overlay.download.zip");
                try
                {
                    await DownloadAndVerifyAsync(descriptor.OverlayDownloadUrl,
                        descriptor.OverlayFileSizeBytes, descriptor.OverlaySha256,
                        tempOverlayZip, descriptor.Id, progress, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return DownloadError(ex, descriptor);
                }
                await Task.Run(() => SafeExtractZip(tempOverlayZip!, tempExtract!), cancellationToken);
            }

            // SDR-07: write the integrity manifest BEFORE smoke-executing
            // any extracted binary, so files a binary drops during --help
            // are never enrolled as trusted. The ZIP hash above is the
            // trust root for this ordering.
            await RuntimeIntegrityManifest.WriteAsync(tempExtract, cancellationToken);

            var validation = await ValidateDirectoryAsync(descriptor, tempExtract, cancellationToken);
            if (!validation.IsValid)
            {
                return new SdCppRuntimeDownloadResult
                {
                    Success = false,
                    Error = "The stable-diffusion.cpp package is incomplete or cannot start.",
                    Details = validation.ValidationError
                };
            }

            progress?.Report(new SdCppRuntimeProgress
            {
                RuntimeId = descriptor.Id,
                BytesReceived = descriptor.FileSizeBytes,
                TotalBytes = descriptor.FileSizeBytes,
                Stage = "Installing"
            });

            var finalDirectory = Path.Combine(RuntimeDirectory, descriptor.InstallDirectoryName);
            InstallDirectoryTransactional(tempExtract, finalDirectory);
            tempExtract = null;

            var installed = await InspectAsync(descriptor,
                new IndexEntry(descriptor, DateTimeOffset.Now), cancellationToken);
            if (installed is null || !installed.IsValid)
            {
                _logger.LogWarning("Installed sd.cpp runtime {Runtime} failed post-install manifest verification: {Error}", descriptor.Id, installed?.ValidationError);
                return new SdCppRuntimeDownloadResult
                {
                    Success = false,
                    Error = "The stable-diffusion.cpp runtime could not be validated after installation: " + (installed?.ValidationError ?? "unknown validation failure"),
                    Details = installed?.ValidationError
                };
            }

            lock (_lock)
            {
                _installed.RemoveAll(r => string.Equals(r.Descriptor.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
                _installed.Add(installed);
            }
            await SaveIndexAsync(cancellationToken);
            RuntimesChanged?.Invoke(this, EventArgs.Empty);
            _logger.LogInformation("Installed sd.cpp runtime {Runtime} ({Bytes:N0} bytes)", descriptor.Id, installed.SizeBytes);
            return new SdCppRuntimeDownloadResult { Success = true, Runtime = installed };
        }
        catch (OperationCanceledException)
        {
            preservePartial = true;
            return new SdCppRuntimeDownloadResult { Success = false, Error = "The stable-diffusion.cpp runtime download was cancelled." };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "stable-diffusion.cpp runtime download failed for {Runtime}", descriptor.Id);
            return new SdCppRuntimeDownloadResult
            {
                Success = false,
                Error = "The stable-diffusion.cpp runtime download failed.",
                Details = ex.Message
            };
        }
        finally
        {
            if (!preservePartial)
            {
                TryDeleteFile(tempZip);
                TryDeleteFile(tempZip is null ? null : tempZip + ".resume.json");
                TryDeleteFile(tempOverlayZip);
                TryDeleteFile(tempOverlayZip is null ? null : tempOverlayZip + ".resume.json");
                TryDeleteDirectory(tempExtract);
            }
            _gate.Release();
        }
    }

    public async Task<InstalledSdCppRuntime?> ValidateAsync(string id, CancellationToken cancellationToken = default)
    {
        var descriptor = FindDescriptor(id);
        if (descriptor is null) return null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.Combine(RuntimeDirectory, descriptor.InstallDirectoryName);
            if (!Directory.Exists(directory))
            {
                lock (_lock)
                    _installed.RemoveAll(r => string.Equals(r.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase));
                await SaveIndexAsync(cancellationToken);
                RuntimesChanged?.Invoke(this, EventArgs.Empty);
                return null;
            }

            // Never execute an unverified binary: verify the install manifest
            // before the --help smoke test touches an installed directory.
            var index = await LoadIndexAsync(cancellationToken);
            var entry = index.FirstOrDefault(i =>
                string.Equals(i.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase));
            var (manifestOk, manifestError) = await RuntimeIntegrityManifest.VerifyAsync(directory, cancellationToken);
            InstalledSdCppRuntime validation;
            if (manifestOk)
            {
                validation = await ValidateDirectoryAsync(descriptor, directory, cancellationToken);
                if (entry is not null)
                    validation = validation with { InstalledAt = entry.InstalledAt, ActualSha256 = entry.Descriptor.Sha256 };
            }
            else
            {
                validation = new InstalledSdCppRuntime
                {
                    Descriptor = descriptor,
                    InstallDirectory = directory,
                    ExecutablePath = Path.Combine(directory, descriptor.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar)),
                    SizeBytes = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                        .Sum(path => new FileInfo(path).Length),
                    ActualSha256 = entry?.Descriptor.Sha256 ?? descriptor.Sha256,
                    InstalledAt = entry?.InstalledAt ?? Directory.GetCreationTime(directory),
                    IsValid = false,
                    ValidationError = manifestError
                };
            }

            lock (_lock)
            {
                _installed.RemoveAll(r => string.Equals(r.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase));
                _installed.Add(validation);
            }
            await SaveIndexAsync(cancellationToken);
            RuntimesChanged?.Invoke(this, EventArgs.Empty);
            return validation;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        var descriptor = FindDescriptor(id);
        if (descriptor is null) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.Combine(RuntimeDirectory, descriptor.InstallDirectoryName);
            // SDR-02 defense in depth: never recursively delete outside the
            // runtime root, whatever a persisted descriptor claims.
            var runtimeRoot = Path.GetFullPath(RuntimeDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullDirectory = Path.GetFullPath(directory);
            if (!fullDirectory.StartsWith(runtimeRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Refusing to remove sd.cpp runtime outside the runtime root: {Path}", fullDirectory);
                return;
            }
            if (Directory.Exists(directory))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not remove sd.cpp runtime directory {Path}", directory);
                    return;
                }
            }

            lock (_lock)
                _installed.RemoveAll(r => string.Equals(r.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase));
            await SaveIndexAsync(cancellationToken);
            RuntimesChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    private SdCppRuntimeDescriptor? FindDescriptor(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_lock)
        {
            var installed = _installed.FirstOrDefault(r =>
                string.Equals(r.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase));
            if (installed is not null) return installed.Descriptor;
        }
        // Index entries carry dynamic update descriptors that the pinned
        // catalog knows nothing about. LoadIndexAsync is synchronous from
        // the caller's point of view only on the sync path below; here we
        // accept the already-loaded installed list plus the catalog, and
        // ValidateAsync/RemoveAsync re-check the index by id where needed.
        return SdCppRuntimeCatalog.Find(id) ?? FindDescriptorByInstallDirectory(id);
    }

    private SdCppRuntimeDescriptor? FindDescriptorByInstallDirectory(string id)
    {
        lock (_lock)
        {
            var installed = _installed.FirstOrDefault(r =>
                string.Equals(r.Descriptor.InstallDirectoryName, id, StringComparison.OrdinalIgnoreCase));
            return installed?.Descriptor;
        }
    }

    private string? ReadBackendPreference()
    {
        try
        {
            return _settings.Settings.StableDiffusion?.RuntimeBackendPreference?.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the sd.cpp runtime backend preference");
            return null;
        }
    }

    private async Task<InstalledSdCppRuntime?> InspectAsync(SdCppRuntimeDescriptor descriptor, IndexEntry? entry,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(RuntimeDirectory, descriptor.InstallDirectoryName);
        if (!Directory.Exists(directory)) return null;
        var executable = Path.Combine(directory, descriptor.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(executable)) return null;
        if ((descriptor.RequiredRelativePaths ?? []).Any(path =>
                !File.Exists(Path.Combine(directory, path.Replace('/', Path.DirectorySeparatorChar)))))
            return null;

        // Presence alone never marks a runtime valid: every executable/DLL
        // must match the manifest recorded at install. A missing manifest
        // is untrusted and surfaces as IsValid=false so the UI offers the
        // download/repair flow, which re-downloads the hash-pinned ZIP and
        // writes a fresh manifest.
        var (manifestOk, manifestError, manifestMigrated) = await RuntimeIntegrityManifest.VerifyOrMigrateLegacyAsync(directory, cancellationToken);
        if (manifestMigrated)
            _logger.LogWarning("Runtime integrity manifest for {Directory} was migrated to full payload coverage (legacy install)", directory);
        return new InstalledSdCppRuntime
        {
            Descriptor = descriptor,
            InstallDirectory = directory,
            ExecutablePath = executable,
            SizeBytes = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length),
            ActualSha256 = entry?.Descriptor.Sha256 ?? descriptor.Sha256,
            InstalledAt = entry?.InstalledAt ?? Directory.GetCreationTime(directory),
            IsValid = manifestOk,
            ValidationError = manifestOk ? null : manifestError
        };
    }

    // --help smoke test only. Callers must first establish trust in the
    // bytes: the catalog-pinned ZIP hash (fresh extract during install) or
    // the runtime integrity manifest (ValidateAsync on an installed dir).
    // Smoke classification tolerates the runner's tail-retained capture:
    // sd-cli/sd-server --help prints a multi-hundred-line banner whose
    // first lines ("stable-diffusion.cpp version ...", "Usage: ...") were
    // evicted by the old 120-line cap, failing every real download.
    internal static bool IsSmokeOutputSuccessful(string output, bool succeeded, int exitCode)
    {
        var text = output.ToLowerInvariant();
        if (text.Contains("usage:")) return true;
        if (exitCode == 0 &&
            (text.Contains("stable-diffusion") || text.Contains("sd-cli") || text.Contains("sd-server")))
            return true;
        return succeeded && text.Contains("usage");
    }
    private static bool IsRocmDescriptor(SdCppRuntimeDescriptor descriptor) =>
        descriptor.Id.Contains("rocm", StringComparison.OrdinalIgnoreCase);

    private static List<string> RocmBinDirectories()
    {
        var additions = new List<string>();
        if (Directory.Exists(@"C:\Program Files\AMD\ROCm\bin"))
            additions.Add(@"C:\Program Files\AMD\ROCm\bin");
        if (Directory.Exists(@"C:\Program Files\AMD\ROCm"))
        {
            foreach (var dir in Directory.GetDirectories(@"C:\Program Files\AMD\ROCm"))
            {
                var bin = Path.Combine(dir, "bin");
                if (Directory.Exists(bin) && !additions.Contains(bin)) additions.Add(bin);
            }
        }
        return additions;
    }

    // ROCm Windows builds need HIP libraries on PATH (see SdServerSession
    // for the server-side twin of this helper).
    private static IReadOnlyDictionary<string, string>? RocmPathEnvironment(SdCppRuntimeDescriptor descriptor)
    {
        if (!IsRocmDescriptor(descriptor)) return null;
        var additions = RocmBinDirectories();
        if (additions.Count == 0) return null;
        var existing = Environment.GetEnvironmentVariable("PATH") ?? "";
        return new Dictionary<string, string>
        {
            ["PATH"] = string.Join(";", additions) + (existing.Length > 0 ? ";" + existing : "")
        };
    }

    // The sd.cpp Windows ROCm build's stable-diffusion.dll imports
    // libhipblaslt.dll, but ROCm for Windows ships the same library as
    // hipblaslt.dll (verified against ROCm 7.2: loader exit 0xC0000135
    // without the shim, clean --help run with it). Copy the ROCm library
    // into the runtime directory under the imported name when it is
    // missing; a future ROCm that ships libhipblaslt.dll natively makes
    // this a no-op.
    private void EnsureRocmHipblasltShim(string directory, SdCppRuntimeDescriptor descriptor)
    {
        if (!IsRocmDescriptor(descriptor)) return;
        try
        {
            var target = Path.Combine(directory, "libhipblaslt.dll");
            if (File.Exists(target)) return;
            foreach (var bin in RocmBinDirectories())
            {
                var source = Path.Combine(bin, "hipblaslt.dll");
                if (!File.Exists(source)) continue;
                File.Copy(source, target, overwrite: false);
                _logger.LogWarning(
                    "Copied {Source} as libhipblaslt.dll into the sd.cpp ROCm runtime ({Target}); the build imports the lib-prefixed name but ROCm ships hipblaslt.dll.",
                    source, target);
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not install libhipblaslt.dll shim into {Directory}", directory);
        }
    }

    private async Task<InstalledSdCppRuntime> ValidateDirectoryAsync(SdCppRuntimeDescriptor descriptor,
        string directory, CancellationToken cancellationToken)
    {
        var executable = Path.Combine(directory, descriptor.ExecutableRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var missing = (descriptor.RequiredRelativePaths ?? [])
            .Select(path => Path.Combine(directory, path.Replace('/', Path.DirectorySeparatorChar)))
            .FirstOrDefault(path => !File.Exists(path));
        if (!File.Exists(executable) || missing is not null)
        {
            return new InstalledSdCppRuntime
            {
                Descriptor = descriptor,
                InstallDirectory = directory,
                ExecutablePath = executable,
                SizeBytes = 0,
                ActualSha256 = descriptor.Sha256,
                InstalledAt = DateTimeOffset.Now,
                IsValid = false,
                ValidationError = missing is null ? "sd-server.exe is missing." : $"A required file is missing: {missing}"
            };
        }

        EnsureRocmHipblasltShim(directory, descriptor);

        var smokeExe = Path.Combine(directory, "sd-cli.exe");
        if (!File.Exists(smokeExe)) smokeExe = executable;

        bool starts;
        string? error;
        try
        {
            var help = await _processRunner.RunAsync(new ProcessRequest
            {
                FileName = smokeExe,
                Arguments = ["--help"],
                WorkingDirectory = directory,
                Timeout = TimeSpan.FromSeconds(20),
                // Help text is ~270 lines; the runner retains only the tail,
                // so the cap must comfortably exceed the banner length.
                MaxCapturedLines = 5000,
                Environment = RocmPathEnvironment(descriptor)
            }, cancellationToken);
            var output = help.StandardOutput + "\n" + help.StandardError;
            starts = IsSmokeOutputSuccessful(output, help.Succeeded, help.ExitCode);
            error = starts ? null :
                IsRocmDescriptor(descriptor) &&
                (help.ExitCode == unchecked((int)0xC0000135) ||
                 output.Contains("hip", StringComparison.OrdinalIgnoreCase))
                    ? "The ROCm runtime libraries could not be loaded (HIP libraries not found or mismatched on PATH). Install AMD ROCm for Windows with HIP support, or use the Vulkan runtime instead."
                    : "The sd.cpp executable did not return its expected usage text.";
        }
        catch (Exception ex)
        {
            starts = false;
            error = ex.Message;
        }

        return new InstalledSdCppRuntime
        {
            Descriptor = descriptor,
            InstallDirectory = directory,
            ExecutablePath = executable,
            SizeBytes = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length),
            ActualSha256 = descriptor.Sha256,
            InstalledAt = Directory.GetCreationTime(directory),
            IsValid = starts,
            ValidationError = error
        };
    }

    private async Task DownloadAndVerifyAsync(string url, long expectedSize, string? expectedSha256,
        string tempZip, string runtimeId, IProgress<SdCppRuntimeProgress>? progress,
        CancellationToken cancellationToken)
    {
        await ResumableDownloader.DownloadAsync(_httpClient, url, tempZip, expectedSize,
            (received, total) => progress?.Report(new SdCppRuntimeProgress
            {
                RuntimeId = runtimeId,
                BytesReceived = received,
                TotalBytes = total,
                Stage = "Downloading"
            }), cancellationToken);

        progress?.Report(new SdCppRuntimeProgress
        {
            RuntimeId = runtimeId,
            BytesReceived = expectedSize,
            TotalBytes = expectedSize,
            Stage = "Verifying"
        });
        var length = new FileInfo(tempZip).Length;
        if (expectedSize > 0 && length != expectedSize)
            throw new InvalidDataException(
                $"The stable-diffusion.cpp package has an unexpected size. Expected {expectedSize:N0} bytes, received {length:N0}.");
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var hash = await ComputeSha256Async(tempZip, cancellationToken);
            if (!string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"The stable-diffusion.cpp package failed its SHA-256 integrity check. Expected {expectedSha256} Actual {hash}");
        }
    }

    private SdCppRuntimeDownloadResult DownloadError(Exception ex, SdCppRuntimeDescriptor descriptor)
    {
        _logger.LogWarning(ex, "sd.cpp runtime download failed for {Runtime}", descriptor.Id);
        return new SdCppRuntimeDownloadResult
        {
            Success = false,
            Error = ex.Message,
            Details = descriptor.DownloadUrl
        };
    }

    // SDR-02: persisted index descriptors are data, not trust roots. A
    // descriptor is usable only when every path it contributes is a plain
    // relative segment (so no traversal/rooted value can escape the runtime
    // root) and its download is hash-pinned HTTPS on github.com.
    private bool IsDescriptorSafe(SdCppRuntimeDescriptor? descriptor, out string error)
    {
        if (descriptor is null) { error = "missing descriptor"; return false; }
        if (!IsSingleSegment(descriptor.Id)) { error = "unsafe runtime id"; return false; }
        if (!IsSingleSegment(descriptor.InstallDirectoryName)) { error = "unsafe install directory name"; return false; }
        if (!IsSafeRelativePath(descriptor.ExecutableRelativePath)) { error = "unsafe executable path"; return false; }
        // SDR-02: a hand-edited index can deserialize RequiredRelativePaths
        // as null; that is unsafe, not a crash and not an empty list.
        if (descriptor.RequiredRelativePaths is null) { error = "missing required paths"; return false; }
        if (descriptor.RequiredRelativePaths.Any(path => !IsSafeRelativePath(path))) { error = "unsafe required path"; return false; }
        if (!IsPinnedHttpsUrl(descriptor.DownloadUrl, descriptor.Sha256, descriptor.FileSizeBytes, descriptor.Version)) { error = "unpinned or non-HTTPS download"; return false; }
        if (!string.IsNullOrWhiteSpace(descriptor.OverlayDownloadUrl) &&
            !IsPinnedHttpsUrl(descriptor.OverlayDownloadUrl, descriptor.OverlaySha256, descriptor.OverlayFileSizeBytes, descriptor.Version))
        { error = "unpinned or non-HTTPS overlay download"; return false; }
        error = "";
        return true;
    }

    private static bool IsSingleSegment(string? value) =>
        IsSafePathSegment(value) &&
        value!.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/', '\\' }) < 0;

    private static bool IsSafeRelativePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (Path.IsPathFullyQualified(value) || Path.IsPathRooted(value)) return false;
        if (value.StartsWith("/") || value.StartsWith("\\")) return false;
        var normalized = value.Replace('\\', '/');
        return normalized.Split('/').All(IsSafePathSegment);
    }

    // SDR-02: one path segment must survive Windows normalization unchanged:
    // no trailing dot/space (silently stripped by the OS), no ADS/drive
    // colon, no device name (CON, NUL, COM1, ...), no wildcards or controls.
    private static bool IsSafePathSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value is "." or "..") return false;
        if (value != value.Trim()) return false;
        if (value.EndsWith('.')) return false;
        if (value.IndexOfAny(new[] { ':', '<', '>', '"', '|', '?', '*', '/', '\\' }) >= 0) return false;
        if (value.Any(char.IsControl)) return false;
        var stem = value.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or
            "COM0" or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
            "LPT0" or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9");
    }

    // SDR-02/SDR-05: downloads are pinned to the full GitHub release prefix
    // github.com/leejet/stable-diffusion.cpp/releases/download/{tag}/{asset}
    // (tag bound to the descriptor version when present), with no userinfo,
    // query, fragment, non-default port, or extra segments.
    private static bool IsPinnedHttpsUrl(string? url, string? sha256, long sizeBytes, string? expectedTag = null)
    {
        if (sizeBytes <= 0) return false;
        if (string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.Port != 443)
            return false;

        // SDR-02: validate the RAW path segments - Uri.AbsolutePath would
        // silently normalize away "."/".." tricks before we could see them.
        string[] segments;
        try
        {
            var original = uri.OriginalString;
            var schemeEnd = original.IndexOf("://", StringComparison.Ordinal);
            var pathStart = schemeEnd >= 0 ? original.IndexOf('/', schemeEnd + 3) : -1;
            if (pathStart < 0) return false;
            var rawPath = original[pathStart..].Split('?', '#')[0];
            var rawParts = rawPath.Split('/');
            // rawParts[0] is "" (leading slash); any later empty segment
            // (double slash) fails the segment safety check below.
            segments = rawParts.Skip(1).Select(Uri.UnescapeDataString).ToArray();
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (segments.Length != 6) return false;
        if (!string.Equals(segments[0], "leejet", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(segments[1], "stable-diffusion.cpp", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(segments[3], "download", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(expectedTag) &&
            !string.Equals(segments[4], expectedTag, StringComparison.OrdinalIgnoreCase))
            return false;
        return segments.All(IsSafePathSegment) &&
               segments[5].EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<IndexEntry>> LoadIndexAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(RuntimeDirectory, "installed-sdcpp-runtimes.json");
        if (!File.Exists(path)) return [];
        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var raw = JsonSerializer.Deserialize<List<IndexEntry>>(json, JsonOptions) ?? [];
            var valid = new List<IndexEntry>();
            foreach (var entry in raw)
            {
                var error = "missing descriptor";
                if (entry?.Descriptor is not null && IsDescriptorSafe(entry.Descriptor, out error))
                {
                    valid.Add(entry);
                }
                else
                {
                    _logger.LogWarning("Dropping sd.cpp runtime index entry {Id}: {Error}", entry?.Descriptor?.Id ?? "<null>", error);
                }
            }
            return valid;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // SDR-17: a corrupt index must not silently revert to the pinned
            // catalog (the installed binary may be a newer dynamic update)
            // nor be overwritten by the next save. Quarantine the file for
            // inspection and suppress saves until RebuildIndexAsync.
            var quarantined = QuarantineCorruptIndex(path);
            lock (_lock) _indexSaveSuppressed = true;
            _logger.LogWarning(ex,
                "The installed sd.cpp runtime index {Path} is corrupt and was quarantined to {Quarantined}. Index saves are suppressed until the index is rebuilt (RebuildIndexAsync); reinstall or rebuild the runtime if needed.",
                path, quarantined ?? "<quarantine failed>");
            return [];
        }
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
            _logger.LogWarning(ex, "Could not quarantine corrupt sd.cpp runtime index {Path}", indexPath);
            return null;
        }
    }

    /// <summary>SDR-17: explicit user-confirmed rebuild after a corrupt
    /// index was quarantined. Clears the save suppression, re-inspects the
    /// installed runtimes from the catalog, and writes a fresh index.</summary>
    public async Task RebuildIndexAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            lock (_lock) _indexSaveSuppressed = false;
            _initialized = false;
        }
        finally
        {
            _gate.Release();
        }

        await InitializeAsync(cancellationToken);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await SaveIndexAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    // SDR-20: startup reconciliation under the gate (no download/install can
    // be in flight). Restores a manifest-valid .backup when the destination
    // is missing (crash between the transactional moves), deletes stale
    // .backup copies when the destination exists, and sweeps .extract
    // staging directories and .download.zip partials left by a killed run.
    private async Task ReconcileRuntimeDirectoryAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(RuntimeDirectory)) return;

        foreach (var directory in Directory.GetDirectories(RuntimeDirectory))
        {
            var name = Path.GetFileName(directory);
            if (name.EndsWith(".extract", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Sweeping stale sd.cpp runtime staging directory {Path}", directory);
                TryDeleteDirectory(directory);
            }
            else if (name.EndsWith(".backup", StringComparison.OrdinalIgnoreCase))
            {
                var destination = directory[..^".backup".Length];
                if (Directory.Exists(destination))
                {
                    _logger.LogInformation("Sweeping stale sd.cpp runtime backup {Path}", directory);
                    TryDeleteDirectory(directory);
                }
                else
                {
                    var (ok, error) = await RuntimeIntegrityManifest.VerifyAsync(directory, cancellationToken);
                    if (ok)
                    {
                        Directory.Move(directory, destination);
                        _logger.LogWarning("Restored sd.cpp runtime backup {Backup} to {Destination} after an interrupted install", directory, destination);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "sd.cpp runtime backup {Backup} was not restored because it failed integrity verification: {Error}",
                            directory, error);
                    }
                }
            }
        }

        foreach (var file in Directory.GetFiles(RuntimeDirectory))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".download.zip", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".download.zip.resume.json", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Sweeping stale sd.cpp runtime download partial {Path}", file);
                TryDeleteFile(file);
            }
        }
    }

    private async Task SaveIndexAsync(CancellationToken cancellationToken)
    {
        // SDR-17: never overwrite a quarantined corrupt index implicitly.
        lock (_lock)
        {
            if (_indexSaveSuppressed)
            {
                _logger.LogWarning("Not saving the sd.cpp runtime index because the previous index was corrupt and quarantined. Rebuild the index explicitly (RebuildIndexAsync) to resume saving.");
                return;
            }
        }

        try
        {
            var path = Path.Combine(RuntimeDirectory, "installed-sdcpp-runtimes.json");
            var temp = path + ".tmp";
            List<IndexEntry> entries;
            lock (_lock)
            {
                entries = _installed
                    .Where(r => r.IsValid)
                    .Select(r => new IndexEntry(r.Descriptor, r.InstalledAt))
                    .ToList();
            }
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(entries, JsonOptions), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save the installed sd.cpp runtime index");
        }
    }

    private static void SafeExtractZip(string zipPath, string destination)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        // SDR-08: bound entry count + expanded size so a compromised
        // update zip cannot fill the disk before checksums matter.
        var entryCount = 0;
        long totalExpanded = 0;
        const int maxEntries = 100_000;
        const long maxExpandedBytes = 2L * 1024 * 1024 * 1024;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.FullName)) continue;
            entryCount++;
            if (entryCount > maxEntries)
                throw new InvalidDataException("The runtime archive exceeds safety limits (too many entries).");
            if (entry.Length > maxExpandedBytes - totalExpanded)
                throw new InvalidDataException("The runtime archive exceeds safety limits (expanded size).");
            totalExpanded += entry.Length;
            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(target, Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The runtime archive contains an unsafe path.");
        }
        archive.ExtractToDirectory(destination, overwriteFiles: true);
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

    private static void TryDeleteFile(string? path)
    {
        try { if (path is not null && File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string? path)
    {
        try { if (path is not null && Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024,
            useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}
using PixelForge.Domain.Models;

namespace PixelForge.Domain.Interfaces;

public interface ISdImageModelManager
{
    string ModelDirectory { get; }
    IReadOnlyList<InstalledSdModel> InstalledModels { get; }
    event EventHandler? ModelsChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    InstalledSdModel? GetInstalled(string id);
    Task<InstalledSdModel?> ResolveModelAsync(string id, CancellationToken cancellationToken = default);
    Task RemoveAsync(string id, CancellationToken cancellationToken = default);
    Task SetModelDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task<SdImageInstallResult> InstallFromHuggingFaceAsync(HfInstallRequest req,
        IProgress<SdImageDownloadProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Recursively scans a user folder for existing diffusion checkpoints
    /// (safetensors/gguf/ckpt), registers them in place (no copying), and detects
    /// multi-file bundles (VAE/text-encoder siblings) for GGUF/diffusion_models layouts.</summary>
    Task<SdFolderImportResult> ImportFolderAsync(string folderPath,
        IProgress<SdImageImportProgress>? progress = null, CancellationToken cancellationToken = default);
}

public interface ISdCppRuntimeManager
{
    string RuntimeDirectory { get; }
    IReadOnlyList<SdCppRuntimeDescriptor> AvailableRuntimes { get; }
    IReadOnlyList<InstalledSdCppRuntime> InstalledRuntimes { get; }
    event EventHandler? RuntimesChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    InstalledSdCppRuntime? GetInstalled();
    InstalledSdCppRuntime? GetInstalled(string id);
    Task<SdCppRuntimeDownloadResult> DownloadAsync(string id,
        IProgress<SdCppRuntimeProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<SdCppRuntimeDownloadResult> DownloadAsync(SdCppRuntimeDescriptor descriptor,
        IProgress<SdCppRuntimeProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<InstalledSdCppRuntime?> ValidateAsync(string id, CancellationToken cancellationToken = default);
    Task RemoveAsync(string id, CancellationToken cancellationToken = default);
    string? GetInstalledVersionTag();
}

public interface ISdCppRuntimeUpdateService
{
    Task<SdRuntimeUpdateInfo?> CheckAsync(CancellationToken cancellationToken = default);
}

public interface IGpuMemoryService
{
    Task<GpuMemoryInfo> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Every enumerated adapter (for diagnostics reporting);
    /// defaults to the single best adapter so existing implementers keep
    /// working unchanged.</summary>
    async Task<IReadOnlyList<GpuMemoryInfo>> GetAllAsync(CancellationToken cancellationToken = default) =>
        [await GetAsync(cancellationToken)];
}
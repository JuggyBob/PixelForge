namespace PixelForge.Domain.Capabilities;

using PixelForge.Domain.Models;

/// <summary>
/// Pinned prebuilt Windows builds of stable-diffusion.cpp (leejet), taken from
/// the GitHub release <c>master-1218-1f84309</c> (commit 1f84309). Sizes and
/// SHA-256 digests are the release asset digests reported by the GitHub API
/// at pin time. The CUDA 12 build additionally needs the separate
/// <c>cudart-sd-bin-win-cu12-x64.zip</c> overlay package (CUDA runtime DLLs),
/// which is downloaded and extracted over the main package.
/// </summary>
public static class SdCppRuntimeCatalog
{
    public const string PinnedVersion = "master-1218-1f84309";
    private const string ReleaseDownloadBase =
        "https://github.com/leejet/stable-diffusion.cpp/releases/download/master-1218-1f84309";
    private const string LicenseUrl = "https://github.com/leejet/stable-diffusion.cpp/blob/master/LICENSE";
    private const string SourceUrl = "https://github.com/leejet/stable-diffusion.cpp";

    public static readonly SdCppRuntimeDescriptor Cuda12 = new()
    {
        Id = "sd-cpp-cuda12",
        Name = "stable-diffusion.cpp master-1218-1f84309 CUDA 12 runtime",
        Version = PinnedVersion,
        DownloadUrl = ReleaseDownloadBase + "/sd-master-1f84309-bin-win-cuda12-x64.zip",
        FileSizeBytes = 441_720_417,
        Sha256 = "a2b64be767e49fb3aba6be3a48338589face9b4146c632be399e188593de0787",
        InstallDirectoryName = "cuda12",
        ExecutableRelativePath = "sd-server.exe",
        LicenseName = "MIT",
        LicenseUrl = LicenseUrl,
        SourceUrl = SourceUrl,
        RequiredRelativePaths =
        [
            "sd-server.exe",
            "sd-cli.exe",
            "stable-diffusion.dll",
            "cudart64_12.dll",
            "cublas64_12.dll",
            "cublasLt64_12.dll"
        ],
        Notes = "Official stable-diffusion.cpp Windows CUDA 12 build. Requires the separate cudart overlay package, downloaded and extracted over this package. Overlay licensing/redistribution terms for the NVIDIA CUDA runtime DLLs (cudart/cublas) were not verified when this build was pinned; the overlay is used locally only.",
        OverlayDownloadUrl = ReleaseDownloadBase + "/cudart-sd-bin-win-cu12-x64.zip",
        OverlayFileSizeBytes = 563_452_046,
        OverlaySha256 = "fe20366827d357c00797eebb58244dddab7fd9a348d70090c3871004c320f38d"
    };

    public static readonly SdCppRuntimeDescriptor Vulkan = new()
    {
        Id = "sd-cpp-vulkan",
        Name = "stable-diffusion.cpp master-1218-1f84309 Vulkan runtime",
        Version = PinnedVersion,
        DownloadUrl = ReleaseDownloadBase + "/sd-master-1f84309-bin-win-vulkan-x64.zip",
        FileSizeBytes = 32_600_937,
        Sha256 = "fb69212ee17136baab83ad483f295c8fbd96efb9603f81142342c042794e9ba6",
        InstallDirectoryName = "vulkan",
        ExecutableRelativePath = "sd-server.exe",
        LicenseName = "MIT",
        LicenseUrl = LicenseUrl,
        SourceUrl = SourceUrl,
        RequiredRelativePaths =
        [
            "sd-server.exe",
            "sd-cli.exe",
            "stable-diffusion.dll",
            "ggml-vulkan.dll"
        ],
        Notes = "Official stable-diffusion.cpp Windows Vulkan build (commit 1f84309). Works for NVIDIA, AMD and Intel GPUs with a Vulkan driver."
    };

    public static readonly SdCppRuntimeDescriptor Rocm = new()
    {
        Id = "sd-cpp-rocm",
        Name = "stable-diffusion.cpp master-1218-1f84309 ROCm 10.1.0 runtime",
        Version = PinnedVersion,
        DownloadUrl = ReleaseDownloadBase + "/sd-master-1f84309-bin-win-rocm-10.1.0-x64.zip",
        FileSizeBytes = 295_533_424,
        Sha256 = "36311ab0bc8628aa974656ded69e1521461952dd4d796cb3ee96c7d61d097f79",
        InstallDirectoryName = "rocm",
        ExecutableRelativePath = "sd-server.exe",
        LicenseName = "MIT",
        LicenseUrl = LicenseUrl,
        SourceUrl = SourceUrl,
        RequiredRelativePaths =
        [
            "sd-server.exe",
            "sd-cli.exe",
            "stable-diffusion.dll"
        ],
        Notes = "Official stable-diffusion.cpp Windows ROCm 10.1.0 build (commit 1f84309). Optional alternative to the Vulkan build on supported AMD hardware."
    };

    public static readonly SdCppRuntimeDescriptor Cpu = new()
    {
        Id = "sd-cpp-cpu",
        Name = "stable-diffusion.cpp master-1218-1f84309 CPU runtime",
        Version = PinnedVersion,
        DownloadUrl = ReleaseDownloadBase + "/sd-master-1f84309-bin-win-cpu-x64.zip",
        FileSizeBytes = 20_569_546,
        Sha256 = "9b6e7e1c28bc116352c8b18982409292fea04c24dc3df5f57621122549331c78",
        InstallDirectoryName = "cpu",
        ExecutableRelativePath = "sd-server.exe",
        LicenseName = "MIT",
        LicenseUrl = LicenseUrl,
        SourceUrl = SourceUrl,
        RequiredRelativePaths =
        [
            "sd-server.exe",
            "sd-cli.exe",
            "stable-diffusion.dll"
        ],
        Notes = "Official stable-diffusion.cpp Windows CPU build (commit 1f84309). Fallback when no suitable GPU backend is available."
    };

    public static readonly IReadOnlyList<SdCppRuntimeDescriptor> All = [Cuda12, Vulkan, Rocm, Cpu];

    // DOM-08: shared normalization (trim + OrdinalIgnoreCase), Id-only.
    public static SdCppRuntimeDescriptor? Find(string? id)
    {
        var value = CatalogLookup.NormalizeId(id);
        return value is null
            ? null
            : All.FirstOrDefault(r => string.Equals(r.Id, value, StringComparison.OrdinalIgnoreCase));
    }
}
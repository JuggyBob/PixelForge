namespace PixelForge.Domain.Models;

public sealed record SdCppRuntimeDescriptor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string DownloadUrl { get; init; }
    public required long FileSizeBytes { get; init; }
    public required string Sha256 { get; init; }
    public required string InstallDirectoryName { get; init; }
    public required string ExecutableRelativePath { get; init; }
    public required string LicenseName { get; init; }
    public required string LicenseUrl { get; init; }
    public required string SourceUrl { get; init; }
    public IReadOnlyList<string> RequiredRelativePaths { get; init; } = [];
    public string? Notes { get; init; }
    public string? OverlayDownloadUrl { get; init; }
    public long OverlayFileSizeBytes { get; init; }
    public string? OverlaySha256 { get; init; }
    // DOM-12: total download size, main package plus overlay package.
    public long TotalFileSizeBytes => FileSizeBytes + OverlayFileSizeBytes;
    public string DisplaySize => TotalFileSizeBytes >= 1024L * 1024 * 1024
        ? $"{TotalFileSizeBytes / 1024d / 1024 / 1024:0.0} GB"
        : $"{TotalFileSizeBytes / 1024d / 1024:0.0} MB";
}

public sealed record InstalledSdCppRuntime
{
    public required SdCppRuntimeDescriptor Descriptor { get; init; }
    public required string InstallDirectory { get; init; }
    public required string ExecutablePath { get; init; }
    public required long SizeBytes { get; init; }
    public required string ActualSha256 { get; init; }
    public required DateTimeOffset InstalledAt { get; init; }
    public bool IsValid { get; init; }
    public string? ValidationError { get; init; }
}

public sealed record SdCppRuntimeProgress
{
    public required string RuntimeId { get; init; }
    public required long BytesReceived { get; init; }
    public required long TotalBytes { get; init; }
    public required string Stage { get; init; }
    public double Fraction => TotalBytes <= 0 ? 0 : Math.Clamp((double)BytesReceived / TotalBytes, 0, 1);
}

public sealed record SdCppRuntimeDownloadResult
{
    public required bool Success { get; init; }
    public InstalledSdCppRuntime? Runtime { get; init; }
    public string? Error { get; init; }
    public string? Details { get; init; }
}

public sealed record InstalledSdModel
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string? SourceRepo { get; init; }
    public string? LicenseName { get; init; }
    public required string DirectoryPath { get; init; }
    public required string MainFileName { get; init; }
    public IReadOnlyList<SdModelFile> Files { get; init; } = [];
    public bool IsValid { get; init; }
    public string? ValidationError { get; init; }
    public required DateTimeOffset InstalledAt { get; init; }
    public string? Architecture { get; init; }
    /// <summary>True for models registered in place from a user folder (never copied);
    /// removing such a registration must never delete the user's files.</summary>
    public bool IsExternal { get; init; }
}

/// <summary>Persisted by NAME in JSON: member names and ordinals are a persistence contract — never rename/reorder/insert; append only and extend the DomainCoreCompatibilityTests snapshot.</summary>
public enum SdImageImportStage { Scanning, Importing, Done }

public sealed record SdImageImportProgress
{
    public required SdImageImportStage Stage { get; init; }
    public required int FilesScanned { get; init; }
    public required int TotalFiles { get; init; }
    public required int ModelsImported { get; init; }
    public string? CurrentFileName { get; init; }
    public double Fraction => TotalFiles <= 0 ? 0 : Math.Clamp((double)FilesScanned / TotalFiles, 0, 1);
}

public sealed record SdFolderImportResult
{
    public required string FolderPath { get; init; }
    public required int DiscoveredCount { get; init; }
    public required int ImportedCount { get; init; }
    public required int SkippedExistingCount { get; init; }
    public required int BundleCount { get; init; }
    public IReadOnlyList<InstalledSdModel> Models { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public sealed record SdModelFile
{
    public required string RelativePath { get; init; }
    public required string FileName { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
}

public sealed record SdImageDownloadProgress
{
    public required string ModelId { get; init; }
    public required string FileName { get; init; }
    public required long BytesReceived { get; init; }
    public required long TotalBytes { get; init; }
    public required string Stage { get; init; }
    public double Fraction => TotalBytes <= 0 ? 0 : Math.Clamp((double)BytesReceived / TotalBytes, 0, 1);
}

public sealed record SdImageInstallResult
{
    public required bool Success { get; init; }
    public InstalledSdModel? Model { get; init; }
    public string? Error { get; init; }
    public string? Details { get; init; }
}

public sealed record HfInstallRequest
{
    public required string RepoId { get; init; }
    public required string FileName { get; init; }
    public string? DisplayName { get; init; }
    public string? LicenseName { get; init; }
    public long? Likes { get; init; }
    public long? Downloads { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    /// <summary>Pinned SHA-256 the downloaded bytes must match (starter
    /// catalog). SDR-03: installs fail closed without a verifiable hash.</summary>
    public string? ExpectedSha256 { get; init; }
    public long? ExpectedSizeBytes { get; init; }
}

public sealed record SdRuntimeUpdateInfo
{
    public required string InstalledTag { get; init; }
    public required string LatestTag { get; init; }
    /// <summary>The preferred (currently installed/requested) backend id,
    /// e.g. "sd-cpp-rocm". Asset* describe the asset that is actually
    /// downloadable in the latest release, which may belong to an
    /// alternative backend (see <see cref="PreferredBackendAvailable"/>).</summary>
    public required string BackendId { get; init; }
    public required string AssetName { get; init; }
    public required long AssetSizeBytes { get; init; }
    public required string AssetSha256 { get; init; }
    public required string DownloadUrl { get; init; }
    /// <summary>True when the latest release ships a Windows asset for
    /// <see cref="BackendId"/> itself, so the update keeps the installed
    /// backend. False when only an alternative backend is offered: the
    /// caller must surface that to the user and confirm before switching
    /// backends (the current runtime is kept otherwise).</summary>
    public bool PreferredBackendAvailable { get; init; } = true;
    /// <summary>Catalog descriptor id of the offered alternative backend
    /// (e.g. "sd-cpp-vulkan") when <see cref="PreferredBackendAvailable"/>
    /// is false; otherwise null.</summary>
    public string? AlternativeBackendId { get; init; }
    /// <summary>True when this update would switch backend family and so
    /// requires explicit user confirmation before downloading.</summary>
    public bool IsAlternativeBackendUpdate => !PreferredBackendAvailable;
}

public sealed record GpuMemoryInfo
{
    public required string AdapterName { get; init; }
    public required string Vendor { get; init; }
    public required long DedicatedBytes { get; init; }
    public required long SharedBytes { get; init; }
}
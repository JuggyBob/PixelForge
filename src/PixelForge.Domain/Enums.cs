namespace PixelForge.Domain;

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum MediaCategory
{
    Unknown = 0,
    Image = 1,
    Audio = 2,
    Video = 3,
    Document = 4,
    Ebook = 5,
    Archive = 6
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Persisted as ordinals in SQLite as well as by name in JSON. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum OperationKind
{
    ImageConvert = 0,
    AudioConvert = 1,
    VideoConvert = 2,
    UpscaleTraditional = 3,
    UpscaleAi = 4,
    DocumentConvert = 5,
    EbookConvert = 6,
    ArchiveConvert = 7,
    AudioProcess = 8,
    ImageProcess = 9,
    VideoProcess = 10,
    VideoUpscale = 11,
    OcrDocument = 12,
    GenerateImage = 13
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Persisted as ordinals in SQLite as well as by name in JSON. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum JobState
{
    Pending = 0,
    Preparing = 1,
    Running = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5,
    Interrupted = 6
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Persisted as ordinals in SQLite as well as by name in JSON. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum JobItemState
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4,
    Skipped = 5
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum CollisionPolicy
{
    UniqueName = 0,
    Skip = 1,
    Overwrite = 2
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ResamplingAlgorithm
{
    NearestNeighbor = 0,
    Bilinear = 1,
    Bicubic = 2,
    Lanczos = 3,
    MitchellNetravali = 4
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ImageResizeMode
{
    None = 0,
    Fit = 1,
    Fill = 2,
    Stretch = 3
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum VideoResizeMode
{
    None = 0,
    Fit = 1,
    Crop = 2,
    Stretch = 3
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum TransparencyMode
{
    Preserve = 0,
    Flatten = 1
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum SubtitleMode
{
    Copy = 0,
    Convert = 1,
    Drop = 2
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum VideoRateControlMode
{
    ConstantQuality = 0,
    Bitrate = 1
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum AudioRateControlMode
{
    ConstantBitrate = 0,
    VariableQuality = 1
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ConversionPreset
{
    Fast = 0,
    Balanced = 1,
    HighQuality = 2
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum UpscaleMethod
{
    Traditional = 0,
    Ai = 1
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ModelTask
{
    ImageUpscale = 0,
    FrameInterpolation = 1,
    ImageRestore = 2,
    ImageGeneration = 3
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum GenerationMode
{
    Create = 0,
    Edit = 1,
    Transform = 2,
    Inpaint = 3,
    Extend = 4,
    Reference = 5
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum CodecKind
{
    Video = 0,
    Audio = 1
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ExecutionProviderKind
{
    Auto = 0,
    Cpu = 1,
    DirectML = 2,
    Vulkan = 3
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ModelBackendKind
{
    OnnxRuntime = 0,
    NcnnVulkan = 1,
    Python = 2,
    LlamaCpp = 3,
    StableDiffusion = 4
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum OcrBackendKind
{
    PpOcr = 0,
    LlamaCpp = 1
}

[Flags]
/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum RateControlCapabilities
{
    None = 0,
    Bitrate = 1,
    ConstantQuality = 2,
    Quantizer = 4,
    Lossless = 8
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ModelAvailability
{
    NotInstalled = 0,
    Installed = 1,
    Downloading = 2,
    UpdateAvailable = 3,
    Invalid = 4,
    Unavailable = 5
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ArchiveAction
{
    Create = 0,
    Repackage = 1,
    Extract = 2
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum AudioToolOperation
{
    NormalizeLoudness = 0,
    ReduceNoise = 1,
    RemoveSilence = 2,
    Trim = 3,
    Merge = 4,
    ConvertChannelsAndRate = 5,
    EditMetadata = 6,
    ExtractFromVideo = 7
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum NoiseReductionMethod
{
    Spectral = 0,
    Rnnoise = 1
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum AudioMetadataMode
{
    Preserve = 0,
    Edit = 1,
    RemoveAll = 2
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum ImageToolOperation
{
    Optimize = 0,
    BatchEdit = 1,
    RemoveBackground = 2,
    EditMetadata = 3
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum WatermarkKind
{
    None = 0,
    Text = 1,
    Image = 2
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum VideoToolOperation
{
    Compress = 0,
    Trim = 1,
    Merge = 2,
    Stabilize = 3,
    Thumbnail = 4,
    Gif = 5,
    ExtractAudio = 6,
    ReplaceAudio = 7,
    Subtitles = 8,
    EditMetadata = 9,
    HdrToSdr = 10,
    ResizeFrameRate = 11
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum VideoCompressionPreset
{
    MaximumQuality = 0,
    Balanced = 1,
    SmallestFile = 2,
    WebOptimized = 3
}

/// <summary>
/// Persisted by NAME in JSON (settings, pipeline, watch-folder and job
/// payloads) via JsonStringEnumConverter. Member names AND
/// ordinals are a persistence contract: never rename, reorder, or insert
/// members. Append new members only, and extend the enum snapshot in
/// DomainCoreCompatibilityTests deliberately in the same change. If a
/// rename is ever unavoidable, ship it with a migration/legacy alias.
/// </summary>
public enum SubtitleToolMode
{
    Extract = 0,
    Convert = 1,
    Embed = 2,
    Drop = 3
}
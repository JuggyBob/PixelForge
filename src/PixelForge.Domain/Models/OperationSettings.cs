using PixelForge.Domain.Capabilities;

namespace PixelForge.Domain.Models;

public static class FormatIds
{
    public const string Copy = "copy";
    public const string None = "none";
    public const string Auto = "auto";
}

public abstract class OperationSettings
{
    public abstract OperationKind Operation { get; }
    public string OutputDirectory { get; set; } = "";
    public CollisionPolicy CollisionPolicy { get; set; } = CollisionPolicy.UniqueName;
    public string FileNameSuffix { get; set; } = "";
    public bool PreserveMetadata { get; set; } = true;
    /// <summary>Hide generated output files (honored centrally by JobService
    /// for every operation, plus the SD engine). Moved to the base class so
    /// every workspace can offer the same quick checkbox.</summary>
    public bool HideOutputFiles { get; set; }
    /// <summary>Write each item's output beside its own input file instead of
    /// in <see cref="OutputDirectory"/>. Honored centrally by JobService
    /// (per-item, batch-safe); generation placeholders (*.gen.txt /
    /// gen-inputs) are exempt and fall back to OutputDirectory. On the base
    /// class like HideOutputFiles so every workspace (and MemberwiseClone-
    /// based Clone) carries it automatically.</summary>
    public bool UseInputFolderAsOutput { get; set; }

    /// <summary>
    /// Canonical stream-copy sentinel check (<see cref="FormatIds.Copy"/>).
    /// Case-insensitive and null-safe; no trimming is performed.
    /// </summary>
    public static bool IsStreamCopy(string? value) =>
        string.Equals(value, FormatIds.Copy, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Canonical no-audio sentinel check (<see cref="FormatIds.None"/>).
    /// Case-insensitive and null-safe; no trimming is performed.
    /// </summary>
    public static bool IsNoAudio(string? value) =>
        string.Equals(value, FormatIds.None, StringComparison.OrdinalIgnoreCase);

    public abstract OperationSettings Clone();
}

public sealed class ImageConversionSettings : OperationSettings
{
    public override OperationKind Operation => OperationKind.ImageConvert;

    public string OutputFormatId { get; set; } = "png";
    public int Quality { get; set; } = 90;
    public int? CompressionLevel { get; set; }
    public bool Lossless { get; set; }
    public bool Progressive { get; set; } = true;
    public int? ResizeWidth { get; set; }
    public int? ResizeHeight { get; set; }
    public ImageResizeMode ResizeMode { get; set; } = ImageResizeMode.Fit;
    public bool PreserveAspectRatio { get; set; } = true;
    public ResamplingAlgorithm Resampling { get; set; } = ResamplingAlgorithm.Lanczos;
    public TransparencyMode TransparencyMode { get; set; } = TransparencyMode.Preserve;
    public string BackgroundColor { get; set; } = "#FFFFFF";
    public bool PreserveAnimation { get; set; } = true;
    public bool FlattenAnimation { get; set; }
    public bool PreserveIccProfile { get; set; } = true;
    public string IcoSizes { get; set; } = "256,128,64,48,32,16";
    public string TiffCompression { get; set; } = "Lzw";
    public int GifColors { get; set; } = 256;
    public int AvifSpeed { get; set; } = 6;

    public override OperationSettings Clone() => (ImageConversionSettings)MemberwiseClone();
}

public sealed class AudioConversionSettings : OperationSettings
{
    public override OperationKind Operation => OperationKind.AudioConvert;

    public string OutputFormatId { get; set; } = "mp3";
    public string CodecId { get; set; } = "mp3";
    public string EncoderId { get; set; } = "libmp3lame";
    public AudioRateControlMode RateControlMode { get; set; } = AudioRateControlMode.ConstantBitrate;
    public int BitrateKbps { get; set; } = 192;
    public int Quality { get; set; } = 5;
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public int? CompressionLevel { get; set; } = 5;

    public override OperationSettings Clone() => (AudioConversionSettings)MemberwiseClone();
}

public sealed class VideoConversionSettings : OperationSettings
{
    public override OperationKind Operation => OperationKind.VideoConvert;

    public string ContainerFormatId { get; set; } = "mp4";
    public string VideoCodecId { get; set; } = "h264";
    public string VideoEncoderId { get; set; } = "";
    public string AudioCodecId { get; set; } = "aac";
    public string AudioEncoderId { get; set; } = "";
    public VideoRateControlMode RateControlMode { get; set; } = VideoRateControlMode.ConstantQuality;
    public double QualityValue { get; set; } = 23;
    public int VideoBitrateKbps { get; set; } = 8000;
    public int AudioBitrateKbps { get; set; } = 192;
    public int? Width { get; set; }
    public int? Height { get; set; }
    public VideoResizeMode ResizeMode { get; set; } = VideoResizeMode.None;
    public bool PreserveAspectRatio { get; set; } = true;
    public double FrameRate { get; set; }
    public ConversionPreset Preset { get; set; } = ConversionPreset.Balanced;
    public string EncoderPreset { get; set; } = "";
    public SubtitleMode SubtitleMode { get; set; } = SubtitleMode.Copy;
    public bool PreserveChapters { get; set; } = true;
    public bool FastStart { get; set; } = true;
    public int AudioChannels { get; set; }
    public int AudioSampleRate { get; set; }
    public bool VideoStreamCopy => OperationSettings.IsStreamCopy(VideoCodecId);
    public bool AudioStreamCopy => OperationSettings.IsStreamCopy(AudioCodecId);
    public bool NoAudio => OperationSettings.IsNoAudio(AudioCodecId);

    public override OperationSettings Clone() => (VideoConversionSettings)MemberwiseClone();
}

public sealed class UpscaleSettings : OperationSettings
{
    public override OperationKind Operation =>
        Method == UpscaleMethod.Ai ? OperationKind.UpscaleAi : OperationKind.UpscaleTraditional;

    public UpscaleMethod Method { get; set; } = UpscaleMethod.Traditional;
    public ResamplingAlgorithm Algorithm { get; set; } = ResamplingAlgorithm.Lanczos;
    public string ModelId { get; set; } = "";
    public int ScaleFactor { get; set; } = 4;
    public int? CustomWidth { get; set; }
    public int? CustomHeight { get; set; }
    public bool PreserveAspectRatio { get; set; } = true;
    public ExecutionProviderKind ExecutionProvider { get; set; } = ExecutionProviderKind.Auto;
    public int TileSize { get; set; }
    public int TileOverlap { get; set; }
    public int? NoiseLevel { get; set; }
    public string OutputFormatId { get; set; } = FormatIds.Auto;
    public int OutputQuality { get; set; } = 95;
    public bool PreserveAlpha { get; set; } = true;
    public bool PreserveIccProfile { get; set; } = true;
    public string BackgroundColor { get; set; } = "#FFFFFF";

    public override OperationSettings Clone() => (UpscaleSettings)MemberwiseClone();
}

public sealed class VideoUpscaleSettings : OperationSettings
{
    public override OperationKind Operation => OperationKind.VideoUpscale;

    public string ContainerFormatId { get; set; } = "mp4";
    public string VideoEncoderId { get; set; } = "";
    public int VideoBitrateKbps { get; set; } = 12000;
    public string AudioCodecId { get; set; } = "copy";
    public int AudioBitrateKbps { get; set; } = 192;

    public bool EnableSuperResolution { get; set; } = true;
    public string ImageModelId { get; set; } = ModelCatalog.RealEsrganX4Plus.Id;
    public int ScaleFactor { get; set; } = 4;

    public bool EnableInterpolation { get; set; }
    public string InterpolationModelId { get; set; } = ModelCatalog.Rife425Lite.Id;
    public int FrameRateMultiplier { get; set; } = 2;

    public ExecutionProviderKind ExecutionProvider { get; set; } = ExecutionProviderKind.Auto;
    public int TileSize { get; set; }
    public int TileOverlap { get; set; }

    /// <summary>Optional motion-adaptive temporal stabilization after frame upscaling.</summary>
    public bool EnableTemporalStability { get; set; }
    /// <summary>0-100; higher blends more aggressively in low-motion regions.</summary>
    public int TemporalStabilityStrength { get; set; } = 50;

    public override OperationSettings Clone() => (VideoUpscaleSettings)MemberwiseClone();
}

public sealed class OcrSettings : OperationSettings
{
    public override OperationKind Operation => OperationKind.OcrDocument;

    public string OcrModelId { get; set; } = OcrModelCatalog.Small.Id;
    public bool GeneratePdf { get; set; }
    public string DocumentName { get; set; } = "ScannedDocument_OCR";
    public bool Preprocess { get; set; } = true;
    public bool PreserveReadingOrder { get; set; } = true;
    public bool ReviewBeforeExport { get; set; }
    public string? ReviewedMarkdownPath { get; set; }
    public string? ReviewedProvider { get; set; }
    public string? ReviewedRuntimeVersion { get; set; }
    public ExecutionProviderKind ExecutionProvider { get; set; } = ExecutionProviderKind.Auto;
    public IReadOnlyList<string> PagePaths { get; set; } = [];

    public override OperationSettings Clone()
    {
        var clone = (OcrSettings)MemberwiseClone();
        if (PagePaths is null)
            clone.PagePaths = [];
        else
            clone.PagePaths = new List<string>(PagePaths);
        return clone;
    }
}

public sealed class ImageGenerationSettings : OperationSettings
{
    public override OperationKind Operation => OperationKind.GenerateImage;

    public string Prompt { get; set; } = "";
    public string NegativePrompt { get; set; } = "";
    public string ModelId { get; set; } = "";
    public GenerationMode Mode { get; set; } = GenerationMode.Create;
    public int Width { get; set; } = 1024;
    public int Height { get; set; } = 1024;
    public int Steps { get; set; } = 20;
    public double Guidance { get; set; } = 7.0;
    public int BatchCount { get; set; } = 1;
    /// <summary>CAI-05: number of generation runs requested in one operation
    /// (additive persisted field; default 1 = a single run, matching legacy
    /// payloads that predate the field).</summary>
    public int Runs { get; set; } = 1;
    /// <summary>Seed value; -1 means random.</summary>
    public long Seed { get; set; } = -1;
    public string Sampler { get; set; } = "";
    public string Scheduler { get; set; } = "";
    public double Strength { get; set; } = 0.75;
    public string MaskPath { get; set; } = "";
    public IReadOnlyList<string> ReferenceImagePaths { get; set; } = [];
    public int ExtendLeft { get; set; }
    public int ExtendRight { get; set; }
    public int ExtendTop { get; set; }
    public int ExtendBottom { get; set; }
    public string OutputFormatId { get; set; } = "png";
    public ExecutionProviderKind ExecutionProvider { get; set; } = ExecutionProviderKind.Auto;

    public override OperationSettings Clone()
    {
        var clone = (ImageGenerationSettings)MemberwiseClone();
        if (ReferenceImagePaths is null)
            clone.ReferenceImagePaths = [];
        else
            clone.ReferenceImagePaths = new List<string>(ReferenceImagePaths);
        return clone;
    }
}

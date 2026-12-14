using PixelForge.Domain.Models;

namespace PixelForge.Domain.Models;

public sealed class WatchFolderRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Watched folder";
    public string InputDirectory { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    /// <summary>When true, processed outputs are written beside each watched
    /// input file (JobService per-item semantics) instead of OutputDirectory.
    /// Persisted additively in watch-folders.json; default false keeps files
    /// written before this field existed loading as the old behavior.</summary>
    public bool UseInputFolderAsOutput { get; set; }
    public bool IncludeSubdirectories { get; set; } = true;
    public bool IgnorePreviouslyProcessed { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public OperationKind Operation { get; set; } = OperationKind.ImageConvert;
    public OperationSettings Settings { get; set; } = new ImageConversionSettings();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastTriggeredAt { get; set; }
    public string? LastError { get; set; }

    public string OperationLabel => Operation switch
    {
        OperationKind.ImageConvert => "Image conversion",
        OperationKind.AudioConvert => "Audio conversion",
        OperationKind.VideoConvert => "Video conversion",
        OperationKind.UpscaleTraditional => "Image upscaling",
        OperationKind.UpscaleAi => "AI image upscaling",
        OperationKind.VideoUpscale => "Video upscaling",
        OperationKind.DocumentConvert => "Document conversion",
        OperationKind.EbookConvert => "E-book conversion",
        OperationKind.ArchiveConvert => "Archive conversion",
        OperationKind.AudioProcess => "Audio tool",
        OperationKind.ImageProcess => "Image tool",
        OperationKind.VideoProcess => "Video tool",
        OperationKind.OcrDocument => "OCR document",
        OperationKind.GenerateImage => "Image generation",
        _ => "Processing"
    };

    /// <summary>
    /// DOM-13: enforces Operation == Settings.Operation (see
    /// ProcessingJob.ValidatePair for why pairing is validated rather than
    /// derived). A mismatched rule must be rejected by the watch boundary
    /// instead of trusting whichever field a consumer happens to read.
    /// </summary>
    public ValidationResult ValidatePair()
    {
        if (Settings is null)
            return ValidationResult.Failure("operation.settings_missing", "Watch rule settings are missing.");
        return Settings.Operation == Operation
            ? ValidationResult.Success()
            : ValidationResult.Failure("operation.settings_mismatch",
                $"Watch rule operation {Operation} does not match its settings operation {Settings.Operation}.");
    }

    public string StatusText => !IsEnabled
        ? "Paused"
        : LastError is null
            ? LastTriggeredAt is { } last ? $"Last run {last:HH:mm:ss}" : "Watching"
            : "Needs attention: " + LastError;

    public WatchFolderRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        InputDirectory = InputDirectory,
        OutputDirectory = OutputDirectory,
        UseInputFolderAsOutput = UseInputFolderAsOutput,
        IncludeSubdirectories = IncludeSubdirectories,
        IgnorePreviouslyProcessed = IgnorePreviouslyProcessed,
        IsEnabled = IsEnabled,
        Operation = Operation,
        Settings = Settings.Clone(),
        CreatedAt = CreatedAt,
        LastTriggeredAt = LastTriggeredAt,
        LastError = LastError
    };
}

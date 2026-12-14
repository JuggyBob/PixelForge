using System.Text.Json;

namespace PixelForge.Domain.Models;

public sealed class ProcessingJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required OperationKind Operation { get; init; }
    public required string Title { get; init; }
    public JobState State { get; set; } = JobState.Pending;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public required OperationSettings Settings { get; set; }
    public string? EngineId { get; set; }
    public string OutputDirectory { get; set; } = "";
    public string? Error { get; set; }
    public string? ErrorDetails { get; set; }
    public string? SourcePath { get; init; }
    public bool PreserveRelativePaths { get; init; }
    public Guid? PipelineId { get; init; }
    public string? PipelineName { get; init; }
    public int PipelineStep { get; init; }
    public int PipelineStepCount { get; init; }
    public List<JobItem> Items { get; init; } = [];
    public string? BatchSummary { get; set; }

    public int TotalItems => Items.Count;
    public int CompletedItems => Items.Count(i => i.State == JobItemState.Completed);
    public int FailedItems => Items.Count(i => i.State == JobItemState.Failed);
    public int CancelledItems => Items.Count(i => i.State == JobItemState.Cancelled);
    public int SkippedItems => Items.Count(i => i.State == JobItemState.Skipped);
    public int FinishedItems => Items.Count(i => i.State is JobItemState.Completed or JobItemState.Failed or JobItemState.Cancelled or JobItemState.Skipped);
    public long TotalInputBytes => Items.Sum(i => i.InputBytes);
    public long TotalOutputBytes => Items.Sum(i => i.OutputBytes ?? 0);
    public double Progress => Items.Count == 0 ? 0 : Items.Average(i => i.State switch
    {
        JobItemState.Completed or JobItemState.Skipped or JobItemState.Failed or JobItemState.Cancelled => 1.0,
        _ => Math.Clamp(i.Progress, 0, 1)
    });
    public bool IsTerminal => State is JobState.Completed or JobState.Failed or JobState.Cancelled or JobState.Interrupted;
    public bool CanCancel => State is JobState.Pending or JobState.Preparing or JobState.Running;
    public bool CanRetry => State is JobState.Failed or JobState.Cancelled or JobState.Interrupted;
    public bool CanRemove => State is JobState.Pending;
    public string ProgressText => $"{FinishedItems} of {TotalItems} · {Progress:P0}";
    public string StateText => State switch
    {
        JobState.Completed when FailedItems > 0 => $"Completed with {FailedItems} failure{(FailedItems == 1 ? "" : "s")}",
        JobState.Completed when CancelledItems > 0 => $"Completed with {CancelledItems} cancelled",
        JobState.Cancelled => "Cancelled",
        JobState.Interrupted => "Interrupted",
        _ => State.ToString()
    };
    public string OperationText => Operation switch
    {
        OperationKind.ImageConvert => "Image conversion",
        OperationKind.AudioConvert => "Audio conversion",
        OperationKind.VideoConvert => "Video conversion",
        OperationKind.UpscaleTraditional => "Image upscaling",
        OperationKind.UpscaleAi => "AI upscaling",
        OperationKind.VideoUpscale => "Video upscaling",
        OperationKind.DocumentConvert => "Document conversion",
        OperationKind.EbookConvert => "Ebook conversion",
        OperationKind.ArchiveConvert => "Archive conversion",
        OperationKind.AudioProcess => "Audio processing",
        OperationKind.ImageProcess => "Image processing",
        OperationKind.VideoProcess => "Video processing",
        OperationKind.OcrDocument => "OCR document",
        OperationKind.GenerateImage => "Image generation",
        _ => "Processing"
    };

    // Deep-enough copy for cross-thread/event use (DOM-02): scalar fields,
    // the item list, each item's collections, each item's MediaInfo
    // Streams/Tags collections, and Settings via Clone() (whose
    // list-bearing clones deep-copy their collections) are all copied, so
    // the snapshot shares no mutable collection with the live job.
    // Callers must hold lock(this) while snapshotting a live job so the
    // Items list cannot change mid-copy.
    public ProcessingJob Snapshot()
    {
        var snapshot = new ProcessingJob
        {
            Id = Id,
            Operation = Operation,
            Title = Title,
            State = State,
            CreatedAt = CreatedAt,
            StartedAt = StartedAt,
            CompletedAt = CompletedAt,
            Settings = Settings?.Clone() ?? new ImageConversionSettings(),
            EngineId = EngineId,
            OutputDirectory = OutputDirectory,
            Error = Error,
            ErrorDetails = ErrorDetails,
            SourcePath = SourcePath,
            PreserveRelativePaths = PreserveRelativePaths,
            PipelineId = PipelineId,
            PipelineName = PipelineName,
            PipelineStep = PipelineStep,
            PipelineStepCount = PipelineStepCount,
            BatchSummary = BatchSummary
        };
        foreach (var item in Items ?? [])
            snapshot.Items.Add(item.Snapshot());
        return snapshot;
    }

    /// <summary>
    /// DOM-13: domain enforcement that the duplicated Operation field agrees
    /// with Settings.Operation. Chosen over deriving Operation from Settings:
    /// Operation is also persisted as its own SQLite ordinal and Settings is
    /// settable after construction, so derivation would silently rewrite
    /// stored history when settings are mutated. Least-breaking contract:
    /// callers validate the pair at boundaries instead of trusting either
    /// field alone.
    /// </summary>
    public ValidationResult ValidatePair()
    {
        if (Settings is null)
            return ValidationResult.Failure("operation.settings_missing", "Job settings are missing.");
        return Settings.Operation == Operation
            ? ValidationResult.Success()
            : ValidationResult.Failure("operation.settings_mismatch",
                $"Job operation {Operation} does not match its settings operation {Settings.Operation}.");
    }
}

public sealed class JobItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid JobId { get; init; }
    public required string InputPath { get; init; }
    public required string FileName { get; init; }
    public string? RelativeDirectory { get; init; }
    public string? PreferredOutputName { get; init; }
    public string? OutputPath { get; set; }
    public string? TempPath { get; set; }
    public JobItemState State { get; set; } = JobItemState.Pending;
    public double Progress { get; set; }
    public string? Message { get; set; }
    /// <summary>Latest step-preview frame (base64 PNG) while running.
    /// Transient UI state; not persisted.</summary>
    public string? PreviewBase64 { get; set; }
    public string? Error { get; set; }
    public string? ErrorDetails { get; set; }
    public string? ErrorCategory { get; set; }
    public string? EngineLog { get; set; }
    public string? RequestedProvider { get; set; }
    public string? ActualProvider { get; set; }
    public string? FallbackReason { get; set; }
    public string? RuntimeVersion { get; set; }
    public string? ModelId { get; set; }
    public string? SkipReason { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public TimeSpan? Duration { get; set; }
    public long InputBytes { get; init; }
    public long? OutputBytes { get; set; }
    public int Attempt { get; set; }
    public MediaInfo? InputInfo { get; init; }
    public MediaInfo? OutputInfo { get; set; }
    public string? OutputFormatId { get; set; }
    public IReadOnlyList<string> Warnings { get; set; } = [];
    public List<string> AdditionalOutputPaths { get; set; } = [];
    public string? VerificationSummary { get; set; }
    public bool IsBatchChild { get; init; }
    public int SortOrder { get; init; }

    public string StateText => State switch
    {
        JobItemState.Completed => "Done",
        JobItemState.Failed => "Failed",
        JobItemState.Cancelled => "Cancelled",
        JobItemState.Skipped => "Skipped",
        JobItemState.Running => Message ?? "Processing",
        _ => "Waiting"
    };

    // See ProcessingJob.Snapshot(): copies every field so a snapshot item
    // can be handed to another thread (event payload or repository write)
    // without observing later worker mutations of the live item.
    public JobItem Snapshot() => new()
    {
        Id = Id,
        JobId = JobId,
        InputPath = InputPath,
        FileName = FileName,
        RelativeDirectory = RelativeDirectory,
        PreferredOutputName = PreferredOutputName,
        OutputPath = OutputPath,
        TempPath = TempPath,
        State = State,
        Progress = Progress,
        Message = Message,
        PreviewBase64 = PreviewBase64,
        Error = Error,
        ErrorDetails = ErrorDetails,
        ErrorCategory = ErrorCategory,
        EngineLog = EngineLog,
        RequestedProvider = RequestedProvider,
        ActualProvider = ActualProvider,
        FallbackReason = FallbackReason,
        RuntimeVersion = RuntimeVersion,
        ModelId = ModelId,
        SkipReason = SkipReason,
        StartedAt = StartedAt,
        CompletedAt = CompletedAt,
        Duration = Duration,
        InputBytes = InputBytes,
        OutputBytes = OutputBytes,
        Attempt = Attempt,
        // DOM-02: deep-copy MediaInfo collections (Streams/Tags), not a
        // shallow record copy that would share the live lists/dictionaries.
        InputInfo = CopyInfo(InputInfo),
        OutputInfo = CopyInfo(OutputInfo),
        OutputFormatId = OutputFormatId,
        Warnings = (Warnings ?? []).ToList(),
        AdditionalOutputPaths = AdditionalOutputPaths is null ? [] : [.. AdditionalOutputPaths],
        VerificationSummary = VerificationSummary,
        IsBatchChild = IsBatchChild,
        SortOrder = SortOrder
    };

    private static MediaInfo? CopyInfo(MediaInfo? info)
    {
        if (info is null) return null;
        // Preserve the source dictionary's comparer when it is a Dictionary
        // (producers use OrdinalIgnoreCase); fall back to a plain copy.
        var tags = info.Tags is null
            ? new Dictionary<string, string>()
            : info.Tags is Dictionary<string, string> dict
                ? new Dictionary<string, string>(dict, dict.Comparer)
                : new Dictionary<string, string>(info.Tags);
        return info with
        {
            Streams = info.Streams is null ? [] : [.. info.Streams],
            Tags = tags
        };
    }
}

public sealed record JobInput
{
    public required string Path { get; init; }
    public MediaInfo? Info { get; init; }
    public string? RelativeDirectory { get; init; }
    public string? PreferredOutputName { get; init; }
}

public sealed record JobRequest
{
    public required OperationKind Operation { get; init; }
    public required string Title { get; init; }
    public required OperationSettings Settings { get; init; }
    public required IReadOnlyList<JobInput> Inputs { get; init; }
    public string? EngineId { get; init; }
    public string? SourcePath { get; init; }
    public bool PreserveRelativePaths { get; init; }
    public string? BatchSummary { get; init; }
    public Guid? PipelineId { get; init; }
    public string? PipelineName { get; init; }
    public int PipelineStep { get; init; }
    public int PipelineStepCount { get; init; }

    /// <summary>DOM-13: see ProcessingJob.ValidatePair: enforces Operation == Settings.Operation.</summary>
    public ValidationResult ValidatePair()
    {
        if (Settings is null)
            return ValidationResult.Failure("operation.settings_missing", "Job request settings are missing.");
        return Settings.Operation == Operation
            ? ValidationResult.Success()
            : ValidationResult.Failure("operation.settings_mismatch",
                $"Request operation {Operation} does not match its settings operation {Settings.Operation}.");
    }
}

/// <summary>
/// DOM-06: Operation and Status are REQUIRED fields in schema-1 history
/// import documents. A document that omits either property must be rejected
/// at the import boundary (see HistoryImportValidator) rather than
/// deserializing to the CLR defaults ImageConvert/Pending, which are
/// indistinguishable from honest values after deserialization.
/// </summary>
public sealed record HistoryEntry
{
    public long Id { get; init; }
    public Guid JobId { get; init; }
    public Guid ItemId { get; init; }
    public OperationKind Operation { get; init; }
    public required string Title { get; init; }
    public string? InputPath { get; init; }
    public string? OutputPath { get; init; }
    public string? InputFileName { get; init; }
    public string? OutputFileName { get; init; }
    public long InputBytes { get; init; }
    public long? OutputBytes { get; init; }
    public string? FormatId { get; init; }
    public string? SettingsJson { get; init; }
    public double DurationMs { get; init; }
    public JobItemState Status { get; init; }
    public string? Error { get; init; }
    public string? ErrorDetails { get; init; }
    public string? ErrorCategory { get; init; }
    public string? EngineLog { get; init; }
    public string? WarningsJson { get; init; }
    public string? RequestedProvider { get; init; }
    public string? ActualProvider { get; init; }
    public string? FallbackReason { get; init; }
    public string? RuntimeVersion { get; init; }
    public string? ModelId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? VerificationSummary { get; init; }
    public Guid? PipelineId { get; init; }
    public string? PipelineName { get; init; }
    public int PipelineStep { get; init; }
    public int PipelineStepCount { get; init; }
}


/// <summary>
/// DOM-06 import-boundary validation for <see cref="HistoryEntry"/>.
/// <para>
/// Field <b>presence</b> can only be judged on the raw JSON element, before
/// deserialization collapses a missing Operation/Status onto the CLR enum
/// defaults (ImageConvert/Pending). The infrastructure import boundary
/// (HistoryRepository, owned by the infra slice) must call
/// <see cref="GetMissingRequiredFields"/> on each entry's JsonElement
/// while decoding the import document and reject entries with missing
/// fields; it then keeps its existing checks (defined enums, unsafe paths,
/// length caps), for which <see cref="ValidateEntry"/> covers the
/// enum/id/title/date part on the already-deserialized entry.
/// </para>
/// </summary>
public static class HistoryImportValidator
{
    /// <summary>JSON property names (case-insensitive) that every schema-1 import entry must carry.</summary>
    public static IReadOnlyList<string> RequiredJsonFields { get; } = ["Operation", "Status"];

    /// <summary>
    /// Returns the required fields absent from <paramref name="entryJson"/>
    /// (missing property, JSON null, or a non-object entry). An empty list
    /// means all required fields are present; <paramref name="entryJson"/>
    /// presence does not by itself prove the values are defined enums.
    /// </summary>
    public static IReadOnlyList<string> GetMissingRequiredFields(JsonElement entryJson)
    {
        if (entryJson.ValueKind != JsonValueKind.Object)
            return [.. RequiredJsonFields];

        var missing = new List<string>();
        foreach (var field in RequiredJsonFields)
        {
            var present = false;
            foreach (var property in entryJson.EnumerateObject())
            {
                if (string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                {
                    present = true;
                    break;
                }
            }

            if (!present) missing.Add(field);
        }

        return missing;
    }

    /// <summary>
    /// Instance-level checks on a deserialized entry, mirroring the import
    /// boundary's existing enum/id/title/date rules. Returns the first
    /// error, or null when valid. Path-safety and length caps remain the
    /// import boundary's responsibility. Note this cannot detect a field
    /// that was absent in JSON (it already defaulted); use
    /// <see cref="GetMissingRequiredFields"/> pre-deserialization for that.
    /// </summary>
    public static string? ValidateEntry(HistoryEntry? entry)
    {
        if (entry is null) return "Record is missing.";
        if (entry.JobId == Guid.Empty || entry.ItemId == Guid.Empty) return "Record has an empty job or item id.";
        if (string.IsNullOrWhiteSpace(entry.Title)) return "Record has no title.";
        if (!Enum.IsDefined(entry.Operation)) return "Record has an invalid operation.";
        if (!Enum.IsDefined(entry.Status)) return "Record has an invalid status.";
        if (entry.CreatedAt == DateTimeOffset.MinValue) return "Record has no creation date.";
        return null;
    }
}

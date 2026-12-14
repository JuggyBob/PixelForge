using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Pipelines;

public sealed record PipelinePlanStep(
    PipelineNodeDefinition Node,
    PipelineActionDescriptor Action,
    OperationSettings Settings,
    PipelineMediaType InputType,
    PipelineMediaType OutputType);

public sealed class PipelineExecutionPlan
{
    public required PipelineDefinition Pipeline { get; init; }
    public required IReadOnlyList<PipelinePlanStep> Steps { get; init; }
    public required IReadOnlyList<string> InputPaths { get; init; }
    public required PipelineMediaType InputType { get; init; }
    public required PipelineMediaType OutputType { get; init; }
    public required PipelineOutputConfiguration Output { get; init; }
    public bool HasSourceStep { get; init; }
}

public sealed class PipelineValidator
{
    private readonly IOperationSettingsSerializer _settingsSerializer;
    private readonly ICapabilityRegistry _registry;
    private readonly IModelManager _models;
    private readonly IOcrModelManager _ocrModels;
    private readonly IMediaInspector _inspector;
    private readonly IFolderScanner _scanner;
    private readonly IFileNameService _fileNames;

    public PipelineValidator(IOperationSettingsSerializer settingsSerializer, ICapabilityRegistry registry,
        IModelManager models, IOcrModelManager ocrModels, IMediaInspector inspector, IFolderScanner scanner,
        IFileNameService fileNames)
    {
        _settingsSerializer = settingsSerializer;
        _registry = registry;
        _models = models;
        _ocrModels = ocrModels;
        _inspector = inspector;
        _scanner = scanner;
        _fileNames = fileNames;
    }

    /// <summary>
    /// Validates the graph and configuration without touching the selected
    /// input files. Safe to call on every editor change.
    /// </summary>
    public PipelineValidationResult ValidateStructure(PipelineDefinition pipeline)
    {
        var issues = new List<PipelineValidationIssue>();
        if (pipeline.SchemaVersion > PipelineDefinition.CurrentSchemaVersion)
        {
            issues.Add(Error("UnsupportedSchema", null, pipeline.SchemaVersion.ToString()));
            return new PipelineValidationResult { Issues = issues };
        }

        if (pipeline.Nodes.Count == 0)
        {
            issues.Add(Error("EmptyPipeline"));
            return new PipelineValidationResult { Issues = issues };
        }

        var inputNodes = pipeline.Nodes.Where(n => n.Kind == PipelineNodeKind.Input).ToList();
        var outputNodes = pipeline.Nodes.Where(n => n.Kind == PipelineNodeKind.Output).ToList();
        var hasSourceAction = pipeline.Nodes.Any(n => n.Kind == PipelineNodeKind.Action &&
            PipelineActionRegistry.Find(n.ActionId)?.IsSource == true);
        if (inputNodes.Count == 0 && !hasSourceAction) issues.Add(Error("MissingInput"));
        if (outputNodes.Count == 0) issues.Add(Error("MissingOutput"));
        if (inputNodes.Count > 1) issues.Add(Error("DuplicateInput", inputNodes[1].Id));
        if (outputNodes.Count > 1) issues.Add(Error("DuplicateOutput", outputNodes[1].Id));
        if (outputNodes.Count != 1 || inputNodes.Count > 1 || (inputNodes.Count == 0 && !hasSourceAction))
            return new PipelineValidationResult { Issues = issues };

        var byId = new Dictionary<string, PipelineNodeDefinition>(StringComparer.Ordinal);
        foreach (var node in pipeline.Nodes)
        {
            if (!byId.TryAdd(node.Id, node))
            {
                issues.Add(Error("DuplicateNodeId", node.Id));
                return new PipelineValidationResult { Issues = issues };
            }
        }

        var outgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var incoming = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var node in pipeline.Nodes)
        {
            outgoing[node.Id] = [];
            incoming[node.Id] = [];
        }

        foreach (var connection in pipeline.Connections)
        {
            if (!byId.ContainsKey(connection.FromNodeId) || !byId.ContainsKey(connection.ToNodeId))
            {
                issues.Add(Error("ConnectionTargetMissing"));
                continue;
            }

            outgoing[connection.FromNodeId].Add(connection.ToNodeId);
            incoming[connection.ToNodeId].Add(connection.FromNodeId);
        }

        // A source action (e.g. Generate image) generates its own inputs:
        // it may legitimately have zero incoming connections, in which
        // case the Input node legitimately has zero outgoing connections
        // and the chain starts at the source action.
        var sourceActions = pipeline.Nodes
            .Where(n => n.Kind == PipelineNodeKind.Action &&
                        PipelineActionRegistry.Find(n.ActionId)?.IsSource == true)
            .ToList();
        var disconnectedSource = sourceActions.Count == 1 && incoming[sourceActions[0].Id].Count == 0
            ? sourceActions[0]
            : null;

        foreach (var node in pipeline.Nodes)
        {
            var ins = incoming[node.Id];
            var outs = outgoing[node.Id];
            switch (node.Kind)
            {
                case PipelineNodeKind.Input:
                    if (ins.Count != 0) issues.Add(Error("InputHasIncoming", node.Id));
                    if (disconnectedSource is null
                        ? outs.Count != 1
                        : outs.Count != 0)
                        issues.Add(Error("InputNeedsOneOutput", node.Id));
                    break;
                case PipelineNodeKind.Output:
                    if (ins.Count != 1) issues.Add(Error("OutputNeedsOneInput", node.Id));
                    if (outs.Count != 0) issues.Add(Error("OutputHasOutgoing", node.Id));
                    break;
                case PipelineNodeKind.Action:
                    if (!ReferenceEquals(node, disconnectedSource) && ins.Count != 1)
                        issues.Add(Error("ActionNeedsOneInput", node.Id));
                    if (outs.Count != 1) issues.Add(Error("ActionNeedsOneOutput", node.Id));
                    break;
            }
        }

        if (issues.Any(i => i.Severity == PipelineIssueSeverity.Error))
            return new PipelineValidationResult { Issues = issues };

        // Follow the only possible chain from Input to Output. A cycle or a
        // second path would have tripped the degree checks above, but walking
        // also gives us the deterministic execution order.
        var order = new List<PipelineNodeDefinition>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = disconnectedSource ?? inputNodes[0];
        while (true)
        {
            if (!visited.Add(current.Id))
            {
                issues.Add(Error("Cycle", current.Id));
                break;
            }

            order.Add(current);
            if (current.Kind == PipelineNodeKind.Output) break;
            var nextId = outgoing[current.Id].FirstOrDefault();
            if (nextId is null || !byId.TryGetValue(nextId, out var next))
            {
                issues.Add(Error("DisconnectedNode", current.Id));
                break;
            }

            current = next;
        }

        // The walk starts at the disconnected source and never visits a
        // present-but-unconnected Input node; with no Input node at all
        // (source-first templates) it visits every node.
        var unvisitedInput = disconnectedSource is not null && inputNodes.Count > 0 ? 1 : 0;
        if (order.Count != pipeline.Nodes.Count - unvisitedInput)
            issues.Add(Error("DisconnectedNode"));

        if (order.LastOrDefault()?.Kind != PipelineNodeKind.Output)
            issues.Add(Error("MissingOutput"));

        var actionNodes = order.Where(n => n.Kind == PipelineNodeKind.Action).ToList();
        if (actionNodes.Count == 0)
            issues.Add(Error("NoOperations"));

        // A source action generates its inputs instead of consuming the
        // Input node's files, so it is only valid as the first step; any
        // further source steps are rejected with the same error.
        for (var i = 0; i < actionNodes.Count; i++)
        {
            var descriptor = PipelineActionRegistry.Find(actionNodes[i].ActionId);
            if (descriptor is { IsSource: true } && i != 0)
                issues.Add(Error("SourceActionNotFirst", actionNodes[i].Id));
        }

        if (actionNodes.Count > 0 &&
            PipelineActionRegistry.Find(actionNodes[0].ActionId) is { IsSource: true })
        {
            var inputConfig = inputNodes.Count > 0
                ? inputNodes[0].Input ?? new PipelineInputConfiguration()
                : new PipelineInputConfiguration();
            if (inputConfig.Paths.Count > 0 || !string.IsNullOrWhiteSpace(inputConfig.FolderPath))
                issues.Add(Warning("SourceIgnoresInput", inputNodes[0].Id));
        }

        foreach (var node in actionNodes)
        {
            var descriptor = PipelineActionRegistry.Find(node.ActionId);
            if (descriptor is null)
            {
                issues.Add(Error("UnknownAction", node.Id, node.ActionId));
                continue;
            }

            var settings = ReadSettings(node, descriptor, issues);
            if (settings is null) continue;
            ValidateSettings(descriptor, settings, node, issues);
            // APP-JOB-17: a generation SOURCE step seeds .gen.txt placeholders,
            // which are not images - only Create mode can run from them. Other
            // modes need a real input image from a preceding step. (Checked
            // here, not in BuildPlanAsync, so it is reported alongside any
            // other structure errors instead of after an early return.)
            if (descriptor.IsSource && ReferenceEquals(node, actionNodes[0]) &&
                settings is ImageGenerationSettings { Mode: not GenerationMode.Create })
                issues.Add(Error("GenerationSourceModeUnsupported", node.Id));
        }

        var outputNode = outputNodes[0];
        var output = outputNode.Output ?? new PipelineOutputConfiguration();
        if (string.IsNullOrWhiteSpace(output.Directory))
            issues.Add(Error("OutputDirectoryMissing", outputNode.Id));
        if (!string.IsNullOrEmpty(output.FileNameSuffix) &&
            !string.Equals(_fileNames.SanitizeSuffix(output.FileNameSuffix), output.FileNameSuffix,
                StringComparison.Ordinal))
            issues.Add(Error("InvalidSuffix", outputNode.Id));

        if (issues.All(i => i.Severity != PipelineIssueSeverity.Error))
            ValidateTypes(order, issues);

        return new PipelineValidationResult { Issues = issues };
    }

    /// <summary>
    /// Validates the structure, every action configuration and the actual input
    /// files. This is the gate used by Run.
    /// </summary>
    public async Task<(PipelineExecutionPlan? Plan, PipelineValidationResult Validation)> BuildPlanAsync(
        PipelineDefinition pipeline, CancellationToken cancellationToken = default,
        string? additionalExcludeDirectory = null)
    {
        if (!_registry.IsInitialized) await _registry.InitializeAsync(cancellationToken);
        var structure = ValidateStructure(pipeline);
        var issues = structure.Issues.ToList();
        if (issues.Any(i => i.Severity == PipelineIssueSeverity.Error))
            return (null, new PipelineValidationResult { Issues = issues });

        var outputNode = pipeline.OutputNode!;
        var inputNode = pipeline.InputNode!;
        var output = outputNode.Output ?? new PipelineOutputConfiguration();
        var order = OrderNodes(pipeline);
        var actionNodes = order.Where(n => n.Kind == PipelineNodeKind.Action).ToList();
        var firstAction = PipelineActionRegistry.Find(actionNodes[0].ActionId)!;

        // A source first step generates its own inputs (PipelineRunService
        // seeds placeholder files), so there is nothing to resolve or
        // inspect and the plan reports Unknown input below.
        var hasSourceStep = firstAction.IsSource;
        IReadOnlyList<string> inputPaths = hasSourceStep
            ? []
            : await ResolveInputPathsAsync(inputNode, firstAction, output.Directory, additionalExcludeDirectory, issues, cancellationToken);
        if (!hasSourceStep && inputPaths.Count == 0)
            issues.Add(Error("NoInputFiles", inputNode.Id));

        var inputType = PipelineMediaType.Unknown;
        if (!hasSourceStep && inputPaths.Count > 0)
        {
            var typeSet = new HashSet<PipelineMediaType>();
            foreach (var path in inputPaths)
            {
                if (Directory.Exists(path) && firstAction.InputTypes.Contains(PipelineMediaType.Folder))
                {
                    typeSet.Add(PipelineMediaType.Folder);
                    continue;
                }

                var info = await _inspector.InspectAsync(path, null, cancellationToken);
                if (!info.IsReadable)
                {
                    issues.Add(Error("InputFileUnreadable", inputNode.Id,
                        $"{Path.GetFileName(path)}: {info.Error}"));
                    continue;
                }

                var type = PipelineActionRegistry.ToPipelineType(info.Category);
                typeSet.Add(type);
                if (!firstAction.InputTypes.Contains(type))
                    issues.Add(Error("InputTypeUnsupported", inputNode.Id,
                        $"{Path.GetFileName(path)}: {type}"));
            }

            if (typeSet.Count > 1)
                issues.Add(Error("MixedInputTypes", inputNode.Id));
            else if (typeSet.Count == 1)
                inputType = typeSet.First();
        }

        if (issues.Any(i => i.Severity == PipelineIssueSeverity.Error))
            return (null, new PipelineValidationResult { Issues = issues });

        var steps = new List<PipelinePlanStep>();
        // For a source step inputType stays Unknown, so the first step
        // reports Unknown and its OutputType seeds the rest of the chain.
        var currentType = inputType;
        foreach (var node in actionNodes)
        {
            var descriptor = PipelineActionRegistry.Find(node.ActionId)!;
            var settings = ReadSettings(node, descriptor, issues);
            if (settings is null) continue;
            var outputType = PipelineActionRegistry.OutputTypeFor(descriptor, settings);
            steps.Add(new PipelinePlanStep(node, descriptor, settings, currentType, outputType));
            currentType = outputType;
        }

        // Archive Extract is terminal by design (IsTerminal, enforced in
        // ValidateTypes), so a final Folder output is valid at any step count
        // (APP-JOB-02: this check previously rejected exactly that case).

        // APP-JOB-11: a GenerateImage source step fans out to BatchCount
        // files even though plan-time inputPaths is empty; count those or
        // the plan passes and the OCR step fails only mid-run.
        var effectiveInputCount = inputPaths.Count;
        if (hasSourceStep && steps.Count > 0 && steps[0].Settings is ImageGenerationSettings generationSettings)
            effectiveInputCount = Math.Clamp(generationSettings.BatchCount, 1, 16);
        if (effectiveInputCount > 1 && steps.Any(s => s.Action.Id == PipelineActionIds.Ocr))
            issues.Add(Error("OcrBatchNotSupported", inputNode?.Id));

        if (issues.Any(i => i.Severity == PipelineIssueSeverity.Error))
            return (null, new PipelineValidationResult { Issues = issues });

        return (new PipelineExecutionPlan
        {
            Pipeline = pipeline,
            Steps = steps,
            InputPaths = inputPaths,
            InputType = inputType,
            OutputType = currentType,
            Output = output,
            HasSourceStep = hasSourceStep
        }, new PipelineValidationResult { Issues = issues });
    }

    public IReadOnlyList<PipelineNodeDefinition> OrderNodes(PipelineDefinition pipeline)
    {
        var input = pipeline.InputNode;
        var byId = new Dictionary<string, PipelineNodeDefinition>(StringComparer.Ordinal);
        foreach (var node in pipeline.Nodes) byId.TryAdd(node.Id, node);
        var next = pipeline.Connections
            .GroupBy(c => c.FromNodeId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ToNodeId, StringComparer.Ordinal);
        // Source-first pipelines may leave the Input node disconnected;
        // the chain then starts at the source action.
        var start = input;
        if (start is null || !next.ContainsKey(start.Id))
        {
            var source = pipeline.Nodes.FirstOrDefault(n =>
                n.Kind == PipelineNodeKind.Action &&
                PipelineActionRegistry.Find(n.ActionId)?.IsSource == true);
            if (source is not null) start = source;
        }
        if (start is null) return [];

        var result = new List<PipelineNodeDefinition>();
        var current = start;
        var guard = new HashSet<string>(StringComparer.Ordinal);
        while (current is not null && guard.Add(current.Id))
        {
            result.Add(current);
            if (current.Kind == PipelineNodeKind.Output) break;
            current = next.TryGetValue(current.Id, out var id) && byId.TryGetValue(id, out var node) ? node : null;
        }

        return result;
    }

    private async Task<IReadOnlyList<string>> ResolveInputPathsAsync(PipelineNodeDefinition inputNode,
        PipelineActionDescriptor firstAction, string? outputDirectory, string? additionalExcludeDirectory,
        List<PipelineValidationIssue> issues, CancellationToken cancellationToken)
    {
        var config = inputNode.Input ?? new PipelineInputConfiguration();
        if (!string.IsNullOrWhiteSpace(config.FolderPath))
        {
            if (!Directory.Exists(config.FolderPath))
            {
                issues.Add(Error("InputFolderMissing", inputNode.Id, config.FolderPath));
                return [];
            }

            // Folder consumers (archive creation) receive the folder itself
            // rather than a flattened list of files, so there is no scan to
            // exclude the output tree from; surface that case as a warning.
            if (firstAction.InputTypes.Contains(PipelineMediaType.Folder))
            {
                var folderExclude = ResolveExcludeDirectory(config.FolderPath, outputDirectory, additionalExcludeDirectory);
                if (folderExclude is not null)
                    issues.Add(Warning("OutputDirectoryInsideInputFolder", inputNode.Id, folderExclude));
                return [config.FolderPath];
            }

            var accepted = firstAction.InputTypes
                .Where(t => t is not PipelineMediaType.Folder and not PipelineMediaType.Unknown)
                .Select(PipelineActionRegistry.ToMediaCategory)
                .Where(c => c != MediaCategory.Unknown)
                .Distinct()
                .ToList();
            var paths = new List<string>();
            var excludeDirectory = ResolveExcludeDirectory(config.FolderPath, outputDirectory, additionalExcludeDirectory);
            var seenScanWarnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var category in accepted)
            {
                var scan = await _scanner.ScanAsync(new FolderScanRequest
                {
                    FolderPath = config.FolderPath,
                    Recursive = config.Recursive,
                    PreserveFolderStructure = config.PreserveFolderStructure,
                    TargetCategory = category,
                    ExcludeDirectory = excludeDirectory
                }, cancellationToken: cancellationToken);
                if (!string.IsNullOrWhiteSpace(scan.Warning) && seenScanWarnings.Add(scan.Warning))
                    issues.Add(Warning("FolderScanWarning", inputNode.Id, scan.Warning));
                paths.AddRange(scan.IncludedFiles.Select(f => f.Path));
            }

            return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // APP-JOB-18: explicit paths are never silently dropped. A missing
        // file (or a missing folder for folder actions) records an error per
        // path, so a pipeline edited down by deletions cannot quietly run
        // on a subset. Folder actions also accept the folder itself here,
        // not only via FolderPath.
        var acceptedPaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in config.Paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !seen.Add(path)) continue;
            var isFolderAction = firstAction.InputTypes.Contains(PipelineMediaType.Folder);
            if (File.Exists(path) || (isFolderAction && Directory.Exists(path)))
            {
                acceptedPaths.Add(path);
            }
            else
            {
                issues.Add(Error("InputFileMissing", inputNode.Id, path));
            }
        }

        return acceptedPaths;
    }

    // Exclude the output (or intermediate) tree only when it is the input
    // folder itself or nested inside it, mirroring how converter folder
    // scans pass their output directory. When the output is elsewhere the
    // scan is left untouched, preserving intentional nested inputs (an
    // ancestor output directory passed unconditionally would exclude
    // every input file).
    private static string? ResolveExcludeDirectory(string folderPath, string? outputDirectory, string? additionalExcludeDirectory)
    {
        var folder = NormalizeDirectory(folderPath);
        if (folder is null) return null;
        foreach (var candidate in new[] { outputDirectory, additionalExcludeDirectory })
        {
            var normalized = NormalizeDirectory(candidate);
            if (normalized is not null &&
                !string.Equals(normalized, folder, StringComparison.OrdinalIgnoreCase) &&
                IsSameOrInside(normalized, folder))
                return normalized;
        }

        return null;
    }

    private static string? NormalizeDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); }
        catch { return null; }
    }

    private static bool IsSameOrInside(string path, string directory) =>
        string.Equals(path, directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private OperationSettings? ReadSettings(PipelineNodeDefinition node, PipelineActionDescriptor descriptor,
        List<PipelineValidationIssue> issues)
    {
        try
        {
            return string.IsNullOrWhiteSpace(node.ConfigurationJson)
                ? descriptor.CreateSettings()
                : _settingsSerializer.Deserialize(descriptor.Operation, node.ConfigurationJson);
        }
        catch (Exception ex)
        {
            issues.Add(Error("InvalidConfiguration", node.Id, ex.Message));
            return null;
        }
    }

    private void ValidateSettings(PipelineActionDescriptor descriptor, OperationSettings settings,
        PipelineNodeDefinition node, List<PipelineValidationIssue> issues)
    {
        switch (settings)
        {
            case ImageConversionSettings image:
                RequireFormat(image.OutputFormatId, MediaCategory.Image, node, "ImageFormatUnavailable", issues);
                if (image.Quality is < 1 or > 100) issues.Add(Error("QualityOutOfRange", node.Id));
                if (image.ResizeWidth is <= 0 or > 32768 || image.ResizeHeight is <= 0 or > 32768)
                    issues.Add(Error("DimensionsOutOfRange", node.Id));
                break;
            case UpscaleSettings upscale:
                if (upscale.Method == UpscaleMethod.Ai)
                {
                    if (string.IsNullOrWhiteSpace(upscale.ModelId))
                        issues.Add(Error("ModelMissing", node.Id));
                    else if (_models.GetInstalled(upscale.ModelId) is not { IsValid: true })
                        issues.Add(Error("ModelNotInstalled", node.Id, upscale.ModelId));
                }

                if (upscale.ScaleFactor is < 2 or > 4) issues.Add(Error("ScaleOutOfRange", node.Id));
                if (!string.Equals(upscale.OutputFormatId, FormatIds.Auto, StringComparison.OrdinalIgnoreCase))
                    RequireFormat(upscale.OutputFormatId, MediaCategory.Image, node, "ImageFormatUnavailable", issues);
                break;
            case VideoConversionSettings video:
                RequireFormat(video.ContainerFormatId, MediaCategory.Video, node, "VideoFormatUnavailable", issues);
                if (video.Width is <= 0 || video.Height is <= 0) issues.Add(Error("DimensionsOutOfRange", node.Id));
                if ((video.ResizeMode != VideoResizeMode.None || video.FrameRate > 0) &&
                    OperationSettings.IsStreamCopy(video.VideoCodecId))
                    issues.Add(Error("StreamCopyCannotTransform", node.Id));
                if (!string.IsNullOrWhiteSpace(video.VideoCodecId) && !OperationSettings.IsStreamCopy(video.VideoCodecId) &&
                    !_registry.IsVideoCodecCompatible(video.ContainerFormatId, video.VideoCodecId))
                    issues.Add(Error("CodecIncompatible", node.Id, video.VideoCodecId));
                if (!string.IsNullOrWhiteSpace(video.AudioCodecId) &&
                    !OperationSettings.IsStreamCopy(video.AudioCodecId) && !OperationSettings.IsNoAudio(video.AudioCodecId) &&
                    !_registry.IsAudioCodecCompatible(video.ContainerFormatId, video.AudioCodecId))
                    issues.Add(Error("CodecIncompatible", node.Id, video.AudioCodecId));
                break;
            case VideoToolSettings videoTool:
                RequireFormat(videoTool.ContainerFormatId, MediaCategory.Video, node, "VideoFormatUnavailable", issues);
                if (videoTool.Tool == VideoToolOperation.Trim && videoTool.TrimEndSeconds > 0 &&
                    videoTool.TrimEndSeconds <= videoTool.TrimStartSeconds)
                    issues.Add(Error("TrimRangeInvalid", node.Id));
                if (videoTool.Tool == VideoToolOperation.Gif && videoTool.GifEndSeconds <= videoTool.GifStartSeconds)
                    issues.Add(Error("TrimRangeInvalid", node.Id));
                if (videoTool.Tool is VideoToolOperation.Thumbnail or VideoToolOperation.Gif)
                {
                    var format = videoTool.Tool == VideoToolOperation.Thumbnail
                        ? videoTool.ThumbnailFormatId
                        : "gif";
                    RequireFormat(format, MediaCategory.Image, node, "ImageFormatUnavailable", issues);
                }
                break;
            case VideoUpscaleSettings videoUpscale:
                RequireFormat(videoUpscale.ContainerFormatId, MediaCategory.Video, node, "VideoFormatUnavailable", issues);
                if (!videoUpscale.EnableSuperResolution && !videoUpscale.EnableInterpolation)
                {
                    issues.Add(Error("NoVideoUpscaleMode", node.Id));
                }
                else
                {
                    if (videoUpscale.EnableSuperResolution)
                    {
                        if (string.IsNullOrWhiteSpace(videoUpscale.ImageModelId))
                            issues.Add(Error("ModelMissing", node.Id));
                        else if (_models.GetInstalled(videoUpscale.ImageModelId) is not { IsValid: true })
                            issues.Add(Error("ModelNotInstalled", node.Id, videoUpscale.ImageModelId));
                        if (videoUpscale.ScaleFactor is < 2 or > 4) issues.Add(Error("ScaleOutOfRange", node.Id));
                    }

                    if (videoUpscale.EnableInterpolation)
                    {
                        if (string.IsNullOrWhiteSpace(videoUpscale.InterpolationModelId))
                            issues.Add(Error("ModelMissing", node.Id));
                        else if (_models.GetInstalled(videoUpscale.InterpolationModelId) is not { IsValid: true })
                            issues.Add(Error("ModelNotInstalled", node.Id, videoUpscale.InterpolationModelId));
                    }
                }
                break;
            case AudioConversionSettings audio:
                RequireFormat(audio.OutputFormatId, MediaCategory.Audio, node, "AudioFormatUnavailable", issues);
                if (audio.BitrateKbps is < 32 or > 512) issues.Add(Error("BitrateOutOfRange", node.Id));
                break;
            case AudioToolSettings audioTool:
                RequireFormat(audioTool.OutputFormatId, MediaCategory.Audio, node, "AudioFormatUnavailable", issues);
                if (audioTool.Tool == AudioToolOperation.Trim && audioTool.TrimEndSeconds > 0 &&
                    audioTool.TrimEndSeconds <= audioTool.TrimStartSeconds)
                    issues.Add(Error("TrimRangeInvalid", node.Id));
                break;
            case ImageToolSettings imageTool:
                RequireFormat(imageTool.OutputFormatId, MediaCategory.Image, node, "ImageFormatUnavailable", issues);
                if (imageTool.Tool == ImageToolOperation.BatchEdit &&
                    (imageTool.CropWidth is <= 0 || imageTool.CropHeight is <= 0))
                    issues.Add(Error("DimensionsOutOfRange", node.Id));
                break;
            case DocumentConversionSettings document:
                RequireFormat(document.OutputFormatId, MediaCategory.Document, node, "DocumentFormatUnavailable", issues);
                break;
            case EbookConversionSettings ebook:
                RequireFormat(ebook.OutputFormatId, MediaCategory.Ebook, node, "EbookFormatUnavailable", issues);
                break;
            case ArchiveConversionSettings archive:
                if (archive.Action != ArchiveAction.Extract)
                    RequireFormat(archive.OutputFormatId, MediaCategory.Archive, node, "ArchiveFormatUnavailable", issues);
                break;
            case ImageGenerationSettings generation:
                // Model-installed is enforced by JobValidator/engine at
                // runtime: this validator has no ISdImageModelManager.
                if (string.IsNullOrWhiteSpace(generation.Prompt))
                    issues.Add(Error("PromptMissing", node.Id));
                if (generation.BatchCount is < 1 or > 16)
                    issues.Add(Error("BatchCountOutOfRange", node.Id));
                if (generation.Width is < 256 or > 4096 || generation.Width % 8 != 0)
                    issues.Add(Error("DimensionsOutOfRange", node.Id));
                if (generation.Height is < 256 or > 4096 || generation.Height % 8 != 0)
                    issues.Add(Error("DimensionsOutOfRange", node.Id));
                if (generation.Steps is < 1 or > 150)
                    issues.Add(Error("StepsOutOfRange", node.Id));
                if (!(generation.Guidance >= 0 && generation.Guidance <= 30))
                    issues.Add(Error("GuidanceOutOfRange", node.Id));
                if (string.IsNullOrWhiteSpace(generation.ModelId))
                    issues.Add(Error("ModelMissing", node.Id));
                RequireFormat(generation.OutputFormatId, MediaCategory.Image, node, "ImageFormatUnavailable", issues);
                // APP-JOB-17: mirror JobValidator's generation checks so a
                // pipeline cannot plan settings the job layer will reject
                // per-item at runtime.
                if (generation.Seed < -1 || generation.Seed > int.MaxValue)
                    issues.Add(Error("SeedOutOfRange", node.Id));
                if (generation.Mode != GenerationMode.Create && !(generation.Strength >= 0 && generation.Strength <= 1))
                    issues.Add(Error("StrengthOutOfRange", node.Id));
                if (generation.Mode == GenerationMode.Inpaint)
                {
                    if (string.IsNullOrWhiteSpace(generation.MaskPath))
                        issues.Add(Error("MaskMissing", node.Id));
                    else if (!File.Exists(generation.MaskPath))
                        issues.Add(Error("MaskNotFound", node.Id, generation.MaskPath));
                }
                if (generation.Mode == GenerationMode.Reference)
                {
                    if (generation.ReferenceImagePaths is null or { Count: 0 })
                    {
                        issues.Add(Error("ReferenceMissing", node.Id));
                    }
                    else
                    {
                        foreach (var referencePath in generation.ReferenceImagePaths)
                        {
                            if (string.IsNullOrWhiteSpace(referencePath) || !File.Exists(referencePath))
                                issues.Add(Error("ReferenceNotFound", node.Id, referencePath));
                        }
                    }
                }
                if (generation.Mode == GenerationMode.Extend)
                {
                    if (generation.ExtendLeft <= 0 && generation.ExtendRight <= 0 &&
                        generation.ExtendTop <= 0 && generation.ExtendBottom <= 0)
                        issues.Add(Error("ExtendMissing", node.Id));
                    if (generation.ExtendLeft < 0 || generation.ExtendRight < 0 ||
                        generation.ExtendTop < 0 || generation.ExtendBottom < 0)
                        issues.Add(Error("ExtendInvalid", node.Id));
                }
                break;
            case OcrSettings ocr:
                if (string.IsNullOrWhiteSpace(ocr.OcrModelId))
                    issues.Add(Error("ModelMissing", node.Id));
                else if (_ocrModels.GetInstalled(ocr.OcrModelId) is not { IsValid: true })
                    issues.Add(Error("OcrModelNotInstalled", node.Id, ocr.OcrModelId));
                if (string.IsNullOrWhiteSpace(ocr.DocumentName))
                    issues.Add(Error("DocumentNameMissing", node.Id));
                break;
        }
    }

    private void RequireFormat(string id, MediaCategory category, PipelineNodeDefinition node, string code,
        List<PipelineValidationIssue> issues)
    {
        var format = _registry.FindFormat(id, category);
        if (format is null || !format.CanWrite)
            issues.Add(Error(code, node.Id, id));
    }

    private void ValidateTypes(IReadOnlyList<PipelineNodeDefinition> order, List<PipelineValidationIssue> issues)
    {
        PipelineActionDescriptor? previous = null;
        OperationSettings? previousSettings = null;
        foreach (var node in order.Where(n => n.Kind == PipelineNodeKind.Action))
        {
            var descriptor = PipelineActionRegistry.Find(node.ActionId);
            if (descriptor is null) continue;
            var settings = ReadSettings(node, descriptor, issues);
            if (settings is null) continue;

            if (previous is not null && previousSettings is not null && !descriptor.IsSource)
            {
                var produced = PipelineActionRegistry.OutputTypeFor(previous, previousSettings);
                if (!descriptor.InputTypes.Contains(produced))
                    issues.Add(Error("TypeMismatch", node.Id));
                if (previous.IsTerminal)
                    issues.Add(Error("TerminalActionNotLast", node.Id));
            }

            if (descriptor.IsTerminal && node != order.Where(n => n.Kind == PipelineNodeKind.Action).Last())
                issues.Add(Error("TerminalActionNotLast", node.Id));

            previous = descriptor;
            previousSettings = settings;
        }
    }

    private static PipelineValidationIssue Error(string code, string? nodeId = null, string? detail = null) =>
        new(PipelineIssueSeverity.Error, code, nodeId, detail);

    private static PipelineValidationIssue Warning(string code, string? nodeId = null, string? detail = null) =>
        new(PipelineIssueSeverity.Warning, code, nodeId, detail);
}

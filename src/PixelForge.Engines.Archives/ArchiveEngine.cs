using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

[assembly: InternalsVisibleTo("PixelForge.Tests.Integration")]

namespace PixelForge.Engines.Archives;

public sealed class ArchiveToolLocator
{
    // ARCH-05: pinned SHA-256 hashes for the bundled tool executables.
    // These values mirror scripts/fetch-dependencies.ps1, which verifies the
    // upstream payloads against exactly these pins before installing them
    // into third_party/ (and the release scripts copy those verified files
    // into the publish layout). They are NOT hashes of whatever happens to
    // sit on disk today: a candidate whose hash differs from its pin is
    // rejected and never executed.
    private static readonly IReadOnlyDictionary<string, string> PinnedSha256 =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["7z.exe"] = "DC0493429FE28136FCB177A0E77C9875CBB3B0BFF5F2F8EEBA4DF302E98CEF76",
            ["7za.exe"] = "DD3757F31C97E33776F2590317D4FB12F2DA075DB3DBB1E3F94D0F2A01D84FFA",
            ["zstd.exe"] = "8076AAE03FEAC7C66B319579E82172EED168DEED2A3F25E5E2D3C60F55E84111"
        };

    // Verification results are memoized per process, keyed by path + length
    // + last-write time, so repeated Discover() calls do not re-hash the
    // tools. Residual (documented): a same-size/same-mtime swap between
    // verification and exec is not detectable by design here.
    private static readonly ConcurrentDictionary<string, bool> VerifiedTools = new();

    private ArchiveToolLocator(string? sevenZip, string? zstd, string? error)
    {
        SevenZipPath = sevenZip;
        ZstdPath = zstd;
        Error = error;
    }

    public string? SevenZipPath { get; }
    public string? ZstdPath { get; }
    public string? Error { get; }
    public bool IsAvailable => SevenZipPath is not null;

    public static ArchiveToolLocator Discover()
    {
        var baseDir = AppContext.BaseDirectory;
        var seven = new List<string>
        {
            Path.Combine(baseDir, "archives", "7z.exe"),
            Path.Combine(baseDir, "archives", "7za.exe"),
            Path.Combine(baseDir, "7z.exe"),
            Path.Combine(baseDir, "7za.exe")
        };
        var zstd = new List<string>
        {
            Path.Combine(baseDir, "archives", "zstd.exe"),
            Path.Combine(baseDir, "zstd.exe")
        };
        // ARCH-05: in a packaged/published layout the search is restricted
        // to app-controlled directories under the executable itself; the
        // ancestor walk into third_party/ is a development-tree convenience
        // only and is skipped there, so a writable ancestor of an installed
        // copy can never shadow the bundled tools.
        if (!IsPackagedLayout(baseDir))
        {
            var current = new DirectoryInfo(baseDir);
            for (var i = 0; i < 10 && current is not null; i++, current = current.Parent)
            {
                seven.Add(Path.Combine(current.FullName, "third_party", "archives", "7z.exe"));
                seven.Add(Path.Combine(current.FullName, "third_party", "archives", "7za.exe"));
                zstd.Add(Path.Combine(current.FullName, "third_party", "archives", "zstd.exe"));
            }
        }

        var sevenPath = PickVerified(seven, out var sevenError);
        var zstdPath = PickVerified(zstd, out var zstdError);
        return new ArchiveToolLocator(sevenPath, zstdPath, sevenError ?? zstdError);
    }

    // A packaged layout has the app executable next to the bundled tool
    // directories (archives/ or documents/). A dev-tree run from Visual
    // Studio also has PixelForge.exe, but without those subdirectories, so
    // the third_party walk-up remains available there.
    internal static bool IsPackagedLayout(string baseDirectory) =>
        File.Exists(Path.Combine(baseDirectory, "PixelForge.exe")) &&
        (Directory.Exists(Path.Combine(baseDirectory, "archives")) ||
         Directory.Exists(Path.Combine(baseDirectory, "documents")));

    private static string? PickVerified(IReadOnlyList<string> candidates, out string? error)
    {
        error = null;
        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            var fileName = Path.GetFileName(candidate);
            if (!PinnedSha256.TryGetValue(fileName, out var expected))
            {
                error = $"The bundled tool '{fileName}' has no pinned SHA-256 hash and will not be executed.";
                return null;
            }

            if (VerifyPinnedHash(candidate, expected)) return candidate;
            error = $"The bundled tool '{fileName}' failed its pinned SHA-256 integrity check and will not be executed. " +
                    "Reinstall the application dependencies (scripts/fetch-dependencies.ps1).";
            return null;
        }

        return null;
    }

    internal static bool VerifyPinnedHash(string toolPath, string expectedSha256)
    {
        try
        {
            var info = new FileInfo(toolPath);
            var key = toolPath + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|" + expectedSha256;
            return VerifiedTools.GetOrAdd(key, _ =>
            {
                using var stream = File.OpenRead(toolPath);
                var actual = Convert.ToHexString(SHA256.HashData(stream));
                return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
            });
        }
        catch
        {
            return false;
        }
    }
}

public sealed class ArchiveEngine : IProcessingEngine
{
    private readonly IProcessRunner _runner;
    private readonly IAppPaths _paths;
    private readonly ILogger<ArchiveEngine> _logger;
    private readonly ArchiveToolLocator _tools;

    public ArchiveEngine(IProcessRunner runner, IAppPaths paths, ILogger<ArchiveEngine> logger)
    {
        _runner = runner;
        _paths = paths;
        _logger = logger;
        _tools = ArchiveToolLocator.Discover();
        if (_tools.Error is not null)
            _logger.LogWarning("Bundled archive tool integrity check failed: {Error}", _tools.Error);
    }

    public string Id => EngineIds.Archives;
    public string DisplayName => "Archive engine";
    public IReadOnlyList<MediaCategory> Categories => [MediaCategory.Archive];

    public Task<EngineCapability> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!_tools.IsAvailable)
            return Task.FromResult(new EngineCapability
            {
                EngineId = Id,
                DisplayName = DisplayName,
                IsAvailable = false,
                Error = "The archive engine is unavailable. The bundled 7-Zip command-line tool was not found."
            });

        var formats = ContentFormatCatalog.ArchiveFormats.Select(definition =>
        {
            var canWrite = definition.Id != "zst" || _tools.ZstdPath is not null;
            return definition.ToMediaFormat(Id, true, canWrite);
        }).ToList();

        return Task.FromResult(new EngineCapability
        {
            EngineId = Id,
            DisplayName = DisplayName,
            Version = "7-Zip 26.06" + (_tools.ZstdPath is null ? "" : " + Zstandard 1.5.7"),
            IsAvailable = true,
            Formats = formats,
            ExecutionProviders =
            [
                new ExecutionProviderInfo
                {
                    Kind = ExecutionProviderKind.Cpu,
                    DisplayName = "CPU",
                    IsAvailable = true,
                    Details = "Archive operations run locally on the CPU."
                }
            ]
        });
    }

    public Task<MediaInfo?> TryInspectAsync(string path, MediaCategory? categoryHint = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) return Task.FromResult<MediaInfo?>(null);
        var definition = ContentFormatCatalog.FindByExtension(Path.GetExtension(fullPath));
        if (definition is null || definition.Category != MediaCategory.Archive)
            return Task.FromResult<MediaInfo?>(null);
        try
        {
            var file = new FileInfo(fullPath);
            if (!LooksLikeFormat(fullPath, definition.Id))
                return Task.FromResult<MediaInfo?>(new MediaInfo
                {
                    FilePath = fullPath,
                    FileName = file.Name,
                    Extension = file.Extension,
                    FileSizeBytes = file.Length,
                    Category = MediaCategory.Archive,
                    FormatId = definition.Id,
                    FormatName = definition.DisplayName,
                    EngineId = Id,
                    Error = $"The file contents do not match the {definition.DisplayName} signature."
                });
            return Task.FromResult<MediaInfo?>(new MediaInfo
            {
                FilePath = fullPath,
                FileName = file.Name,
                Extension = file.Extension,
                FileSizeBytes = file.Length,
                Category = MediaCategory.Archive,
                FormatId = definition.Id,
                FormatName = definition.DisplayName,
                EngineId = Id
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult<MediaInfo?>(new MediaInfo
            {
                FilePath = fullPath, FileName = Path.GetFileName(fullPath), Extension = Path.GetExtension(fullPath),
                FileSizeBytes = new FileInfo(fullPath).Length, Category = MediaCategory.Archive,
                EngineId = Id, Error = ex.Message
            });
        }
    }

    public Task<ValidationResult> ValidateAsync(ProcessingRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Settings is not ArchiveConversionSettings settings)
            return Task.FromResult(ValidationResult.Failure("archive.settings", "The archive settings are invalid."));
        if (!_tools.IsAvailable)
            return Task.FromResult(ValidationResult.Failure("archive.engine", "The archive engine is unavailable."));
        var target = ContentFormatCatalog.FindById(settings.OutputFormatId);
        if (settings.Action != ArchiveAction.Extract &&
            (target is null || target.Category != MediaCategory.Archive))
            return Task.FromResult(ValidationResult.Failure("archive.format", "The selected archive format is not supported."));
        if (target is { Id: "zst" } && _tools.ZstdPath is null)
            return Task.FromResult(ValidationResult.Failure("archive.zstd", "The bundled Zstandard tool is unavailable."));
        if (settings.Action is ArchiveAction.Repackage or ArchiveAction.Extract &&
            request.InputInfo?.Category != MediaCategory.Archive)
            return Task.FromResult(ValidationResult.Failure("archive.input",
                settings.Action == ArchiveAction.Extract
                    ? "Extraction requires an archive input."
                    : "Repackaging requires an archive input."));
        return Task.FromResult(ValidationResult.Success());
    }

    public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request, IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (request.Settings is not ArchiveConversionSettings settings)
            return ProcessingResult.Fail("The archive settings are invalid.");
        if (settings.Action == ArchiveAction.Extract)
            return await ProcessExtractAsync(request, settings, progress, stopwatch, cancellationToken);

        var target = ContentFormatCatalog.FindById(settings.OutputFormatId);
        if (target is null) return ProcessingResult.Fail("The archive target format is not supported.");

        var workDir = Path.Combine(_paths.TempDirectory, "archives", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            var outputPath = Path.Combine(workDir, "output" + target.Extension);
            progress.Report(ProcessingProgress.Percent(0.1, "Preparing archive."));
            ProcessResult result;
            if (settings.Action == ArchiveAction.Repackage)
            {
                var (maxEntries, maxExpanded) = GetClampedLimits(settings);
                var extractDir = Path.Combine(workDir, "extracted");
                Directory.CreateDirectory(extractDir);
                // ARCH-03: preflight listing sizes + streaming quota extraction
                // (see ExtractArchiveToStagingAsync); the on-disk poll inside
                // the capped multi-entry route remains as a backstop only.
                var outcome = await ExtractArchiveToStagingAsync(
                    request.InputPath, extractDir, workDir, maxEntries, maxExpanded, cancellationToken);
                if (outcome.Error is not null)
                    return ProcessingResult.Fail(outcome.Error, outcome.ErrorDetails, stopwatch.Elapsed);
                if (outcome.LinkDetected)
                    return ProcessingResult.Fail("The archive contains a symbolic link or reparse point and was rejected.");
                if (outcome.LimitExceeded)
                    return ProcessingResult.Fail("The expanded archive is larger than the configured safety limit.", null, stopwatch.Elapsed);
                var extract = outcome.Result;
                if (!extract.Succeeded)
                    return ProcessingResult.Fail("The archive could not be extracted.", Tail(extract.StandardError), stopwatch.Elapsed);
                if (outcome.IsSingleStream &&
                    Directory.EnumerateFiles(extractDir, "*", SearchOption.AllDirectories).Count() != 1)
                    return ProcessingResult.Fail("The archive is not a single-file .zst stream as its extension claims; it was rejected.");
                var extractedVerification = VerifyExtractedFolder(extractDir, maxExpanded, requireFiles: false);
                if (!extractedVerification.IsValid)
                    return ProcessingResult.Fail(extractedVerification.Summary,
                        extractedVerification.Details, stopwatch.Elapsed);
                var entries = Directory.EnumerateFileSystemEntries(extractDir).ToList();
                if (settings.OutputFormatId is "gz" or "bz2" or "xz" or "zst" && entries.Count != 1)
                    return ProcessingResult.Fail($"A .{settings.OutputFormatId} file can contain only one compressed file; the archive has {entries.Count} top-level entries.");
                result = await CreateAsync(extractDir, outputPath, target, settings.CompressionLevel, workDir, cancellationToken);
            }
            else
            {
                result = await CreateAsync(Path.GetDirectoryName(request.InputPath)!, outputPath, target,
                    settings.CompressionLevel, workDir, cancellationToken, Path.GetFileName(request.InputPath));
            }

            if (!result.Succeeded)
                return ProcessingResult.Fail("The archive could not be created.", Tail(result.StandardError), stopwatch.Elapsed);
            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                return ProcessingResult.Fail("The archive engine produced no output.");
            var verification = await VerifyOutputAsync(request, outputPath, cancellationToken);
            if (!verification.IsValid)
                return ProcessingResult.Fail(verification.Summary, verification.Details, stopwatch.Elapsed);
            if (File.Exists(request.TempOutputPath)) File.Delete(request.TempOutputPath);
            File.Copy(outputPath, request.TempOutputPath, overwrite: true);
            stopwatch.Stop();
            progress.Report(ProcessingProgress.Percent(1, "Archive ready."));
            var info = new MediaInfo
            {
                FilePath = request.TempOutputPath,
                FileName = Path.GetFileName(request.TempOutputPath),
                Extension = target.Extension,
                FileSizeBytes = new FileInfo(request.TempOutputPath).Length,
                Category = MediaCategory.Archive,
                FormatId = target.Id,
                FormatName = target.DisplayName,
                EngineId = Id
            };
            return ProcessingResult.Ok(request.TempOutputPath, info, info.FileSizeBytes, stopwatch.Elapsed, verification);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Archive operation failed for {Path}", request.InputPath);
            return ProcessingResult.Fail("The archive operation failed.", ex.Message, stopwatch.Elapsed);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); }
            catch { }
        }
    }

    private async Task<ProcessingResult> ProcessExtractAsync(ProcessingRequest request, ArchiveConversionSettings settings,
        IProgress<ProcessingProgress> progress, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var workDir = Path.Combine(_paths.TempDirectory, "archives", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            progress.Report(ProcessingProgress.Percent(0.1, "Reading archive contents…"));
            var (maxEntries, maxExpanded) = GetClampedLimits(settings);
            var extractDir = Path.Combine(workDir, "extracted");
            Directory.CreateDirectory(extractDir);
            progress.Report(ProcessingProgress.Percent(0.35, "Extracting archive…"));
            var outcome = await ExtractArchiveToStagingAsync(
                request.InputPath, extractDir, workDir, maxEntries, maxExpanded, cancellationToken);
            if (outcome.Error is not null)
                return ProcessingResult.Fail(outcome.Error, outcome.ErrorDetails, stopwatch.Elapsed);
            if (outcome.LinkDetected)
                return ProcessingResult.Fail("The archive contains a symbolic link or reparse point and was rejected.");
            if (outcome.LimitExceeded)
                return ProcessingResult.Fail("The expanded archive is larger than the configured safety limit.", null, stopwatch.Elapsed);
            var extract = outcome.Result;
            if (!extract.Succeeded)
                return ProcessingResult.Fail("The archive could not be extracted. It may be corrupted or password-protected.",
                    Tail(extract.StandardError), stopwatch.Elapsed);

            if (outcome.IsSingleStream &&
                Directory.EnumerateFiles(extractDir, "*", SearchOption.AllDirectories).Count() != 1)
                return ProcessingResult.Fail("The archive is not a single-file .zst stream as its extension claims; it was rejected.");
            progress.Report(ProcessingProgress.Percent(0.8, "Validating extracted files…"));
            var verification = VerifyExtractedFolder(extractDir, maxExpanded);
            if (!verification.IsValid)
                return ProcessingResult.Fail(verification.Summary, verification.Details, stopwatch.Elapsed);

            if (Directory.Exists(request.TempOutputPath))
                Directory.Delete(request.TempOutputPath, recursive: true);
            CopyDirectory(extractDir, request.TempOutputPath);
            stopwatch.Stop();
            progress.Report(ProcessingProgress.Percent(1, "Archive extracted."));
            var info = verification.ActualInfo! with
            {
                FilePath = request.TempOutputPath,
                FileName = Path.GetFileName(request.TempOutputPath)
            };
            return ProcessingResult.Ok(request.TempOutputPath, info, info.FileSizeBytes, stopwatch.Elapsed, verification)
                with { IsDirectoryOutput = true };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Archive extraction failed for {Path}", request.InputPath);
            return ProcessingResult.Fail("The archive could not be extracted.", ex.Message, stopwatch.Elapsed);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private sealed record ExtractionOutcome(ProcessResult Result, bool LimitExceeded, bool LinkDetected,
        string? Error, string? ErrorDetails, bool IsSingleStream)
    {
        private static readonly ProcessResult FailedResult =
            new() { ExitCode = -1, Duration = TimeSpan.Zero, WasCancelled = true };

        public static ExtractionOutcome Failed(ProcessResult? result, string error, string? details = null,
            bool limitExceeded = false) =>
            new(result ?? FailedResult, limitExceeded, false, error, details, false);
    }

    private static string? ListingPreflightError(ArchiveListing listing, int maxEntries, long maxExpanded)
    {
        if (listing.UnsafePath is not null)
            return $"The archive contains an unsafe path: {listing.UnsafePath}";
        if (listing.Error is not null) return listing.Error;
        if (listing.Count > maxEntries)
            return $"The archive contains too many entries ({listing.Count:N0}).";
        if (listing.SizeKnown && listing.TotalSize > maxExpanded)
            return "The expanded archive is larger than the configured safety limit.";
        return null;
    }

    // ARCH-03 (hard cap, primary): extraction is routed by what the listing
    // actually proves, not by polling alone.
    //  - Multi-entry containers (zip/tar/7z): the streamed listing sum of
    //    per-entry header sizes is a hard pre-extraction gate (entry sizes
    //    come from the zip/tar headers themselves); unknown sizes fail
    //    closed. The 100 ms poll in RunExtractionCappedAsync is a backstop.
    //  - Single-stream formats (gz/bz2/xz/zst): the decompressed bytes are
    //    counted and written through a quota stream (7z x -so / zstd -d -c)
    //    that aborts the moment the cap is exceeded, so a lying frame
    //    header (absent/wrapped FCS, ISIZE) cannot overshoot.
    //  - Composite .tar.<fmt> names: stage 1 streams the inner .tar out
    //    under the same quota; stage 2 runs the full tar preflight
    //    (paths, link fields, sizes, count) before anything is extracted.
    //    (Bundled 7-Zip 26.06 treats these single-stream on x, leaving the
    //    inner tar entries with no preflight at all.)
    private async Task<ExtractionOutcome> ExtractArchiveToStagingAsync(string archivePath, string extractDir,
        string workDir, int maxEntries, long maxExpanded, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(archivePath);
        var listing = await ListEntriesAsync(fullPath, maxEntries, maxExpanded, cancellationToken);
        if (ListingPreflightError(listing, maxEntries, maxExpanded) is { } error)
            return ExtractionOutcome.Failed(null, error);

        var archiveType = listing.ArchiveType;
        var singleStreamType = archiveType is "gzip" or "bzip2" or "xz" or "zstd" or "lzma";
        if (IsCompositeArchiveName(fullPath) && (singleStreamType || archiveType is null))
            return await ExtractCompositeToStagingAsync(fullPath, extractDir, workDir, maxEntries, maxExpanded,
                listing, cancellationToken);

        if (listing.IsSingleStreamZstd)
        {
            if (_tools.ZstdPath is not null)
            {
                if (!TryGetContainedOutputPath(extractDir, SingleStreamOutputName(fullPath), out var dest))
                    return ExtractionOutcome.Failed(null, $"The archive contains an unsafe path: {Path.GetFileName(fullPath)}");
                var (streamResult, streamLimit) = await RunStreamedExtractionAsync(
                    CreateZstdStreamStartInfo(fullPath, workDir), dest, maxExpanded, cancellationToken);
                if (streamLimit)
                    return ExtractionOutcome.Failed(streamResult,
                        "The expanded archive is larger than the configured safety limit.", limitExceeded: true);
                return new ExtractionOutcome(streamResult, false, false, null, null, true);
            }

            // No zstd tool: fall back to the capped 7z route (FCS preflight
            // above still applies when the frame stores its size).
            var (fallback, fallbackLimit, fallbackLink) = await RunExtractionCappedAsync(
                fullPath, extractDir, workDir, maxExpanded, cancellationToken);
            return new ExtractionOutcome(fallback, fallbackLimit, fallbackLink, null, null, true);
        }

        if (singleStreamType && listing.Count == 1 && listing.FirstEntryPath is not null && !listing.FirstEntryIsFolder)
        {
            if (IsUnsafeEntryPath(listing.FirstEntryPath) ||
                !TryGetContainedOutputPath(extractDir, listing.FirstEntryPath, out var dest))
                return ExtractionOutcome.Failed(null, $"The archive contains an unsafe path: {listing.FirstEntryPath}");
            var (streamResult, streamLimit) = await RunStreamedExtractionAsync(
                CreateSevenZipStreamStartInfo(fullPath, listing.FirstEntryPath, workDir), dest, maxExpanded, cancellationToken);
            if (streamLimit)
                return ExtractionOutcome.Failed(streamResult,
                    "The expanded archive is larger than the configured safety limit.", limitExceeded: true);
            return new ExtractionOutcome(streamResult, false, false, null, null, true);
        }

        if (singleStreamType && listing.Count == 0)
        {
            // Header-open-only single stream without a stored entry name
            // (plain .bz2/.xz): stream the whole archive under quota.
            if (!TryGetContainedOutputPath(extractDir, SingleStreamOutputName(fullPath), out var dest))
                return ExtractionOutcome.Failed(null, $"The archive contains an unsafe path: {Path.GetFileName(fullPath)}");
            var startInfo = archiveType == "zstd" && _tools.ZstdPath is not null
                ? CreateZstdStreamStartInfo(fullPath, workDir)
                : CreateSevenZipStreamStartInfo(fullPath, null, workDir);
            var (streamResult, streamLimit) = await RunStreamedExtractionAsync(startInfo, dest, maxExpanded, cancellationToken);
            if (streamLimit)
                return ExtractionOutcome.Failed(streamResult,
                    "The expanded archive is larger than the configured safety limit.", limitExceeded: true);
            return new ExtractionOutcome(streamResult, false, false, null, null, true);
        }

        if (!listing.SizeKnown)
            return ExtractionOutcome.Failed(null,
                "The expanded size of the archive could not be determined from its listing, so it was rejected before extraction.");

        var (extract, limitExceeded, linkDetected) = await RunExtractionCappedAsync(
            fullPath, extractDir, workDir, maxExpanded, cancellationToken);
        return new ExtractionOutcome(extract, limitExceeded, linkDetected, null, null, false);
    }

    private async Task<ExtractionOutcome> ExtractCompositeToStagingAsync(string fullPath, string extractDir,
        string workDir, int maxEntries, long maxExpanded, ArchiveListing listing, CancellationToken cancellationToken)
    {
        var stageDir = Path.Combine(workDir, "composite-stage");
        Directory.CreateDirectory(stageDir);
        var stagedTar = Path.Combine(stageDir, "inner.tar");
        var zstdFamily = fullPath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ||
                         fullPath.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase) ||
                         fullPath.EndsWith(".tzst", StringComparison.OrdinalIgnoreCase);

        ProcessResult stageResult;
        bool stageLimit;
        if (zstdFamily)
        {
            if (_tools.ZstdPath is null)
                return ExtractionOutcome.Failed(null,
                    "The bundled Zstandard tool is unavailable, so this composite archive cannot be extracted safely.");
            (stageResult, stageLimit) = await RunStreamedExtractionAsync(
                CreateZstdStreamStartInfo(fullPath, workDir), stagedTar, maxExpanded, cancellationToken);
        }
        else
        {
            (stageResult, stageLimit) = await RunStreamedExtractionAsync(
                CreateSevenZipStreamStartInfo(fullPath, listing.Count == 1 ? listing.FirstEntryPath : null, workDir),
                stagedTar, maxExpanded, cancellationToken);
        }

        if (stageLimit)
            return ExtractionOutcome.Failed(stageResult,
                "The expanded archive is larger than the configured safety limit.", limitExceeded: true);
        if (!stageResult.Succeeded)
            return ExtractionOutcome.Failed(stageResult, "The archive could not be extracted.", Tail(stageResult.StandardError));

        if (!IsTarFile(stagedTar))
        {
            // Named like a composite but the payload is not tar: deliver the
            // staged single file (the same outcome 7z x gives a single
            // stream) instead of unpacking anything unpreflighted.
            if (!TryGetContainedOutputPath(extractDir, CompositeFallbackName(fullPath), out var dest))
                return ExtractionOutcome.Failed(null, $"The archive contains an unsafe path: {Path.GetFileName(fullPath)}");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(stagedTar, dest, overwrite: true);
            return new ExtractionOutcome(stageResult, false, false, null, null, true);
        }

        var inner = await ListEntriesAsync(stagedTar, maxEntries, maxExpanded, cancellationToken);
        if (ListingPreflightError(inner, maxEntries, maxExpanded) is { } innerError)
            return ExtractionOutcome.Failed(null, innerError);
        if (!inner.SizeKnown)
            return ExtractionOutcome.Failed(null,
                "The expanded size of the archive could not be determined from its listing, so it was rejected before extraction.");

        var (extract, limitExceeded, linkDetected) = await RunExtractionCappedAsync(
            stagedTar, extractDir, workDir, maxExpanded, cancellationToken);
        return new ExtractionOutcome(extract, limitExceeded, linkDetected, null, null, false);
    }

    private static bool IsCompositeArchiveName(string fullPath)
    {
        string[] suffixes = [".tar.gz", ".tgz", ".tar.bz2", ".tbz2", ".tbz", ".tar.xz", ".txz", ".tar.zst", ".tzst"];
        return suffixes.Any(suffix => fullPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private static string SingleStreamOutputName(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        string[] suffixes = [".zstd", ".bzip2", ".gzip", ".lzma", ".zst", ".bz2", ".gz", ".xz"];
        foreach (var suffix in suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suffix.Length];
                break;
            }
        }

        name = name.Trim();
        return name.Length == 0 || name is "." or ".." ? "output" : name;
    }

    private static string CompositeFallbackName(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        string[] shortSuffixes = [".tgz", ".tbz2", ".tbz", ".txz", ".tzst"];
        foreach (var suffix in shortSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name[..^suffix.Length] + ".tar";
        }

        return SingleStreamOutputName(fullPath);
    }

    private static bool IsTarFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 512) return false;
            Span<byte> magic = stackalloc byte[5];
            stream.Seek(257, SeekOrigin.Begin);
            if (stream.Read(magic) != 5) return false;
            return Encoding.ASCII.GetString(magic) == "ustar";
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetContainedOutputPath(string extractRoot, string entryName, out string outputPath)
    {
        var root = Path.GetFullPath(extractRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = entryName.Replace('/', '\\').TrimStart('\\');
        outputPath = Path.GetFullPath(Path.Combine(root, relative));
        return outputPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private ProcessStartInfo CreateSevenZipStreamStartInfo(string archivePath, string? entryName, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _tools.SevenZipPath!,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("x");
        startInfo.ArgumentList.Add(archivePath);
        if (entryName is not null) startInfo.ArgumentList.Add(entryName);
        startInfo.ArgumentList.Add("-so");
        startInfo.ArgumentList.Add("-spd");
        startInfo.ArgumentList.Add("-y");
        return startInfo;
    }

    private ProcessStartInfo CreateZstdStreamStartInfo(string archivePath, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _tools.ZstdPath!,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-q");
        startInfo.ArgumentList.Add("-d");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(archivePath);
        return startInfo;
    }

    // ARCH-03 streaming quota copy: bytes are counted as they leave the
    // decompressor's stdout; exceeding the cap kills the process tree and
    // deletes the partial file. No poll interval can overshoot this cap.
    private static async Task<(ProcessResult Result, bool LimitExceeded)> RunStreamedExtractionAsync(
        ProcessStartInfo startInfo, string outputPath, long maxExpanded, CancellationToken cancellationToken)
    {
        var fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        var limitExceeded = false;
        try
        {
            if (!process.Start())
                return (new ProcessResult { ExitCode = -1, Duration = stopwatch.Elapsed, WasCancelled = true }, false);
            var stderrTask = DrainStandardErrorAsync(process.StandardError);
            using var killRegistration = linkedCts.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            });
            await using (var output = new FileStream(fullOutput, FileMode.Create, FileAccess.Write,
                             FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(), linkedCts.Token);
                    if (read == 0) break;
                    total += read;
                    if (total > maxExpanded)
                    {
                        limitExceeded = true;
                        try { process.Kill(entireProcessTree: true); } catch { }
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token);
                }
            }

            try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
            var standardError = "";
            try { standardError = await stderrTask; } catch { }
            stopwatch.Stop();
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);
            if (limitExceeded)
            {
                TryDeleteFile(fullOutput);
                return (new ProcessResult
                {
                    ExitCode = -1, Duration = stopwatch.Elapsed, WasCancelled = true, StandardError = standardError
                }, true);
            }

            return (new ProcessResult
            {
                ExitCode = process.HasExited ? process.ExitCode : -1,
                Duration = stopwatch.Elapsed,
                StandardError = standardError,
                TimedOut = timeoutCts.IsCancellationRequested
            }, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            TryDeleteFile(fullOutput);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(fullOutput);
            return (new ProcessResult
            {
                ExitCode = -1, Duration = stopwatch.Elapsed, WasCancelled = true, TimedOut = true
            }, limitExceeded);
        }
    }

    private static async Task<string> DrainStandardErrorAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length))) > 0)
            {
                if (text.Length < 65536)
                    text.Append(buffer, 0, Math.Min(read, 65536 - text.Length));
            }
        }
        catch { /* stderr is diagnostics only */ }

        return text.ToString();
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private VerificationResult VerifyExtractedFolder(string path, long maxExpandedBytes, bool requireFiles = true)
    {
        if (!Directory.Exists(path))
            return VerificationResult.Fail("The extracted folder does not exist.");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = true
        };
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                return VerificationResult.Fail("The archive contains a symbolic link or reparse point and was rejected.");
            if (entry is FileInfo linkedFile && linkedFile.LinkTarget is not null)
            {
                // ARCH-02: a hardlink whose target lives outside the
                // extraction tree would copy outside content into the
                // output. Internal hardlinks (target inside) are fine.
                // Fail closed when the target cannot be resolved inside:
                // previously an unresolved link was silently skipped here.
                string? resolved;
                try { resolved = linkedFile.ResolveLinkTarget(false)?.FullName; }
                catch (Exception ex)
                {
                    return VerificationResult.Fail("The archive contains a link that could not be verified and was rejected.", details: ex.Message);
                }
                var root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (resolved is null ||
                    !resolved.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return VerificationResult.Fail("The archive contains a link to a file outside the extraction folder and was rejected.");
            }
        }
        var files = Directory.EnumerateFiles(path, "*", options).ToList();
        if (requireFiles && files.Count == 0)
            return VerificationResult.Fail("The archive produced an empty folder.");
        long total = 0;
        foreach (var file in files)
        {
            long length;
            try { length = new FileInfo(file).Length; }
            catch (Exception ex)
            {
                return VerificationResult.Fail("An extracted file could not be inspected and the archive was rejected.", details: ex.Message);
            }
            // Saturating add: fail as soon as the limit is exceeded instead
            // of overflowing on a crafted set of huge files.
            if (length > maxExpandedBytes - total)
                return VerificationResult.Fail("The expanded archive is larger than the configured safety limit.");
            total += length;
        }

        if (total > maxExpandedBytes)
            return VerificationResult.Fail("The expanded archive is larger than the configured safety limit.");
        var info = new MediaInfo
        {
            FilePath = path,
            FileName = Path.GetFileName(path),
            Extension = "",
            FileSizeBytes = total,
            Category = MediaCategory.Archive,
            FormatId = "folder",
            FormatName = "Extracted archive",
            EngineId = Id,
            Tags = new Dictionary<string, string>
            {
                ["Entries"] = files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["ExpandedBytes"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }
        };
        return VerificationResult.Ok(info,
            $"Extracted folder · {files.Count} file{(files.Count == 1 ? "" : "s")} · {FormatBytes(total)}");
    }

    private static void CopyDirectory(string source, string destination)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = true
        };
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos("*", options))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The extracted archive contains a reparse point and cannot be copied safely.");
            // Mirror VerifyExtractedFolder: never copy content reached
            // through a link whose target escapes the source tree.
            if (entry is FileInfo linkedFile && linkedFile.LinkTarget is not null)
            {
                string? resolved;
                try { resolved = linkedFile.ResolveLinkTarget(false)?.FullName; }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("The extracted archive contains a link that could not be verified and cannot be copied safely.", ex);
                }
                var root = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (resolved is null ||
                    !resolved.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The extracted archive contains a link to a file outside the source folder and cannot be copied safely.");
            }
        }
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", options))
        {
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            var relative = Path.GetRelativePath(source, file);
            File.Copy(file, Path.Combine(destination, relative), overwrite: true);
        }
    }

    private static string FormatBytes(long bytes) => bytes >= 1024L * 1024
        ? $"{bytes / 1024d / 1024:0.0} MB"
        : $"{bytes / 1024d:0.0} KB";

    public async Task<VerificationResult> VerifyOutputAsync(ProcessingRequest request, string outputPath,
        CancellationToken cancellationToken = default)
    {
        // ARCH-06: absolute operands only, so a leading '-' is never a switch.
        outputPath = Path.GetFullPath(outputPath);
        if (request.Settings is ArchiveConversionSettings { Action: ArchiveAction.Extract } extract)
            // Same clamped limit as ProcessAsync/ProcessExtractAsync (BUG-4).
            return VerifyExtractedFolder(outputPath, GetClampedLimits(extract).MaxExpanded);
        var target = request.Settings is ArchiveConversionSettings s ? ContentFormatCatalog.FindById(s.OutputFormatId) : null;
        if (target is null) return VerificationResult.Fail("The archive output format is unknown.");
        if (target.Id == "zst")
        {
            var test = await RunZstdAsync(["-t", outputPath], cancellationToken);
            if (!test.Succeeded) return VerificationResult.Fail("Zstandard validation failed.", details: Tail(test.StandardError));
        }
        else
        {
            var test = await Run7zaAsync(["t", outputPath], Path.GetDirectoryName(outputPath)!, cancellationToken);
            if (!test.Succeeded) return VerificationResult.Fail("Archive validation failed.", details: Tail(test.StandardError));
        }

        var file = new FileInfo(outputPath);
        if (!file.Exists || file.Length == 0) return VerificationResult.Fail("The archive output is empty.");
        var info = new MediaInfo
        {
            FilePath = outputPath,
            FileName = file.Name,
            Extension = target.Extension,
            FileSizeBytes = file.Length,
            Category = MediaCategory.Archive,
            FormatId = target.Id,
            FormatName = target.DisplayName,
            EngineId = Id
        };
        return VerificationResult.Ok(info, $"{target.DisplayName} · {file.Length / 1024d / 1024:0.0} MB · verified");
    }

    public Task<string?> CreateThumbnailAsync(string inputPath, string outputPath, int maxSize,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    private async Task<ProcessResult> CreateAsync(string workingDirectory, string outputPath, FormatDefinition target,
        int level, string workDir, CancellationToken cancellationToken, string? singleEntry = null)
    {
        // ARCH-06: absolute operands only (see ListEntriesAsync).
        outputPath = Path.GetFullPath(outputPath);
        var boundedLevel = Math.Clamp(level, 1, 9);
        if (target.Id == "zst")
        {
            var input = singleEntry is not null
                ? Path.Combine(workingDirectory, singleEntry)
                : Directory.EnumerateFileSystemEntries(workingDirectory).FirstOrDefault()
                  ?? throw new InvalidOperationException("The archive has no entries to compress.");
            input = Path.GetFullPath(input);
            return await RunZstdAsync(["-q", "-f", $"-{Math.Clamp(level, 1, 19)}", "-o", outputPath, input], cancellationToken);
        }

        var args = new List<string> { "a", "-t" + (target.TechnicalId ?? target.Id), outputPath, "-y", $"-mx={boundedLevel}" };
        if (singleEntry is not null)
        {
            // Never pass a bare file name: 7-Zip treats a leading '-' as a
            // command switch. Prefixing with a relative directory keeps the
            // stored entry name while guaranteeing an operand.
            args.Add("." + Path.DirectorySeparatorChar + singleEntry);
        }
        else
        {
            args.Add("*");
            args.Add("-r");
        }
        return await Run7zaAsync(args, workingDirectory, cancellationToken);
    }

    // Shared clamped limits (BUG-4): ProcessAsync, ProcessExtractAsync and
    // VerifyOutputAsync must all enforce exactly the same ceilings.
    private static (int MaxEntries, long MaxExpanded) GetClampedLimits(ArchiveConversionSettings settings) =>
        (Math.Clamp(settings.MaxEntryCount, 1, HardMaxEntryCount),
         Math.Clamp(settings.MaxExpandedBytes, 1, HardMaxExpandedBytes));

    private sealed record ArchiveListing(int Count, long TotalSize, bool SizeKnown,
        string? UnsafePath, string? Error, string CommonRoot)
    {
        // ARCH-01: true only when the .zst shortcut was taken after magic
        // verification; extraction must then yield exactly one file.
        public bool IsSingleStreamZstd { get; init; }
        // ARCH-02/03: content type from the listing header (Type =), plus the
        // first entry (for single-stream routing). Link-field coverage and
        // unknown-size detection happen in the parser and are folded into
        // Error / SizeKnown before this record is returned.
        public string? ArchiveType { get; init; }
        public string? FirstEntryPath { get; init; }
        public bool FirstEntryIsFolder { get; init; }
    }

    private async Task<ArchiveListing> ListEntriesAsync(
        string archivePath, int maxEntries, long maxExpanded, CancellationToken cancellationToken)
    {
        // ARCH-06: always hand 7-Zip an absolute operand so a relative name
        // beginning with '-' can never be parsed as a switch.
        archivePath = Path.GetFullPath(archivePath);
        var definition = ContentFormatCatalog.FindByExtension(Path.GetExtension(archivePath));
        if (definition is null)
            return new ArchiveListing(0, 0, false, null, "The archive format is not recognized.", "");
        // ARCH-01: the single-stream shortcut is earned by CONTENT, not by
        // extension alone. A ZIP payload named .zst (or a .tar.zst composite)
        // must go through the streaming listing parser like every other
        // format; only a verified zstd frame stream that is not a named
        // .tar.zst composite takes the shortcut (and extraction is then
        // post-checked to exactly one file at both call sites).
        if (definition.Id == "zst" &&
            !archivePath.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase) &&
            HasZstdMagic(archivePath))
        {
            // A .zst stream holds exactly one file and stores no entry name to
            // path-check. Its real expanded size comes from the frame header
            // content size when present (BUG-2); when absent the size is
            // unknown here and the capped extraction path enforces the limit.
            var expanded = TryGetZstdExpandedSize(archivePath);
            string? zstError = expanded is { } known && known > maxExpanded
                ? "The expanded archive is larger than the configured safety limit."
                : null;
            return new ArchiveListing(1, expanded ?? 0, expanded.HasValue, null, zstError, "")
            {
                IsSingleStreamZstd = true,
                ArchiveType = "zstd"
            };
        }

        // Stream the full -slt listing line-by-line (BUG-1). CaptureOutput=false
        // means ProcessRunner retains nothing; the parser keeps only constant
        // state (current block, counters, common-root prefix), so memory is
        // bounded regardless of entry count. On the first limit/path breach
        // the parser cancels abortCts, which kills the listing process.
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parser = new SevenZipListingParser(maxEntries, maxExpanded, abortCts);
        var result = await _runner.RunStreamingAsync(new ProcessRequest
        {
            FileName = _tools.SevenZipPath!,
            Arguments = ["l", "-slt", archivePath],
            WorkingDirectory = Path.GetDirectoryName(archivePath)!,
            Timeout = TimeSpan.FromMinutes(15),
            MaxCapturedLines = 10,
            CaptureOutput = false
        }, parser.OnLine, null, abortCts.Token);
        parser.Complete();
        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);
        ArchiveListing ToListing(string? error) => new(
            parser.Count, parser.TotalSize, parser.SizeKnown, parser.UnsafePath, error, parser.CommonRoot)
        {
            ArchiveType = parser.ArchiveType,
            FirstEntryPath = parser.FirstEntryPath,
            FirstEntryIsFolder = parser.FirstEntryIsFolder
        };
        if (parser.UnsafePath is not null)
            return ToListing($"The archive contains an unsafe path: {parser.UnsafePath}");
        if (parser.Error is not null)
            return ToListing(parser.Error);
        if (!result.Succeeded)
            return ToListing("The archive could not be listed.");
        // ARCH-02: multi-entry containers must expose per-entry link fields
        // (Attributes for zip/7z, Mode/Link fields for tar) in the listing;
        // anything else (unknown or other types, e.g. a mislabeled RAR/WIM)
        // is rejected because link entries in it cannot be preflighted.
        // Single-stream types carry no entries at that layer and are routed
        // through quota streaming / composite staging instead.
        if (parser.Count > 0)
        {
            var type = parser.ArchiveType;
            var isMultiEntry = type is "zip" or "tar" or "7z";
            var isSingleStream = type is "gzip" or "bzip2" or "xz" or "zstd" or "lzma";
            if (!isMultiEntry && !isSingleStream)
                return ToListing("The archive listing provides no format or link-field coverage PixelForge can preflight, so the archive was rejected.");
            if (isMultiEntry && parser.EntriesWithoutLinkCoverage > 0)
                return ToListing("The archive listing provides no link-field coverage for some entries, so the archive was rejected before extraction.");
        }

        return ToListing(null);
    }

    /// <summary>
    /// Incremental parser for <c>7z l -slt</c> output. The first block describes
    /// the archive itself (it carries archive-level fields such as
    /// <c>Physical Size =</c> and precedes the <c>----------</c> separator);
    /// every later block is an entry. No entry is ever dropped by name
    /// comparison (BUG-3): each entry path is checked with
    /// <c>IsUnsafeEntryPath</c> as its block completes, including the
    /// first and single-entry cases, and a candidate first block that lacks
    /// archive-level fields is promoted to an entry instead of discarded.
    /// The common-root prefix is tracked incrementally for diagnostics only;
    /// it never exempts any entry from the per-entry path check (a leading
    /// component could only be stripped safely once it is known to be the
    /// prefix of ALL entries, which cannot be decided until the end).
    /// </summary>
    private sealed class SevenZipListingParser
    {
        private readonly int _maxEntries;
        private readonly long _maxExpanded;
        private readonly CancellationTokenSource _abortCts;
        private readonly List<string> _commonRoot = [];
        private bool _hasAnyEntry;

        private bool _entriesEnabled;
        private string? _headerCandidatePath;
        private long? _headerCandidateSize;
        private bool _headerCandidateHasArchiveFields;
        private bool _headerCandidateResolved;

        private string? _currentPath;
        private long? _currentSize;
        private string? _currentAttributes;
        private string? _headerCandidateAttributes;
        private bool _inEntry;
        private bool _currentIsFolder;
        private bool _currentHasLinkCoverage;
        private bool _currentSizeUnknown;
        private bool _headerCandidateIsFolder;
        private bool _headerCandidateHasLinkCoverage;
        private bool _headerCandidateSizeUnknown;
        private bool _hasUnknownSize;
        private bool _hasOrphanSizeField;

        public SevenZipListingParser(int maxEntries, long maxExpanded, CancellationTokenSource abortCts)
        {
            _maxEntries = maxEntries;
            _maxExpanded = maxExpanded;
            _abortCts = abortCts;
        }

        public int Count { get; private set; }
        public long TotalSize { get; private set; }
        public string? UnsafePath { get; private set; }
        public string? Error { get; private set; }
        public string CommonRoot => string.Join("\\", _commonRoot);
        public string? ArchiveType { get; private set; }
        public string? FirstEntryPath { get; private set; }
        public bool FirstEntryIsFolder { get; private set; }
        public int EntriesWithoutLinkCoverage { get; private set; }
        // ARCH-03: sizes are only "known" when every entry carried a parsable
        // Size and no orphan/dangling Size field appeared (header-open-only
        // streams such as .tar.bz2/.tar.xz listings emit a bare "Size ="
        // with no Path). Unknown sizes fail closed in the caller.
        public bool SizeKnown => !_hasUnknownSize && !_hasOrphanSizeField;

        public void OnLine(string line)
        {
            if (Error is not null || UnsafePath is not null) return;
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                // A blank line ends a block. If it ends the archive-header
                // block (archive-level fields seen), later blocks are entries
                // even when no separator line follows.
                if (_headerCandidatePath is not null && !_headerCandidateResolved &&
                    _headerCandidateHasArchiveFields)
                {
                    _headerCandidateResolved = true;
                    _headerCandidateAttributes = null;
                    _entriesEnabled = true;
                }
                FinalizeCurrentEntry();
                return;
            }
            if (trimmed.Length >= 3 && trimmed.All(c => c == '-'))
            {
                // Separator before the entries (repeated before each entry in
                // some 7-Zip versions): the archive header is complete here.
                if (_inEntry) FinalizeCurrentEntry();
                else if (_headerCandidatePath is not null && !_headerCandidateResolved)
                {
                    _headerCandidateResolved = true;
                    _headerCandidateAttributes = null;
                    _entriesEnabled = true;
                }
                _entriesEnabled = true;
                return;
            }
            if (trimmed.StartsWith("Path =", StringComparison.OrdinalIgnoreCase))
            {
                OnPath(trimmed[(trimmed.IndexOf('=') + 1)..].TrimStart());
                return;
            }
            if (trimmed.StartsWith("Type =", StringComparison.OrdinalIgnoreCase))
            {
                if (!_inEntry && _headerCandidatePath is not null && !_headerCandidateResolved)
                    ArchiveType = trimmed[(trimmed.IndexOf('=') + 1)..].Trim();
                return;
            }
            if (trimmed.StartsWith("Folder =", StringComparison.OrdinalIgnoreCase))
            {
                var isFolder = trimmed[(trimmed.IndexOf('=') + 1)..].Trim() == "+";
                if (_inEntry) _currentIsFolder = isFolder;
                else if (_headerCandidatePath is not null && !_headerCandidateResolved)
                    _headerCandidateIsFolder = isFolder;
                return;
            }
            if (trimmed.StartsWith("Attributes =", StringComparison.OrdinalIgnoreCase))
            {
                // ARCH-02: zip entries created on Unix report the mode string
                // (e.g. "lrwxrwxrwx" for a symlink). A leading 'l' marks a
                // link entry; reject it in preflight instead of trusting
                // extraction-time behaviour. (Tar listings carry no
                // Attributes field; those are caught by the poll-time
                // reparse probe during extraction.)
                // ARCH-02 coverage: the mere presence of an Attributes field
                // (any value) means this format exposes link identity for
                // the entry; 'l' specifically marks a link entry.
                if (_inEntry) _currentHasLinkCoverage = true;
                else if (_headerCandidatePath is not null && !_headerCandidateResolved)
                    _headerCandidateHasLinkCoverage = true;
                var attributes = trimmed[(trimmed.IndexOf('=') + 1)..].Trim();
                if (attributes.Length >= 1 && attributes[0] == 'l')
                {
                    if (_inEntry) _currentAttributes = attributes;
                    else if (_headerCandidatePath is not null && !_headerCandidateResolved) _headerCandidateAttributes = attributes;
                }
                return;
            }
            if (trimmed.StartsWith("Mode =", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Symbolic Link =", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Hard Link =", StringComparison.OrdinalIgnoreCase))
            {
                // ARCH-02 (reaudit): tar listings carry link identity here
                // (Mode "lrwxrwxrwx" / "l---------", plus Symbolic Link= /
                // Hard Link= target fields) instead of Attributes. Any of
                // these on an entry marks it a link for preflight rejection
                // — deterministic at default integrity, unlike the poll.
                // ARCH-02 coverage: tar blocks always carry Mode (and empty
                // Symbolic/Hard Link fields for regular files), so presence
                // of any of these fields is link-field coverage.
                if (_inEntry) _currentHasLinkCoverage = true;
                else if (_headerCandidatePath is not null && !_headerCandidateResolved)
                    _headerCandidateHasLinkCoverage = true;
                var separator = trimmed.IndexOf('=');
                var value = separator >= 0 ? trimmed[(separator + 1)..].Trim() : "";
                var isLink = trimmed.StartsWith("Mode =", StringComparison.OrdinalIgnoreCase)
                    ? value.StartsWith('l')
                    : value.Length > 0;
                if (isLink)
                {
                    if (_inEntry) _currentAttributes = "link";
                    else if (_headerCandidatePath is not null && !_headerCandidateResolved) _headerCandidateAttributes = "link";
                }
                return;
            }
            if (trimmed.StartsWith("Size =", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(trimmed[(trimmed.IndexOf('=') + 1)..].Trim(), out var size))
                {
                    if (_inEntry && _currentSize is null) _currentSize = size;
                    else if (!_inEntry && _headerCandidatePath is not null &&
                             !_headerCandidateResolved && _headerCandidateSize is null)
                        _headerCandidateSize = size;
                    else if (!_inEntry)
                        _hasOrphanSizeField = true; // Size with no entry (header-open-only stream)
                }
                else if (_inEntry) _currentSizeUnknown = true;
                else if (_headerCandidatePath is not null && !_headerCandidateResolved)
                    _headerCandidateSizeUnknown = true;
                else _hasOrphanSizeField = true;
                return;
            }
            if (trimmed.StartsWith("Physical Size =", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Headers Size =", StringComparison.OrdinalIgnoreCase))
            {
                if (!_inEntry) _headerCandidateHasArchiveFields = true;
            }
        }

        public void Complete()
        {
            if (_inEntry) FinalizeCurrentEntry();
            else if (_headerCandidatePath is not null && !_headerCandidateResolved &&
                     !_headerCandidateHasArchiveFields)
            {
                // No separator/archive fields ever appeared: the only/last
                // block was a real entry, not an archive header (BUG-3).
                FinalizeEntry(_headerCandidatePath, _headerCandidateSize, _headerCandidateAttributes,
                    _headerCandidateHasLinkCoverage, _headerCandidateIsFolder, _headerCandidateSizeUnknown);
                _headerCandidateResolved = true;
                    _headerCandidateAttributes = null;
            }
        }

        private void OnPath(string value)
        {
            if (_inEntry) FinalizeCurrentEntry();
            else if (_headerCandidatePath is not null && !_headerCandidateResolved)
            {
                // A second Path block starts: classify the first block now.
                if (_headerCandidateHasArchiveFields)
                {
                    _headerCandidateResolved = true;
                    _headerCandidateAttributes = null; // genuine archive header
                }
                else
                {
                    // No archive-level fields: it was a real entry (BUG-3).
                    FinalizeEntry(_headerCandidatePath, _headerCandidateSize, _headerCandidateAttributes,
                        _headerCandidateHasLinkCoverage, _headerCandidateIsFolder, _headerCandidateSizeUnknown);
                    _headerCandidateResolved = true;
                    _headerCandidateAttributes = null;
                    _entriesEnabled = true;
                }
            }
            if (value is "-" or "") return;
            if (!_entriesEnabled && !_headerCandidateResolved && _headerCandidatePath is null && Count == 0 && !_hasAnyEntry)
            {
                _headerCandidatePath = value;
                _headerCandidateSize = null;
                _headerCandidateHasArchiveFields = false;
                _headerCandidateIsFolder = false;
                _headerCandidateHasLinkCoverage = false;
                _headerCandidateSizeUnknown = false;
                return;
            }
            _currentPath = value;
            _currentSize = null;
            _currentAttributes = null;
            _currentIsFolder = false;
            _currentHasLinkCoverage = false;
            _currentSizeUnknown = false;
            _inEntry = true;
            _entriesEnabled = true;
        }

        private void FinalizeCurrentEntry()
        {
            if (!_inEntry) return;
            _inEntry = false;
            var path = _currentPath;
            var size = _currentSize;
            var attributes = _currentAttributes;
            var isFolder = _currentIsFolder;
            var hasLinkCoverage = _currentHasLinkCoverage;
            var sizeUnknown = _currentSizeUnknown || size is null;
            _currentPath = null;
            _currentSize = null;
            _currentAttributes = null;
            _currentIsFolder = false;
            _currentHasLinkCoverage = false;
            _currentSizeUnknown = false;
            if (path is not null) FinalizeEntry(path, size, attributes, hasLinkCoverage, isFolder, sizeUnknown);
        }

        private void FinalizeEntry(string path, long? size, string? attributes,
            bool hasLinkCoverage, bool isFolder, bool sizeUnknown)
        {
            if (Error is not null || UnsafePath is not null) return;
            if (FirstEntryPath is null)
            {
                FirstEntryPath = path;
                FirstEntryIsFolder = isFolder;
            }
            if (!hasLinkCoverage) EntriesWithoutLinkCoverage++;
            if (sizeUnknown || size is null) _hasUnknownSize = true;
            Count++;
            UpdateCommonRoot(path);
            if (attributes is not null)
            {
                UnsafePath = path;
                Abort();
                return;
            }
            var entrySize = Math.Max(0, size ?? 0);
            if (entrySize > _maxExpanded - TotalSize)
            {
                TotalSize = _maxExpanded;
                Error = "The expanded archive is larger than the configured safety limit.";
                Abort();
                return;
            }
            TotalSize += entrySize;
            if (Count > _maxEntries)
            {
                Error = $"The archive contains too many entries ({Count:N0}).";
                Abort();
                return;
            }
            if (IsUnsafeEntryPath(path))
            {
                UnsafePath = path;
                Abort();
            }
        }

        private void UpdateCommonRoot(string path)
        {
            var parts = path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (!_hasAnyEntry)
            {
                _commonRoot.AddRange(parts);
                _hasAnyEntry = true;
                return;
            }
            var common = 0;
            while (common < _commonRoot.Count && common < parts.Length &&
                   string.Equals(_commonRoot[common], parts[common], StringComparison.OrdinalIgnoreCase))
                common++;
            _commonRoot.RemoveRange(common, _commonRoot.Count - common);
        }

        private void Abort()
        {
            try { _abortCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Returns the exact expanded size of a .zst stream from its frame
    /// headers (Frame_Content_Size), summed over all frames, or null when
    /// any frame omits its content size / the stream is malformed or uses a
    /// legacy magic. Null means "unknown": callers must not treat the
    /// compressed size as expanded size, and the capped extraction path
    /// (BUG-2) enforces the limit while writing instead.
    /// </summary>
    // ARCH-01: zstd frame magic (0xFD2FB528) or a skippable-frame magic
    // (0x184D2A50..0x184D2A5F), little-endian on disk.
    private static bool HasZstdMagic(string archivePath)
    {
        try
        {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> magic = stackalloc byte[4];
            if (stream.Read(magic) < 4) return false;
            var value = BitConverter.ToUInt32(magic);
            return value == 0xFD2FB528u || (value >= 0x184D2A50u && value <= 0x184D2A5Fu);
        }
        catch
        {
            return false;
        }
    }

        private static long? TryGetZstdExpandedSize(string archivePath)
    {
        try
        {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> scratch = stackalloc byte[8];
            long total = 0;
            while (stream.Position < stream.Length)
            {
                if (!ReadExact(stream, scratch[..4])) return null;
                var magic = BitConverter.ToUInt32(scratch[..4]);
                if (magic is >= 0x184D2A50 and <= 0x184D2A5F)
                {
                    // Skippable frame: magic + 4-byte frame size + payload.
                    if (!ReadExact(stream, scratch[..4])) return null;
                    var skip = BitConverter.ToUInt32(scratch[..4]);
                    if (!SkipExact(stream, skip)) return null;
                    continue;
                }
                if (magic != 0xFD2FB528) return null; // not a current zstd frame
                if (!ReadExact(stream, scratch[..1])) return null;
                var descriptor = scratch[0];
                var fcsFlag = descriptor >> 6;
                var singleSegment = (descriptor & 0x20) != 0;
                var checksumFlag = (descriptor & 0x04) != 0;
                var dictionaryIdSize = (descriptor & 0x03) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
                if (!singleSegment && !SkipExact(stream, 1)) return null; // window descriptor
                if (!SkipExact(stream, dictionaryIdSize)) return null;
                var fcsFieldSize = fcsFlag switch { 0 => singleSegment ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
                if (fcsFieldSize == 0) return null; // content size not stored
                if (!ReadExact(stream, scratch[..fcsFieldSize])) return null;
                long frameSize = fcsFieldSize switch
                {
                    1 => scratch[0],
                    2 => BitConverter.ToUInt16(scratch[..2]) + 256L,
                    4 => BitConverter.ToUInt32(scratch[..4]),
                    _ => BitConverter.ToInt64(scratch[..8])
                };
                if (frameSize < 0) return null;
                if (frameSize > long.MaxValue - total) return long.MaxValue;
                total += frameSize;
                // Skip blocks to reach the next frame boundary.
                while (true)
                {
                    if (!ReadExact(stream, scratch[..3])) return null;
                    var header = scratch[0] | (scratch[1] << 8) | (scratch[2] << 16);
                    var lastBlock = (header & 1) != 0;
                    var blockType = (header >> 1) & 0x3;
                    var blockSize = header >> 3;
                    if (blockType == 3) return null; // reserved
                    if (!SkipExact(stream, blockType == 1 ? 1 : blockSize)) return null;
                    if (lastBlock) break;
                }
                if (checksumFlag && !SkipExact(stream, 4)) return null;
            }
            return stream.Position == stream.Length ? total : null;
        }
        catch
        {
            return null;
        }

        static bool ReadExact(Stream stream, Span<byte> buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer[read..]);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        static bool SkipExact(Stream stream, long count)
        {
            if (count < 0 || stream.Position > stream.Length - count) return false;
            stream.Seek(count, SeekOrigin.Current);
            return stream.Position <= stream.Length;
        }
    }

    /// <summary>
    /// Extracts with <c>7z x</c> while enforcing a hard written-bytes cap
    /// (BUG-2): the destination is polled during extraction and, as soon as
    /// its on-disk total exceeds <paramref name="maxExpanded"/>, the linked
    /// token kills the 7-Zip process tree and the partial output is deleted.
    /// This caps every format (including .zst frames without a stored
    /// content size, where no exact preflight size exists); a single write
    /// between polls can overshoot the cap, but the partial result is
    /// always removed and never reaches verification/copy-out.
    /// </summary>
    private async Task<(ProcessResult Result, bool LimitExceeded, bool LinkDetected)> RunExtractionCappedAsync(
        string archivePath, string extractDir, string workDir, long maxExpanded, CancellationToken cancellationToken)
    {
        // ARCH-06: absolute operands only (see ListEntriesAsync).
        archivePath = Path.GetFullPath(archivePath);
        extractDir = Path.GetFullPath(extractDir);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var task = Run7zaAsync(["x", archivePath, $"-o{extractDir}", "-y"], workDir, linkedCts.Token);
        var limitExceeded = false;
        var linkDetected = false;
        while (!task.IsCompleted)
        {
            try
            {
                await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(100), linkedCts.Token));
            }
            catch (OperationCanceledException)
            {
                break; // external cancellation: await below surfaces the result
            }
            if (task.IsCompleted || cancellationToken.IsCancellationRequested) break;
            if (Directory.Exists(extractDir))
            {
                // ARCH-02: the same poll that enforces the size cap also
                // watches for reparse points materializing mid-extraction
                // (tar symlink entries carry no listing attributes, so a
                // link followed by entries under it must be stopped while
                // 7z is still writing, not after).
                var (overLimit, foundLink) = ProbeExtractionTree(extractDir, maxExpanded);
                if (overLimit || foundLink)
                {
                    limitExceeded = overLimit;
                    linkDetected = foundLink;
                    linkedCts.Cancel();
                    break;
                }
            }
        }

        ProcessResult result;
        try
        {
            result = await task;
        }
        catch (OperationCanceledException) when (!limitExceeded && cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            result = new ProcessResult { ExitCode = -1, Duration = TimeSpan.Zero, WasCancelled = true };
        }

        if (limitExceeded || linkDetected)
        {
            try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true); } catch { }
            try { Directory.CreateDirectory(extractDir); } catch { }
        }
        return (result, limitExceeded, linkDetected);
    }

    // ARCH-02: single poll-time walk computing the capped on-disk total
    // and detecting reparse points WITHOUT descending into them. Entries
    // that change under the walk are skipped (later polls re-check); only
    // a definite reparse attribute aborts the extraction.
    private static (bool LimitExceeded, bool LinkDetected) ProbeExtractionTree(string extractDir, long cap)
    {
        long total = 0;
        var inspected = 0;
        var pending = new Stack<string>();
        pending.Push(extractDir);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            System.IO.FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(current).GetFileSystemInfos(); }
            catch { continue; }
            foreach (var entry in entries)
            {
                // REAUDIT-04: past the inspection budget, fail closed as
                // over-limit instead of silently disabling both caps.
                if (++inspected > 400_000) return (true, false);
                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        return (false, true);
                    if (entry is DirectoryInfo)
                    {
                        pending.Push(entry.FullName);
                    }
                    else
                    {
                        var length = ((FileInfo)entry).Length;
                        if (length > cap - total) return (true, false);
                        total += length;
                    }
                }
                catch { /* entry changed under us; a later poll re-checks */ }
            }
        }
        return (false, false);
    }

    private const int HardMaxEntryCount = 100_000;
    private const long HardMaxExpandedBytes = 20L * 1024 * 1024 * 1024;

    // ARCH-04: Windows reserved device names (stem before the first dot,
    // case-insensitive). Writing "CON.txt"/"COM1" would target the device
    // instead of a file in the extraction tree.
    private static readonly HashSet<string> ReservedDeviceStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static bool IsUnsafeEntryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (path.IndexOf('\0') >= 0) return true;
        if (path.Any(char.IsControl)) return true;

        var normalized = path.Replace('/', '\\');
        // Absolute, UNC, device and drive-qualified names are never valid
        // relative archive entries. Reject alternate data stream colons too.
        if (normalized.StartsWith('\\')) return true;
        if (normalized.IndexOf(':') >= 0) return true;
        var sawComponent = false;
        foreach (var part in normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            // ARCH-04: normalize "." components ("./file", "a/./b" from GNU
            // tar) instead of rejecting them; ".." stays rejected below.
            if (part == ".") continue;
            sawComponent = true;
            // Windows strips trailing dots/spaces, so ".. " can normalize
            // to ".."; reject any such component outright.
            var trimmed = part.TrimEnd(' ', '.');
            if (trimmed.Length == 0) return true;
            if (part.EndsWith('.') || part.EndsWith(' ')) return true;
            var stem = trimmed.Split('.')[0];
            if (ReservedDeviceStems.Contains(stem)) return true;
        }

        return !sawComponent;
    }

    private async Task<ProcessResult> Run7zaAsync(IReadOnlyList<string> args, string workingDirectory,
        CancellationToken cancellationToken) =>
        await _runner.RunAsync(new ProcessRequest
        {
            FileName = _tools.SevenZipPath!,
            Arguments = args,
            WorkingDirectory = workingDirectory,
            Timeout = TimeSpan.FromMinutes(15),
            MaxCapturedLines = 400
        }, cancellationToken);

    private async Task<ProcessResult> RunZstdAsync(IReadOnlyList<string> args, CancellationToken cancellationToken) =>
        await _runner.RunAsync(new ProcessRequest
        {
            FileName = _tools.ZstdPath!,
            Arguments = args,
            WorkingDirectory = _paths.TempDirectory,
            Timeout = TimeSpan.FromMinutes(15),
            MaxCapturedLines = 200
        }, cancellationToken);

    private static bool LooksLikeFormat(string path, string id)
    {
        Span<byte> header = stackalloc byte[512];
        using var stream = File.OpenRead(path);
        var read = stream.Read(header);
        if (read <= 0) return false;
        var data = header[..read];
        return id switch
        {
            "zip" => data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B &&
                     (data[2] == 0x03 || data[2] == 0x05 || data[2] == 0x07),
            "7z" => data.Length >= 6 && data[..6].SequenceEqual(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }),
            "gz" => data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B,
            "bz2" => data.Length >= 3 && data[0] == (byte)'B' && data[1] == (byte)'Z' && data[2] == (byte)'h',
            "xz" => data.Length >= 6 && data[..6].SequenceEqual(new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 }),
            "zst" => data.Length >= 4 && data[0] == 0x28 && data[1] == 0xB5 && data[2] == 0x2F && data[3] == 0xFD,
            "tar" => data.Length >= 262 && Encoding.ASCII.GetString(data.Slice(257, 5).ToArray()) == "ustar",
            _ => false
        };
    }

    private static string? Tail(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
    }
}

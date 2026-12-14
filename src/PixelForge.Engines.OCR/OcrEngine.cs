using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using ImageMagick;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using PixelForge.Engines.Documents;

[assembly: InternalsVisibleTo("PixelForge.Tests.Integration")]

namespace PixelForge.Engines.OCR;

public sealed class OcrEngine : IProcessingEngine, IOcrReviewService, IDisposable
{
    private readonly IOcrModelManager _models;
    private readonly DocumentEngine _documents;
    private readonly IAppPaths _paths;
    private readonly ILlamaCppOcrService _llama;
    private readonly ILlamaCppRuntimeManager _llamaRuntime;
    private readonly ILogger<OcrEngine> _logger;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private RunnerHolder? _currentRunner;
    // Bounded retired cache: keep at most the most recently retired runner
    // warm (for A -> B -> A switches). Each runner owns two ONNX sessions
    // (~140 MB for Medium), so older retired holders are dropped from
    // tracking and dispose their sessions when in-flight work drains.
    private const int MaxRetiredRunners = 1;
    private readonly List<RunnerHolder> _retiredRunners = [];
    // OCR-05: 0 = running, 1 = disposed. Accessed via Volatile/Interlocked
    // because Dispose() can race in-flight recognitions on other threads.
    private int _disposed;

    private bool IsEngineDisposed => Volatile.Read(ref _disposed) != 0;

    public OcrEngine(IOcrModelManager models, DocumentEngine documents,
        IAppPaths paths, ILlamaCppOcrService llama, ILlamaCppRuntimeManager llamaRuntime,
        ILogger<OcrEngine> logger)
    {
        _models = models;
        _documents = documents;
        _paths = paths;
        _llama = llama;
        _llamaRuntime = llamaRuntime;
        _logger = logger;
    }

    public string Id => EngineIds.Ocr;
    public string DisplayName => "OCR engine";
    public IReadOnlyList<MediaCategory> Categories => [MediaCategory.Image];

    public async Task<EngineCapability> ProbeAsync(CancellationToken cancellationToken = default)
    {
        await _llamaRuntime.InitializeAsync(cancellationToken);
        var formats = new List<MediaFormat>
        {
            ContentFormatCatalog.Docx.ToMediaFormat(Id, false, true),
            ContentFormatCatalog.Pdf.ToMediaFormat(Id, false, true)
        };
        return new EngineCapability
        {
            EngineId = Id,
            DisplayName = DisplayName,
            Version = "PP-OCRv6 · optional llama.cpp OCR",
            IsAvailable = true,
            Formats = formats,
            ExecutionProviders =
            [
                new ExecutionProviderInfo
                {
                    Kind = ExecutionProviderKind.Cpu,
                    DisplayName = "CPU",
                    IsAvailable = true,
                    Details = "PP-OCRv6 and llama.cpp advanced OCR run locally on the CPU."
                },
                new ExecutionProviderInfo
                {
                    Kind = ExecutionProviderKind.DirectML,
                    DisplayName = "DirectML",
                    IsAvailable = true,
                    Details = "DirectML is used when the selected PP-OCRv6 model supports it; CPU fallback is automatic."
                },
                new ExecutionProviderInfo
                {
                    Kind = ExecutionProviderKind.Vulkan,
                    DisplayName = "Vulkan (llama.cpp)",
                    IsAvailable = _llama.IsRuntimeAvailable,
                    Details = _llama.IsRuntimeAvailable
                        ? "Advanced OCR models run through the local llama.cpp Vulkan build; CPU fallback is available."
                        : "Install an advanced OCR model to prepare the llama.cpp runtime."
                }
            ]
        };
    }

    public Task<MediaInfo?> TryInspectAsync(string path, MediaCategory? categoryHint = null,
        CancellationToken cancellationToken = default) => Task.FromResult<MediaInfo?>(null);

    public Task<string?> CreateThumbnailAsync(string inputPath, string outputPath, int maxSize,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    public async Task<ValidationResult> ValidateAsync(ProcessingRequest request,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<ValidationIssue>();
        if (request.Settings is not OcrSettings settings)
        {
            issues.Add(ValidationIssue.Error("ocr.settings", "The OCR settings are invalid."));
            return new ValidationResult { Issues = issues };
        }

        var pages = settings.PagePaths.Count > 0 ? settings.PagePaths : [request.InputPath];
        if (pages.Count == 0)
            issues.Add(ValidationIssue.Error("ocr.pages", "Add at least one image page."));
        for (var i = 0; i < pages.Count; i++)
        {
            var path = pages[i];
            if (!File.Exists(path))
            {
                issues.Add(ValidationIssue.Error($"ocr.page.{i}", $"Page {i + 1} does not exist: {path}"));
                continue;
            }

            try
            {
                // Header-only check (ping): avoid fully decoding large page
                // images just to validate them, and reject oversize pages
                // before OCR allocates for them (limits mirror PpOcrV6Runner).
                var info = new MagickImageInfo(path);
                var width = info.Width;
                var height = info.Height;
                if (width < 8 || height < 8)
                    issues.Add(ValidationIssue.Error($"ocr.page.{i}",
                        $"Page {i + 1} is too small to recognize: {Path.GetFileName(path)}"));
                else if (width > PpOcrV6Runner.MaxImageDimension || height > PpOcrV6Runner.MaxImageDimension ||
                         (long)width * height > PpOcrV6Runner.MaxImagePixels)
                    issues.Add(ValidationIssue.Error($"ocr.page.{i}",
                        $"Page {i + 1} is too large for OCR ({width}x{height}): {Path.GetFileName(path)}"));
            }
            catch (Exception ex)
            {
                issues.Add(ValidationIssue.Error($"ocr.page.{i}",
                    $"Page {i + 1} is not a readable image: {Path.GetFileName(path)} ({ex.Message})"));
            }
        }

        if (string.IsNullOrWhiteSpace(settings.DocumentName))
            issues.Add(ValidationIssue.Error("ocr.name", "Enter a document name."));

        var descriptor = OcrModelCatalog.Find(settings.OcrModelId);
        if (descriptor is null)
            issues.Add(ValidationIssue.Error("ocr.model.unknown", "The selected OCR model is not in the catalogue."));
        else
        {
            var model = await _models.ResolveAsync(settings.OcrModelId, cancellationToken);
            if (model is null)
                issues.Add(ValidationIssue.Error("ocr.model.missing",
                    $"Install {descriptor.Name} before starting OCR."));
            else if (descriptor.Backend == OcrBackendKind.LlamaCpp && !_llama.IsRuntimeAvailable)
                issues.Add(ValidationIssue.Error("ocr.runtime.missing",
                    "The llama.cpp runtime is not installed. Install it from AI Models before using this OCR model."));
        }

        if (settings.GeneratePdf)
        {
            var docCapability = await _documents.ProbeAsync(cancellationToken);
            var pdf = docCapability.Formats.FirstOrDefault(f => f.Id == "pdf" && f.CanWrite);
            if (pdf is null)
                issues.Add(ValidationIssue.Warning("ocr.pdf.unavailable",
                    "PDF generation is unavailable because the bundled Typst PDF engine could not be found. The DOCX will still be generated."));
        }

        return new ValidationResult { Issues = issues };
    }

    public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (request.Settings is not OcrSettings settings)
            return ProcessingResult.Fail("The OCR settings are invalid.");

        var pages = settings.PagePaths.Count > 0 ? settings.PagePaths : [request.InputPath];
        if (!string.IsNullOrWhiteSpace(settings.ReviewedMarkdownPath))
        {
            if (!File.Exists(settings.ReviewedMarkdownPath))
                return ProcessingResult.Fail("The reviewed OCR text is missing.",
                    "The reviewed text file was removed. Run the OCR review again or disable review before export.", stopwatch.Elapsed);
            return await ProcessReviewedAsync(request, settings, progress, cancellationToken);
        }
        var installed = await _models.ResolveAsync(settings.OcrModelId, cancellationToken);
        if (installed is null)
            return ProcessingResult.Fail("The selected OCR model is not installed or failed validation.");
        if (installed.Descriptor.Backend == OcrBackendKind.LlamaCpp)
            return await ProcessLlamaCppAsync(request, settings, installed, pages, progress, cancellationToken);

        var warnings = new List<string>();
        var workDir = Path.Combine(_paths.TempDirectory, "ocr", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var markdownPath = Path.Combine(workDir, "document.md");
        string? pdfTemp = null;
        RunnerHolder? runnerHolder = null;
        try
        {
            progress.Report(ProcessingProgress.Percent(0.04, "Loading OCR model…"));
            var loadWatch = Stopwatch.StartNew();
            runnerHolder = await GetRunnerHolderAsync(installed, settings.ExecutionProvider, cancellationToken);
            var runner = runnerHolder.Runner;
            loadWatch.Stop();
            _logger.LogInformation("OCR {Model} loaded on {Provider} in {Elapsed:0.0} ms",
                installed.Descriptor.Id, runner.ProviderDescription, loadWatch.Elapsed.TotalMilliseconds);
            if (runner.ActualProvider == ExecutionProviderKind.Cpu &&
                settings.ExecutionProvider == ExecutionProviderKind.DirectML)
                warnings.Add("DirectML could not initialize PP-OCRv6; the OCR model ran on the CPU instead.");
            else if (runner.ActualProvider == ExecutionProviderKind.Cpu &&
                     settings.ExecutionProvider == ExecutionProviderKind.Vulkan)
                warnings.Add("Vulkan is used by advanced OCR; PP-OCRv6 ran on the CPU instead.");
            else if (runner.IsMixedProvider)
                warnings.Add("The OCR detector and recognizer did not run on the same provider: " +
                             $"detector {runner.DetectorProvider}, recognizer {runner.RecognizerProvider}.");

            var pageResults = new List<OcrPageLines>();
            var failedPages = new List<int>();
            for (var i = 0; i < pages.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pagePath = pages[i];
                progress.Report(ProcessingProgress.Percent(
                    0.1 + 0.65 * i / Math.Max(1, pages.Count),
                    $"Recognizing page {i + 1} of {pages.Count}…"));
                try
                {
                    var pageWatch = Stopwatch.StartNew();
                    var page = await Task.Run(
                        () => runner.Recognize(pagePath, settings.Preprocess, cancellationToken),
                        cancellationToken);
                    pageWatch.Stop();
                    _logger.LogInformation("OCR page {Page}/{Total} took {Elapsed:0.0} ms and produced {Lines} lines",
                        i + 1, pages.Count, pageWatch.Elapsed.TotalMilliseconds, page.Lines.Count);
                    if (page.Lines.Count == 0) warnings.Add($"Page {i + 1} contained no readable text.");
                    pageResults.Add(new OcrPageLines(i + 1, page.Width, page.Height, page.Lines));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "OCR page {Page} of {Total} failed recognition", i + 1, pages.Count);
                    failedPages.Add(i + 1);
                    warnings.Add($"Page {i + 1} could not be read and was skipped: {ex.Message}");
                    pageResults.Add(new OcrPageLines(i + 1, 0, 0, []));
                }
            }

            if (pageResults.All(p => p.Lines.Count == 0))
                return ProcessingResult.Fail("No readable text was detected on any page.",
                    failedPages.Count > 0
                        ? $"Pages {string.Join(", ", failedPages)} failed to recognize. " +
                          "Try a clearer scan, a larger image, or a different OCR model tier."
                        : "Try a clearer scan, a larger image, or a different OCR model tier.");

            // BUG-7: failed pages are exported as a (visible) blank page so
            // page order/breaks are preserved, but the result is never a
            // silent success: the partial failure is reported in Warnings
            // (persisted on the job item) and in the verification
            // summary/details below, while completed pages still export.
            if (failedPages.Count > 0)
                warnings.Add($"PARTIAL RESULT: {failedPages.Count} of {pages.Count} page" +
                             $"{(pages.Count == 1 ? "" : "s")} failed recognition and " +
                             $"{(failedPages.Count == 1 ? "is" : "are")} missing from the document " +
                             $"(page{(failedPages.Count == 1 ? "" : "s")} {string.Join(", ", failedPages)}). " +
                             "Re-run those pages or review the source images.");

            var lowConfidence = pageResults.SelectMany(p => p.Lines)
                .Count(l => l.Confidence > 0 && l.Confidence < 0.55f);
            if (lowConfidence > 0)
                warnings.Add($"{lowConfidence} low-confidence text region{(lowConfidence == 1 ? "" : "s")} " +
                             "were retained in the document. Review the source page where accuracy matters.");

            progress.Report(ProcessingProgress.Percent(0.78, "Reconstructing document…"));
            var markdown = OcrMarkdownBuilder.Build(pageResults);
            await File.WriteAllTextAsync(markdownPath, markdown, new UTF8Encoding(false), cancellationToken);

            progress.Report(ProcessingProgress.Percent(0.84, "Generating DOCX…"));
            var docxRequest = BuildDocumentRequest(request, markdownPath, request.TempOutputPath, "docx", settings);
            var docxResult = await _documents.ProcessAsync(docxRequest, progress, cancellationToken);
            if (!docxResult.Success)
                return ProcessingResult.Fail(docxResult.Error ?? "The DOCX could not be generated.", docxResult.ErrorDetails,
                    stopwatch.Elapsed);

            var docxVerification = await _documents.VerifyOutputAsync(docxRequest, request.TempOutputPath, cancellationToken);
            if (!docxVerification.IsValid)
                return ProcessingResult.Fail("The generated DOCX failed verification.", docxVerification.Details,
                    stopwatch.Elapsed);

            var (structuralError, structuralWarning) = VerifyDocxStructure(request.TempOutputPath, pageResults);
            if (structuralError is not null)
            {
                _logger.LogError("OCR DOCX structural verification failed: {Error}", structuralError);
                TryDelete(request.TempOutputPath);
                return ProcessingResult.Fail("The generated DOCX failed structural verification.", structuralError, stopwatch.Elapsed);
            }
            if (structuralWarning is not null) warnings.Add(structuralWarning);
            warnings.AddRange(docxResult.Warnings);

            var additional = new List<string>();
            if (settings.GeneratePdf)
            {
                progress.Report(ProcessingProgress.Percent(0.92, "Generating PDF…"));
                pdfTemp = Path.ChangeExtension(request.TempOutputPath, ".pdf");
                var docxInfo = docxVerification.ActualInfo;
                var pdfRequest = BuildDocumentRequest(request, request.TempOutputPath, pdfTemp, "pdf", settings, docxInfo);
                var pdfResult = await _documents.ProcessAsync(pdfRequest, progress, cancellationToken);
                if (pdfResult.Success)
                {
                    var pdfVerification = await _documents.VerifyOutputAsync(pdfRequest, pdfTemp, cancellationToken);
                    if (pdfVerification.IsValid)
                    {
                        additional.Add(pdfTemp);
                        warnings.Add("PDF also generated beside the DOCX.");
                    }
                    else
                    {
                        warnings.Add("The PDF failed verification and was removed. The DOCX is still available.");
                        TryDelete(pdfTemp);
                        pdfTemp = null;
                    }
                }
                else
                {
                    warnings.Add("The PDF could not be generated. The DOCX is still available. " +
                                 (pdfResult.Error ?? ""));
                    TryDelete(pdfTemp);
                    pdfTemp = null;
                }
            }

            var outputInfo = docxVerification.ActualInfo ?? new MediaInfo
            {
                FilePath = request.TempOutputPath,
                FileName = Path.GetFileName(request.TempOutputPath),
                Extension = ".docx",
                FileSizeBytes = new FileInfo(request.TempOutputPath).Length,
                Category = MediaCategory.Document,
                FormatId = "docx",
                FormatName = "Microsoft Word document",
                EngineId = EngineIds.Documents
            };
            var summary = $"OCR · {runner.ProviderDescription} · {pageResults.Count} page{(pageResults.Count == 1 ? "" : "s")} · " +
                          $"{pageResults.Sum(p => p.Lines.Count)} text lines" +
                          (failedPages.Count > 0
                              ? $" · PARTIAL: page(s) {string.Join(", ", failedPages)} missing"
                              : "");
            var verification = VerificationResult.Ok(outputInfo, summary) with
            {
                Details = failedPages.Count > 0
                    ? $"Failed pages: {string.Join(", ", failedPages)} of {pages.Count}. " +
                      "The exported document contains only the successfully recognized pages."
                    : null
            };
            stopwatch.Stop();
            return ProcessingResult.Ok(request.TempOutputPath, outputInfo,
                new FileInfo(request.TempOutputPath).Length, stopwatch.Elapsed, verification, warnings)
                with
                {
                    AdditionalOutputPaths = additional,
                    RequestedProvider = settings.ExecutionProvider.ToString(),
                    ActualProvider = runner.ProviderDescription,
                    FallbackReason = settings.ExecutionProvider == ExecutionProviderKind.DirectML &&
                                     runner.ActualProvider == ExecutionProviderKind.Cpu
                        ? "DirectML could not initialize the OCR sessions; PP-OCRv6 ran on the CPU."
                        : null,
                    ModelId = settings.OcrModelId,
                    RuntimeVersion = "ONNX Runtime"
                };
        }
        catch (OperationCanceledException)
        {
            TryDelete(pdfTemp);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR processing failed");
            TryDelete(pdfTemp);
            return ProcessingResult.Fail("OCR processing failed.", ex.ToString(), stopwatch.Elapsed);
        }
        finally
        {
            runnerHolder?.Release();
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    public async Task<OcrReviewResult> RecognizeAsync(OcrSettings settings,
        IProgress<ProcessingProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var pages = settings.PagePaths.Count > 0 ? settings.PagePaths : [];
        if (pages.Count == 0)
            return new OcrReviewResult { Error = "Add at least one page before reviewing OCR text." };

        var installed = await _models.ResolveAsync(settings.OcrModelId, cancellationToken);
        if (installed is null)
            return new OcrReviewResult { Error = "The selected OCR model is not installed or failed validation." };

        RunnerHolder? runnerHolder = null;
        try
        {
            if (installed.Descriptor.Backend == OcrBackendKind.LlamaCpp)
            {
                var useGpu = settings.ExecutionProvider != ExecutionProviderKind.Cpu;
                var result = await _llama.RecognizeAsync(installed, pages,
                    installed.Descriptor.Prompt ?? "Extract all text in reading order. Preserve tables as Markdown.",
                    useGpu, progress ?? new Progress<ProcessingProgress>(), cancellationToken);
                if (!result.Success)
                    return new OcrReviewResult
                    {
                        Error = result.Error ?? "Advanced OCR inference failed.",
                        ErrorDetails = result.Details
                    };
                return new OcrReviewResult
                {
                    Success = true,
                    Markdown = result.Markdown,
                    Provider = result.Provider,
                    ModelId = settings.OcrModelId,
                    RuntimeVersion = "llama.cpp " + LlamaCppRuntimeCatalog.Vulkan.Version,
                    Warnings = string.IsNullOrWhiteSpace(result.Warning) ? [] : [result.Warning]
                };
            }

            var warnings = new List<string>();
            runnerHolder = await GetRunnerHolderAsync(installed, settings.ExecutionProvider, cancellationToken);
            var runner = runnerHolder.Runner;
            if (runner.ActualProvider == ExecutionProviderKind.Cpu &&
                settings.ExecutionProvider == ExecutionProviderKind.DirectML)
                warnings.Add("DirectML could not initialize PP-OCRv6; the preview ran on the CPU instead.");
            else if (runner.IsMixedProvider)
                warnings.Add("The OCR detector and recognizer did not run on the same provider: " +
                             $"detector {runner.DetectorProvider}, recognizer {runner.RecognizerProvider}.");

            var pageResults = new List<OcrPageLines>();
            var failedPages = new List<int>();
            for (var i = 0; i < pages.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(ProcessingProgress.Percent(
                    0.05 + 0.9 * i / Math.Max(1, pages.Count),
                    $"Recognizing page {i + 1} of {pages.Count}…"));
                try
                {
                    var page = await Task.Run(
                        () => runner.Recognize(pages[i], settings.Preprocess, cancellationToken),
                        cancellationToken);
                    pageResults.Add(new OcrPageLines(i + 1, page.Width, page.Height, page.Lines));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Mirror ProcessAsync: one bad page must not lose the rest
                    // of the review, and must never be silent (BUG-7).
                    _logger.LogWarning(ex, "OCR review page {Page} of {Total} failed recognition", i + 1, pages.Count);
                    failedPages.Add(i + 1);
                    warnings.Add($"Page {i + 1} could not be recognized and was skipped: {ex.Message}");
                    pageResults.Add(new OcrPageLines(i + 1, 0, 0, []));
                }
            }

            if (pageResults.All(p => p.Lines.Count == 0))
                return new OcrReviewResult
                {
                    Error = "No readable text was detected on any page.",
                    ErrorDetails = failedPages.Count > 0
                        ? $"Pages {string.Join(", ", failedPages)} failed to recognize."
                        : null
                };

            if (failedPages.Count > 0)
                warnings.Add($"PARTIAL RESULT: page{(failedPages.Count == 1 ? "" : "s")} " +
                             $"{string.Join(", ", failedPages)} failed recognition and " +
                             $"{(failedPages.Count == 1 ? "is" : "are")} missing from the review text.");

            var lowConfidence = pageResults.SelectMany(p => p.Lines)
                .Count(l => l.Confidence > 0 && l.Confidence < 0.55f);
            if (lowConfidence > 0)
                warnings.Add($"{lowConfidence} low-confidence text region{(lowConfidence == 1 ? "" : "s")} " +
                             "were retained. Correct them in the review before export.");

            return new OcrReviewResult
            {
                Success = true,
                Markdown = OcrMarkdownBuilder.Build(pageResults),
                Provider = runner.ProviderDescription,
                ModelId = settings.OcrModelId,
                RuntimeVersion = "ONNX Runtime",
                Warnings = warnings
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR review failed");
            return new OcrReviewResult
            {
                Error = "OCR review failed.",
                ErrorDetails = ex.ToString()
            };
        }
        finally
        {
            runnerHolder?.Release();
        }
    }

    private async Task<ProcessingResult> ProcessReviewedAsync(ProcessingRequest request, OcrSettings settings,
        IProgress<ProcessingProgress> progress, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var reviewedPath = settings.ReviewedMarkdownPath!;
        var workDir = Path.Combine(_paths.TempDirectory, "ocr-reviewed", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var sanitizedPath = Path.Combine(workDir, "reviewed.md");
        string? pdfTemp = null;
        try
        {
            var warnings = new List<string>
            {
                "The reviewed OCR text was used instead of running recognition again."
            };
            if (!string.IsNullOrWhiteSpace(settings.ReviewedProvider))
                warnings.Add($"Reviewed text was produced by {settings.ReviewedProvider}.");

            // Reviewed Markdown gets the same raw-block scrubbing as the
            // llama.cpp path (LlamaCppOcrService.RemoveRawBlocks) so a
            // reviewed file cannot inject raw OpenXML/HTML into the
            // generated document through Pandoc.
            var reviewedText = await File.ReadAllTextAsync(reviewedPath, cancellationToken);
            var sanitized = RemoveRawBlocks(reviewedText, out var removedBlocks, out var unclosedFence);
            if (removedBlocks > 0)
                warnings.Add($"Removed {removedBlocks} raw-format block{(removedBlocks == 1 ? "" : "s")} " +
                             "from the reviewed text before export.");
            if (unclosedFence)
                warnings.Add("The reviewed text contained an unclosed raw-format fence; text after it was removed before export.");
            await File.WriteAllTextAsync(sanitizedPath, sanitized, new UTF8Encoding(false), cancellationToken);

            progress.Report(ProcessingProgress.Percent(0.6, "Using reviewed text…"));
            var docxRequest = BuildDocumentRequest(request, sanitizedPath, request.TempOutputPath, "docx", settings);
            var docxResult = await _documents.ProcessAsync(docxRequest, progress, cancellationToken);
            if (!docxResult.Success)
                return ProcessingResult.Fail(docxResult.Error ?? "The DOCX could not be generated.", docxResult.ErrorDetails,
                    stopwatch.Elapsed);

            var docxVerification = await _documents.VerifyOutputAsync(docxRequest, request.TempOutputPath, cancellationToken);
            if (!docxVerification.IsValid)
                return ProcessingResult.Fail("The generated DOCX failed verification.", docxVerification.Details,
                    stopwatch.Elapsed);

            var (structuralError, structuralWarning) = VerifyDocxStructure(request.TempOutputPath, settings.PagePaths.Count);
            if (structuralError is not null)
            {
                _logger.LogError("OCR DOCX structural verification failed: {Error}", structuralError);
                TryDelete(request.TempOutputPath);
                return ProcessingResult.Fail("The generated DOCX failed structural verification.", structuralError, stopwatch.Elapsed);
            }
            if (structuralWarning is not null) warnings.Add(structuralWarning);
            warnings.AddRange(docxResult.Warnings);

            var additional = new List<string>();
            if (settings.GeneratePdf)
            {
                progress.Report(ProcessingProgress.Percent(0.92, "Generating PDF…"));
                pdfTemp = Path.ChangeExtension(request.TempOutputPath, ".pdf");
                var pdfRequest = BuildDocumentRequest(request, request.TempOutputPath, pdfTemp, "pdf", settings,
                    docxVerification.ActualInfo);
                var pdfResult = await _documents.ProcessAsync(pdfRequest, progress, cancellationToken);
                if (pdfResult.Success)
                {
                    var pdfVerification = await _documents.VerifyOutputAsync(pdfRequest, pdfTemp, cancellationToken);
                    if (pdfVerification.IsValid)
                    {
                        additional.Add(pdfTemp);
                        warnings.Add("PDF also generated beside the DOCX.");
                    }
                    else
                    {
                        warnings.Add("The PDF failed verification and was removed. The DOCX is still available.");
                        TryDelete(pdfTemp);
                        pdfTemp = null;
                    }
                }
                else
                {
                    warnings.Add("The PDF could not be generated. The DOCX is still available. " +
                                 (pdfResult.Error ?? ""));
                    TryDelete(pdfTemp);
                    pdfTemp = null;
                }
            }

            var outputInfo = docxVerification.ActualInfo ?? new MediaInfo
            {
                FilePath = request.TempOutputPath,
                FileName = Path.GetFileName(request.TempOutputPath),
                Extension = ".docx",
                FileSizeBytes = new FileInfo(request.TempOutputPath).Length,
                Category = MediaCategory.Document,
                FormatId = "docx",
                FormatName = "Microsoft Word document",
                EngineId = EngineIds.Documents
            };
            var summary = $"OCR · reviewed text · {settings.PagePaths.Count} page" +
                          $"{(settings.PagePaths.Count == 1 ? "" : "s")}";
            stopwatch.Stop();
            return ProcessingResult.Ok(request.TempOutputPath, outputInfo,
                    new FileInfo(request.TempOutputPath).Length, stopwatch.Elapsed,
                    VerificationResult.Ok(outputInfo, summary), warnings)
                with
                {
                    AdditionalOutputPaths = additional,
                    RequestedProvider = settings.ExecutionProvider.ToString(),
                    ActualProvider = settings.ReviewedProvider ?? "Reviewed text",
                    ModelId = settings.OcrModelId,
                    RuntimeVersion = settings.ReviewedRuntimeVersion ?? "Reviewed text"
                };
        }
        catch (OperationCanceledException)
        {
            TryDelete(pdfTemp);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reviewed OCR document generation failed");
            TryDelete(pdfTemp);
            return ProcessingResult.Fail("Reviewed OCR document generation failed.", ex.ToString(), stopwatch.Elapsed);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private async Task<ProcessingResult> ProcessLlamaCppAsync(ProcessingRequest request, OcrSettings settings,
        InstalledOcrModel installed, IReadOnlyList<string> pages, IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var workDir = Path.Combine(_paths.TempDirectory, "ocr", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var markdownPath = Path.Combine(workDir, "document.md");
        string? pdfTemp = null;
        try
        {
            progress.Report(ProcessingProgress.Percent(0.04, $"Starting {installed.Descriptor.Name}…"));
            var useGpu = settings.ExecutionProvider != ExecutionProviderKind.Cpu;
            var result = await _llama.RecognizeAsync(installed, pages,
                installed.Descriptor.Prompt ?? "Extract all text in reading order. Preserve tables as Markdown.",
                useGpu, progress, cancellationToken);
            if (!result.Success)
                return ProcessingResult.Fail(result.Error ?? "Advanced OCR inference failed.", result.Details,
                    stopwatch.Elapsed);

            var warnings = new List<string>();
            if (!string.IsNullOrWhiteSpace(result.Warning)) warnings.Add(result.Warning);
            warnings.Add($"Advanced OCR executed through {result.Provider} in {result.Duration.TotalSeconds:0.0} s.");

            progress.Report(ProcessingProgress.Percent(0.78, "Reconstructing document…"));
            await File.WriteAllTextAsync(markdownPath, result.Markdown, new UTF8Encoding(false), cancellationToken);

            progress.Report(ProcessingProgress.Percent(0.84, "Generating DOCX…"));
            var docxRequest = BuildDocumentRequest(request, markdownPath, request.TempOutputPath, "docx", settings);
            var docxResult = await _documents.ProcessAsync(docxRequest, progress, cancellationToken);
            if (!docxResult.Success)
                return ProcessingResult.Fail(docxResult.Error ?? "The DOCX could not be generated.", docxResult.ErrorDetails,
                    stopwatch.Elapsed);

            var docxVerification = await _documents.VerifyOutputAsync(docxRequest, request.TempOutputPath, cancellationToken);
            if (!docxVerification.IsValid)
                return ProcessingResult.Fail("The generated DOCX failed verification.", docxVerification.Details,
                    stopwatch.Elapsed);

            var (structuralError, structuralWarning) = VerifyDocxStructure(request.TempOutputPath, pages.Count);
            if (structuralError is not null)
            {
                _logger.LogError("OCR DOCX structural verification failed: {Error}", structuralError);
                TryDelete(request.TempOutputPath);
                return ProcessingResult.Fail("The generated DOCX failed structural verification.", structuralError, stopwatch.Elapsed);
            }
            if (structuralWarning is not null) warnings.Add(structuralWarning);
            warnings.AddRange(docxResult.Warnings);

            var additional = new List<string>();
            if (settings.GeneratePdf)
            {
                progress.Report(ProcessingProgress.Percent(0.92, "Generating PDF…"));
                pdfTemp = Path.ChangeExtension(request.TempOutputPath, ".pdf");
                var docxInfo = docxVerification.ActualInfo;
                var pdfRequest = BuildDocumentRequest(request, request.TempOutputPath, pdfTemp, "pdf", settings, docxInfo);
                var pdfResult = await _documents.ProcessAsync(pdfRequest, progress, cancellationToken);
                if (pdfResult.Success)
                {
                    var pdfVerification = await _documents.VerifyOutputAsync(pdfRequest, pdfTemp, cancellationToken);
                    if (pdfVerification.IsValid)
                    {
                        additional.Add(pdfTemp);
                        warnings.Add("PDF also generated beside the DOCX.");
                    }
                    else
                    {
                        warnings.Add("The PDF failed verification and was removed. The DOCX is still available.");
                        TryDelete(pdfTemp);
                        pdfTemp = null;
                    }
                }
                else
                {
                    warnings.Add("The PDF could not be generated. The DOCX is still available. " +
                                 (pdfResult.Error ?? ""));
                    TryDelete(pdfTemp);
                    pdfTemp = null;
                }
            }

            var outputInfo = docxVerification.ActualInfo ?? new MediaInfo
            {
                FilePath = request.TempOutputPath,
                FileName = Path.GetFileName(request.TempOutputPath),
                Extension = ".docx",
                FileSizeBytes = new FileInfo(request.TempOutputPath).Length,
                Category = MediaCategory.Document,
                FormatId = "docx",
                FormatName = "Microsoft Word document",
                EngineId = EngineIds.Documents
            };
            var summary = $"OCR · {result.Provider} · {pages.Count} page{(pages.Count == 1 ? "" : "s")}";
            var verification = VerificationResult.Ok(outputInfo, summary);
            stopwatch.Stop();
            return ProcessingResult.Ok(request.TempOutputPath, outputInfo,
                    new FileInfo(request.TempOutputPath).Length, stopwatch.Elapsed, verification, warnings)
                with
                {
                    AdditionalOutputPaths = additional,
                    RequestedProvider = settings.ExecutionProvider.ToString(),
                    ActualProvider = result.Provider,
                    FallbackReason = settings.ExecutionProvider is ExecutionProviderKind.DirectML or ExecutionProviderKind.Vulkan &&
                                     result.Provider.Contains("CPU", StringComparison.OrdinalIgnoreCase)
                        ? "The requested GPU provider was unavailable; advanced OCR ran on the CPU."
                        : null,
                    ModelId = settings.OcrModelId,
                    RuntimeVersion = "llama.cpp " + LlamaCppRuntimeCatalog.Vulkan.Version
                };
        }
        catch (OperationCanceledException)
        {
            TryDelete(pdfTemp);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Advanced OCR processing failed");
            TryDelete(pdfTemp);
            return ProcessingResult.Fail("Advanced OCR processing failed.", ex.ToString(), stopwatch.Elapsed);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    public async Task<VerificationResult> VerifyOutputAsync(ProcessingRequest request, string outputPath,
        CancellationToken cancellationToken = default)
    {
        if (request.Settings is not OcrSettings settings)
            return VerificationResult.Fail("The OCR settings are invalid.");
        var docxRequest = BuildDocumentRequest(request, request.InputPath, outputPath, "docx", settings);
        var verification = await _documents.VerifyOutputAsync(docxRequest, outputPath, cancellationToken);
        if (!verification.IsValid) return verification;
        if (request.Operation == OperationKind.OcrDocument)
        {
            // DOC-03: malformed DOCX XML fails verification instead of
            // escaping as an exception (or, historically, as a warning).
            try
            {
                using var zip = ZipFile.OpenRead(outputPath);
                var document = zip.GetEntry("word/document.xml");
                if (document is null) return VerificationResult.Fail("The DOCX is missing word/document.xml.");
                using var stream = document.Open();
                var xml = XDocument.Load(stream);
                // Check real text content (w:t runs), not serialized markup length:
                // a document.xml skeleton alone runs to hundreds of characters, so
                // the previous length check passed empty documents. An actually
                // empty text run still fails here; short real documents pass.
                var textLength = xml.Descendants()
                    .Where(n => n.Name.LocalName == "t")
                    .Sum(n => n.Value.Trim().Length);
                if (textLength == 0) return VerificationResult.Fail("The DOCX does not contain meaningful text.");
            }
            catch (Exception ex)
            {
                return VerificationResult.Fail("The DOCX could not be inspected.", details: ex.Message);
            }
        }

        return verification;
    }

    // Returns a refcounted holder; callers MUST Release() when done (in a
    // finally). Retired holders dispose their ONNX sessions only when the
    // last in-flight recognition releases them, and the retired cache is
    // bounded to MaxRetiredRunners entries.
    private async Task<RunnerHolder> GetRunnerHolderAsync(InstalledOcrModel model, ExecutionProviderKind provider,
        CancellationToken cancellationToken)
    {
        // OCR-05: a disposed engine hands out no holders. Checked before
        // the gate (fail fast on the caller's thread) and again under it
        // (Dispose may complete while this call waits).
        ObjectDisposedException.ThrowIf(IsEngineDisposed, this);
        await _sessionGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(IsEngineDisposed, this);
            var key = $"{model.Descriptor.Id}|{provider}";
            RunnerHolder? reactivated = null;
            var detached = new List<RunnerHolder>();
            lock (_retiredRunners)
            {
                if (_currentRunner is not null && !_currentRunner.IsRetired && !_currentRunner.IsDisposed &&
                    string.Equals(_currentRunner.Key, key, StringComparison.Ordinal))
                {
                    _currentRunner.Acquire();
                    return _currentRunner;
                }

                _retiredRunners.RemoveAll(h => h.IsDisposed);
                var retiredIndex = _retiredRunners.FindIndex(h =>
                    string.Equals(h.Key, key, StringComparison.Ordinal));
                if (retiredIndex >= 0)
                {
                    reactivated = _retiredRunners[retiredIndex];
                    _retiredRunners.RemoveAt(retiredIndex);
                }

                if (_currentRunner is not null)
                {
                    detached.Add(_currentRunner);
                    _retiredRunners.Insert(0, _currentRunner);
                    _currentRunner = null;
                    while (_retiredRunners.Count > MaxRetiredRunners)
                    {
                        var excess = _retiredRunners[^1];
                        _retiredRunners.RemoveAt(_retiredRunners.Count - 1);
                        detached.Add(excess);
                    }
                }
            }

            // Retire outside the lock: Retire may dispose ONNX sessions.
            // Detached holders dispose their sessions on last Release if
            // recognition work is still in flight (see RunnerHolder).
            foreach (var detachedHolder in detached) detachedHolder.Retire();

            if (reactivated is not null && reactivated.TryReactivate())
            {
                reactivated.Acquire();
                lock (_retiredRunners) _currentRunner = reactivated;
                return reactivated;
            }

            var runner = new PpOcrV6Runner(model.DetectorPath, model.RecognizerPath, model.DictionaryPath, provider);
            var holder = new RunnerHolder(key, runner);
            holder.Acquire();
            if (IsEngineDisposed)
            {
                // Dispose raced the load: retire instead of handing out a
                // live holder from a dead engine (sessions dispose when
                // the reference we just took is released by Retire path).
                holder.Retire();
                holder.Release();
                throw new ObjectDisposedException(nameof(OcrEngine));
            }

            lock (_retiredRunners) _currentRunner = holder;
            _logger.LogInformation("Loaded OCR model {Model} on {Provider}", model.Descriptor.Id, runner.ActualProvider);
            return holder;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private static ProcessingRequest BuildDocumentRequest(ProcessingRequest request, string inputPath,
        string tempOutputPath, string formatId, OcrSettings settings, MediaInfo? inputInfo = null)
    {
        return new ProcessingRequest
        {
            JobId = request.JobId,
            ItemId = request.ItemId,
            Operation = OperationKind.DocumentConvert,
            Settings = new DocumentConversionSettings
            {
                OutputFormatId = formatId,
                Title = settings.DocumentName,
                Author = "PixelForge OCR"
            },
            InputPath = inputPath,
            TempOutputPath = tempOutputPath,
            OutputFormatId = formatId,
            TempDirectory = request.TempDirectory,
            InputInfo = inputInfo
        };
    }

    // DOC-03: structural XML failures (missing part, malformed XML, no
    // text) are ERRORS that fail the job; only the missing-page-breaks
    // observation remains a warning because the text itself is intact.
    private static (string? Error, string? Warning) VerifyDocxStructure(string path, IReadOnlyList<OcrPageLines> pages) =>
        VerifyDocxStructure(path, pages.Count);

    private static (string? Error, string? Warning) VerifyDocxStructure(string path, int pageCount)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("word/document.xml");
            if (entry is null) return ("The generated DOCX has no word/document.xml part.", null);
            using var stream = entry.Open();
            var xml = XDocument.Load(stream);
            var textLength = xml.Descendants()
                .Where(n => n.Name.LocalName == "t")
                .Sum(n => n.Value.Trim().Length);
            if (textLength == 0) return ("The generated DOCX contains almost no text.", null);
            if (pageCount > 1)
            {
                var breaks = xml.Descendants().Count(n => n.Name.LocalName == "br" &&
                    n.Attributes().Any(a => a.Name.LocalName == "type" &&
                                             string.Equals(a.Value, "page", StringComparison.OrdinalIgnoreCase)));
                if (breaks < pageCount - 1)
                    return (null, $"The DOCX contains {breaks} page break(s) for {pageCount} pages; text order is still preserved.");
            }

            return (null, null);
        }
        catch (Exception ex)
        {
            return ("The DOCX package could not be inspected: " + ex.Message, null);
        }
    }

    // Drops fenced raw-format blocks (```{=...} / ~~~{=...}). Mirror of
    // LlamaCppOcrService.RemoveRawBlocks (PixelForge.Application — not
    // referenced by this assembly); keep the two implementations in sync.
    // PixelForge adds its own page-break fences after sanitisation in the
    // PP-OCR path; model/user-provided raw OpenXML could otherwise inject
    // arbitrary document parts through Pandoc.
    private static string RemoveRawBlocks(string value, out int removedBlocks, out bool unclosedFence)
    {
        removedBlocks = 0;
        unclosedFence = false;
        if (value.IndexOf("{=", StringComparison.Ordinal) < 0) return value;
        var kept = new List<string>();
        var inRaw = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        foreach (var line in value.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (!inRaw)
            {
                if (TryReadFence(trimmed, out var ch, out var length, out var info) &&
                    info.StartsWith("{=", StringComparison.Ordinal))
                {
                    inRaw = true;
                    fenceChar = ch;
                    fenceLength = length;
                    removedBlocks++;
                    continue;
                }

                kept.Add(line);
                continue;
            }

            if (TryReadFence(trimmed, out var closeChar, out var closeLength, out _) &&
                closeChar == fenceChar && closeLength >= fenceLength)
            {
                inRaw = false;
            }
        }

        // OCR-04: still inside a raw fence at EOF means the tail was
        // dropped with the block; surface it instead of dropping silently.
        unclosedFence = inRaw;
        var joined = string.Join("\n", kept);
        // OCR-02: inline raw spans (a backtick code span immediately
        // followed by a raw-format attribute such as {=openxml}) survive
        // fence-only stripping; remove each such span so model text
        // cannot inject raw OpenXML into generated DOCX output.
        var inlineRaw = new Regex("\\x60[^\\x60\\n]*\\x60\\{=[^}]*\\}");
        removedBlocks += inlineRaw.Matches(joined).Count;
        joined = inlineRaw.Replace(joined, "");
        return joined.Trim();
    }

    private static bool TryReadFence(string line, out char fence, out int length, out string info)
    {
        fence = '\0';
        length = 0;
        info = "";
        if (line.Length < 3 || (line[0] != '`' && line[0] != '~')) return false;
        fence = line[0];
        var index = 0;
        while (index < line.Length && line[index] == fence) index++;
        if (index < 3) return false;
        length = index;
        info = line[index..].TrimStart();
        return true;
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }


    public void Dispose()
    {
        // OCR-05: disposal is retire, never teardown-under-use. Holders
        // are retired (sessions dispose at refcount 0 when in-flight
        // recognitions release), new holder requests fail fast via the
        // Volatile check in GetRunnerHolderAsync, and the gate is NOT
        // disposed here because a waiter may still be queued on it (the
        // semaphore is reclaimed with the engine; previously disposing
        // it raced queued WaitAsync calls). Interlocked guard makes
        // double-Dispose safe.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var current = _currentRunner;
        _currentRunner = null;
        RunnerHolder[] retired;
        lock (_retiredRunners)
        {
            retired = _retiredRunners.ToArray();
            _retiredRunners.Clear();
        }

        current?.Retire();
        foreach (var holder in retired) holder.Retire();
    }
}

// Refcounted wrapper around a PpOcrV6Runner's ONNX sessions (mirrors the
// SessionHolder pattern in Engines.Upscaling, implemented locally because
// OCR is a separate assembly). A retired holder disposes its sessions only
// when the last in-flight recognition releases it, so model switches - and
// engine Dispose (OCR-05) - never tear down sessions still in use, and
// retired sessions no longer accumulate until app shutdown. There is
// deliberately no Dispose() on the holder: disposal happens exactly once,
// from Retire/Release when the reference count reaches zero.
internal sealed class RunnerHolder
{
    private readonly object _sync = new();
    private int _references;
    private bool _retired;
    private bool _disposed;

    public RunnerHolder(string key, PpOcrV6Runner runner)
    {
        Key = key;
        Runner = runner;
    }

    public string Key { get; }
    public PpOcrV6Runner Runner { get; }

    public bool IsDisposed
    {
        get { lock (_sync) return _disposed; }
    }

    public bool IsRetired
    {
        get { lock (_sync) return _retired; }
    }

    public void Acquire()
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RunnerHolder));
            _references++;
        }
    }

    public void Release()
    {
        PpOcrV6Runner? toDispose = null;
        lock (_sync)
        {
            // OCR-05 underflow guard: releasing more than was acquired is
            // a caller bug; clamp at zero instead of corrupting the count
            // (a negative count would never reach the dispose check).
            if (_references == 0) return;
            _references--;
            if (_retired && _references == 0 && !_disposed)
            {
                _disposed = true;
                toDispose = Runner;
            }
        }

        toDispose?.Dispose();
    }

    public void Retire()
    {
        PpOcrV6Runner? toDispose = null;
        lock (_sync)
        {
            _retired = true;
            if (_references == 0 && !_disposed)
            {
                _disposed = true;
                toDispose = Runner;
            }
        }

        toDispose?.Dispose();
    }

    // Lock-guarded so a concurrent Release() cannot dispose the runner
    // between the caller's disposed check and reactivation.
    public bool TryReactivate()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            _retired = false;
            return true;
        }
    }
}

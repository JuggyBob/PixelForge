using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using PixelForge.Domain;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;
using UglyToad.PdfPig;

[assembly: InternalsVisibleTo("PixelForge.Tests.Integration")]
[assembly: InternalsVisibleTo("PixelForge.Engines.OCR")]

namespace PixelForge.Engines.Documents;

public sealed class DocumentToolLocator
{
    // ARCH-05: pinned SHA-256 hashes for the bundled tool executables.
    // These mirror scripts/fetch-dependencies.ps1, which verifies the
    // upstream payloads against exactly these pins before installing them
    // into third_party/ (the release scripts then copy those verified
    // files into the publish layout). A candidate whose hash differs from
    // its pin is rejected and never executed; Typst is invoked only
    // indirectly by Pandoc, so it is pinned here and exposed only when it
    // verifies (a mismatch disables PDF output with the usual message).
    private static readonly IReadOnlyDictionary<string, string> PinnedSha256 =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["pandoc.exe"] = "7AB6244548BA15494FAB956230050516FE8F57C36EC2DFB50133719AD3B5A791",
            ["typst.exe"] = "081217A463ADB006F8894B44227FE4B9C9E91FC85F5463D5948E8370DB9BB31E"
        };

    // Memoized per process (path + length + mtime + pin), so repeated
    // Discover() calls do not re-hash the ~240 MB Pandoc binary.
    // Residual (documented): a same-size/same-mtime swap between
    // verification and exec is not detectable by design here.
    private static readonly ConcurrentDictionary<string, bool> VerifiedTools = new();

    private DocumentToolLocator(string? pandoc, string? typst, string? error)
    {
        PandocPath = pandoc;
        TypstPath = typst;
        Error = error;
    }

    public string? PandocPath { get; }
    public string? TypstPath { get; }
    public string? Error { get; }
    public bool HasPandoc => PandocPath is not null;
    public bool HasTypst => TypstPath is not null;

    public static DocumentToolLocator Discover()
    {
        var baseDir = AppContext.BaseDirectory;
        var pandocCandidates = new List<string>
        {
            Path.Combine(baseDir, "documents", "pandoc", "pandoc.exe"),
            Path.Combine(baseDir, "pandoc", "pandoc.exe")
        };
        var typstCandidates = new List<string>
        {
            Path.Combine(baseDir, "documents", "typst", "typst.exe"),
            Path.Combine(baseDir, "typst", "typst.exe")
        };

        // ARCH-05: in a packaged/published layout search only the
        // app-controlled directories under the executable; the ancestor
        // walk into third_party/ is a development-tree convenience and is
        // skipped there. (Mirror of ArchiveToolLocator.IsPackagedLayout.)
        if (!IsPackagedLayout(baseDir))
        {
            var current = new DirectoryInfo(baseDir);
            for (var i = 0; i < 10 && current is not null; i++, current = current.Parent)
            {
                pandocCandidates.Add(Path.Combine(current.FullName, "third_party", "documents", "pandoc", "pandoc.exe"));
                typstCandidates.Add(Path.Combine(current.FullName, "third_party", "documents", "typst", "typst.exe"));
            }
        }

        var pandoc = PickVerified(pandocCandidates, "pandoc.exe", out var pandocError);
        var typst = PickVerified(typstCandidates, "typst.exe", out var typstError);
        var error = pandoc is null
            ? pandocError ?? "The document converter engine is unavailable. Pandoc was not found in the application dependencies."
            : typstError;
        return new DocumentToolLocator(pandoc, typst, error);
    }

    internal static bool IsPackagedLayout(string baseDirectory) =>
        File.Exists(Path.Combine(baseDirectory, "PixelForge.exe")) &&
        (Directory.Exists(Path.Combine(baseDirectory, "archives")) ||
         Directory.Exists(Path.Combine(baseDirectory, "documents")));

    private static string? PickVerified(IReadOnlyList<string> candidates, string toolName, out string? error)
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

/// <summary>
/// Shared Markdown escaping for plain-text content that will be fed to
/// Pandoc (PDF-extracted text here; PP-OCR/lama text via
/// OcrMarkdownBuilder, which delegates to this class). Keeping ONE
/// implementation avoids the drift that left the two historical copies
/// covering different leading constructs (DOC-04).
/// </summary>
internal static class MarkdownEscaper
{
    public static string EscapeInline(string text) =>
        text.Replace("\\", "\\\\")
            .Replace("`", "\\`")
            .Replace("|", "\\|")
            .Replace("*", "\\*")
            .Replace("_", "\\_")
            .Replace("[", "\\[")
            .Replace("]", "\\]")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");

    /// <summary>
    /// Escapes a single line that will be emitted at line start: inline
    /// metacharacters everywhere, plus the line-start constructs inline
    /// escaping cannot see - headings/bullets ('#', '-', '+'), ordered
    /// lists ("1. "), tilde fences ("~~~"), setext underlines ("==="),
    /// and indented code blocks (leading indent of 4+ columns, which is
    /// dropped so it cannot swallow following lines into a code block).
    /// </summary>
    public static string EscapeLine(string line)
    {
        var escaped = EscapeInline(line.TrimEnd('\r'));
        if (LeadingIndentColumns(escaped) >= 4)
            escaped = escaped.TrimStart(' ', '\t');
        var trimmedStart = escaped.TrimStart();
        if (trimmedStart.Length == 0) return escaped;

        var firstIndex = escaped.Length - trimmedStart.Length;
        var first = trimmedStart[0];
        if ((first is '#' or '-' or '+') || (first == '=' && trimmedStart.All(c => c == '=')))
        {
            return escaped[..firstIndex] + "\\" + escaped[firstIndex..];
        }

        // Tilde fence: escape each of the first three tildes - escaping
        // only the first leaves a literal "~~" behind, which Pandoc reads
        // as a strikethrough/fence start.
        if (first == '~' && trimmedStart.StartsWith("~~~"))
        {
            return escaped[..firstIndex] + "\\~\\~\\~" + escaped[(firstIndex + 3)..];
        }

        // Ordered-list marker, e.g. "1. text" must not become a list item.
        var digitCount = 0;
        while (digitCount < trimmedStart.Length && char.IsDigit(trimmedStart[digitCount])) digitCount++;
        if (digitCount is >= 1 and <= 9 && digitCount + 1 < trimmedStart.Length &&
            trimmedStart[digitCount] is '.' or ')' && trimmedStart[digitCount + 1] == ' ')
        {
            var markerIndex = firstIndex + digitCount;
            return escaped[..markerIndex] + "\\" + escaped[markerIndex..];
        }

        return escaped;
    }

    private static int LeadingIndentColumns(string line)
    {
        var columns = 0;
        foreach (var c in line)
        {
            if (c == ' ') columns++;
            else if (c == '\t') columns += 4;
            else break;
        }

        return columns;
    }
}

public sealed class DocumentEngine : IProcessingEngine
{
    private readonly IProcessRunner _runner;
    private readonly IAppPaths _paths;
    private readonly ILogger<DocumentEngine> _logger;
    private readonly DocumentToolLocator _tools;

    public DocumentEngine(IProcessRunner runner, IAppPaths paths, ILogger<DocumentEngine> logger)
    {
        _runner = runner;
        _paths = paths;
        _logger = logger;
        _tools = DocumentToolLocator.Discover();
        if (_tools.Error is not null)
            _logger.LogWarning("Bundled document tool unavailable or failed integrity check: {Error}", _tools.Error);
    }

    public string Id => EngineIds.Documents;
    public string DisplayName => "Document engine";
    public IReadOnlyList<MediaCategory> Categories => [MediaCategory.Document, MediaCategory.Ebook];

    public Task<EngineCapability> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!_tools.HasPandoc)
            return Task.FromResult(new EngineCapability
            {
                EngineId = Id,
                DisplayName = DisplayName,
                IsAvailable = false,
                Error = _tools.Error
            });

        var formats = new List<MediaFormat>();
        foreach (var definition in ContentFormatCatalog.DocumentFormats)
        {
            var canWrite = definition.Id != "pdf" || _tools.HasTypst;
            formats.Add(definition.ToMediaFormat(Id, true, canWrite));
        }

        foreach (var definition in ContentFormatCatalog.EbookFormats)
        {
            var canWrite = definition.Id != "pdf" || _tools.HasTypst;
            formats.Add(definition.ToMediaFormat(Id, true, canWrite) with { Category = MediaCategory.Ebook });
        }

        var version = FileVersionInfo.GetVersionInfo(_tools.PandocPath!).ProductVersion ?? "Pandoc";
        return Task.FromResult(new EngineCapability
        {
            EngineId = Id,
            DisplayName = DisplayName,
            Version = $"Pandoc {version}" + (_tools.HasTypst ? " + Typst" : " (PDF output unavailable)"),
            IsAvailable = true,
            Formats = formats,
            ExecutionProviders =
            [
                new ExecutionProviderInfo
                {
                    Kind = ExecutionProviderKind.Cpu,
                    DisplayName = "CPU",
                    IsAvailable = true,
                    Details = "Document conversion runs locally on the CPU."
                }
            ]
        });
    }

    public Task<MediaInfo?> TryInspectAsync(string path, MediaCategory? categoryHint = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) return Task.FromResult<MediaInfo?>(null);
        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        var detected = FormatCatalog.DetectCategoryByExtension(extension);
        var category = categoryHint is MediaCategory.Document or MediaCategory.Ebook
            ? categoryHint.Value
            : detected;
        if (category is not (MediaCategory.Document or MediaCategory.Ebook))
            return Task.FromResult<MediaInfo?>(null);

        var definition = ContentFormatCatalog.FindByExtension(extension);
        if (definition is null) return Task.FromResult<MediaInfo?>(null);

        try
        {
            var file = new FileInfo(fullPath);
            var info = new MediaInfo
            {
                FilePath = fullPath,
                FileName = file.Name,
                Extension = extension,
                FileSizeBytes = file.Length,
                Category = category,
                FormatId = definition.Id,
                FormatName = definition.DisplayName,
                EngineId = Id
            };

            switch (definition.Id)
            {
                case "pdf":
                {
                    using var pdf = PdfDocument.Open(fullPath);
                    var pages = pdf.NumberOfPages;
                    if (pages <= 0) return Task.FromResult<MediaInfo?>(info with { Error = "The PDF has no pages." });
                    return Task.FromResult<MediaInfo?>(info with
                    {
                        FrameCount = pages,
                        IsMultipage = pages > 1,
                        FormatName = "PDF document"
                    });
                }
                case "docx":
                case "odt":
                case "epub":
                {
                    using var archive = ZipFile.OpenRead(fullPath);
                    var names = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (definition.Id == "docx" && !names.Contains("word/document.xml"))
                        return Task.FromResult<MediaInfo?>(info with { Error = "The file is not a valid DOCX document." });
                    if (definition.Id == "odt" && !names.Contains("content.xml"))
                        return Task.FromResult<MediaInfo?>(info with { Error = "The file is not a valid ODT document." });
                    if (definition.Id == "epub" &&
                        (!names.Contains("META-INF/container.xml") || !names.Contains("mimetype")))
                        return Task.FromResult<MediaInfo?>(info with { Error = "The file is not a valid EPUB e-book." });
                    return Task.FromResult<MediaInfo?>(info);
                }
                default:
                {
                    // HTML, Markdown, RTF and text inputs are validated as non-empty
                    // UTF-8/UTF-16 text. The sample is decoded with the detected
                    // encoding (BOM or BOM-less UTF-16 NUL pattern) so UTF-16
                    // documents are not rejected for their embedded NUL bytes.
                    // DOC-02: sample only the first 4 KiB; reading the whole
                    // file here OOMed the app when merely inspecting a huge
                    // text file.
                    using var stream = File.OpenRead(fullPath);
                    if (stream.Length == 0)
                        return Task.FromResult<MediaInfo?>(info with { Error = "The document is empty." });
                    var sample = new byte[Math.Min(4096, stream.Length)];
                    stream.ReadExactly(sample);
                    var text = DecodeTextSample(sample);
                    if (!IsPlausibleText(text))
                        return Task.FromResult<MediaInfo?>(info with { Error = "The file does not look like a valid text document." });
                    return Task.FromResult<MediaInfo?>(info);
                }
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult<MediaInfo?>(new MediaInfo
            {
                FilePath = fullPath,
                FileName = Path.GetFileName(fullPath),
                Extension = extension,
                FileSizeBytes = new FileInfo(fullPath).Length,
                Category = category,
                FormatId = definition.Id,
                FormatName = definition.DisplayName,
                EngineId = Id,
                Error = ex.Message
            });
        }
    }

    public Task<ValidationResult> ValidateAsync(ProcessingRequest request, CancellationToken cancellationToken = default)
    {
        var issues = new List<ValidationIssue>();
        var settings = request.Settings switch
        {
            DocumentConversionSettings document => (document.OutputFormatId, ContentFormatCatalog.DocumentFormats),
            EbookConversionSettings ebook => (ebook.OutputFormatId, ContentFormatCatalog.EbookFormats),
            _ => (null, null)
        };
        if (settings.Item1 is null || settings.Item2 is null)
            return Task.FromResult(ValidationResult.Failure("documents.settings",
                "The document settings do not match the operation."));

        var target = settings.Item2.FirstOrDefault(f =>
            string.Equals(f.Id, settings.Item1, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            return Task.FromResult(ValidationResult.Failure("documents.format",
                "The selected document target format is not supported."));
        if (target.Id == "pdf" && !_tools.HasTypst)
            issues.Add(ValidationIssue.Error("documents.pdf.engine",
                "PDF output requires the bundled Typst PDF engine, which is unavailable."));
        if (!_tools.HasPandoc)
            issues.Add(ValidationIssue.Error("documents.pandoc",
                _tools.Error ?? "The document engine is unavailable."));

        return Task.FromResult(new ValidationResult { Issues = issues });
    }

    public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request, IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (!_tools.HasPandoc)
            return ProcessingResult.Fail(_tools.Error ?? "The document engine is unavailable.");
        if (request.Settings is not (DocumentConversionSettings or EbookConversionSettings))
            return ProcessingResult.Fail("The document settings are invalid.");

        var outputFormatId = request.Settings switch
        {
            DocumentConversionSettings d => d.OutputFormatId,
            EbookConversionSettings e => e.OutputFormatId,
            _ => ""
        };
        var target = ContentFormatCatalog.FindById(outputFormatId);
        if (target is null) return ProcessingResult.Fail("The selected target format is not supported.");
        if (target.Id == "pdf" && !_tools.HasTypst)
            return ProcessingResult.Fail("PDF output requires the bundled Typst engine, which is unavailable.");

        var workDir = Path.Combine(_paths.TempDirectory, "documents", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var sourceExtension = Path.GetExtension(request.InputPath).ToLowerInvariant();
        var sourceCopy = Path.Combine(workDir, "input" + sourceExtension);
        var outputCopy = Path.Combine(workDir, "output" + target.Extension);
        var markdownFallback = Path.Combine(workDir, "input.md");

        try
        {
            progress.Report(ProcessingProgress.Percent(0.05, "Preparing document."));
            if (string.Equals(sourceExtension, ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                var text = ExtractPdfText(request.InputPath);
                if (string.IsNullOrWhiteSpace(text))
                    return ProcessingResult.Fail("The PDF contains no extractable text. Scanned PDFs require OCR, which is not included.");
                await File.WriteAllTextAsync(markdownFallback, text, new UTF8Encoding(false), cancellationToken);
                sourceCopy = markdownFallback;
                progress.Report(ProcessingProgress.Percent(0.25, "PDF text extracted."));
            }
            else if (IsTextInputExtension(sourceExtension))
            {
                // Pandoc expects UTF-8 input. UTF-16 text inputs (BOM'd or
                // BOM-less) are transcoded to UTF-8 in the work dir, preserving
                // the temp-file behaviour and copied filename/extension; UTF-8
                // text and all binary formats are copied verbatim below.
                TextEncodingKind kind;
                using (var stream = File.OpenRead(request.InputPath))
                {
                    var sample = new byte[Math.Min(4096, stream.Length)];
                    stream.ReadExactly(sample);
                    kind = DetectTextEncoding(sample);
                }

                if (kind == TextEncodingKind.Utf8)
                {
                    File.Copy(request.InputPath, sourceCopy, overwrite: true);
                }
                else
                {
                    // DOC-02: stream the transcode instead of materializing
                    // the whole UTF-16 text in memory.
                    var encoding = kind == TextEncodingKind.Utf16Le ? Encoding.Unicode : Encoding.BigEndianUnicode;
                    await using var input = File.OpenRead(request.InputPath);
                    using var reader = new StreamReader(input, encoding);
                    await using var output = File.Create(sourceCopy);
                    using var writer = new StreamWriter(output, new UTF8Encoding(false));
                    var buffer = new char[8192];
                    int read;
                    while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                        await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            else
            {
                File.Copy(request.InputPath, sourceCopy, overwrite: true);
            }

            // DOC-01 (warning only, accepted residual): Pandoc resolves
            // http(s) resource references from markdown/HTML sources when
            // embedding or extracting media, fetching them in the user's
            // context. That applies to every embed-capable target
            // (HTML --embed-resources, PDF --extract-media, and the images
            // Pandoc embeds into DOCX/EPUB), so the detector now runs for
            // all of them instead of only HTML/PDF. Legitimate local
            // embedding is unchanged (--resource-path already confines
            // local lookups to the work dir); external references are
            // flagged on the result so the user can review the output
            // before sharing it. The detector scans a bounded 1 MiB
            // sample (SourceReferencesExternalResourcesAsync), so
            // references beyond that sample are a documented residual.
            // Binary-container inputs (docx/odt/epub sources) are not
            // scanned: Pandoc's readers for those do not fetch http(s)
            // media, and scanning compressed containers would only
            // produce noise.
            var warnings = new List<string>();
            if (target.Id is "html" or "pdf" or "docx" or "epub" && IsTextInputExtension(sourceExtension) &&
                await SourceReferencesExternalResourcesAsync(sourceCopy, cancellationToken))
            {
                warnings.Add("The source references external (http/https) resources; the converter may have fetched and embedded them in the output. Review the output before sharing it.");
            }

            var arguments = new List<string>
            {
                Path.GetFileName(sourceCopy),
                "-o",
                Path.GetFileName(outputCopy),
                "--resource-path", workDir
            };
            if (target.Id == "pdf")
            {
                arguments.AddRange(["--pdf-engine", "typst", "--extract-media", "media"]);
            }
            else if (target.Id is "html")
            {
                arguments.AddRange(["--standalone", "--embed-resources"]);
            }
            else if (target.Id is "md")
            {
                arguments.AddRange(["--to", "gfm"]);
            }
            else if (target.Id is "txt")
            {
                arguments.AddRange(["--to", "plain"]);
            }
            else if (target.Id is "rtf")
            {
                arguments.AddRange(["--to", "rtf"]);
            }

            var metadata = request.Settings switch
            {
                DocumentConversionSettings d => (d.Title, d.Author),
                EbookConversionSettings e => (e.Title, e.Author),
                _ => (null, null)
            };
            if (!string.IsNullOrWhiteSpace(metadata.Item1))
                arguments.AddRange(["--metadata", "title=" + metadata.Item1]);
            if (!string.IsNullOrWhiteSpace(metadata.Item2))
                arguments.AddRange(["--metadata", "author=" + metadata.Item2]);

            var env = new Dictionary<string, string>();
            if (_tools.HasTypst)
            {
                var typstDir = Path.GetDirectoryName(_tools.TypstPath!)!;
                var path = Environment.GetEnvironmentVariable("PATH") ?? "";
                env["PATH"] = typstDir + Path.PathSeparator + path;
            }

            progress.Report(ProcessingProgress.Percent(0.35, "Converting document."));
            var result = await _runner.RunAsync(new ProcessRequest
            {
                FileName = _tools.PandocPath!,
                Arguments = arguments,
                WorkingDirectory = workDir,
                Environment = env,
                Timeout = TimeSpan.FromMinutes(10),
                MaxCapturedLines = 300
            }, cancellationToken);
            if (!result.Succeeded)
            {
                var message = LastLine(result.StandardError) ?? LastLine(result.StandardOutput) ?? "Document conversion failed.";
                return ProcessingResult.Fail(message, result.StandardError, stopwatch.Elapsed);
            }

            progress.Report(ProcessingProgress.Percent(0.9, "Validating document."));
            if (!File.Exists(outputCopy) || new FileInfo(outputCopy).Length == 0)
                return ProcessingResult.Fail("The document converter produced no output.");
            var verification = VerifyOutput(request, outputCopy, target, request.InputPath, sourceExtension);
            if (!verification.IsValid)
                return ProcessingResult.Fail($"Output validation failed: {verification.Summary}", verification.Details, stopwatch.Elapsed);

            if (File.Exists(request.TempOutputPath)) File.Delete(request.TempOutputPath);
            File.Copy(outputCopy, request.TempOutputPath, overwrite: true);
            stopwatch.Stop();
            progress.Report(ProcessingProgress.Percent(1, "Document ready."));
            var outputInfo = BuildOutputInfo(request.TempOutputPath, target, request.Operation);
            return ProcessingResult.Ok(request.TempOutputPath, outputInfo, new FileInfo(request.TempOutputPath).Length,
                stopwatch.Elapsed, verification, warnings: warnings);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Document conversion failed for {Path}", request.InputPath);
            return ProcessingResult.Fail("The document could not be converted.", ex.Message, stopwatch.Elapsed);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); }
            catch { /* best effort */ }
        }
    }

    public Task<VerificationResult> VerifyOutputAsync(ProcessingRequest request, string outputPath,
        CancellationToken cancellationToken = default)
    {
        var id = request.Settings switch
        {
            DocumentConversionSettings d => d.OutputFormatId,
            EbookConversionSettings e => e.OutputFormatId,
            _ => ""
        };
        var target = ContentFormatCatalog.FindById(id);
        if (target is null) return Task.FromResult(VerificationResult.Fail("Unknown document output format."));
        return Task.FromResult(VerifyOutput(request, outputPath, target, request.InputPath, Path.GetExtension(request.InputPath)));
    }

    public Task<string?> CreateThumbnailAsync(string inputPath, string outputPath, int maxSize,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    private VerificationResult VerifyOutput(ProcessingRequest request, string path, FormatDefinition target,
        string inputPath, string inputExtension)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0)
                return VerificationResult.Fail("The output document is empty.");
            switch (target.Id)
            {
                case "pdf":
                {
                    using var pdf = PdfDocument.Open(path);
                    if (pdf.NumberOfPages <= 0) return VerificationResult.Fail("The PDF has no pages.");
                    var info = new MediaInfo
                    {
                        FilePath = path, FileName = Path.GetFileName(path), Extension = ".pdf", FileSizeBytes = file.Length,
                        Category = MediaCategory.Document, FormatId = "pdf", FormatName = "PDF document",
                        FrameCount = pdf.NumberOfPages, IsMultipage = pdf.NumberOfPages > 1
                    };
                    return VerificationResult.Ok(info, $"PDF · {pdf.NumberOfPages} page(s) · {file.Length / 1024d:0.0} KB");
                }
                case "docx":
                case "odt":
                case "epub":
                {
                    // DOC-03: parse the key XML parts (well-formedness is
                    // enforced by XDocument.Load, whose exceptions land in
                    // the catch below) and require real text content -
                    // entry-existence alone let corrupt output pass.
                    var failure = target.Id switch
                    {
                        "docx" => VerifyDocxPackage(path),
                        "odt" => VerifyOdtPackage(path),
                        _ => VerifyEpubPackage(path)
                    };
                    if (failure is not null) return VerificationResult.Fail(failure);
                    var info = new MediaInfo
                    {
                        FilePath = path, FileName = Path.GetFileName(path), Extension = target.Extension,
                        FileSizeBytes = file.Length, Category = target.Category, FormatId = target.Id,
                        FormatName = target.DisplayName
                    };
                    return VerificationResult.Ok(info, $"{target.DisplayName} · {file.Length / 1024d:0.0} KB");
                }
                default:
                {
                    if (file.Length < 1) return VerificationResult.Fail("The output text is empty.");
                    // DOC-03: a 1-byte (or whitespace-only) text output is
                    // not a successful conversion; sample a bounded prefix.
                    var sample = new byte[(int)Math.Min(65536, file.Length)];
                    using (var stream = File.OpenRead(path)) stream.ReadExactly(sample);
                    if (!Encoding.UTF8.GetString(sample).Any(c => !char.IsWhiteSpace(c)))
                        return VerificationResult.Fail("The output text contains no readable text.");
                    var info = new MediaInfo
                    {
                        FilePath = path, FileName = Path.GetFileName(path), Extension = target.Extension,
                        FileSizeBytes = file.Length, Category = target.Category, FormatId = target.Id,
                        FormatName = target.DisplayName
                    };
                    var warnings = string.Equals(inputExtension, ".pdf", StringComparison.OrdinalIgnoreCase)
                        ? "PDF text was extracted; original PDF layout is not preserved."
                        : null;
                    return VerificationResult.Ok(info, $"{target.DisplayName} · {file.Length / 1024d:0.0} KB")
                        with { Details = warnings };
                }
            }
        }
        catch (Exception ex)
        {
            return VerificationResult.Fail("The output document could not be reopened.", details: ex.ToString());
        }
    }

    // DOC-03 package verification helpers. Each returns a failure message
    // or null; XML well-formedness exceptions propagate to VerifyOutput's
    // catch, which fails verification - fail closed.
    private static string? VerifyDocxPackage(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml");
        if (entry is null) return "The DOCX output is missing its document part.";
        using var stream = entry.Open();
        var xml = XDocument.Load(stream);
        var textLength = xml.Descendants()
            .Where(n => n.Name.LocalName == "t")
            .Sum(n => n.Value.Trim().Length);
        return textLength == 0 ? "The DOCX output contains no text." : null;
    }

    private static string? VerifyOdtPackage(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("content.xml");
        if (entry is null) return "The ODT output is missing its content part.";
        using var stream = entry.Open();
        var xml = XDocument.Load(stream);
        var textLength = xml.DescendantNodes().OfType<XText>().Sum(t => t.Value.Trim().Length);
        return textLength == 0 ? "The ODT output contains no text." : null;
    }

    private static string? VerifyEpubPackage(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains("META-INF/container.xml") || !names.Contains("mimetype"))
            return "The EPUB output is missing required structure.";
        var containerEntry = zip.GetEntry("META-INF/container.xml")!;
        using (var stream = containerEntry.Open())
        {
            var container = XDocument.Load(stream);
            var rootFile = container.Descendants().FirstOrDefault(n => n.Name.LocalName == "rootfile");
            var opfPath = rootFile?.Attributes().FirstOrDefault(a => a.Name.LocalName == "full-path")?.Value;
            if (string.IsNullOrWhiteSpace(opfPath))
                return "The EPUB container.xml has no rootfile.";
            var opfEntry = zip.GetEntry(opfPath.Replace('\\', '/'));
            if (opfEntry is null) return "The EPUB output is missing its package document.";
            var opfDir = opfPath.Replace('\\', '/');
            opfDir = opfDir.Contains('/') ? opfDir[..opfDir.LastIndexOf('/')] : "";
            using var opfStream = opfEntry.Open();
            var opf = XDocument.Load(opfStream);
            var manifest = opf.Descendants().Where(n => n.Name.LocalName == "item").ToDictionary(
                n => n.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value ?? "",
                n => n.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value ?? "",
                StringComparer.Ordinal);
            var spineRefs = opf.Descendants().Where(n => n.Name.LocalName == "itemref")
                .Select(n => n.Attributes().FirstOrDefault(a => a.Name.LocalName == "idref")?.Value)
                .Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (spineRefs.Count == 0) return "The EPUB package has an empty spine.";
            long textLength = 0;
            var parsed = 0;
            foreach (var idref in spineRefs)
            {
                if (!manifest.TryGetValue(idref!, out var href) || string.IsNullOrEmpty(href)) continue;
                var entryName = ResolveEpubEntryPath(opfDir, href);
                var spineEntry = zip.GetEntry(entryName);
                if (spineEntry is null) continue;
                using var spineStream = spineEntry.Open();
                var document = XDocument.Load(spineStream);
                textLength += document.DescendantNodes().OfType<XText>().Sum(t => t.Value.Trim().Length);
                parsed++;
            }

            if (parsed == 0) return "The EPUB spine documents could not be read.";
            return textLength == 0 ? "The EPUB output contains no text." : null;
        }
    }

    private static string ResolveEpubEntryPath(string baseDirectory, string href)
    {
        var decoded = Uri.UnescapeDataString(href.Replace('\\', '/'));
        var combined = decoded.StartsWith('/') ? decoded[1..] :
            string.IsNullOrEmpty(baseDirectory) ? decoded : baseDirectory + "/" + decoded;
        var parts = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(part);
        }

        return string.Join("/", parts);
    }

    private static MediaInfo BuildOutputInfo(string path, FormatDefinition target, OperationKind operation)
    {
        var file = new FileInfo(path);
        return new MediaInfo
        {
            FilePath = path,
            FileName = file.Name,
            Extension = target.Extension,
            FileSizeBytes = file.Length,
            Category = target.Category,
            FormatId = target.Id,
            FormatName = target.DisplayName,
            EngineId = EngineIds.Documents
        };
    }

    private static string ExtractPdfText(string path)
    {
        var sb = new StringBuilder();
        using var pdf = PdfDocument.Open(path);
        for (var i = 1; i <= pdf.NumberOfPages; i++)
        {
            var text = pdf.GetPage(i).Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (sb.Length > 0) sb.AppendLine();
            // Extracted PDF text is plain text, not Markdown: escape it line by
            // line so metacharacters in the source cannot be reinterpreted by
            // Pandoc as headings, tables, lists or raw HTML.
            foreach (var line in text.Trim().Replace("\r\n", "\n").Split('\n'))
                sb.AppendLine(MarkdownEscaper.EscapeLine(line));
        }

        return sb.ToString().Trim();
    }


    // DOC-01: narrow external-reference detection over a bounded text
    // sample: markdown ](http...) links/images and reference-style
    // definitions, plus HTML src=/href= attributes. Plain URLs in prose
    // and local relative references deliberately do not match.
    private static readonly Regex ExternalMarkdownReferencePattern = new(
        @"\]\(\s*https?://|^\s{0,3}\[[^\]\n]+\]:\s*https?://",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex ExternalHtmlReferencePattern = new(
        @"\b(?:src|href)\s*=\s*[""']?\s*https?://",
        RegexOptions.IgnoreCase);

    internal static bool ContainsExternalResourceReference(string sample) =>
        ExternalMarkdownReferencePattern.IsMatch(sample) ||
        ExternalHtmlReferencePattern.IsMatch(sample);

    // Streaming bounded sample (first 1 MiB of the UTF-8 work copy);
    // never reads the whole source file.
    private static async Task<bool> SourceReferencesExternalResourcesAsync(string path, CancellationToken cancellationToken)
    {
        const int maxSampleBytes = 1024 * 1024;
        await using var stream = File.OpenRead(path);
        using var sample = new MemoryStream();
        var buffer = new byte[81920];
        while (sample.Length < maxSampleBytes)
        {
            var wanted = (int)Math.Min(buffer.Length, maxSampleBytes - sample.Length);
            var read = await stream.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken);
            if (read == 0) break;
            sample.Write(buffer, 0, read);
        }

        // Resource URLs are ASCII, and the work copy is UTF-8
        // normalized for text inputs, so UTF-8 decoding preserves the
        // http:// / https:// spellings needed for detection.
        return ContainsExternalResourceReference(Encoding.UTF8.GetString(sample.ToArray()));
    }

    private static bool IsTextInputExtension(string extension) => extension switch
    {
        ".txt" or ".text" or ".md" or ".markdown" or ".html" or ".htm" or ".rtf" => true,
        _ => false
    };

    private enum TextEncodingKind { Utf8, Utf16Le, Utf16Be }

    // Sniffs a text document's encoding from its BOM (UTF-8 / UTF-16LE /
    // UTF-16BE), falling back to the NUL-byte pattern of BOM-less UTF-16:
    // ASCII-heavy UTF-16 text has a NUL in every other byte, overwhelmingly
    // on one side, whereas UTF-8/binary data is symmetric. UTF-8 is the default.
    private static TextEncodingKind DetectTextEncoding(ReadOnlySpan<byte> sample)
    {
        if (sample.Length >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF)
            return TextEncodingKind.Utf8;
        if (sample.Length >= 2 && sample[0] == 0xFF && sample[1] == 0xFE)
            return TextEncodingKind.Utf16Le;
        if (sample.Length >= 2 && sample[0] == 0xFE && sample[1] == 0xFF)
            return TextEncodingKind.Utf16Be;

        var pairs = sample.Length / 2;
        if (pairs >= 2)
        {
            var inspected = Math.Min(pairs, 2048);
            var evenNul = 0; // NUL at even indexes -> big-endian ASCII
            var oddNul = 0;  // NUL at odd indexes -> little-endian ASCII
            for (var i = 0; i < inspected * 2; i++)
            {
                if (sample[i] != 0) continue;
                if (i % 2 == 0) evenNul++; else oddNul++;
            }

            var dominant = Math.Max(evenNul, oddNul);
            var other = Math.Min(evenNul, oddNul);
            if (dominant >= Math.Max(2, inspected / 2) && dominant >= other * 3)
                return evenNul > oddNul ? TextEncodingKind.Utf16Be : TextEncodingKind.Utf16Le;
        }

        return TextEncodingKind.Utf8;
    }

    private static string DecodeTextSample(ReadOnlySpan<byte> sample)
    {
        return DetectTextEncoding(sample) switch
        {
            TextEncodingKind.Utf16Le => Encoding.Unicode.GetString(TrimUtf16Sample(sample, bigEndian: false)),
            TextEncodingKind.Utf16Be => Encoding.BigEndianUnicode.GetString(TrimUtf16Sample(sample, bigEndian: true)),
            _ => Encoding.UTF8.GetString(sample)
        };
    }

    // Drops a UTF-16 BOM and any trailing partial code unit (possible when a
    // fixed-size sample cut the byte stream) before decoding.
    private static ReadOnlySpan<byte> TrimUtf16Sample(ReadOnlySpan<byte> sample, bool bigEndian)
    {
        var bomLength = sample.Length >= 2 &&
                        ((bigEndian && sample[0] == 0xFE && sample[1] == 0xFF) ||
                         (!bigEndian && sample[0] == 0xFF && sample[1] == 0xFE)) ? 2 : 0;
        var length = sample.Length - bomLength;
        if (length % 2 != 0) length--;
        return sample.Slice(bomLength, length);
    }

    private static bool IsPlausibleText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var bad = text.Count(c => c == '\uFFFD' || c == '\0');
        return bad <= Math.Max(2, text.Length / 100);
    }

    private static string? LastLine(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
    }
}

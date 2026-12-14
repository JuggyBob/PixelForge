using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Models;

/// <summary>
/// Runs advanced OCR models through a loopback-only llama.cpp server. The
/// server is started for one OCR job and stopped in a finally block so it does
/// not remain resident after the job finishes.
/// </summary>
public sealed class LlamaCppOcrService : ILlamaCppOcrService
{
    private readonly ILlamaCppRuntimeManager _runtime;
    private readonly ILogger<LlamaCppOcrService> _logger;

    public LlamaCppOcrService(ILlamaCppRuntimeManager runtime, ILogger<LlamaCppOcrService> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    public bool IsRuntimeAvailable =>
        _runtime.GetInstalled(LlamaCppRuntimeCatalog.Vulkan.Id) is { IsValid: true };

    public async Task<LlamaOcrResult> RecognizeAsync(InstalledOcrModel model, IReadOnlyList<string> pagePaths,
        string prompt, bool useGpu, IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken = default)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await RecognizeAttemptAsync(model, pagePaths, prompt, useGpu, progress, cancellationToken);
            }
            catch (LoopbackPortUnavailableException) when (attempt < maxAttempts)
            {
                _logger.LogWarning(
                    "The loopback OCR port became unavailable; retrying with another port (attempt {Attempt} of {Max}).",
                    attempt, maxAttempts);
            }
            catch (LoopbackPortUnavailableException)
            {
                return new LlamaOcrResult
                {
                    Success = false,
                    Error = "The advanced OCR server could not bind a loopback port.",
                    Details = "Close other OCR jobs or applications using the loopback port and try again."
                };
            }
        }
    }

    private async Task<LlamaOcrResult> RecognizeAttemptAsync(InstalledOcrModel model,
        IReadOnlyList<string> pagePaths, string prompt, bool useGpu, IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken)
    {
        var descriptor = model.Descriptor;
        if (descriptor.MainModel is null || descriptor.MmprojModel is null)
            return new LlamaOcrResult { Success = false, Error = "The advanced OCR model manifest is incomplete." };
        var runtime = _runtime.GetInstalled(descriptor.RuntimeId ?? LlamaCppRuntimeCatalog.Vulkan.Id);
        if (runtime is null)
            return new LlamaOcrResult
            {
                Success = false,
                Error = "The llama.cpp runtime is not installed.",
                Details = "Install the llama.cpp Vulkan runtime from AI Models before using this OCR model."
            };
        if (!File.Exists(model.MainModelPath) || !File.Exists(model.MmprojPath))
            return new LlamaOcrResult { Success = false, Error = "The GGUF model files are missing." };

        // Re-verify the runtime integrity manifest (plus its --version smoke
        // test) immediately before launching. GetInstalled alone reflects
        // startup-time state, so a binary replaced after startup must not
        // be executed on cached trust.
        InstalledLlamaCppRuntime validatedRuntime;
        try
        {
            var validated = await _runtime.ValidateAsync(runtime.Descriptor.Id, cancellationToken);
            if (validated is null || !validated.IsValid)
            {
                return new LlamaOcrResult
                {
                    Success = false,
                    Error = "The llama.cpp runtime failed its integrity check and was not started.",
                    Details = validated?.ValidationError ?? "Install the llama.cpp runtime again from AI Models (or reinstall the OCR model) and try again."
                };
            }

            validatedRuntime = validated;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "llama.cpp runtime validation failed before OCR launch");
            return new LlamaOcrResult
            {
                Success = false,
                Error = "The llama.cpp runtime could not be validated and was not started.",
                Details = "Install the llama.cpp runtime again from AI Models (or reinstall the OCR model) and try again."
            };
        }

        runtime = validatedRuntime;

        // Per-launch random API key. The bundled llama-server supports
        // --api-key / LLAMA_API_KEY (see the env assignment below); we send
        // it as a Bearer token on every request. This defeats the
        // free-port reserve/release race: a foreign service that wins the
        // port between FindFreePort and process start does not know the
        // key, so it cannot answer our authenticated calls as a valid
        // llama-server, and WaitForReadyAsync retries on a fresh port.
        var apiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        var port = FindFreePort();
        var logs = new ConcurrentQueue<string>();
        var vulkanSeen = new int[1];
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = runtime.ExecutablePath,
                WorkingDirectory = runtime.InstallDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            },
            EnableRaisingEvents = true
        };
        process.StartInfo.ArgumentList.Add("-m");
        process.StartInfo.ArgumentList.Add(model.MainModelPath);
        process.StartInfo.ArgumentList.Add("--mmproj");
        process.StartInfo.ArgumentList.Add(model.MmprojPath);
        process.StartInfo.ArgumentList.Add("-ngl");
        process.StartInfo.ArgumentList.Add(useGpu ? "99" : "0");
        process.StartInfo.ArgumentList.Add("--host");
        process.StartInfo.ArgumentList.Add("127.0.0.1");
        process.StartInfo.ArgumentList.Add("--port");
        process.StartInfo.ArgumentList.Add(port.ToString());
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("8192");
        process.StartInfo.ArgumentList.Add("--parallel");
        process.StartInfo.ArgumentList.Add("1");
        process.StartInfo.ArgumentList.Add("--no-webui");
        process.StartInfo.ArgumentList.Add("--jinja");
        process.StartInfo.ArgumentList.Add("--alias");
        process.StartInfo.ArgumentList.Add("pixel-forge-ocr");
        // SDR-14 residual, resolved: the installed llama-server --help
        // shows "--api-key KEY (env: LLAMA_API_KEY)" (and a file variant),
        // so the per-launch key is passed via the environment instead of
        // argv, where every local process listing could read it. Residual:
        // the environment block is still readable by same-user processes;
        // the key is per-launch random, loopback-only, and lives only for
        // the job. The file alternative would need a plaintext temp file
        // with its own ACL/cleanup problems, so env was chosen.
        process.StartInfo.Environment["LLAMA_API_KEY"] = apiKey;
        process.StartInfo.ArgumentList.Add("-v");

        var stopwatch = Stopwatch.StartNew();
        var processStarted = false;
        try
        {
            process.OutputDataReceived += (_, e) => AddLog(logs, e.Data, vulkanSeen);
            process.ErrorDataReceived += (_, e) => AddLog(logs, e.Data, vulkanSeen);
            if (!process.Start())
                return new LlamaOcrResult { Success = false, Error = "llama-server.exe could not start." };
            processStarted = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var http = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromMinutes(10)
            };
            // Every request (health, props probe, completions) carries the
            // per-launch key; a foreign port owner cannot forge a valid reply.
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", apiKey);
            if (!await WaitForReadyAsync(http, process, logs, model.MainModelPath, cancellationToken))
            {
                if (process.HasExited && LooksLikePortConflict(logs))
                    throw new LoopbackPortUnavailableException(
                        "llama-server exited because the selected loopback port was already in use.", logs.ToArray());
                return new LlamaOcrResult
                {
                    Success = false,
                    Error = "The llama.cpp OCR server did not become ready.",
                    Details = "Check that the runtime and model files are installed and that no other OCR job is running."
                };
            }

            var pages = new List<string>();
            var removedRawBlocks = 0;
            var unclosedRawFence = false;
            for (var i = 0; i < pagePaths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report(ProcessingProgress.Percent(0.12 + 0.7 * i / Math.Max(1, pagePaths.Count),
                    $"Recognizing page {i + 1} of {pagePaths.Count} with {descriptor.Name}…"));
                var page = await RecognizePageAsync(http, descriptor, pagePaths[i], prompt, cancellationToken);
                if (!page.Success)
                    return new LlamaOcrResult { Success = false, Error = page.Error, Details = page.Details };
                // OCR-04: raw-block removals are surfaced on the result
                // (mirroring the reviewed-text path in OcrEngine) instead
                // of being dropped silently at this layer.
                removedRawBlocks += page.RemovedBlocks;
                unclosedRawFence |= page.UnclosedRawFence;
                if (!string.IsNullOrWhiteSpace(page.Text)) pages.Add(page.Text.Trim());
            }

            if (pages.Count == 0)
                return new LlamaOcrResult { Success = false, Error = "The advanced OCR model returned no text." };

            var markdown = JoinPages(pages);
            _logger.LogInformation("llama.cpp output tail: {Lines}", string.Join(" | ", logs.TakeLast(12)));
            var usedVulkan = useGpu && Volatile.Read(ref vulkanSeen[0]) == 1;
            var provider = useGpu
                ? usedVulkan ? "llama.cpp Vulkan" : "llama.cpp GPU"
                : "llama.cpp CPU";
            var warningParts = new List<string>();
            if (useGpu && !usedVulkan)
                warningParts.Add("llama.cpp did not report a Vulkan device; the OCR result may have used CPU execution.");
            if (removedRawBlocks > 0)
            {
                warningParts.Add($"Removed {removedRawBlocks} raw-format block{(removedRawBlocks == 1 ? "" : "s")} " +
                                 "from the model output before export.");
                _logger.LogWarning("Removed {RemovedBlocks} raw-format block(s) from llama.cpp OCR output", removedRawBlocks);
            }

            if (unclosedRawFence)
            {
                warningParts.Add("The model output contained an unclosed raw-format fence; text after it was removed before export.");
                _logger.LogWarning("llama.cpp OCR output contained an unclosed raw-format fence; the tail was removed");
            }

            var warning = warningParts.Count == 0 ? null : string.Join(" ", warningParts);
            stopwatch.Stop();
            return new LlamaOcrResult
            {
                Success = true,
                Markdown = markdown,
                Provider = provider,
                Warning = warning,
                Duration = stopwatch.Elapsed
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LoopbackPortUnavailableException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Advanced OCR inference failed for {Model}", descriptor.Id);
            return new LlamaOcrResult
            {
                Success = false,
                Error = "Advanced OCR inference failed.",
                Details = $"The OCR server process failed ({ex.GetType().Name}). Check the runtime and model files."
            };
        }
        finally
        {
            // B8: cleanup failures must be diagnosable, not swallowed - a
            // failed kill can leave an orphaned server process behind.
            if (processStarted)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not stop the llama.cpp OCR server process");
                }

                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning("The llama.cpp OCR server did not exit within 10 seconds; it may remain running");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not wait for the llama.cpp OCR server to exit");
                }
            }

            try { process.Dispose(); } catch { }
        }
    }

    private static async Task<(bool Success, string Text, string? Error, string? Details, int RemovedBlocks, bool UnclosedRawFence)> RecognizePageAsync(
        HttpClient http, OcrModelDescriptor descriptor, string pagePath, string prompt,
        CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(pagePath, cancellationToken);
        }
        catch (Exception ex)
        {
            return (false, "", $"Page could not be read: {Path.GetFileName(pagePath)}", ex.Message, 0, false);
        }

        var mime = Path.GetExtension(pagePath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png"
        };
        var payload = new
        {
            model = "pixel-forge-ocr",
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "image_url", image_url = new { url = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" } },
                        new { type = "text", text = string.IsNullOrWhiteSpace(prompt) ? descriptor.Prompt : prompt }
                    }
                }
            },
            max_tokens = 4096,
            temperature = 0,
            stream = false
        };

        using var response = await http.PostAsync("/v1/chat/completions",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            return (false, "", $"The OCR server returned {(int)response.StatusCode}.", null, 0, false);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
            var text = content.ValueKind == JsonValueKind.String
                ? content.GetString() ?? ""
                : content.EnumerateArray()
                    .Where(part => part.TryGetProperty("text", out _))
                    .Select(part => part.GetProperty("text").GetString())
                    .Where(part => !string.IsNullOrWhiteSpace(part))
                    .Aggregate("", (a, b) => a + b);
            var cleaned = CleanMarkdown(text, out var removedBlocks, out var unclosedFence);
            return (true, cleaned, null, null, removedBlocks, unclosedFence);
        }
        catch (Exception)
        {
            return (false, "", "The OCR server returned an unexpected response.",
                "The recognized text could not be read. Try again or use the PP-OCR engine.", 0, false);
        }
    }

    // Ready means: our still-running server answered the authenticated
    // /health with {"status":"ok"} (a "loading" status keeps polling
    // until the existing deadline). Any other 200 shape, or a healthy
    // answer after our process exited (a foreign service won the port
    // race and answered instead), throws LoopbackPortUnavailableException
    // so RecognizeAsync retries on a fresh port rather than sending OCR
    // payloads to whatever happens to own the loopback port.
    private static async Task<bool> WaitForReadyAsync(HttpClient http, Process process,
        ConcurrentQueue<string> logs, string expectedModelPath, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
                return false;
            try
            {
                using var response = await http.GetAsync("/health", cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    var status = TryReadHealthStatus(body);
                    if (status is null)
                    {
                        throw new LoopbackPortUnavailableException(
                            "The service answering /health did not return a llama-server health response.", logs.ToArray());
                    }

                    if (string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        if (process.HasExited)
                        {
                            throw new LoopbackPortUnavailableException(
                                "llama-server exited while another service answered /health on the selected port.", logs.ToArray());
                        }

                        await VerifyServerIdentityAsync(http, process, logs, expectedModelPath, cancellationToken);
                        return true;
                    }

                    if (!status.Contains("loading", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new LoopbackPortUnavailableException(
                            $"The service answering /health reported an unexpected status '{status}'.", logs.ToArray());
                    }
                    // status indicates the model is still loading: keep polling.
                }
            }
            catch (LoopbackPortUnavailableException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
            await Task.Delay(500, cancellationToken);
        }
        return false;
    }

    private static string? TryReadHealthStatus(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("status", out var status) &&
                   status.ValueKind == JsonValueKind.String
                ? status.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // SDR-14: strict second identity proof on top of the per-launch API
    // key. /props must answer, must carry a model path, its file name must
    // match the model we launched, and a fully-qualified reported path
    // must equal the expected model path. Any missing field, unreadable
    // body, or mismatch is a hard failure (LoopbackPortUnavailableException
    // -> fresh-port retry -> job failure), never an opportunistic pass:
    // a foreign service that somehow learned the key still cannot forge
    // the launched model's identity. Cancellation propagates as-is.
    internal static async Task VerifyServerIdentityAsync(HttpClient http, Process process,
        ConcurrentQueue<string> logs, string expectedModelPath, CancellationToken cancellationToken)
    {
        LoopbackPortUnavailableException Mismatch(string message) =>
            new(message, logs.ToArray());
        try
        {
            using var response = await http.GetAsync("/props", cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw Mismatch($"The service answering /props returned {(int)response.StatusCode} instead of the launched model's identity.");
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            string? reported;
            using (var doc = JsonDocument.Parse(body))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw Mismatch("The service answering /props did not return a JSON object.");
                reported = null;
                foreach (var property in new[] { "model_path", "modelPath" })
                {
                    if (doc.RootElement.TryGetProperty(property, out var value) &&
                        value.ValueKind == JsonValueKind.String)
                    {
                        reported = value.GetString();
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(reported))
                throw Mismatch("The service answering /props reported no model path.");
            var normalized = reported.Replace('\\', '/');
            var reportedName = normalized[(normalized.LastIndexOf('/') + 1)..];
            if (!string.Equals(reportedName, Path.GetFileName(expectedModelPath), StringComparison.OrdinalIgnoreCase))
                throw Mismatch("The service answering /props reported a different model than the one launched.");
            if (Path.IsPathFullyQualified(reported) &&
                !string.Equals(Path.GetFullPath(reported), Path.GetFullPath(expectedModelPath), StringComparison.OrdinalIgnoreCase))
                throw Mismatch("The service answering /props reported a different model path than the one launched.");

            if (process.HasExited)
                throw Mismatch("llama-server exited while another service answered on the selected port.");
        }
        catch (LoopbackPortUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Mismatch($"The launched model's identity could not be verified via /props ({ex.GetType().Name}).");
        }
    }

    internal static string CleanMarkdown(string text, out int removedBlocks, out bool unclosedFence)
    {
        var value = RemoveRawBlocks(text.Trim(), out removedBlocks, out unclosedFence);
        if (value.StartsWith("<md>", StringComparison.OrdinalIgnoreCase))
            value = value[4..].Trim();
        if (value.EndsWith("</md>", StringComparison.OrdinalIgnoreCase))
            value = value[..^5].Trim();
        if (value.StartsWith("```markdown", StringComparison.OrdinalIgnoreCase))
            value = value["```markdown".Length..].TrimStart();
        if (value.StartsWith("```", StringComparison.OrdinalIgnoreCase))
            value = value[3..].TrimStart();
        if (value.EndsWith("```", StringComparison.Ordinal))
            value = value[..^3].TrimEnd();
        var prefix = "The text recognition results are as follows:";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            value = value[prefix.Length..].TrimStart();
        return value.Trim();
    }

    /// <summary>
    /// Drops fenced raw-format blocks emitted by the model. PixelForge adds its
    /// own page-break fences after sanitisation; model-provided raw OpenXML
    /// could otherwise inject arbitrary document parts through Pandoc.
    /// </summary>
    // OCR-04: removedBlocks counts fenced + inline raw spans removed;
    // unclosedFence reports a fence still open at EOF (tail dropped).
    // Mirror of OcrEngine.RemoveRawBlocks - keep the two in sync.
    internal static string RemoveRawBlocks(string value, out int removedBlocks, out bool unclosedFence)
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

        unclosedFence = inRaw;
        var joined = string.Join("\n", kept);
        // OCR-02: inline raw spans (backtick code span + raw-format
        // attribute) survive fence-only stripping; remove them so model
        // text cannot inject raw OpenXML into generated DOCX output.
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

    private static string JoinPages(IReadOnlyList<string> pages)
    {
        const string pageBreak = "\n\n```{=openxml}\n<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>\n```\n\n";
        return string.Join(pageBreak, pages);
    }

    private static void AddLog(ConcurrentQueue<string> logs, string? line, int[] vulkanSeen)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (line.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("ggml_vulkan", StringComparison.OrdinalIgnoreCase))
            Volatile.Write(ref vulkanSeen[0], 1);
        logs.Enqueue(line);
        while (logs.Count > 200) logs.TryDequeue(out _);
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool LooksLikePortConflict(IReadOnlyCollection<string> logs)
    {
        string[] markers =
        [
            "bind", "address already in use", "only one usage", "permission denied", "access a socket"
        ];
        return logs.Any(line => markers.Any(marker =>
            line.Contains(marker, StringComparison.OrdinalIgnoreCase)));
    }

    internal sealed class LoopbackPortUnavailableException(string message, IReadOnlyList<string> logs)
        : Exception(message)
    {
        public IReadOnlyList<string> Logs { get; } = logs;
    }
}

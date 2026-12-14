using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Models;

namespace PixelForge.Engines.StableDiffusion;

/// <summary>
/// One warm sd-server.exe process bound to loopback for a single
/// (runtime, model) pair. The stable-diffusion.cpp server holds the model
/// in GPU/CPU memory, so the engine keeps one session warm across jobs
/// instead of paying a cold model load per image, and stops it after a
/// bounded idle period (see SdServerSessionManager). Launch and readiness
/// mirror LlamaCppOcrService: direct Process (IProcessRunner is a
/// run-to-completion API and cannot own a long-lived server), a free
/// loopback port, a per-launch random API key sent as a Bearer token on
/// every request, and strict alive checks while polling readiness so a
/// foreign service that wins the port race cannot be mistaken for ours.
/// </summary>
internal sealed class SdServerSession : IDisposable
{
    private const int MaxLogLines = 200;
    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReadinessPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly Process _process;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentQueue<string> _logs;
    private readonly ILogger _logger;
    private readonly string? _apiKeyFilePath;
    private bool _disposed;

    private SdServerSession(Process process, HttpClient httpClient, ConcurrentQueue<string> logs, ILogger logger,
        string? apiKeyFilePath = null)
    {
        _process = process;
        _httpClient = httpClient;
        _logs = logs;
        _logger = logger;
        _apiKeyFilePath = apiKeyFilePath;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetThreadErrorMode(uint mode, out uint previousMode);

    // ROCm Windows builds need HIP libraries (amdhip64_7.dll, hipblas*.dll)
    // on PATH; the installer places them under the ROCm installation,
    // which is rarely on PATH. Prepend discovered ROCm bin dirs so the
    // server can start without machine-wide PATH edits.
    internal static void AugmentRocmPath(ProcessStartInfo startInfo)
    {
        var additions = new List<string>();
        if (Directory.Exists(@"C:\Program Files\AMD\ROCm\bin"))
            additions.Add(@"C:\Program Files\AMD\ROCm\bin");
        if (Directory.Exists(@"C:\Program Files\AMD\ROCm"))
        {
            foreach (var dir in Directory.GetDirectories(@"C:\Program Files\AMD\ROCm"))
            {
                var bin = Path.Combine(dir, "bin");
                if (Directory.Exists(bin) && !additions.Contains(bin)) additions.Add(bin);
            }
        }
        if (additions.Count == 0) return;
        var existing = startInfo.Environment.TryGetValue("PATH", out var value)
            ? value
            : Environment.GetEnvironmentVariable("PATH") ?? "";
        startInfo.Environment["PATH"] = string.Join(";", additions) + (existing.Length > 0 ? ";" + existing : "");
    }

    internal HttpClient Client => _httpClient;

    /// <summary>
    /// Backend token the server itself reported in its capabilities body
    /// (IMG-06), e.g. "vulkan"/"cuda"/"cpu"/"rocm". Null when the server
    /// did not report one; callers must not silently substitute the
    /// descriptor token and claim it as the actual provider.
    /// </summary>
    internal string? ReportedBackend { get; private set; }

    internal void SetReportedBackend(string? backend) => ReportedBackend =
        string.IsNullOrWhiteSpace(backend) ? null : backend.Trim().ToLowerInvariant();

    /// <summary>True when the server's capabilities advertise the cheap
    /// latent-projection step preview ("proj" in preview_modes).</summary>
    internal bool SupportsProjPreview { get; private set; }

    internal void SetSupportsProjPreview(bool supports) => SupportsProjPreview = supports;

    internal bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                return true;
            }
        }
    }

    internal string LogTail => string.Join(Environment.NewLine, _logs);

    /// <summary>
    /// Canonical backend token (cuda12/vulkan/rocm/cpu) for a runtime
    /// descriptor id: the sd-cpp-/sdcpp- prefix is stripped so telemetry
    /// and cache keys do not depend on the descriptor naming convention.
    /// </summary>
    internal static string BackendToken(string? descriptorId)
    {
        if (string.IsNullOrWhiteSpace(descriptorId))
            return "unknown";
        var value = descriptorId.Trim();
        if (value.StartsWith("sd-cpp-", StringComparison.OrdinalIgnoreCase))
            value = value["sd-cpp-".Length..];
        else if (value.StartsWith("sdcpp-", StringComparison.OrdinalIgnoreCase))
            value = value["sdcpp-".Length..];
        return string.IsNullOrWhiteSpace(value) ? "unknown" : value.ToLowerInvariant();
    }

    internal static string MainModelPath(InstalledSdModel model) =>
        NormalizePath(Path.IsPathRooted(model.MainFileName)
            ? model.MainFileName
            : Path.Combine(model.DirectoryPath, model.MainFileName));

    /// <summary>
    /// Per-file fingerprint for the session cache key (IMG-08): upper-cased
    /// path (Windows comparisons are case-insensitive) plus length and
    /// last-write time, so a model/runtime/component replaced in place at
    /// the same path invalidates the warm session instead of serving the
    /// old file until idle eviction.
    /// </summary>
    internal static string FileFingerprint(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                ? string.Create(CultureInfo.InvariantCulture, $"{path.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")
                : path.ToUpperInvariant() + "|missing";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path.ToUpperInvariant() + "|unreadable";
        }
    }

    /// <summary>
    /// Cache key for session reuse: runtime executable, main model file,
    /// recorded component files (each with length + last-write fingerprint)
    /// and backend token.
    /// </summary>
    internal static string BuildCacheKey(InstalledSdCppRuntime runtime, InstalledSdModel model)
    {
        var components = ComponentFiles(model).Select(c => FileFingerprint(c.FilePath));
        return string.Join("\n",
        [
            FileFingerprint(runtime.ExecutablePath),
            FileFingerprint(MainModelPath(model)),
            string.Join("|", components),
            BackendToken(runtime.Descriptor.Id)
        ]);
    }

    internal static IReadOnlyList<string> BuildComponentArguments(InstalledSdModel model) =>
        ComponentFiles(model).SelectMany(c => new[] { c.Flag, c.FilePath }).ToList();

    /// <summary>
    /// Flag for the main (first) model file. Single-file full checkpoints
    /// load with -m. A standalone diffusion file in the ComfyUI-style
    /// diffusion_models directory that carries separately classified
    /// components (Z-Image/Flux/Qwen bundles: gguf or safetensors plus
    /// --llm/--vae/--t5xxl/--clip_*) loads with --diffusion-model, the
    /// canonical sd-server form for that layout (server README Z-Image
    /// example). Live probes confirmed a Z-Image GGUF also works via -m
    /// with the same components, so any other layout keeps -m.
    /// </summary>
    internal static string MainModelFlag(
        InstalledSdModel model,
        IReadOnlyList<(string Flag, string FilePath)> components)
    {
        if (components.Count == 0)
            return "-m";
        var mainDir = Path.GetDirectoryName(MainModelPath(model)) ?? "";
        var leaf = Path.GetFileName(mainDir.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.Equals(leaf, "diffusion_models", StringComparison.OrdinalIgnoreCase)
            ? "--diffusion-model"
            : "-m";
    }

    internal static IReadOnlyList<string> BuildModelArguments(InstalledSdModel model)
    {
        var components = ComponentFiles(model);
        var arguments = new List<string> { MainModelFlag(model, components), MainModelPath(model) };
        foreach (var (flag, filePath) in components)
        {
            arguments.Add(flag);
            arguments.Add(filePath);
        }
        return arguments;
    }

    /// <summary>
    /// Best-effort architecture hint for request shaping. InstalledSdModel
    /// only records "GGUF" for gguf installs, so a z-image token in the
    /// recorded architecture or main file name (the same signal sd.cpp
    /// itself uses to detect the Z-Image family) maps to "z-image".
    /// Returns the recorded architecture otherwise, or null.
    /// </summary>
    internal static string? DetectArchitectureHint(InstalledSdModel model)
    {
        foreach (var candidate in new[] { model.Architecture, model.MainFileName })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            var normalized = Path.GetFileName(candidate)!.ToLowerInvariant().Replace('_', '-');
            if (normalized.Contains("z-image") || normalized.Contains("zimage"))
                return "z-image";
        }
        return string.IsNullOrWhiteSpace(model.Architecture) ? null : model.Architecture;
    }

    /// <summary>
    /// Component files for multi-file checkpoints, classified from the
    /// recorded relative path by exact filename tokens (split on '_', '-',
    /// '.'), never loose substrings: ae / vae tokens or a vae directory
    /// segment map to --vae (so the Flux/Z-Image ae.safetensors works),
    /// qwen (and mistral) encoder tokens map to --llm, qwen vision tokens
    /// to --llm_vision, t5/t5xxl/umt5 tokens to --t5xxl, clip+l/g tokens to
    /// --clip_l/--clip_g and clip+vision to --clip_vision. The main model
    /// file itself is never treated as a component, and only the first
    /// recorded file per flag wins. Single-file installs record no
    /// components, so sd-server is launched with -m only. Existence is not
    /// checked here (this is a pure classifier); StartAsync checks every
    /// classified component before launch so a missing file fails fast
    /// with its exact path instead of a lazy first-job load error.
    /// </summary>
    internal static IReadOnlyList<(string Flag, string FilePath)> ComponentFiles(InstalledSdModel model)
    {
        var result = new List<(string Flag, string FilePath)>();
        if (model.Files is null)
            return result;

        var mainPath = NormalizePath(MainModelPath(model));
        foreach (var file in model.Files)
        {
            var resolved = ResolveModelFilePath(model, file);
            if (string.Equals(NormalizePath(resolved), mainPath, StringComparison.OrdinalIgnoreCase))
                continue;

            var flag = ClassifyComponentFlag(file);
            if (flag is null)
                continue;
            if (result.Any(c => string.Equals(c.Flag, flag, StringComparison.Ordinal)))
                continue;
            result.Add((flag, resolved));
        }

        return result;
    }

    internal static string? ClassifyComponentFlag(SdModelFile file)
    {
        var stem = Path.GetFileNameWithoutExtension(ComponentFileName(file)).ToLowerInvariant();
        var tokens = stem.Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        bool HasToken(string token) => tokens.Contains(token);
        bool HasTokenStartingWith(string prefix) => tokens.Any(t => t.StartsWith(prefix, StringComparison.Ordinal));

        // Recorded directory segments (e.g. ../vae/ae.safetensors from a
        // folder import) are a strong fallback signal; the absolute
        // resolved path is deliberately not consulted.
        var recordedPath = (!string.IsNullOrWhiteSpace(file.RelativePath) ? file.RelativePath : file.FileName)
            .Replace('\\', '/').ToLowerInvariant();
        var segments = recordedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var directories = segments.Length > 1 ? segments[..^1] : [];

        if ((HasToken("clip") && HasToken("vision")) || HasToken("clipvision"))
            return "--clip_vision";
        if ((HasToken("vision") || HasToken("vit") || HasTokenStartingWith("vision"))
            && stem.Contains("qwen", StringComparison.Ordinal))
            return "--llm_vision";
        if (HasToken("t5") || HasToken("t5xxl") || HasToken("umt5") || HasTokenStartingWith("t5xxl"))
            return "--t5xxl";
        if (HasToken("clip") && HasToken("l"))
            return "--clip_l";
        if (HasToken("clip") && HasToken("g"))
            return "--clip_g";
        if (HasToken("vae") || HasToken("ae") || directories.Contains("vae"))
            return "--vae";
        if (stem.Contains("qwen", StringComparison.Ordinal) || HasToken("mistral"))
            return "--llm";
        return null;
    }

    private static string ResolveModelFilePath(InstalledSdModel model, SdModelFile file)
    {
        var relative = !string.IsNullOrWhiteSpace(file.RelativePath) ? file.RelativePath : file.FileName;
        // Folder-imported bundles record relatives such as
        // "..\vae\ae.safetensors" against the main file's directory;
        // GetFullPath resolves them to the real component path.
        return NormalizePath(Path.IsPathRooted(relative)
            ? relative
            : Path.Combine(model.DirectoryPath, relative));
    }

    private static string ComponentFileName(SdModelFile file) =>
        !string.IsNullOrWhiteSpace(file.FileName)
            ? file.FileName
            : Path.GetFileName(file.RelativePath ?? "");

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    internal static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    internal static async Task<SdServerSession> StartAsync(
        InstalledSdCppRuntime runtime,
        InstalledSdModel model,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var executable = runtime.ExecutablePath;
        var mainFile = MainModelPath(model);
        if (!File.Exists(executable))
            throw new InvalidOperationException($"sd-server.exe was not found at '{executable}'.");
        if (!File.Exists(mainFile))
            throw new InvalidOperationException($"The selected image model file was not found at '{mainFile}'.");

        // Fail fast on missing bundle components before paying a server
        // launch: sd-server only loads components lazily at the first job
        // (verified live on 9e2415c - a nonexistent --vae becomes ready in
        // ~0.5s, then the job fails), so without this check the user gets
        // a first-job failure instead of an immediate, exact-path error.
        foreach (var (flag, filePath) in ComponentFiles(model))
        {
            if (!File.Exists(filePath))
                throw new InvalidOperationException(
                    $"The selected image model component '{flag} {Path.GetFileName(filePath)}' was not found at '{filePath}'.");
        }

        // IMG-08/SDR-14: port-bind retry loop mirroring LlamaCppOcrService.
        // FindFreePort releases the listener before sd-server binds, so a
        // foreign process can win the race; when the process dies with a
        // bind conflict, or a 2xx capabilities answer fails the sd-server
        // identity check, dispose and retry on a fresh port (max 3 tries).
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await StartAttemptAsync(runtime, model, logger, cancellationToken);
            }
            catch (LoopbackPortUnavailableException ex) when (attempt < maxAttempts)
            {
                logger.LogWarning(
                    "The sd.cpp loopback port became unavailable; retrying with another port (attempt {Attempt} of {Max}).",
                    attempt, maxAttempts);
            }
            catch (LoopbackPortUnavailableException ex)
            {
                throw new InvalidOperationException(
                    $"The sd.cpp server could not bind a loopback port: {ex.Message} Log tail: {ex.LogTail}", ex);
            }
        }
    }

    private static async Task<SdServerSession> StartAttemptAsync(
        InstalledSdCppRuntime runtime,
        InstalledSdModel model,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var executable = runtime.ExecutablePath;
        var mainFile = MainModelPath(model);
        var port = FindFreePort();
        var apiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        // IMG-08: --api-key-file instead of --api-key in argv. Verified in
        // sd-server --help (9e2415c): "--api-key-file: file with API keys,
        // one per line (keeps them off the command line)". Residual: the
        // key file is readable by the same user for the server's lifetime
        // (deleted on session dispose), which is strictly narrower than a
        // process-listing-visible argv secret. There is no env-var option
        // in the help output.
        var apiKeyFilePath = Path.Combine(Path.GetTempPath(), $"sd-server-{Guid.NewGuid():N}.key");
        await File.WriteAllTextAsync(apiKeyFilePath, apiKey + "\n", cancellationToken);
        var logs = new ConcurrentQueue<string>();

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable) is { Length: > 0 } exeDir
                ? exeDir
                : runtime.InstallDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in BuildModelArguments(model))
            startInfo.ArgumentList.Add(argument);
        // No --backend and no -t: the installed runtime is already a
        // backend-specific build (CUDA/Vulkan/ROCm/CPU), and unverified
        // optional flags risk failing server startup outright. The
        // server defaults (thread pool sized to the machine) are used.
        startInfo.ArgumentList.Add("--listen-ip");
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add("--listen-port");
        startInfo.ArgumentList.Add(port.ToString());
        startInfo.ArgumentList.Add("--api-key-file");
        startInfo.ArgumentList.Add(apiKeyFilePath);

        SetThreadErrorMode(0x0001 | 0x8000, out _);
        if (BackendToken(runtime.Descriptor.Id) == "rocm")
            AugmentRocmPath(startInfo);
        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        var httpClient = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromMinutes(10)
        };
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        var session = new SdServerSession(process, httpClient, logs, logger, apiKeyFilePath);
        try
        {
            process.OutputDataReceived += (_, e) => AddLog(logs, e.Data);
            process.ErrorDataReceived += (_, e) => AddLog(logs, e.Data);
            if (!process.Start())
            {
                session.Dispose();
                throw new InvalidOperationException("sd-server.exe could not be started.");
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            logger.LogInformation(
                "sd.cpp server starting (backend {Backend}, model {Model}, port {Port})",
                BackendToken(runtime.Descriptor.Id), Path.GetFileName(mainFile), port);

            var readiness = await WaitForReadyAsync(httpClient, process, logs, cancellationToken);
            if (readiness.PortUnavailable)
            {
                session.Dispose();
                throw new LoopbackPortUnavailableException(
                    "The service answering /sdcpp/v1/capabilities was not this sd-server (port taken by another process, or the server exited on bind).",
                    logs.ToArray());
            }

            if (!readiness.Ready)
            {
                try { process.WaitForExit(2000); } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
                var reason = process.HasExited
                    ? $"exited with code {SafeExitCode(process)}"
                    : $"did not become ready within {ReadinessTimeout.TotalMinutes:0} minutes";
                var tail = session.LogTail;
                if (string.IsNullOrWhiteSpace(tail))
                    tail = "(no server log output captured)";
                session.Dispose();
                throw new InvalidOperationException(
                    $"The sd.cpp server {reason} before becoming ready. Log tail: {tail}");
            }

            // IMG-06: keep the backend the server reported about itself;
            // the engine uses it for ActualProvider instead of guessing
            // from the runtime descriptor.
            session.SetReportedBackend(readiness.Backend);
            session.SetSupportsProjPreview(readiness.SupportsProjPreview);
            logger.LogInformation(
                "sd.cpp server is ready (backend {Backend}, reported backend {ReportedBackend}, model {Model})",
                BackendToken(runtime.Descriptor.Id), session.ReportedBackend ?? "unknown", Path.GetFileName(mainFile));
            return session;
        }
        catch (OperationCanceledException)
        {
            session.Dispose();
            throw;
        }
        catch (LoopbackPortUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            var tail = session.LogTail;
            if (string.IsNullOrWhiteSpace(tail))
                tail = "(no server log output captured)";
            session.Dispose();
            throw new InvalidOperationException(
                $"Failed to start the sd.cpp server: {ex.Message} Log tail: {tail}", ex);
        }
    }

    private readonly record struct ReadinessResult(bool Ready, string? Backend, bool PortUnavailable, bool SupportsProjPreview);

    /// <summary>
    /// Readiness is a 2xx from GET /sdcpp/v1/capabilities with our
    /// per-launch Bearer key whose body passes the sd-server identity
    /// check (IsSdCapabilitiesBody), with the process still alive. A 401
    /// is not accepted - the key is ours, so 401 means a foreign service
    /// or a still-loading server; polling continues until the deadline.
    /// A 2xx body that fails the identity check, or a bind conflict in
    /// the server logs, reports PortUnavailable so the caller retries on
    /// a fresh port (mirrors the llama.cpp pattern).
    /// </summary>
    private static async Task<ReadinessResult> WaitForReadyAsync(
        HttpClient httpClient, Process process, ConcurrentQueue<string> logs, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + ReadinessTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
                return new ReadinessResult(false, null, LooksLikePortConflict(logs), false);
            try
            {
                using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                pollCts.CancelAfter(TimeSpan.FromSeconds(5));
                using var response = await httpClient.GetAsync("/sdcpp/v1/capabilities", pollCts.Token);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(pollCts.Token);
                    if (IsSdCapabilitiesBody(body, out var backend, out var supportsProj))
                    {
                        if (process.HasExited)
                            return new ReadinessResult(false, null, true, false);
                        return new ReadinessResult(true, backend, false, supportsProj);
                    }

                    return new ReadinessResult(false, null, true, false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
            {
                // Per-poll timeout, connection refused while the server is
                // still binding/loading the model, or a reset socket: keep polling.
            }
            await Task.Delay(ReadinessPollInterval, cancellationToken);
        }
        return new ReadinessResult(false, null, false, false);
    }

    /// <summary>
    /// Identity check for a capabilities body (IMG-08/SDR-14): a JSON object
    /// that is recognisably an sd-server capabilities document - it carries
    /// the "supported_modes" + "current_mode" pair the sd.cpp server emits,
    /// or an sdcpp/stable-diffusion marker in a key or shallow string value.
    /// Also extracts the server-reported backend token (IMG-06) when one is
    /// present under a backend/runtime/device key; null when not reported.
    /// </summary>
    internal static bool IsSdCapabilitiesBody(string? body, out string? reportedBackend) =>
        IsSdCapabilitiesBody(body, out reportedBackend, out _);

    private static bool HasProjPreview(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "preview_modes", StringComparison.OrdinalIgnoreCase) ||
                property.Value.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var mode in property.Value.EnumerateArray())
            {
                if (mode.ValueKind == JsonValueKind.String &&
                    string.Equals(mode.GetString(), "proj", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    internal static bool IsSdCapabilitiesBody(string? body, out string? reportedBackend, out bool supportsProjPreview)
    {
        reportedBackend = null;
        supportsProjPreview = false;
        if (string.IsNullOrWhiteSpace(body))
            return false;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            var sdShape = HasPropertyIgnoreCase(root, "supported_modes")
                && HasPropertyIgnoreCase(root, "current_mode");
            if (!sdShape && !ContainsSdMarker(root, 0))
                return false;
            reportedBackend = FindReportedBackend(root, 0);
            supportsProjPreview = HasProjPreview(root);
            return true;
        }
    }

    private static bool HasPropertyIgnoreCase(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool ContainsSdMarker(JsonElement element, int depth)
    {
        if (depth > 3)
            return false;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.Contains("sdcpp", StringComparison.OrdinalIgnoreCase)
                        || property.Name.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
                        || ContainsSdMarker(property.Value, depth + 1))
                        return true;
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsSdMarker(item, depth + 1))
                        return true;
                }
                return false;
            case JsonValueKind.String:
                var text = element.GetString() ?? "";
                return text.Contains("sdcpp", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("stable_diffusion", StringComparison.OrdinalIgnoreCase);
            default:
                return false;
        }
    }

    private static string? FindReportedBackend(JsonElement element, int depth)
    {
        if (depth > 4)
            return null;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "backend", "runtime", "device" })
            {
                if (TryPropertyIgnoreCase(element, key, out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    var normalized = NormalizeReportedBackend(value.GetString());
                    if (normalized is not null)
                        return normalized;
                }
            }

            foreach (var key in new[] { "backends", "devices" })
            {
                if (TryPropertyIgnoreCase(element, key, out var value)
                    && value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var normalized = NormalizeReportedBackend(item.GetString());
                            if (normalized is not null)
                                return normalized;
                        }
                    }
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                var nested = FindReportedBackend(property.Value, depth + 1);
                if (nested is not null)
                    return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindReportedBackend(item, depth + 1);
                if (nested is not null)
                    return nested;
            }
        }
        return null;
    }

    private static bool TryPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Normalizes a server-reported backend/device string ("vulkan0",
    /// "cuda1", "diffusion=vulkan0,clip=cpu", "Vulkan (AMD ...)", "cpu")
    /// to a plain family token ("vulkan", "cuda", "rocm", "cpu", ...), or
    /// null when the value names no known family - callers report that as
    /// unknown rather than guessing (IMG-06).
    /// </summary>
    internal static string? NormalizeReportedBackend(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.Trim().ToLowerInvariant();
        if (text.Contains('='))
        {
            string? assignment = null;
            foreach (var segment in text.Split(','))
            {
                var trimmed = segment.Trim();
                if (assignment is null && trimmed.Contains('='))
                    assignment = trimmed;
                if (trimmed.StartsWith("diffusion=", StringComparison.Ordinal))
                {
                    assignment = trimmed;
                    break;
                }
            }
            if (assignment is not null)
                text = assignment[(assignment.IndexOf('=') + 1)..].Trim();
        }

        var token = text.Split(new[] { ' ', '(', ')', ';', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "";
        while (token.Length > 0 && char.IsDigit(token[^1]))
            token = token[..^1];
        token = token.Trim('-', '_');
        if (token.Length == 0)
            return null;
        if (token.StartsWith("cuda", StringComparison.Ordinal)) return "cuda";
        if (token.StartsWith("vulkan", StringComparison.Ordinal)) return "vulkan";
        if (token.StartsWith("hip", StringComparison.Ordinal)
            || token.StartsWith("rocm", StringComparison.Ordinal)) return "rocm";
        if (token.StartsWith("cpu", StringComparison.Ordinal)) return "cpu";
        if (token.StartsWith("metal", StringComparison.Ordinal)) return "metal";
        if (token.StartsWith("sycl", StringComparison.Ordinal)) return "sycl";
        return null;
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

    private sealed class LoopbackPortUnavailableException(string message, IReadOnlyList<string> logs)
        : Exception(message)
    {
        public string LogTail => string.Join(Environment.NewLine, logs);
    }

    /// <summary>
    /// Cancellation of one server job, awaited by the engine before the
    /// session lease is released (IMG-07). Runs with its own 10-second
    /// timeout (never the caller's already-cancelled token), never throws,
    /// and never kills the server. Returns true only when the server
    /// confirmed the cancellation with a 2xx; false means the job may
    /// still be running on the warm server, so the engine must evict the
    /// session instead of reusing it for the next job.
    /// </summary>
    internal async Task<bool> TryCancelJobAsync(string jobId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(jobId))
            return false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"/sdcpp/v1/jobs/{Uri.EscapeDataString(jobId)}/cancel");
            using var response = await _httpClient.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "sd.cpp server did not confirm cancellation of job {JobId} (HTTP {StatusCode}); server left running",
                    jobId, (int)response.StatusCode);
                return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug(
                "Cancellation request for sd.cpp job {JobId} timed out; server left running", jobId);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not cancel sd.cpp job {JobId}; server left running", jobId);
            return false;
        }
    }

    private static void AddLog(ConcurrentQueue<string> logs, string? line)
    {
        if (line is null)
            return;
        logs.Enqueue(line);
        while (logs.Count > MaxLogLines)
            logs.TryDequeue(out _);
    }

    private static string SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode.ToString();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return "unknown";
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not stop the sd.cpp server process");
        }

        try
        {
            _process.WaitForExit(5000);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not wait for the sd.cpp server to exit");
        }

        try
        {
            _process.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not dispose the sd.cpp server process handle");
        }

        try
        {
            _httpClient.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not dispose the sd.cpp HTTP client");
        }

        // IMG-08: the per-launch API key lives in this file (never in argv);
        // remove it with the session so the secret does not outlive the server.
        if (_apiKeyFilePath is not null)
        {
            try
            {
                if (File.Exists(_apiKeyFilePath))
                    File.Delete(_apiKeyFilePath);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not delete the sd.cpp API key file");
            }
        }
    }
}

/// <summary>
/// Owns the single warm SdServerSession for the engine. Acquisition is a
/// lease on a one-permit gate: the caller holds the gate from AcquireAsync
/// until Release, so session switches (start/dispose/switch-model) never
/// overlap and generations against the server are serialized even when
/// the engine is called directly without the JobService generation slot.
/// The reference count guards idle disposal: when it reaches zero a
/// 5-minute timer starts, a new acquisition cancels it, and a key change
/// disposes the old session only at refcount zero. Because the gate is
/// held for the whole lease, a caller with a different key queues on the
/// gate until the current holder releases; same-key callers then reuse
/// the warm server instead of starting a second one. Releasing a session
/// that is not current is logged and still frees the gate.
/// </summary>
internal sealed class SdServerSessionManager : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger _logger;
    private SdServerSession? _current;
    private string? _currentKey;
    private int _refCount;
    private bool _evictOnRelease;
    private Timer? _idleTimer;
    private bool _disposed;

    public SdServerSessionManager(ILogger logger)
    {
        _logger = logger;
    }

    public async Task<SdServerSession> AcquireAsync(
        string key,
        Func<CancellationToken, Task<SdServerSession>> startAsync,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        SdServerSession? displaced = null;
        try
        {
            lock (_sync)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(SdServerSessionManager));
                _idleTimer?.Dispose();
                _idleTimer = null;
                if (_current is not null
                    && string.Equals(_currentKey, key, StringComparison.Ordinal)
                    && !_current.HasExited)
                {
                    _refCount++;
                    // Gate ownership transfers to the caller; Release frees it.
                    return _current;
                }
                if (_current is not null)
                {
                    displaced = _current;
                    _current = null;
                    _currentKey = null;
                    _refCount = 0;
                }
            }

            displaced?.Dispose();
            var started = await startAsync(cancellationToken);
            lock (_sync)
            {
                if (_disposed)
                {
                    displaced = started;
                    _current = null;
                    _currentKey = null;
                    _refCount = 0;
                }
                else
                {
                    _current = started;
                    _currentKey = key;
                    _refCount = 1;
                    _evictOnRelease = false;
                    return started;
                }
            }
            displaced?.Dispose();
            throw new ObjectDisposedException(nameof(SdServerSessionManager));
        }
        catch
        {
            try
            {
                _gate.Release();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SemaphoreFullException)
            {
                _logger.LogWarning(ex, "Could not release the sd.cpp session gate after a failed acquisition");
            }
            throw;
        }
    }

    /// <summary>
    /// Marks the current session for disposal instead of warm reuse when
    /// its lease is released (IMG-07: the server did not confirm cancelling
    /// the previous job, so it may still be running on this server).
    /// No-op for a stale/non-current session.
    /// </summary>
    public void Evict(SdServerSession? session)
    {
        lock (_sync)
        {
            if (session is not null && ReferenceEquals(session, _current))
                _evictOnRelease = true;
        }
    }

    public void Release(SdServerSession? session)
    {
        var stale = false;
        var releaseGate = true;
        SdServerSession? retireOnLastRelease = null;
        SdServerSession? retireEvicted = null;
        var disposeGate = false;
        lock (_sync)
        {
            if (session is not null && ReferenceEquals(session, _current))
            {
                if (_refCount == 0)
                {
                    // IMG-04: double release of an already-returned lease.
                    // Do not touch the gate (another caller may hold it now)
                    // or the idle timer.
                    stale = true;
                    releaseGate = false;
                }
                else
                {
                    _refCount--;
                    if (_refCount == 0)
                    {
                        if (_disposed)
                        {
                            // IMG-04: disposal was deferred while leased; this
                            // was the last lease, so retire session + gate now.
                            retireOnLastRelease = _current;
                            _current = null;
                            _currentKey = null;
                            _evictOnRelease = false;
                            disposeGate = true;
                        }
                        else if (_evictOnRelease)
                        {
                            // IMG-07: unconfirmed job cancellation - dispose
                            // the warm server instead of reusing it while the
                            // previous job may still be running. The gate
                            // itself stays alive for the next acquisition.
                            retireEvicted = _current;
                            _current = null;
                            _currentKey = null;
                            _evictOnRelease = false;
                        }
                        else
                        {
                            var captured = _current;
                            _idleTimer?.Dispose();
                            _idleTimer = new Timer(OnIdleTimer, captured, IdleTimeout, Timeout.InfiniteTimeSpan);
                        }
                    }
                }
            }
            else
            {
                // IMG-04: a stale/non-current release must not corrupt the
                // current session's refcount or idle timer; it only frees the
                // gate matched to its own acquisition.
                stale = true;
            }
        }

        retireOnLastRelease?.Dispose();
        retireEvicted?.Dispose();
        if (disposeGate)
        {
            try { _gate.Dispose(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not dispose the sd.cpp session gate"); }
            return;
        }
        if (stale && releaseGate)
            _logger.LogWarning("Released an sd.cpp session that is not the current warm session; freeing the session gate anyway");
        if (!releaseGate) return;
        try
        {
            _gate.Release();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SemaphoreFullException)
        {
            _logger.LogWarning(ex, "Could not release the sd.cpp session gate");
        }
    }

    private void OnIdleTimer(object? state)
    {
        SdServerSession? expired = null;
        Timer? fired = null;
        lock (_sync)
        {
            if (_disposed || _current is null || _refCount != 0 || !ReferenceEquals(_current, state))
                return;
            expired = _current;
            fired = _idleTimer;
            _current = null;
            _currentKey = null;
            _idleTimer = null;
        }
        fired?.Dispose();
        expired.Dispose();
    }

    public void Dispose()
    {
        SdServerSession? retireNow = null;
        var disposeGateNow = false;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _idleTimer?.Dispose();
            _idleTimer = null;
            if (_refCount == 0)
            {
                retireNow = _current;
                _current = null;
                _currentKey = null;
                disposeGateNow = true;
            }
            // IMG-04: while a generation lease is outstanding the session
            // (and gate) stay alive; Release retires them when the last
            // lease returns, instead of killing the server mid-generation.
        }
        retireNow?.Dispose();
        if (disposeGateNow)
        {
            try
            {
                _gate.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not dispose the sd.cpp session gate");
            }
        }
    }
}

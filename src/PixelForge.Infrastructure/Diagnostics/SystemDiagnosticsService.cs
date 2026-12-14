using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Diagnostics;

public sealed class SystemDiagnosticsService : IDiagnosticsService
{
    private readonly ICapabilityRegistry _registry;
    private readonly IModelManager _models;
    private readonly IAppPaths _paths;
    private readonly ISettingsService _settings;
    private readonly IGpuMemoryService _gpuMemory;

    public SystemDiagnosticsService(ICapabilityRegistry registry, IModelManager models, IAppPaths paths,
        ISettingsService settings, IGpuMemoryService gpuMemory)
    {
        _registry = registry;
        _models = models;
        _paths = paths;
        _settings = settings;
        _gpuMemory = gpuMemory;
    }

    public async Task<SystemDiagnostics> BuildAsync(CancellationToken cancellationToken = default)
    {
        await _registry.InitializeAsync(cancellationToken);
        return await Task.Run(async () =>
        {
            var cpu = QueryFirst("Win32_Processor", "Name", "NumberOfLogicalProcessors");
            var system = QueryFirst("Win32_ComputerSystem", "TotalPhysicalMemory");
            var gpus = await QueryGpusAsync(cancellationToken);
            var engines = _registry.Engines.Select(e => new EngineStatusInfo
            {
                EngineId = e.EngineId,
                DisplayName = e.DisplayName,
                IsAvailable = e.IsAvailable,
                Version = e.Version,
                StatusText = e.IsAvailable ? "Ready" : "Unavailable",
                Error = e.Error,
                Details = BuildEngineDetails(e)
            }).ToList();

            var videoCodecs = _registry.Engines.Where(e => e.IsAvailable).SelectMany(e => e.VideoCodecs)
                .Where(c => c.IsAvailable).Select(c => c.DisplayName).Distinct().OrderBy(s => s).ToList();
            var audioCodecs = _registry.Engines.Where(e => e.IsAvailable).SelectMany(e => e.AudioCodecs)
                .Where(c => c.IsAvailable).Select(c => c.DisplayName).Distinct().OrderBy(s => s).ToList();
            var formats = _registry.ImageOutputFormats.Select(f => f.NormalizedExtension)
                .Distinct().OrderBy(s => s).ToList();

            var upscaleEngine = _registry.GetEngine(EngineIds.Upscaling);
            return new SystemDiagnostics
            {
                AppVersion = GetAppVersion(),
                OperatingSystem = $"{RuntimeInformation.OSDescription} ({Environment.OSVersion.Version})",
                Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                CpuName = cpu.GetValueOrDefault("Name") ?? "Unknown CPU",
                LogicalCoreCount = int.TryParse(cpu.GetValueOrDefault("NumberOfLogicalProcessors"), out var cores) ? cores : Environment.ProcessorCount,
                TotalMemoryBytes = long.TryParse(system.GetValueOrDefault("TotalPhysicalMemory"), out var memory) ? memory : 0,
                Gpus = gpus,
                Engines = engines,
                ExecutionProviders = _registry.ExecutionProviders,
                InstalledModels = _models.InstalledModels,
                AvailableVideoCodecs = videoCodecs,
                AvailableAudioCodecs = audioCodecs,
                AvailableImageFormats = formats,
                SettingsPath = _paths.SettingsFile,
                DatabasePath = _paths.DatabaseFile,
                LogsPath = _paths.LogsDirectory,
                ModelDirectory = _models.ModelDirectory,
                TempDirectory = _settings.Settings.Processing.TempDirectory,
                AiRuntimeVersion = upscaleEngine?.Version
            };
        }, cancellationToken);
    }

    public async Task<string> BuildReportAsync(CancellationToken cancellationToken = default)
    {
        var diagnostics = await BuildAsync(cancellationToken);
        return BuildReport(diagnostics);
    }

    public Task<string> BuildReportAsync(SystemDiagnostics diagnostics, CancellationToken cancellationToken = default) =>
        Task.FromResult(BuildReport(diagnostics));

    private string BuildReport(SystemDiagnostics d)
    {
        var sb = new StringBuilder();
        sb.AppendLine("PixelForge diagnostics");
        sb.AppendLine("=====================");
        sb.AppendLine($"App version:        {d.AppVersion}");
        sb.AppendLine($"Operating system:   {d.OperatingSystem}");
        sb.AppendLine($"Architecture:       {d.Architecture}");
        sb.AppendLine($"CPU:                {d.CpuName} ({d.LogicalCoreCount} logical cores)");
        sb.AppendLine($"Memory:             {d.TotalMemoryBytes / 1024d / 1024 / 1024:0.0} GB");
        foreach (var gpu in d.Gpus)
        {
            // B13: AdapterRAM is a 32-bit CIM property; values at/above 2 GiB
            // may wrap/clamp rather than report the true VRAM (no uint64
            // equivalent exists in Win32_VideoController via WMI), so flag them.
            var memoryNote = gpu.AdapterMemoryBytes is >= 0x8000_0000L && !gpu.MemoryIsExact ? " (>=4 GB, truncated)" : "";
            sb.AppendLine($"GPU:                {gpu.Name} · driver {gpu.DriverVersion ?? "unknown"} · {gpu.AdapterMemoryBytes / 1024d / 1024 / 1024:0.0} GB reported{memoryNote}");
        }
        sb.AppendLine();
        sb.AppendLine("Engines");
        foreach (var e in d.Engines)
        {
            sb.AppendLine($"  {e.DisplayName} [{e.EngineId}] {e.Version} — {(e.IsAvailable ? "READY" : "UNAVAILABLE")}");
            if (!string.IsNullOrWhiteSpace(e.Error)) sb.AppendLine($"    Error: {e.Error}");
            foreach (var detail in e.Details) sb.AppendLine($"    {detail}");
        }

        sb.AppendLine();
        sb.AppendLine("AI execution providers");
        foreach (var p in d.ExecutionProviders)
            sb.AppendLine($"  {p.DisplayName} — {(p.IsAvailable ? "available" : "unavailable")} {(p.DeviceName is null ? "" : $"({p.DeviceName})")}");

        sb.AppendLine();
        sb.AppendLine("Installed models");
        if (d.InstalledModels.Count == 0) sb.AppendLine("  None");
        foreach (var m in d.InstalledModels)
            sb.AppendLine($"  {m.Descriptor.Name} {m.Descriptor.Version} — {(m.IsValid ? "valid" : "INVALID")} — {m.FilePath}");

        sb.AppendLine();
        sb.AppendLine($"Video codecs ({d.AvailableVideoCodecs.Count}): {string.Join(", ", d.AvailableVideoCodecs)}");
        sb.AppendLine($"Audio codecs ({d.AvailableAudioCodecs.Count}): {string.Join(", ", d.AvailableAudioCodecs)}");
        sb.AppendLine($"Image output formats ({d.AvailableImageFormats.Count}): {string.Join(", ", d.AvailableImageFormats)}");
        sb.AppendLine();
        sb.AppendLine($"Settings:  {d.SettingsPath}");
        sb.AppendLine($"Database:  {d.DatabasePath}");
        sb.AppendLine($"Logs:      {d.LogsPath}");
        sb.AppendLine($"Models:    {d.ModelDirectory}");
        sb.AppendLine($"Temp:      {d.TempDirectory}");
        // Reports are meant to be shared (B10): redact absolute local paths
        // (username/profile, data/model/log/temp roots) from the whole report
        // text, preserving file names and structure. The live log file is
        // deliberately not redacted (local debugging value; see FileLogger).
        return RedactReport(sb.ToString(), d);
    }

    // B10: shareable-report redaction. Replaces, in priority order, the user
    // profile/home prefix with %USERPROFILE%, then PixelForge data-dir roots
    // with %PIXELFORGE_DATA_DIR%, then model/log/temp roots with their own
    // placeholders. File names and the remaining structure are preserved.
    // Applied only to BuildReport output, never to the live log file or to
    // the SystemDiagnostics model returned by BuildAsync.
    private string RedactReport(string report, SystemDiagnostics d)
    {
        var replacements = new List<(string Root, string Placeholder)>();

        void Add(string? root, string placeholder)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            var trimmed = root.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // Skip drive/filesystem roots and very short prefixes: replacing
            // them would corrupt unrelated paths.
            if (trimmed.Length <= 3) return;
            foreach (var variant in new[]
                     {
                         trimmed,
                         trimmed.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     })
            {
                var exists = false;
                foreach (var existing in replacements)
                {
                    if (string.Equals(existing.Root, variant, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists) replacements.Add((variant, placeholder));
            }
        }

        // INFRA-23: data-dir roots are replaced BEFORE %USERPROFILE% so the
        // common "...\AppData\Local\PixelForge\..." paths become
        // %PIXELFORGE_DATA_DIR%\... instead of leaking the subpath structure.
        Add(SafeGet(() => _paths.RootDirectory), "%PIXELFORGE_DATA_DIR%");
        Add(SafeGet(() => Path.GetDirectoryName(d.SettingsPath)), "%PIXELFORGE_DATA_DIR%");
        Add(SafeGet(() => Path.GetDirectoryName(d.DatabasePath)), "%PIXELFORGE_DATA_DIR%");
        Add(SafeGet(() => Path.GetDirectoryName(d.LogsPath)), "%PIXELFORGE_DATA_DIR%");
        Add(SafeGet(() => Path.GetDirectoryName(_paths.SettingsFile)), "%PIXELFORGE_DATA_DIR%");
        Add(SafeGet(() => Path.GetDirectoryName(_paths.DatabaseFile)), "%PIXELFORGE_DATA_DIR%");
        Add(SafeGet(() => Path.GetDirectoryName(_paths.LogsDirectory)), "%PIXELFORGE_DATA_DIR%");
        Add(SafeGet(() =>
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(local) ? null : Path.Combine(local, "PixelForge");
        }), "%PIXELFORGE_DATA_DIR%");
        // INFRA-23: install directory (engine errors often embed it).
        Add(SafeGet(() => AppContext.BaseDirectory), "%APP_DIR%");

        Add(SafeGet(() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), "%USERPROFILE%");
        Add(SafeGet(() => Environment.GetEnvironmentVariable("USERPROFILE")), "%USERPROFILE%");
        Add(SafeGet(() => Environment.GetEnvironmentVariable("HOME")), "%USERPROFILE%");

        Add(SafeGet(() => d.ModelDirectory), "%MODEL_DIR%");
        Add(SafeGet(() => _models.ModelDirectory), "%MODEL_DIR%");
        Add(SafeGet(() => d.LogsPath), "%LOGS_DIR%");
        Add(SafeGet(() => _paths.LogsDirectory), "%LOGS_DIR%");
        Add(SafeGet(() => d.TempDirectory), "%TEMP_DIR%");
        Add(SafeGet(() => _settings.Settings.Processing.TempDirectory), "%TEMP_DIR%");

        var redacted = report;
        foreach (var (root, placeholder) in replacements)
        {
            try
            {
                redacted = ReplacePathPrefix(redacted, root, placeholder);
            }
            catch
            {
                // Best-effort: skip this root rather than failing the report.
            }
        }

        return ScrubAbsolutePaths(redacted);
    }

    // INFRA-23 fallback: any absolute Windows path that survived the known
    // roots (engine error text, out-of-root model FilePaths) is reduced to
    // its file name under a placeholder, so shared reports leak no local
    // directory structure or username.
    private static string ScrubAbsolutePaths(string text)
    {
        var builder = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            var start = FindAbsolutePathStart(text, index);
            if (start < 0)
            {
                builder.Append(text, index, text.Length - index);
                break;
            }

            var end = start;
            while (end < text.Length && IsPathChar(text[end])) end++;
            var path = text[start..end];
            var fileName = Path.GetFileName(path.TrimEnd('.', ' '));
            builder.Append(text, index, start - index);
            builder.Append("%PATH%");
            if (!string.IsNullOrEmpty(fileName))
            {
                builder.Append(Path.DirectorySeparatorChar);
                builder.Append(fileName);
            }
            // Preserve a trailing sentence period consumed as part of the token.
            if (end > start && text[end - 1] == '.') builder.Append('.');
            index = end;
        }

        return builder.ToString();
    }

    private static int FindAbsolutePathStart(string text, int from)
    {
        for (var i = from; i + 2 < text.Length; i++)
        {
            if (char.IsLetter(text[i]) && text[i + 1] == ':' && text[i + 2] is '\\' or '/')
                return i;
            // UNC path
            if (text[i] is '\\' && i + 1 < text.Length && text[i + 1] is '\\' or '/')
                return i;
        }

        return -1;
    }

    private static bool IsPathChar(char ch) =>
        !(char.IsWhiteSpace(ch) || ch is '"' or '\'' or '<' or '>' or '|' or ',' or ';' or ')' or ']' or '(' or '[');

    private static string? SafeGet(Func<string?> value)
    {
        try
        {
            return value();
        }
        catch
        {
            return null;
        }
    }

    private static string ReplacePathPrefix(string text, string root, string placeholder)
    {
        if (text.Length == 0 || root.Length == 0) return text;
        var builder = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            var match = text.IndexOf(root, index, StringComparison.OrdinalIgnoreCase);
            if (match < 0)
            {
                builder.Append(text, index, text.Length - index);
                break;
            }

            var after = match + root.Length;
            var boundaryOk = after >= text.Length || IsPathBoundary(text[after]);
            if (!boundaryOk)
            {
                builder.Append(text, index, match + 1 - index);
                index = match + 1;
                continue;
            }

            builder.Append(text, index, match - index);
            builder.Append(placeholder);
            index = after;
        }

        return builder.ToString();
    }

    private static bool IsPathBoundary(char ch) =>
        ch is '\\' or '/' or '"' or '\'' or ' ' or '\t' or '\r' or '\n' or ',' or ';' or ')' or ']' or ':' or '.';

    private static List<string> BuildEngineDetails(EngineCapability e)
    {
        var details = new List<string>();
        var read = e.Formats.Where(f => f.CanRead).Select(f => f.NormalizedExtension).Distinct().ToList();
        var write = e.Formats.Where(f => f.CanWrite).Select(f => f.NormalizedExtension).Distinct().ToList();
        if (read.Count > 0) details.Add($"Read: {string.Join(" ", read)}");
        if (write.Count > 0) details.Add($"Write: {string.Join(" ", write)}");
        var hardware = e.VideoCodecs.Where(c => c.IsAvailable).SelectMany(c => c.Encoders)
            .Where(x => x.IsHardware && x.IsAvailable).Select(x => x.Id).Distinct().ToList();
        if (hardware.Count > 0) details.Add($"Hardware encoders: {string.Join(", ", hardware)}");
        return details;
    }

    private static Dictionary<string, string> QueryFirst(string wmiClass, params string[] properties)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT {string.Join(",", properties)} FROM {wmiClass}");
            // INFRA-22: dispose the collection and each object so COM
            // references are released deterministically, not at finalization.
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var item = obj;
                foreach (var property in properties)
                {
                    var value = obj[property]?.ToString();
                    if (!string.IsNullOrWhiteSpace(value)) result[property] = value;
                }

                break;
            }
        }
        catch
        {
            // WMI is best-effort.
        }

        return result;
    }

    private async Task<List<GpuInfo>> QueryGpusAsync(CancellationToken cancellationToken)
    {
        var result = new List<GpuInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, DriverVersion, AdapterRAM, AdapterCompatibility FROM Win32_VideoController");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using var item = obj;
                var name = obj["Name"]?.ToString() ?? "GPU";
                // B13: Win32_VideoController.AdapterRAM is a 32-bit CIM uint32
                // and there is no uint64 VRAM property in this WMI class to
                // switch to, so values above 4 GB wrap/clamp at the source.
                // Interpret a signed rendering as its uint32 bit pattern, and
                // let BuildReport flag >= 2 GiB values as truncated (see there).
                long? memory = ParseAdapterRam(obj["AdapterRAM"]);
                result.Add(new GpuInfo
                {
                    Name = name,
                    DriverVersion = obj["DriverVersion"]?.ToString(),
                    AdapterMemoryBytes = memory,
                    Vendor = obj["AdapterCompatibility"]?.ToString()
                });
            }
        }
        catch
        {
            // WMI is best-effort.
        }

        // DXGI reports true 64-bit dedicated memory; WMI AdapterRAM is a
        // 32-bit property that wraps/clamps at 4 GB (a 16 GB card reads as
        // ~4 GB). Prefer DXGI where the adapter name matches.
        try
        {
            var dxgi = await _gpuMemory.GetAllAsync(cancellationToken);
            for (var i = 0; i < result.Count; i++)
            {
                var match = dxgi.FirstOrDefault(d => GpuNamesMatch(d.AdapterName, result[i].Name));
                if (match is not null && match.DedicatedBytes > 0)
                    result[i] = result[i] with { AdapterMemoryBytes = match.DedicatedBytes, MemoryIsExact = true };
            }
        }
        catch
        {
            // DXGI is best-effort; WMI values remain.
        }

        return result;
    }

    private static bool GpuNamesMatch(string? dxgiName, string? wmiName)
    {
        if (string.IsNullOrWhiteSpace(dxgiName) || string.IsNullOrWhiteSpace(wmiName)) return false;
        static string Norm(string s) => s.ToLowerInvariant()
            .Replace("(tm)", "").Replace("(r)", "").Replace(" ", "").Replace("-", "").Replace("_", "");
        var a = Norm(dxgiName);
        var b = Norm(wmiName);
        return a == b || a.Contains(b) || b.Contains(a);
    }

    private static long? ParseAdapterRam(object? value)
    {
        try
        {
            switch (value)
            {
                case uint u:
                    return u;
                case ulong ul:
                    return ul <= long.MaxValue ? (long)ul : null;
                case int i:
                    return unchecked((uint)i);
                case long l:
                    return l >= 0 ? l : unchecked((uint)l);
                case short s:
                    return s >= 0 ? (long)s : unchecked((uint)(int)s);
                case null:
                    return null;
                default:
                    var text = value.ToString();
                    if (!long.TryParse(text, out var ram)) return null;
                    return ram >= 0 ? ram : unchecked((uint)ram);
            }
        }
        catch
        {
            return null;
        }
    }

    private static string GetAppVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(SystemDiagnosticsService).Assembly;
        var version = assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        return version;
    }
}

using Microsoft.Extensions.Logging;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Models;

public enum LlamaCppRuntimeUpgradeOutcome
{
    NotNeeded,
    AlreadyCurrent,
    Updated,
    Failed,
    Cancelled
}

public sealed record LlamaCppRuntimeUpgradeResult
{
    public required LlamaCppRuntimeUpgradeOutcome Outcome { get; init; }
    public InstalledLlamaCppRuntime? Runtime { get; init; }
    public string? Error { get; init; }
    public string? Details { get; init; }
}

/// <summary>
/// Detects an older llama.cpp runtime left in the user profile by a previous
/// PixelForge build and replaces it with the runtime required by this build.
/// The migration downloads the current verified package instead of reusing an
/// old binary, then removes the superseded directory.
/// </summary>
public sealed class LlamaCppRuntimeUpgradeService
{
    private readonly ILlamaCppRuntimeManager _runtime;
    private readonly ILogger<LlamaCppRuntimeUpgradeService> _logger;

    public LlamaCppRuntimeUpgradeService(ILlamaCppRuntimeManager runtime,
        ILogger<LlamaCppRuntimeUpgradeService> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    public string RuntimeId => LlamaCppRuntimeCatalog.Vulkan.Id;

    public async Task<LlamaCppRuntimeUpgradeResult> UpgradeAsync(
        IProgress<LlamaCppDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _runtime.InitializeAsync(cancellationToken);
        SweepStaleStagingArtifacts();
        if (_runtime.GetInstalled(RuntimeId) is { IsValid: true } installed)
        {
            DeleteLegacyRuntimes();
            return new LlamaCppRuntimeUpgradeResult
            {
                Outcome = LlamaCppRuntimeUpgradeOutcome.AlreadyCurrent,
                Runtime = installed
            };
        }

        var legacy = FindLegacyRuntimeDirectory();
        if (legacy is null)
            return new LlamaCppRuntimeUpgradeResult { Outcome = LlamaCppRuntimeUpgradeOutcome.NotNeeded };

        _logger.LogInformation("Upgrading llama.cpp runtime from {Legacy} to {Current}",
            Path.GetFileName(legacy), RuntimeId);
        var result = await _runtime.DownloadAsync(RuntimeId, progress, cancellationToken);
        if (!result.Success)
        {
            if (cancellationToken.IsCancellationRequested)
                return new LlamaCppRuntimeUpgradeResult
                {
                    Outcome = LlamaCppRuntimeUpgradeOutcome.Cancelled,
                    Error = "The runtime upgrade was cancelled."
                };

            _logger.LogWarning("llama.cpp runtime upgrade failed: {Error}", result.Error);
            return new LlamaCppRuntimeUpgradeResult
            {
                Outcome = LlamaCppRuntimeUpgradeOutcome.Failed,
                Error = result.Error ?? "The llama.cpp runtime could not be updated.",
                Details = result.Details
            };
        }

        // Remove every superseded directory, not only the one that triggered
        // the upgrade, so multiple stale versions do not accumulate.
        DeleteLegacyRuntimes();
        return new LlamaCppRuntimeUpgradeResult
        {
            Outcome = LlamaCppRuntimeUpgradeOutcome.Updated,
            Runtime = result.Runtime
        };
    }

    public string? FindLegacyRuntimeDirectory()
    {
        var root = _runtime.RuntimeDirectory;
        if (!Directory.Exists(root)) return null;

        try
        {
            // Snapshot first (B5): deleting while enumerating a live
            // directory can skip entries or abort the sweep.
            var snapshot = Directory.GetDirectories(root);
            var legacy = snapshot
                .Where(IsManagedLegacyRuntime)
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (legacy is not null) return legacy;

            // Pre-manifest install in the current directory name: the
            // runtime manager never trusts it, so route it through the
            // same re-download/repair upgrade path instead of silently
            // keeping an unusable runtime. (Post-fix installs always
            // carry runtime-hashes.json, so this fires only once.)
            var current = Path.Combine(root, LlamaCppRuntimeCatalog.Vulkan.InstallDirectoryName);
            if (Directory.Exists(current) &&
                File.Exists(Path.Combine(current, LlamaCppRuntimeCatalog.Vulkan.ExecutableRelativePath)) &&
                !RuntimeIntegrityManifest.Exists(current))
                return current;

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not inspect legacy llama.cpp runtimes");
            return null;
        }
    }

    // SDR-20: the upgrade sweep also clears stale staging/download
    // artifacts (the runtime manager's own startup reconciliation runs
    // first; this keeps the upgrade path self-contained). .backup
    // directories are left alone here - only the manager restores a
    // manifest-valid backup, so a sole surviving copy is never swept.
    private void SweepStaleStagingArtifacts()
    {
        var root = _runtime.RuntimeDirectory;
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var directory in Directory.GetDirectories(root))
            {
                if (!Path.GetFileName(directory).EndsWith(".extract", StringComparison.OrdinalIgnoreCase))
                    continue;
                DeleteDirectoryTree(directory);
            }

            foreach (var file in Directory.GetFiles(root))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".download.zip", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".download.zip.resume.json", StringComparison.OrdinalIgnoreCase))
                    DeleteFileQuietly(file);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not sweep stale llama.cpp runtime staging artifacts");
        }
    }

    private void DeleteDirectoryTree(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove stale llama.cpp runtime staging directory {Directory}", directory);
        }
    }

    private static void DeleteFileQuietly(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }

    private void DeleteLegacyRuntimes()
    {
        var root = _runtime.RuntimeDirectory;
        if (!Directory.Exists(root)) return;
        try
        {
            // Snapshot before deleting (B5); DeleteDirectory handles and
            // logs failures per directory so one failure cannot abort the sweep.
            foreach (var directory in Directory.GetDirectories(root))
            {
                if (!IsManagedLegacyRuntime(directory)) continue;
                DeleteDirectory(directory);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove a superseded llama.cpp runtime");
        }
    }

    /// <summary>
    /// A legacy runtime must live directly under the managed runtime root,
    /// contain the complete executable payload (checked by content below)
    /// and must not be a reparse point. Requiring the full payload - not
    /// merely a file named llama-server.exe - prevents the automatic
    /// upgrade sweep from deleting unrelated user folders.
    /// </summary>
    private bool IsManagedLegacyRuntime(string directory)
    {
        try
        {
            var root = Path.GetFullPath(_runtime.RuntimeDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            var name = Path.GetFileName(full);
            if (string.Equals(name, LlamaCppRuntimeCatalog.Vulkan.InstallDirectoryName,
                    StringComparison.OrdinalIgnoreCase))
                return false;
            // B15: identify legacy runtimes by payload content (below), not
            // by a "llama-cpp-" + "vulkan" naming scheme - older builds used
            // other directory names. Staging/transaction leftovers are
            // managed separately and are never swept here.
            if (name.StartsWith(".", StringComparison.Ordinal) ||
                name.EndsWith(".extract", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".download", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".backup", StringComparison.OrdinalIgnoreCase))
                return false;

            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return false;

            return File.Exists(Path.Combine(full, "llama-server.exe")) &&
                   File.Exists(Path.Combine(full, "ggml-base.dll")) &&
                   (File.Exists(Path.Combine(full, "ggml-vulkan.dll")) ||
                    File.Exists(Path.Combine(full, "llama-server-impl.dll")));
        }
        catch
        {
            return false;
        }
    }

    private void DeleteDirectory(string directory)
    {
        try
        {
            if (IsManagedLegacyRuntime(directory) && Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove superseded llama.cpp runtime {Directory}", directory);
        }
    }
}

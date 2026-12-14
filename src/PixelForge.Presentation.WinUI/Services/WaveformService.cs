using System.Security.Cryptography;
using System.Text;
using PixelForge.Domain.Interfaces;
using PixelForge.Engines.FFmpeg;

namespace PixelForge.Presentation.Services;

public interface IWaveformService
{
    Task<string?> GenerateAsync(string inputPath, CancellationToken cancellationToken = default);
}

/// <summary>
/// Generates a real waveform image from the audio signal using FFmpeg's
/// showwavespic filter. Results are cached by path, size and timestamp.
/// PRE-26: generation writes a temp file that is validated (PNG signature)
/// and atomically moved into place, so a killed FFmpeg can never leave a
/// partial PNG masquerading as a valid cache entry. The cache is pruned
/// to a bounded count, and post-disposal calls return null instead of
/// throwing ObjectDisposedException from the gate.
/// </summary>
public sealed class WaveformService : IWaveformService, IDisposable
{
    private const int MaxCachedWaveforms = 200;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly IProcessRunner _runner;
    private readonly IAppPaths _paths;
    private readonly IAppLogger _logger;
    private readonly FFmpegLocator _locator;
    private readonly SemaphoreSlim _gate = new(2, 2);

    public WaveformService(IProcessRunner runner, IAppPaths paths, IAppLogger logger)
    {
        _runner = runner;
        _paths = paths;
        _logger = logger;
        _locator = FFmpegLocator.Discover();
    }

    public async Task<string?> GenerateAsync(string inputPath, CancellationToken cancellationToken = default)
    {
        if (!_locator.IsAvailable || !File.Exists(inputPath)) return null;
        var info = new FileInfo(inputPath);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")));
        var directory = Path.Combine(_paths.CacheDirectory, "waveforms");
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, key + ".png");
        if (IsValidPng(output)) return output;
        DeleteQuietly(output);

        var acquired = false;
        string? tempOutput = null;
        try
        {
            // PRE-26: WaitAsync inside the try so a disposed gate yields
            // null (logged) instead of escaping to the caller.
            await _gate.WaitAsync(cancellationToken);
            acquired = true;
            cancellationToken.ThrowIfCancellationRequested();
            if (IsValidPng(output)) return output;
            DeleteQuietly(output);

            tempOutput = output + ".tmp-" + Guid.NewGuid().ToString("N");
            var result = await _runner.RunAsync(new ProcessRequest
            {
                FileName = _locator.FfmpegPath!,
                Arguments =
                [
                    "-hide_banner", "-nostdin", "-y", "-loglevel", "error",
                    "-i", inputPath,
                    "-filter_complex", "[0:a]showwavespic=s=1200x160:colors=#D2693A[wave]",
                    "-map", "[wave]", "-frames:v", "1",
                    "-f", "image2", tempOutput
                ],
                WorkingDirectory = _paths.TempDirectory,
                Timeout = TimeSpan.FromMinutes(5),
                MaxCapturedLines = 80
            }, cancellationToken);
            if (!result.Succeeded || !IsValidPng(tempOutput))
            {
                _logger.LogWarning("Waveform generation failed for {Path}: {Error}", inputPath,
                    result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault());
                return null;
            }

            // Atomic publish: readers only ever see a complete PNG.
            File.Move(tempOutput, output, overwrite: true);
            tempOutput = null;
            PruneCache(directory);
            return output;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogWarning("Waveform generation skipped (service disposed) for {Path}: {Message}", inputPath, ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Waveform generation failed for {Path}: {Message}", inputPath, ex.Message);
            return null;
        }
        finally
        {
            if (tempOutput is not null) DeleteQuietly(tempOutput);
            if (acquired)
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static bool IsValidPng(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= PngSignature.Length) return false;
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[PngSignature.Length];
            var read = stream.Read(header);
            return read == PngSignature.Length && header.SequenceEqual(PngSignature);
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void PruneCache(string directory)
    {
        try
        {
            var files = Directory.EnumerateFiles(directory, "*.png")
                .Select(f => new FileInfo(f))
                .Where(f => f.Exists)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            foreach (var stale in files.Skip(MaxCachedWaveforms))
            {
                try { stale.Delete(); } catch { }
            }
            // Orphaned temp files from killed generations.
            foreach (var temp in Directory.EnumerateFiles(directory, "*.tmp-*"))
                DeleteQuietly(temp);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Waveform cache prune failed: {Message}", ex.Message);
        }
    }

    public void Dispose() => _gate.Dispose();
}

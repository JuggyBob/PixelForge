using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Capabilities;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.Models;

/// <summary>
/// Checks the upstream stable-diffusion.cpp GitHub release for a newer build
/// of the installed backend. Rolling master tags are not semver-ordered, so
/// the check is a plain tag comparison: when the latest release tag differs
/// from the installed tag and that release ships a Windows asset for the
/// installed backend, an <see cref="SdRuntimeUpdateInfo"/> is returned. When
/// the release has no asset for the installed backend but does ship an
/// alternative backend, the info says so
/// (<see cref="SdRuntimeUpdateInfo.PreferredBackendAvailable"/> is false) so
/// the caller can ask the user instead of silently switching backends.
/// When no suitable asset exists at all the current install is kept
/// (returns null).
/// Responses are cached in the app cache directory with the same ETag /
/// orphan-ETag retry-once pattern as the application UpdateService.
/// </summary>
public sealed class SdCppRuntimeUpdateService : ISdCppRuntimeUpdateService
{
    private const string LatestReleaseApi =
        "https://api.github.com/repos/leejet/stable-diffusion.cpp/releases/latest";
    private const string UserAgent = "PixelForge/1.1 (+local desktop sd.cpp runtime check)";
    private const string CudartAssetName = "cudart-sd-bin-win-cu12-x64.zip";
    private const long MaxReleaseBodyBytes = 10L * 1024 * 1024;

    private static async Task<string?> ReadCappedReleaseBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxReleaseBodyBytes) return null;
            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private readonly ISdCppRuntimeManager _runtime;
    private readonly IAppPaths _paths;
    private readonly ILogger<SdCppRuntimeUpdateService> _logger;
    private readonly HttpClient _http;

    // Overlay (CUDA runtime DLLs) asset belonging to the most recently
    // parsed release, consumed by ToDescriptor. Keyed by tag so a stale
    // overlay from an older check is never paired with a newer main asset.
    private string? _overlayTag;
    private string? _overlayDownloadUrl;
    private long _overlayFileSizeBytes;
    private string? _overlaySha256;

    public SdCppRuntimeUpdateService(ISdCppRuntimeManager runtime, IAppPaths paths,
        ILogger<SdCppRuntimeUpdateService> logger)
        : this(runtime, paths, logger, new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
    {
    }

    public SdCppRuntimeUpdateService(ISdCppRuntimeManager runtime, IAppPaths paths,
        ILogger<SdCppRuntimeUpdateService> logger, HttpClient http)
    {
        _runtime = runtime;
        _paths = paths;
        _logger = logger;
        _http = http;
    }

    public async Task<SdRuntimeUpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var installed = _runtime.GetInstalled();
        if (installed is null)
        {
            _logger.LogDebug("No sd.cpp runtime installed; skipping runtime update check");
            return null;
        }

        var installedTag = _runtime.GetInstalledVersionTag() ?? installed.Descriptor.Version;
        if (string.IsNullOrWhiteSpace(installedTag))
        {
            _logger.LogDebug("Installed sd.cpp runtime reports no version tag; skipping update check");
            return null;
        }

        // Vendor (cached by the runtime manager at init) only orders the
        // alternative-backend offer; the installed backend stays preferred.
        var gpuVendor = (_runtime as SdCppRuntimeManager)?.GpuVendor;

        var cacheFile = Path.Combine(_paths.CacheDirectory, "sdcpp-release.json");
        var etagFile = Path.Combine(_paths.CacheDirectory, "sdcpp-release.etag");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var retriedWithoutEtag = false;
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
                request.Headers.UserAgent.ParseAdd(UserAgent);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

                if (!retriedWithoutEtag && File.Exists(etagFile))
                {
                    var cachedEtag = (await File.ReadAllTextAsync(etagFile, timeout.Token)).Trim();
                    if (!string.IsNullOrWhiteSpace(cachedEtag))
                        request.Headers.TryAddWithoutValidation("If-None-Match", cachedEtag);
                }

                // SDR-18: stream the release body under a hard cap instead
                // of buffering an unbounded ResponseContentRead body.
                using var response = await _http.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    string? cached = null;
                    try
                    {
                        if (File.Exists(cacheFile) && new FileInfo(cacheFile).Length <= MaxReleaseBodyBytes)
                        {
                            var text = await File.ReadAllTextAsync(cacheFile, timeout.Token);
                            if (!string.IsNullOrWhiteSpace(text)) cached = text;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Cached sd.cpp release response could not be read");
                    }

                    if (cached is not null)
                        return ParseAndRememberOverlay(cached, installed.Descriptor.Id, installedTag, gpuVendor);

                    // Orphan ETag: Not Modified but no usable cached body.
                    // Clear the stored ETag and retry ONCE without
                    // If-None-Match in this same check.
                    TryDeleteEtagFile(etagFile);
                    if (retriedWithoutEtag) return null;
                    retriedWithoutEtag = true;
                    continue;
                }

                if ((int)response.StatusCode >= 400)
                {
                    _logger.LogWarning("sd.cpp release check failed: HTTP {Status}", (int)response.StatusCode);
                    return null;
                }

                var json = await ReadCappedReleaseBodyAsync(response.Content, timeout.Token);
                if (string.IsNullOrWhiteSpace(json)) return null;

                Directory.CreateDirectory(_paths.CacheDirectory);
                await File.WriteAllTextAsync(cacheFile, json, timeout.Token);
                var etag = response.Headers.ETag?.Tag;
                if (!string.IsNullOrWhiteSpace(etag))
                    await File.WriteAllTextAsync(etagFile, etag, timeout.Token);

                return ParseAndRememberOverlay(json, installed.Descriptor.Id, installedTag, gpuVendor);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "sd.cpp runtime update check failed");
            return null;
        }
    }

    /// <summary>
    /// Builds a download-ready descriptor from an update result by copying
    /// the installed descriptor and replacing version, URL, size and hash.
    /// For CUDA updates the cudart overlay asset from the same release
    /// (remembered by <see cref="CheckAsync"/>) replaces the overlay trio;
    /// without a remembered same-tag overlay the update is refused
    /// (mixed-version runtimes are never built, SDR-06).
    /// When the release only offers an alternative backend
    /// (<see cref="SdRuntimeUpdateInfo.PreferredBackendAvailable"/> is
    /// false, or the asset belongs to a different backend than
    /// <see cref="SdRuntimeUpdateInfo.BackendId"/>), the descriptor is
    /// refused unless <paramref name="allowAlternativeBackend"/> is true,
    /// i.e. the user confirmed the switch; a confirmed descriptor is
    /// built from the alternative catalog template (its own install
    /// directory and required files) and the current install is left
    /// untouched. A working installation is never silently replaced by
    /// a different backend family.
    /// </summary>
    public SdCppRuntimeDescriptor? ToDescriptor(SdRuntimeUpdateInfo info,
        bool allowAlternativeBackend = false, bool allowDowngrade = false)
    {
        if (info is null) return null;
        // SDR-05: a downgrade (or an unorderable tag pair) is never built
        // into a descriptor silently; it needs the explicit confirm flag.
        if (!allowDowngrade && !string.IsNullOrWhiteSpace(info.InstalledTag) &&
            !IsNewerTag(info.LatestTag, info.InstalledTag))
        {
            _logger.LogWarning(
                "Refusing sd.cpp runtime update from {Installed} to {Latest}: not a newer tag (pass allowDowngrade only on explicit user confirmation)",
                info.InstalledTag, info.LatestTag);
            return null;
        }
        if (!IsPinnedSdCppDownloadUrl(info.DownloadUrl, info.LatestTag, info.AssetName))
        {
            _logger.LogWarning("Refusing sd.cpp runtime update: asset URL is not the pinned leejet/stable-diffusion.cpp release URL for tag {Tag}", info.LatestTag);
            return null;
        }
        var installedToken = GpuBackendSelector.ToBackendToken(info.BackendId);
        var assetToken = GpuBackendSelector.ToBackendToken(info.AssetName);
        var switchesBackend = !info.PreferredBackendAvailable ||
            (installedToken is not null && assetToken is not null &&
             !string.Equals(installedToken, assetToken, StringComparison.OrdinalIgnoreCase));
        if (switchesBackend && !allowAlternativeBackend)
        {
            _logger.LogWarning(
                "Refusing sd.cpp backend switch from {Backend} to alternative asset {Asset} without user confirmation",
                info.BackendId, info.AssetName);
            return null;
        }

        SdCppRuntimeDescriptor descriptor;
        if (switchesBackend)
        {
            var alternativeId = info.AlternativeBackendId ??
                                GpuBackendSelector.ToDescriptorId(assetToken);
            var template = SdCppRuntimeCatalog.Find(alternativeId);
            if (template is null)
            {
                _logger.LogWarning("Refusing sd.cpp alternative-backend update: no catalog descriptor for {AlternativeId}", alternativeId);
                return null;
            }
            descriptor = template;
        }
        else
        {
            var installed = _runtime.GetInstalled(info.BackendId) ?? _runtime.GetInstalled();
            if (installed is null) return null;
            descriptor = installed.Descriptor;
        }
        var effectiveToken = assetToken ?? installedToken;

        string? overlayUrl = null;
        long overlaySize = 0;
        string? overlaySha256 = null;
        if (string.Equals(effectiveToken,
                GpuBackendSelector.Cuda12Token, StringComparison.OrdinalIgnoreCase))
        {
            if (_overlayDownloadUrl is not null &&
                string.Equals(_overlayTag, info.LatestTag, StringComparison.Ordinal) &&
                IsPinnedSdCppDownloadUrl(_overlayDownloadUrl, info.LatestTag, CudartAssetName))
            {
                overlayUrl = _overlayDownloadUrl;
                overlaySize = _overlayFileSizeBytes;
                overlaySha256 = _overlaySha256;
            }
            else
            {
                // SDR-06: never mix a previous release's cudart overlay into
                // a new main package; without the same-tag overlay asset the
                // update descriptor cannot be built safely.
                _logger.LogWarning("Refusing sd.cpp CUDA update without a same-release cudart overlay asset");
                return null;
            }
        }

        var name = descriptor.Version is not null &&
                   descriptor.Name.Contains(descriptor.Version, StringComparison.Ordinal)
            ? descriptor.Name.Replace(descriptor.Version, info.LatestTag, StringComparison.Ordinal)
            : descriptor.Name;

        return new SdCppRuntimeDescriptor
        {
            Id = descriptor.Id,
            Name = name,
            Version = info.LatestTag,
            DownloadUrl = info.DownloadUrl,
            FileSizeBytes = info.AssetSizeBytes,
            Sha256 = info.AssetSha256,
            InstallDirectoryName = descriptor.InstallDirectoryName,
            ExecutableRelativePath = descriptor.ExecutableRelativePath,
            LicenseName = descriptor.LicenseName,
            LicenseUrl = descriptor.LicenseUrl,
            SourceUrl = descriptor.SourceUrl,
            RequiredRelativePaths = descriptor.RequiredRelativePaths,
            Notes = descriptor.Notes,
            OverlayDownloadUrl = overlayUrl,
            OverlayFileSizeBytes = overlaySize,
            OverlaySha256 = overlaySha256
        };
    }

    /// <summary>
    /// Parses a GitHub latest-release JSON body and returns update info when
    /// the release tag differs from <paramref name="installedTag"/>. When
    /// the release contains a Windows x64 asset for
    /// <paramref name="backendId"/> (a descriptor id such as
    /// "sd-cpp-vulkan" or a bare token "vulkan") the info carries that
    /// asset with <see cref="SdRuntimeUpdateInfo.PreferredBackendAvailable"/>
    /// true. When the preferred backend has no asset but an alternative
    /// does, the info carries the alternative asset with the preferred
    /// flag false and <see cref="SdRuntimeUpdateInfo.AlternativeBackendId"/>
    /// set, so the caller can offer (never silently apply) the switch;
    /// <paramref name="vendor"/> orders the alternative choice.
    /// Returns null otherwise (keep the current install).
    /// </summary>
    public static SdRuntimeUpdateInfo? ParseLatestRelease(string json, string backendId, string? installedTag,
        string? vendor = null) =>
        ParseLatestRelease(json, backendId, installedTag, vendor, allowDowngrade: false);

    /// <summary>SDR-05: with <paramref name="allowDowngrade"/> false (the
    /// <see cref="CheckAsync"/> offer path) an update is only returned when
    /// the release tag is provably newer than the installed tag; equal,
    /// older, and unorderable tag pairs yield null. The explicit confirm
    /// path passes <paramref name="allowDowngrade"/> true.</summary>
    public static SdRuntimeUpdateInfo? ParseLatestRelease(string json, string backendId, string? installedTag,
        string? vendor, bool allowDowngrade)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(backendId)) return null;

        var token = GpuBackendSelector.ToBackendToken(backendId)
            ?? backendId.Trim().ToLowerInvariant();

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("tag_name", out var tagElement) ||
                tagElement.ValueKind != JsonValueKind.String)
                return null;
            var latestTag = tagElement.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(latestTag)) return null;
            if (!string.IsNullOrWhiteSpace(installedTag) &&
                string.Equals(latestTag, installedTag.Trim(), StringComparison.OrdinalIgnoreCase))
                return null;
            if (!allowDowngrade && !string.IsNullOrWhiteSpace(installedTag) &&
                !IsNewerTag(latestTag, installedTag))
                return null;
            if (!root.TryGetProperty("assets", out var assets) ||
                assets.ValueKind != JsonValueKind.Array)
                return null;

            var parsedAssets = new List<AssetInfo>();
            foreach (var asset in assets.EnumerateArray())
            {
                var parsed = ParseAsset(asset, latestTag);
                if (parsed is not null) parsedAssets.Add(parsed.Value);
            }

            var preferred = parsedAssets.FirstOrDefault(a => MatchesBackendAsset(a.Name, token));
            if (preferred.Name is not null)
            {
                return new SdRuntimeUpdateInfo
                {
                    InstalledTag = installedTag?.Trim() ?? "",
                    LatestTag = latestTag,
                    BackendId = backendId,
                    AssetName = preferred.Name,
                    AssetSizeBytes = preferred.Size,
                    AssetSha256 = preferred.Sha256,
                    DownloadUrl = preferred.Url,
                    PreferredBackendAvailable = true,
                    AlternativeBackendId = null
                };
            }

            // Preferred backend has no Windows asset in this release. Offer
            // the best alternative (vendor-ordered) explicitly instead of
            // silently substituting it; unknown backend tokens (no catalog
            // descriptor, e.g. a hypothetical SYCL install) keep the old
            // null behaviour.
            var isKnownToken = string.Equals(token, GpuBackendSelector.Cuda12Token, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(token, GpuBackendSelector.VulkanToken, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(token, GpuBackendSelector.RocmToken, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(token, GpuBackendSelector.CpuToken, StringComparison.OrdinalIgnoreCase);
            if (!isKnownToken) return null;
            // Only assets that match a known Windows backend pattern count
            // as alternatives (a Linux asset merely containing "vulkan"
            // in its name must not be offered as a Windows download).
            var knownTokens = new[]
            {
                GpuBackendSelector.Cuda12Token, GpuBackendSelector.VulkanToken,
                GpuBackendSelector.RocmToken, GpuBackendSelector.CpuToken
            };
            var alternativeToken = GpuBackendSelector.SelectAlternativeToken(
                vendor, token,
                parsedAssets.Where(a => knownTokens.Any(t => MatchesBackendAsset(a.Name, t)))
                    .Select(a => a.Name));
            if (alternativeToken is null) return null;
            var alternative = parsedAssets.FirstOrDefault(a => MatchesBackendAsset(a.Name, alternativeToken));
            if (alternative.Name is null) return null;
            return new SdRuntimeUpdateInfo
            {
                InstalledTag = installedTag?.Trim() ?? "",
                LatestTag = latestTag,
                BackendId = backendId,
                AssetName = alternative.Name,
                AssetSizeBytes = alternative.Size,
                AssetSha256 = alternative.Sha256,
                DownloadUrl = alternative.Url,
                PreferredBackendAvailable = false,
                AlternativeBackendId = GpuBackendSelector.ToDescriptorId(alternativeToken)
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private SdRuntimeUpdateInfo? ParseAndRememberOverlay(string json, string backendId, string installedTag, string? vendor)
    {
        var info = ParseLatestRelease(json, backendId, installedTag, vendor);
        if (info is null) return null;

        // The overlay belongs to the asset actually offered (preferred or
        // confirmed alternative CUDA build), keyed by the release tag.
        if (string.Equals(GpuBackendSelector.ToBackendToken(info.AssetName),
                GpuBackendSelector.Cuda12Token, StringComparison.OrdinalIgnoreCase))
        {
            var overlay = FindCudartOverlayAsset(json, info.LatestTag);
            _overlayTag = info.LatestTag;
            _overlayDownloadUrl = overlay?.Url;
            _overlayFileSizeBytes = overlay?.Size ?? 0;
            _overlaySha256 = overlay?.Sha256;
        }
        return info;
    }

    private static bool MatchesBackendAsset(string assetName, string backendToken)
    {
        if (!assetName.StartsWith("sd-", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(backendToken, GpuBackendSelector.RocmToken, StringComparison.OrdinalIgnoreCase))
        {
            // ROCm Windows assets carry the ROCm version in the file name,
            // e.g. sd-master-1f84309-bin-win-rocm-10.1.0-x64.zip.
            return assetName.Contains("-win-rocm-", StringComparison.OrdinalIgnoreCase) &&
                   assetName.EndsWith("-x64.zip", StringComparison.OrdinalIgnoreCase);
        }
        return assetName.EndsWith($"-win-{backendToken}-x64.zip", StringComparison.OrdinalIgnoreCase);
    }

    private static AssetInfo? FindCudartOverlayAsset(string json, string latestTag)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("assets", out var assets) ||
                assets.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var asset in assets.EnumerateArray())
            {
                var parsed = ParseAsset(asset, latestTag);
                if (parsed is null) continue;
                if (string.Equals(parsed.Value.Name, CudartAssetName, StringComparison.OrdinalIgnoreCase))
                    return parsed;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private readonly record struct AssetInfo(string Name, long Size, string Sha256, string Url);

    private static AssetInfo? ParseAsset(JsonElement asset, string latestTag)
    {
        if (asset.ValueKind != JsonValueKind.Object) return null;
        if (!asset.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
            return null;
        if (!asset.TryGetProperty("browser_download_url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
            return null;
        var name = nameElement.GetString()?.Trim();
        var url = urlElement.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) return null;
        // SDR-02/SDR-05: the download URL must be exactly the GitHub
        // release-asset location for this repository AND this release tag
        // AND this asset name - a mere prefix substring anywhere in the
        // path (or another tag's directory) is not accepted.
        if (!IsPinnedSdCppDownloadUrl(url, latestTag, name))
            return null;
        if (!asset.TryGetProperty("size", out var sizeElement) ||
            !sizeElement.TryGetInt64(out var size) || size <= 0)
            return null;

        var digest = "";
        if (asset.TryGetProperty("digest", out var digestElement) && digestElement.ValueKind == JsonValueKind.String)
            digest = digestElement.GetString()?.Trim() ?? "";
        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            digest = digest["sha256:".Length..];
        // Only digest-pinned assets are updateable; an unpinned asset would
        // fail (or worse, bypass) the manager's SHA-256 verification.
        if (!IsSha256Hex(digest)) return null;
        return new AssetInfo(name, size, digest, url);
    }

    /// <summary>Full-prefix pin for sd.cpp release assets:
    /// https://github.com/leejet/stable-diffusion.cpp/releases/download/{tag}/{asset}
    /// with no userinfo, query, fragment, non-default port, or extra path
    /// segments. Segments are compared after percent-decoding and must be
    /// free of traversal/ADS/device-name spellings.</summary>
    internal static bool IsPinnedSdCppDownloadUrl(string? url, string? expectedTag, string? expectedAssetName)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.Port != 443)
            return false;

        // SDR-02: validate the RAW path segments - Uri.AbsolutePath would
        // silently normalize away "."/".." tricks before we could see them.
        string[] segments;
        try
        {
            var original = uri.OriginalString;
            var schemeEnd = original.IndexOf("://", StringComparison.Ordinal);
            var pathStart = schemeEnd >= 0 ? original.IndexOf('/', schemeEnd + 3) : -1;
            if (pathStart < 0) return false;
            var rawPath = original[pathStart..].Split('?', '#')[0];
            var rawParts = rawPath.Split('/');
            // rawParts[0] is "" (leading slash); any later empty segment
            // (double slash) fails the segment safety check below.
            segments = rawParts.Skip(1).Select(Uri.UnescapeDataString).ToArray();
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (segments.Length != 6) return false;
        if (!string.Equals(segments[0], "leejet", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(segments[1], "stable-diffusion.cpp", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(segments[3], "download", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(expectedTag) &&
            !string.Equals(segments[4], expectedTag, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(expectedAssetName) &&
            !string.Equals(segments[5], expectedAssetName, StringComparison.OrdinalIgnoreCase))
            return false;
        return segments.All(IsSafeUrlSegment);
    }

    private static bool IsSafeUrlSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        if (segment is "." or "..") return false;
        if (segment != segment.Trim()) return false;
        if (segment.EndsWith('.')) return false;
        if (segment.IndexOfAny(new[] { ':', '<', '>', '"', '|', '?', '*', '/', '\\' }) >= 0) return false;
        if (segment.Any(char.IsControl)) return false;
        var stem = segment.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or
            "COM0" or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
            "LPT0" or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9");
    }

    // SDR-05: rolling tags are not semver, so ordering is explicit and
    // conservative. "master-<number>-<sha>" tags order by <number>;
    // dotted-numeric tags (v1.2.3) order component-wise. Anything else,
    // and cross-format pairs, are unorderable (never "newer").
    internal static bool IsNewerTag(string? latestTag, string? installedTag) =>
        CompareTags(latestTag, installedTag) is > 0;

    internal static int? CompareTags(string? latestTag, string? installedTag)
    {
        if (string.IsNullOrWhiteSpace(latestTag) || string.IsNullOrWhiteSpace(installedTag))
            return null;
        var latest = latestTag.Trim();
        var installed = installedTag.Trim();
        if (string.Equals(latest, installed, StringComparison.OrdinalIgnoreCase)) return 0;

        var a = ParseOrderableTag(latest);
        var b = ParseOrderableTag(installed);
        if (a is null || b is null || a.Value.Kind != b.Value.Kind) return null;

        var aParts = a.Value.Parts;
        var bParts = b.Value.Parts;
        for (var i = 0; i < Math.Max(aParts.Length, bParts.Length); i++)
        {
            var av = i < aParts.Length ? aParts[i] : 0;
            var bv = i < bParts.Length ? bParts[i] : 0;
            if (av != bv) return av.CompareTo(bv);
        }

        return 0;
    }

    private readonly record struct OrderableTag(string Kind, long[] Parts);

    private static OrderableTag? ParseOrderableTag(string tag)
    {
        // master-1218-1f84309 (rolling sd.cpp tags)
        if (tag.StartsWith("master-", StringComparison.OrdinalIgnoreCase))
        {
            var rest = tag["master-".Length..];
            var dash = rest.IndexOf('-');
            var numberText = dash >= 0 ? rest[..dash] : rest;
            return long.TryParse(numberText, out var number)
                ? new OrderableTag("master", [number])
                : null;
        }

        // v1.2.3 / 1.2.3 with optional -suffix/+build metadata
        var core = tag.TrimStart('v', 'V');
        var suffixAt = core.IndexOfAny(new[] { '-', '+' });
        if (suffixAt >= 0) core = core[..suffixAt];
        var pieces = core.Split('.');
        var parts = new long[pieces.Length];
        for (var i = 0; i < pieces.Length; i++)
        {
            if (!long.TryParse(pieces[i], out parts[i])) return null;
        }

        return core.Length > 0 ? new OrderableTag("numeric", parts) : null;
    }

    private static bool IsSha256Hex(string value) =>
        value.Length == 64 && value.All(c =>
            c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));

    private void TryDeleteEtagFile(string etagFile)
    {
        try
        {
            if (File.Exists(etagFile)) File.Delete(etagFile);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not delete stored sd.cpp release ETag {Path}", etagFile);
        }
    }
}
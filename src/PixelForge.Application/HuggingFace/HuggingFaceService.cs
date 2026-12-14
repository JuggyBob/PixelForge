using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Application.HuggingFace;

/// <summary>
/// Read-only Hugging Face models API client (no auth token, 30-second request
/// timeouts). Search targets pipeline_tag=text-to-image; detail requests use
/// ?blobs=true so sibling sizes and Git LFS SHA-256 digests are available for
/// pinned, verified installs. Network failures are logged and surfaced as an
/// empty search result / null detail / null README so callers can fall back
/// to request-supplied fields; preview caching lets download exceptions fly.
/// </summary>
public sealed class HuggingFaceService : IHuggingFaceService
{
    internal const string SiteBase = "https://huggingface.co";
    internal const string ApiBase = "https://huggingface.co/api/models";
    private const string UserAgent = "PixelForge";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private const long MaxPreviewBytes = 25L * 1024 * 1024;

    /// <summary>Hard cap for every JSON/README body read through this client.</summary>
    internal const long MaxApiBodyBytes = 10L * 1024 * 1024;

    private static readonly Regex MarkdownImageRegex = new(
        @"!\[[^\]]*\]\(\s*(?<url>[^\s\)]+)", RegexOptions.Compiled);
    private static readonly Regex HtmlImageRegex = new(
        @"<img\b[^>]*?\bsrc\s*=\s*[""'](?<url>[^""']+)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MarkdownLinkRegex = new(
        @"\[([^\]]+)\]\([^\)]*\)", RegexOptions.Compiled);
    private static readonly Regex MarkdownImageStripRegex = new(
        @"!\[[^\]]*\]\([^\)]*\)", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".avif"
    };

    private readonly IAppPaths _paths;
    private readonly ILogger<HuggingFaceService> _logger;
    private readonly HttpClient _http;

    public HuggingFaceService(IAppPaths paths, ILogger<HuggingFaceService> logger)
        : this(paths, logger, new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = RequestTimeout })
    {
    }

    public HuggingFaceService(IAppPaths paths, ILogger<HuggingFaceService> logger, HttpClient http)
    {
        _paths = paths;
        _logger = logger;
        _http = http;
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public async Task<IReadOnlyList<HfModelSummary>> SearchAsync(string query, HfModelSort sort, int limit, int skip,
        CancellationToken ct = default)
    {
        var effectiveLimit = limit <= 0 ? 20 : Math.Min(limit, 100);
        var effectiveSkip = Math.Max(0, skip);
        var (sortParam, _) = sort switch
        {
            HfModelSort.Newest => ("createdAt", -1),
            HfModelSort.MostLikes => ("likes", -1),
            // Recommended has no server relevance ranking for this query
            // shape; downloads descending is the documented stand-in, which
            // is also what MostDownloaded requests.
            HfModelSort.Recommended => ("downloads", -1),
            HfModelSort.MostDownloaded => ("downloads", -1),
            HfModelSort.Name => ("downloads", -1),
            _ => ("downloads", -1)
        };

        var url = $"{ApiBase}?pipeline_tag=text-to-image&sort={sortParam}&direction=-1" +
                  $"&limit={effectiveLimit}&skip={effectiveSkip}&full=false";
        if (!string.IsNullOrWhiteSpace(query))
            url += $"&search={Uri.EscapeDataString(query.Trim())}";

        var json = await GetStringOrNullAsync(url, ct);
        if (json is null) return [];

        var results = ParseSearchJson(json);
        // Name ordering is client-side over the returned page only: the
        // caller pages with skip/limit, so this sorts one page, not the
        // whole result set.
        return sort == HfModelSort.Name
            ? results.OrderBy(r => r.RepoId, StringComparer.OrdinalIgnoreCase).ToList()
            : results;
    }

    public async Task<HfModelDetail?> GetDetailAsync(string repoId, bool includeReadme, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoId) || !HasSafePathSegments(repoId))
        {
            _logger.LogWarning("Refusing Hugging Face detail request for unsafe repo id {RepoId}", repoId);
            return null;
        }
        var url = $"{ApiBase}/{EscapePathSegments(repoId.Trim())}?blobs=true";
        var json = await GetStringOrNullAsync(url, ct);
        if (json is null) return null;

        var readme = includeReadme ? await GetReadmeAsync(repoId, ct) : null;
        return ParseDetailJson(json, readme);
    }

    public async Task<string?> GetReadmeAsync(string repoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoId) || !HasSafePathSegments(repoId))
        {
            _logger.LogWarning("Refusing Hugging Face README request for unsafe repo id {RepoId}", repoId);
            return null;
        }
        var url = $"{SiteBase}/{EscapePathSegments(repoId.Trim())}/raw/main/README.md";
        return await GetStringOrNullAsync(url, ct);
    }

    // SDR-11: preview URLs come from untrusted README content; refuse
    // loopback/private/link-local/metadata targets (SSRF into the user's
    // LAN) and any userinfo-bearing URL.
    private static bool IsPrivateOrLocalHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(host, out var ip) && IsPrivateOrLocalAddress(ip);
    }

    private static bool IsPrivateOrLocalAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        // IPv4-mapped IPv6 addresses unwrap to their IPv4 form first.
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) ||
                   bytes[0] == 0 ||
                   (bytes[0] == 198 && bytes[1] == 18);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return (bytes[0] & 0xFE) == 0xFC ||
                   (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) ||
                   (bytes[0] == 0xFF) ||
                   (bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0 &&
                    bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                    bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0 &&
                    bytes[12] == 0 && bytes[13] == 0 && bytes[14] == 0 && bytes[15] == 1);
        }
        return false;
    }

    // SDR-11/X-10: every hop and the final URI of a preview fetch must be
    // HTTPS on a public host with no userinfo. Where DNS resolution is
    // feasible the resolved addresses are checked too (IP-literal hosts are
    // already covered lexically); a DNS failure is logged and the check is
    // skipped (the request itself will fail DNS in production). This does
    // not pin the validated address against rebinding between the check and
    // the connect, which an injected HttpClient cannot enforce.
    private async Task ValidatePreviewUriAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || IsPrivateOrLocalHost(uri.Host))
            throw new ArgumentException("Preview image URL must be an HTTPS URL on a public host.", nameof(uri));

        if (IPAddress.TryParse(uri.Host, out _)) return;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            if (addresses.Any(IsPrivateOrLocalAddress))
                throw new ArgumentException("Preview image URL resolves to a non-public address.", nameof(uri));
        }
        catch (SocketException ex)
        {
            _logger.LogDebug(ex, "Could not resolve preview host {Host}; skipping the resolved-address check", uri.Host);
        }
    }

    private static readonly string[] RasterPreviewExtensions = [".png", ".jpg", ".gif", ".webp", ".bmp", ".avif"];
    private const int MaxPreviewRedirects = 5;

    public async Task<string> CachePreviewImageAsync(string imageUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imageUrl) ||
            !Uri.TryCreate(imageUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Preview image URL must be an absolute http/https URL.", nameof(imageUrl));

        // SDR-11: HTTPS public hosts only for README-driven preview fetches.
        await ValidatePreviewUriAsync(uri, ct);

        var directory = Path.Combine(_paths.CacheDirectory, "hf-previews");
        Directory.CreateDirectory(directory);

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(imageUrl.Trim())))
            .ToLowerInvariant();
        var hashPrefix = hash[..16];

        // SDR-11: revalidate a cache hit (existence + sane size) before
        // returning it, and serve it without touching the network. An
        // oversized or empty entry is stale by definition and is dropped.
        foreach (var extension in RasterPreviewExtensions)
        {
            var cachedPath = Path.Combine(directory, hashPrefix + extension);
            if (!File.Exists(cachedPath)) continue;
            var cachedLength = new FileInfo(cachedPath).Length;
            if (cachedLength > 0 && cachedLength <= MaxPreviewBytes)
                return cachedPath;
            TryDelete(cachedPath);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        // SDR-11/X-10: follow redirects manually (the default client built
        // by this class disables auto-redirects), revalidating every hop
        // and the final URI a redirect-following injected handler lands on.
        var currentUri = uri;
        HttpResponseMessage? response = null;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is not null && !string.Equals(finalUri.AbsoluteUri, currentUri.AbsoluteUri, StringComparison.Ordinal))
            {
                await ValidatePreviewUriAsync(finalUri, timeout.Token);
                currentUri = finalUri;
            }

            var location = response.Headers.Location;
            var isRedirect = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
            if (!isRedirect || location is null)
                break;

            if (hop >= MaxPreviewRedirects)
            {
                response.Dispose();
                throw new InvalidOperationException("Preview image request redirected too many times.");
            }

            Uri nextUri;
            try
            {
                nextUri = new Uri(currentUri, location);
            }
            catch (UriFormatException ex)
            {
                response.Dispose();
                throw new ArgumentException("Preview image redirect target is not a valid URL.", nameof(imageUrl), ex);
            }

            await ValidatePreviewUriAsync(nextUri, timeout.Token);
            response.Dispose();
            response = null;
            currentUri = nextUri;
        }

        using (response)
        {
            if (!response!.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"Preview image request failed with {(int)response.StatusCode} {response.ReasonPhrase}.");

            // SDR-11: the extension comes from an enforced raster content
            // type (or, for octet-stream/missing types, a raster URL
            // extension) - never a guessed default, and never SVG.
            var contentType = response.Content.Headers.ContentType?.MediaType;
            var extension = ExtensionFromPreviewContentType(contentType, currentUri)
                            ?? throw new InvalidOperationException(
                                "The preview response is not a supported raster image.");
            if (response.Content.Headers.ContentLength is { } length && length > MaxPreviewBytes)
                throw new InvalidOperationException("Preview image exceeds the 25 MB cache limit.");

            var finalPath = Path.Combine(directory, hashPrefix + extension);
            var tempPath = finalPath + ".tmp";
            var tooLarge = false;
            await using (var source = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                             128 * 1024, useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token)) > 0)
                {
                    total += read;
                    if (total > MaxPreviewBytes)
                    {
                        tooLarge = true;
                        break;
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                }
            }

            if (tooLarge)
            {
                TryDelete(tempPath);
                throw new InvalidOperationException("Preview image exceeds the 25 MB cache limit.");
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }
    }

    public async Task<string?> GetAuthorAvatarUrlAsync(string author, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(author)) return null;
        var encoded = Uri.EscapeDataString(author.Trim());
        foreach (var url in new[]
        {
            $"https://huggingface.co/api/organizations/{encoded}/avatar",
            $"https://huggingface.co/api/users/{encoded}/avatar"
        })
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(RequestTimeout);
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode) continue;
                var json = await ReadCappedStringAsync(response.Content, MaxApiBodyBytes, timeout.Token);
                if (json is null) continue;
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("avatarUrl", out var avatar) &&
                    avatar.ValueKind == JsonValueKind.String)
                {
                    var avatarUrl = avatar.GetString();
                    // BitmapImage cannot render SVG (the default for user avatars).
                    if (!string.IsNullOrWhiteSpace(avatarUrl) &&
                        !avatarUrl.Contains(".svg", StringComparison.OrdinalIgnoreCase))
                        return avatarUrl;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try the next endpoint shape.
            }
        }
        return null;
    }

    // -- Pure parsing helpers (public static for tests) -------------------

    public static IReadOnlyList<HfModelSummary> ParseSearchJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            var results = new List<HfModelSummary>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var summary = ParseSummary(element);
                if (summary is not null) results.Add(summary);
            }

            return results;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static HfModelDetail? ParseDetailJson(string json, string? readme)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var (repoId, author, name, pipelineTag, tags, license, likes, downloads, created, modified) =
                ParseSummaryFields(root);
            if (string.IsNullOrWhiteSpace(repoId) || !HasSafePathSegments(repoId)) return null;

            var files = new List<HfModelFile>();
            if (root.TryGetProperty("siblings", out var siblings) &&
                siblings.ValueKind == JsonValueKind.Array)
            {
                foreach (var sibling in siblings.EnumerateArray())
                {
                    var fileName = GetString(sibling, "rfilename");
                    if (string.IsNullOrWhiteSpace(fileName) || !HasSafePathSegments(fileName)) continue;
                    files.Add(new HfModelFile
                    {
                        FileName = fileName,
                        SizeBytes = GetLong(sibling, "size") ?? GetLfsLong(sibling, "size") ?? 0,
                        Sha256 = GetLfsString(sibling, "sha256") ?? GetLfsString(sibling, "oid"),
                        IsMainModelFile = false,
                        DownloadUrl = BuildResolveUrl(repoId, fileName)
                    });
                }
            }

            var main = SelectMainModelFile(files);
            var finalFiles = files
                .Select(f => ReferenceEquals(f, main) ? f with { IsMainModelFile = true } : f with { IsMainModelFile = false })
                .ToList();

            IReadOnlyList<string> previewImages = string.IsNullOrWhiteSpace(readme)
                ? []
                : ExtractPreviewImages(readme, repoId);

            // SDR-18: saturating sum - hostile/huge sibling sizes cannot
            // overflow into a negative total.
            long saturatingTotal = 0;
            foreach (var file in finalFiles)
            {
                if (file.SizeBytes <= 0) continue;
                if (saturatingTotal > long.MaxValue - file.SizeBytes)
                    saturatingTotal = long.MaxValue;
                else
                    saturatingTotal += file.SizeBytes;
            }

            return new HfModelDetail
            {
                RepoId = repoId,
                Author = author,
                Name = name,
                PipelineTag = pipelineTag,
                Tags = tags,
                LicenseName = license,
                Likes = likes,
                Downloads = downloads,
                CreatedAt = created,
                LastModified = modified,
                IconUrl = previewImages.FirstOrDefault(),
                Description = string.IsNullOrWhiteSpace(readme) ? null : ExtractDescription(readme),
                Files = finalFiles,
                ReadmeMarkdown = readme,
                PreviewImages = previewImages,
                TotalBytes = saturatingTotal,
                Gated = ParseGated(root)
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts preview image URLs from README markdown: markdown images and
    /// HTML img tags, in document order, de-duplicated and capped at 12.
    /// Relative paths resolve against
    /// https://huggingface.co/{repoId}/resolve/main/{path}; site-relative
    /// paths against https://huggingface.co. Data URIs are skipped.
    /// </summary>
    public static IReadOnlyList<string> ExtractPreviewImages(string readme, string repoId)
    {
        if (string.IsNullOrWhiteSpace(readme) || string.IsNullOrWhiteSpace(repoId)) return [];

        var candidates = new List<(int Index, string Raw)>();
        foreach (Match match in MarkdownImageRegex.Matches(readme))
            candidates.Add((match.Index, match.Groups["url"].Value));
        foreach (Match match in HtmlImageRegex.Matches(readme))
            candidates.Add((match.Index, match.Groups["url"].Value));

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, raw) in candidates.OrderBy(c => c.Index))
        {
            var resolved = ResolvePreviewUrl(raw, repoId);
            if (resolved is null) continue;
            if (!seen.Add(resolved)) continue;
            results.Add(resolved);
            if (results.Count >= 12) break;
        }

        return results;
    }

    /// <summary>
    /// Heuristic main-model selection: among .safetensors/.gguf/.ckpt files
    /// that are not vae/clip/t5/text-encoder/tokenizer components, prefer
    /// root-level files (single-file checkpoints such as sd_xl_base_1.0 or
    /// Illustrious-XL live at the repo root), then pick the largest. The
    /// root preference stops a giant diffusers-layout unet shard
    /// (unet/diffusion_pytorch_model.safetensors, fp32) from beating the
    /// single-file checkpoint. Component detection excludes path segments
    /// named vae/text_encoder/tokenizer/etc. and file names containing
    /// "vae", "clip" or "t5" (covers sd_xl_base_1.0_0.9vae.safetensors and
    /// clip_l.safetensors). Returns null when no candidate remains.
    /// </summary>
    public static HfModelFile? SelectMainModelFile(IReadOnlyList<HfModelFile> files)
    {
        if (files is null || files.Count == 0) return null;
        var candidates = files.Where(f =>
            IsModelFile(f.FileName) && !IsComponentFile(f.FileName)).ToList();
        if (candidates.Count == 0) return null;
        var roots = candidates.Where(f => !IsNested(f.FileName)).ToList();
        var pool = roots.Count > 0 ? roots : candidates;
        // SDR-18: deterministic tie-breaks so equal-size candidates
        // resolve identically regardless of input order.
        return pool.OrderByDescending(f => f.SizeBytes)
            .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.FileName, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// Builds https://huggingface.co/{repoId}/resolve/main/{fileName} with
    /// each path segment URI-escaped (slashes preserved as separators).
    /// Shared with the SD image model manager (same assembly).
    /// </summary>
    internal static string BuildResolveUrl(string repoId, string fileName) =>
        $"{SiteBase}/{EscapePathSegments(repoId)}/resolve/main/{EscapePathSegments(fileName)}";

    // -- HTTP -------------------------------------------------------------

    private async Task<string?> GetStringOrNullAsync(string url, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            // SDR-18: stream the body under a hard cap instead of buffering
            // an unbounded ResponseContentRead body into memory.
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                // 404 (no README/model) and 401 (gated repo without a token)
                // both surface as "no data"; the caller decides the fallback.
                _logger.LogDebug("Hugging Face request {Url} returned HTTP {Status}",
                    url, (int)response.StatusCode);
                return null;
            }

            var body = await ReadCappedStringAsync(response.Content, MaxApiBodyBytes, timeout.Token);
            if (body is null)
                _logger.LogWarning("Hugging Face response for {Url} exceeded the {Cap:N0}-byte limit and was discarded", url, MaxApiBodyBytes);
            return body;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Hugging Face request failed for {Url}", url);
            return null;
        }
    }

    /// <summary>Reads a text body with a hard byte cap; returns null when the
    /// body exceeds <paramref name="maxBytes"/> (never buffers unboundedly).</summary>
    internal static async Task<string?> ReadCappedStringAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // -- JSON helpers ------------------------------------------------------

    private static HfModelSummary? ParseSummary(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var (repoId, author, name, pipelineTag, tags, license, likes, downloads, created, modified) =
            ParseSummaryFields(element);
        if (string.IsNullOrWhiteSpace(repoId)) return null;
        return new HfModelSummary
        {
            RepoId = repoId,
            Author = author,
            Name = name,
            PipelineTag = pipelineTag,
            Tags = tags,
            LicenseName = license,
            Likes = likes,
            Downloads = downloads,
            CreatedAt = created,
            LastModified = modified,
            IconUrl = null
        };
    }

    private static (string RepoId, string Author, string Name, string? PipelineTag, IReadOnlyList<string> Tags,
        string? License, long Likes, long Downloads, DateTimeOffset Created, DateTimeOffset Modified)
        ParseSummaryFields(JsonElement element)
    {
        var repoId = GetString(element, "id") ?? GetString(element, "modelId") ?? "";
        var author = GetString(element, "author") ?? "";
        if (string.IsNullOrWhiteSpace(author) && repoId.Contains('/'))
            author = repoId[..repoId.IndexOf('/')];
        var name = repoId.Contains('/') ? repoId[(repoId.IndexOf('/') + 1)..] : repoId;
        if (string.IsNullOrWhiteSpace(name)) name = repoId;

        var tags = GetStringArray(element, "tags");
        var license = GetLicense(element, tags);
        var created = GetDate(element, "createdAt") ?? DateTimeOffset.MinValue;
        var modified = GetDate(element, "lastModified") ?? created;
        return (repoId, author, name, GetString(element, "pipeline_tag"), tags, license,
            GetLong(element, "likes") ?? 0,
            GetLong(element, "downloads") ?? GetLong(element, "downloadsCount") ?? 0,
            created, modified);
    }

    private static string? GetLicense(JsonElement element, IReadOnlyList<string> tags)
    {
        if (element.TryGetProperty("cardData", out var cardData) &&
            cardData.ValueKind == JsonValueKind.Object)
        {
            var license = GetString(cardData, "license");
            var licenseName = GetString(cardData, "license_name");
            if (!string.IsNullOrWhiteSpace(license) &&
                !string.Equals(license, "other", StringComparison.OrdinalIgnoreCase))
                return license;
            if (!string.IsNullOrWhiteSpace(licenseName)) return licenseName;
            if (!string.IsNullOrWhiteSpace(license)) return license;
        }

        foreach (var tag in tags)
        {
            if (tag.StartsWith("license:", StringComparison.OrdinalIgnoreCase))
            {
                var value = tag["license:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }

        return null;
    }

    private static bool ParseGated(JsonElement element)
    {
        if (!element.TryGetProperty("gated", out var gated)) return false;
        return gated.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => ParseGatedString(gated.GetString()),
            JsonValueKind.Number => gated.TryGetInt64(out var n) && n != 0,
            _ => false
        };
    }

    private static bool ParseGatedString(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

    private static string? GetString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
    }

    private static long? GetLong(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(property, out var value)) return null;
        // SDR-18: negative sizes/counts are nonsense; treat as absent.
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number >= 0 ? number : null;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), out var parsed))
            return parsed >= 0 ? parsed : null;
        return null;
    }

    private static string? GetLfsString(JsonElement sibling, string property)
    {
        if (!sibling.TryGetProperty("lfs", out var lfs) || lfs.ValueKind != JsonValueKind.Object) return null;
        return GetString(lfs, property);
    }

    private static long? GetLfsLong(JsonElement sibling, string property)
    {
        if (!sibling.TryGetProperty("lfs", out var lfs) || lfs.ValueKind != JsonValueKind.Object) return null;
        return GetLong(lfs, property);
    }

    private static DateTimeOffset? GetDate(JsonElement element, string property)
    {
        var text = GetString(element, property);
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object) return [];
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array) return [];
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(text)) result.Add(text);
            }
        }

        return result;
    }

    // -- Preview / description helpers -------------------------------------

    private static string? ResolvePreviewUrl(string raw, string repoId)
    {
        var text = raw.Trim().Trim('<', '>');
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        if (text.StartsWith("//", StringComparison.Ordinal)) text = "https:" + text;

        string resolved;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            resolved = text;
        }
        else if (text.StartsWith("/", StringComparison.Ordinal))
        {
            // SDR-12: reject dot-segment traversal in site-relative paths.
            var sitePath = text.TrimStart('/').Split('?', '#')[0];
            if (!HasSafePathSegments(sitePath)) return null;
            resolved = SiteBase + text;
        }
        else
        {
            var relative = text;
            while (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
            relative = relative.TrimStart('/');
            if (string.IsNullOrWhiteSpace(relative) || !HasSafePathSegments(relative.Split('?', '#')[0])) return null;
            resolved = BuildResolveUrl(repoId, relative);
        }

        var path = resolved.Split('?', '#')[0];
        var extension = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(extension) && !ImageExtensions.Contains(extension)) return null;
        return resolved;
    }

    private static string? ExtractDescription(string readme)
    {
        // Skip a leading YAML frontmatter block (--- ... ---) so raw
        // license/tag metadata never becomes the card description.
        var trimmed = readme.TrimStart();
        if (trimmed.StartsWith("---", StringComparison.Ordinal))
        {
            var normalized = trimmed.Replace("\r\n", "\n");
            var end = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (end > 0) readme = normalized[(end + 4)..];
        }

        var paragraph = new List<string>();
        foreach (var rawLine in readme.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (paragraph.Count > 0) break;
                continue;
            }

            if (paragraph.Count == 0 &&
                (line.StartsWith("#", StringComparison.Ordinal) ||
                 line.StartsWith("|", StringComparison.Ordinal) ||
                 line.StartsWith("<!--", StringComparison.Ordinal) ||
                 line.StartsWith("<", StringComparison.Ordinal) ||
                 line.StartsWith("![", StringComparison.Ordinal)))
                continue;
            if (line.StartsWith("#", StringComparison.Ordinal) ||
                line.StartsWith("|", StringComparison.Ordinal))
            {
                if (paragraph.Count > 0) break;
                continue;
            }

            paragraph.Add(line);
        }

        if (paragraph.Count == 0) return null;
        var text = MarkdownImageStripRegex.Replace(string.Join(" ", paragraph), "");
        text = MarkdownLinkRegex.Replace(text, "$1");
        text = text.Replace("`", "", StringComparison.Ordinal).Replace("*", "", StringComparison.Ordinal);
        // Strip inline HTML (<br>, <p>, link tags) and decode common
        // entities so descriptions render as plain text everywhere.
        text = Regex.Replace(text, @"<br\s*/?>", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ", RegexOptions.IgnoreCase);
        text = text.Replace("&nbsp;", " ")
            .Replace("&amp;", "&")
            .Replace("&lt;", "<")
            .Replace("&gt;", ">")
            .Replace("&quot;", "\"")
            .Replace("&#39;", "'");
        text = WhitespaceRegex.Replace(text, " ").Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text.Length <= 300 ? text : text[..300].Trim();
    }

    private static bool IsModelFile(string fileName) =>
        fileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase);

    private static bool IsNested(string fileName) =>
        fileName.Contains('/') || fileName.Contains('\\');

    private static bool IsComponentFile(string fileName)
    {
        var segments = fileName.Split('/', '\\');
        string[] componentSegments = ["vae", "vae_1_0", "text_encoder", "text_encoder_2", "tokenizer", "tokenizer_2", "safety_checker"];
        foreach (var segment in segments)
        {
            foreach (var component in componentSegments)
            {
                if (string.Equals(segment, component, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        var leaf = segments[^1].ToLowerInvariant();
        return leaf.Contains("vae", StringComparison.Ordinal) ||
               leaf.Contains("clip", StringComparison.Ordinal) ||
               leaf.Contains("t5", StringComparison.Ordinal) ||
               leaf.Contains("text_encoder", StringComparison.Ordinal) ||
               leaf.Contains("text-encoder", StringComparison.Ordinal);
    }

    // SDR-12: repo/file paths must never smuggle dot segments or Windows
    // traversal spellings into a built URL. Each segment must be non-empty,
    // not "."/"..", free of colons (ADS/drive) and control characters, and
    // must not end in a dot or space (which Windows silently strips).
    internal static bool HasSafePathSegments(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (var segment in path.Split('/', '\\'))
        {
            if (segment.Length == 0) return false;
            if (segment is "." or "..") return false;
            if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
            if (segment != segment.Trim()) return false;
            if (segment.IndexOfAny(new[] { ':', '<', '>', '"', '|', '?', '*' }) >= 0) return false;
            if (segment.Any(char.IsControl)) return false;
        }

        return true;
    }

    private static string EscapePathSegments(string path)
    {
        if (!HasSafePathSegments(path))
            throw new ArgumentException($"Unsafe path segments in '{path}'.", nameof(path));
        return string.Join("/", path.Split('/', '\\').Select(Uri.EscapeDataString));
    }

    // SDR-11: SVG is executable-adjacent markup, never a cached raster
    // preview; octet-stream/missing types may still fall back to a raster
    // extension on the (already validated) URL. Anything else is rejected.
    private static string? ExtensionFromPreviewContentType(string? contentType, Uri uri)
    {
        var mediaType = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        var fromContentType = mediaType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/bmp" or "image/x-ms-bmp" => ".bmp",
            "image/avif" => ".avif",
            _ => null
        };
        if (fromContentType is not null) return fromContentType;
        if (mediaType is not null && mediaType.StartsWith("image/", StringComparison.Ordinal))
            return null;
        if (mediaType is not null and not ("application/octet-stream" or "binary/octet-stream"))
            return null;
        return ExtensionFromUrl(uri);
    }

     private static string? ExtensionFromUrl(Uri uri)
    {
        var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        return extension switch
        {
            ".png" => ".png",
            ".jpg" or ".jpeg" => ".jpg",
            ".gif" => ".gif",
            ".webp" => ".webp",
            ".bmp" => ".bmp",
            ".avif" => ".avif",
            _ => null
        };
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
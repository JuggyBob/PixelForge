using PixelForge.Domain.Models;

namespace PixelForge.Domain.Interfaces;

/// <summary>
/// Read-only access to the public Hugging Face models API (no auth token):
/// text-to-image search, per-model detail with file sizes and LFS digests,
/// README fetching, and preview-image caching. Model file downloads are the
/// responsibility of ISdImageModelManager, which consumes the URLs/digests
/// reported here.
/// </summary>
public interface IHuggingFaceService
{
    Task<IReadOnlyList<HfModelSummary>> SearchAsync(string query, HfModelSort sort, int limit, int skip,
        CancellationToken ct = default);

    Task<HfModelDetail?> GetDetailAsync(string repoId, bool includeReadme, CancellationToken ct = default);

    Task<string?> GetReadmeAsync(string repoId, CancellationToken ct = default);

    /// <summary>
    /// Downloads a preview image into CacheDirectory/hf-previews (capped at
    /// 25 MB) and returns the local file path. Throws on unreachable, invalid
    /// or oversized images.
    /// </summary>
    Task<string> CachePreviewImageAsync(string imageUrl, CancellationToken ct = default);

    /// <summary>
    /// Best raster (non-SVG) avatar image URL for a HF author/organization,
    /// or null when none is available. Used for fast list icons without
    /// fetching each model's README.
    /// </summary>
    Task<string?> GetAuthorAvatarUrlAsync(string author, CancellationToken ct = default);
}
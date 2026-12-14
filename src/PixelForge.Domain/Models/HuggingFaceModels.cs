namespace PixelForge.Domain.Models;

/// <summary>
/// Sort orders for Hugging Face text-to-image model search. The server-side
/// mapping lives in the Hugging Face service: Recommended and MostDownloaded
/// both request downloads descending (HF has no relevance ranking for an
/// empty query), Newest requests createdAt descending, MostLikes requests
/// likes descending, and Name sorts the returned page client-side by repo id.
/// </summary>
public enum HfModelSort
{
    Recommended = 0,
    Newest = 1,
    MostDownloaded = 2,
    MostLikes = 3,
    Name = 4
}

/// <summary>How a model file is expected to fit the available GPU/RAM budget.</summary>
public enum HfFitLevel
{
    FitsGpu = 0,
    PartialOffload = 1,
    FitsRamOnly = 2,
    TooLarge = 3
}

/// <summary>One row of Hugging Face search results (no file list, no README).</summary>
public sealed record HfModelSummary
{
    /// <summary>Full repository id, for example "stabilityai/stable-diffusion-xl-base-1.0".</summary>
    public required string RepoId { get; init; }

    /// <summary>Author/organization segment of <see cref="RepoId"/> (before the first '/').</summary>
    public required string Author { get; init; }

    /// <summary>Model name segment of <see cref="RepoId"/> (after the first '/').</summary>
    public required string Name { get; init; }

    public string? PipelineTag { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? LicenseName { get; init; }
    public long Likes { get; init; }
    public long Downloads { get; init; }
    public DateTimeOffset LastModified { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Best available card icon. The models API does not reliably return an
    /// author avatar in detail responses, so the detail parser falls back to
    /// the first README preview image; search summaries usually leave this null.
    /// </summary>
    public string? IconUrl { get; init; }
}

/// <summary>One file (sibling) in a Hugging Face model repository.</summary>
public sealed record HfModelFile
{
    /// <summary>Repository-relative file name exactly as reported by the API (rfilename).</summary>
    public required string FileName { get; init; }

    public required long SizeBytes { get; init; }

    /// <summary>
    /// SHA-256 of the file when the API reports one (Git LFS digest). Null for
    /// small Git-tracked files, which have no LFS digest.
    /// </summary>
    public string? Sha256 { get; init; }

    /// <summary>
    /// True for the heuristic main model file: the largest root-level
    /// .safetensors/.gguf/.ckpt file that is not a vae/clip/t5/text-encoder
    /// component (see the Hugging Face service's SelectMainModelFile).
    /// </summary>
    public bool IsMainModelFile { get; init; }

    /// <summary>
    /// Direct resolve URL for this file. The detail parser fills this with
    /// https://huggingface.co/{repoId}/resolve/main/{fileName}; installers may
    /// substitute a different URL (for example a loopback test server) and
    /// otherwise build the resolve URL themselves.
    /// </summary>
    public string? DownloadUrl { get; init; }
}

/// <summary>Full Hugging Face model detail: summary fields plus files and README data.</summary>
public sealed record HfModelDetail
{
    public required string RepoId { get; init; }
    public required string Author { get; init; }
    public required string Name { get; init; }
    public string? PipelineTag { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? LicenseName { get; init; }
    public long Likes { get; init; }
    public long Downloads { get; init; }
    public DateTimeOffset LastModified { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? IconUrl { get; init; }

    /// <summary>First plain-text paragraph of the README, when one could be derived.</summary>
    public string? Description { get; init; }

    public IReadOnlyList<HfModelFile> Files { get; init; } = [];

    /// <summary>Raw README.md markdown, or null when the repository has no README.</summary>
    public string? ReadmeMarkdown { get; init; }

    /// <summary>Absolute preview image URLs extracted from the README (at most 12, de-duplicated).</summary>
    public IReadOnlyList<string> PreviewImages { get; init; } = [];

    /// <summary>Sum of all sibling file sizes reported by the API.</summary>
    public long TotalBytes { get; init; }

    /// <summary>
    /// True when the repository is gated (the API reports gated as a boolean
    /// or as the strings "auto"/"manual"). The UI should warn that accepting
    /// the gate on huggingface.co may be required before download works.
    /// </summary>
    public bool Gated { get; init; }
}

/// <summary>Result of estimating whether a model file fits the local hardware.</summary>
public sealed record HfFitResult
{
    public required HfFitLevel Level { get; init; }

    /// <summary>Estimated accelerator memory the weights plus runtime overhead would take.</summary>
    public required long EstimatedVramBytes { get; init; }

    /// <summary>
    /// Human-readable English source string describing the level. This is
    /// intentionally a source string, not a localized resource key: the UI
    /// layer localizes display text from the level/message when rendering.
    /// </summary>
    public string? MessageKey { get; init; }
}
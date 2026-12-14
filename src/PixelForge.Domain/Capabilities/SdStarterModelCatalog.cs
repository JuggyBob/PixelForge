namespace PixelForge.Domain.Capabilities;

/// <summary>
/// One pinned starter model offered for one-click download in the AI Images
/// UI. Sizes and SHA-256 digests are pinned from Hugging Face API metadata
/// (siblings with blobs=true, LFS sha256), never guessed: a starter only
/// appears here when its repository metadata was reachable unauthenticated.
/// </summary>
public sealed record SdStarterModel
{
    public required string RepoId { get; init; }
    public required string FileName { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
    public required string DisplayName { get; init; }
    public required string IntendedUse { get; init; }
    public required string LicenseName { get; init; }
    public required string Architecture { get; init; }
    public required string RecommendedSettingsNote { get; init; }

    /// <summary>Canonical resolve URL of the pinned file on huggingface.co.</summary>
    public string DownloadUrl => $"https://huggingface.co/{RepoId}/resolve/main/{FileName}";
}

/// <summary>
/// Starter catalogue pinned from the Hugging Face API on 2026-12-09
/// (GET /api/models/{repo}?blobs=true, unauthenticated):
/// - SDXL base: the originally requested mirror
///   segmenteverything/sd_xl_base_1.0 returned HTTP 401 ("Invalid username
///   or password") and that author currently has no public repositories, so
///   the canonical upstream stabilityai/stable-diffusion-xl-base-1.0 is used
///   instead. It serves the same root file (sd_xl_base_1.0.safetensors,
///   6,938,078,334 bytes - matching the spike hf-models.json), gated=false,
///   license openrail++, LFS sha256 below from blobs=true.
/// - SDXS 512: akleine/sdxs-512 is public (gated=false, openrail++); the
///   882,587,118-byte size matches the spike hf-models.json and the sha256
///   is the blobs=true LFS digest.
/// - Illustrious XL v0.1 (OnomaAIResearch/Illustrious-XL-v0.1) was requested
///   but the API returned HTTP 401 unauthenticated (also recorded in the
///   spike hf-models.json), so it is deliberately NOT pinned here - no hash
///   is guessed. A verified follow-up candidate for the main agent to pin is
///   OnomaAIResearch/Illustrious-XL-v1.1 (gated=false, license "other" /
///   license_name "sdxl-license", Illustrious-XL-v1.1.safetensors,
///   6,938,040,728 bytes, sha256
///   536863e9f0c13b0ce834e2f8a19ada425ee4f722c0ad3d0051ec7e6adaa8156c from
///   blobs=true on 2026-12-09); it is a newer version than v0.1, so adding
///   it is a deliberate product decision, not a silent substitution.
/// </summary>
public static class SdStarterModelCatalog
{
    public static readonly SdStarterModel StableDiffusionXlBase = new()
    {
        RepoId = "stabilityai/stable-diffusion-xl-base-1.0",
        FileName = "sd_xl_base_1.0.safetensors",
        SizeBytes = 6_938_078_334,
        Sha256 = "31e35c80fc4829d14f90153f4c74cd59c90b779f6afe05a74cd6120b893f7e5b",
        DisplayName = "Stable Diffusion XL (base)",
        IntendedUse = "General-purpose text-to-image at 1024px: photos, illustration and design drafts.",
        LicenseName = "openrail++",
        Architecture = "SDXL",
        RecommendedSettingsNote = "1024x1024, 20-30 steps, CFG 5-7; Euler a or DPM++ 2M Karras are good starting samplers."
    };

    public static readonly SdStarterModel Sdxs512 = new()
    {
        RepoId = "akleine/sdxs-512",
        FileName = "sdxs.safetensors",
        SizeBytes = 882_587_118,
        Sha256 = "6cca5bfd11b588cdfb4602018c7e623d24c95fdfdc5ab2d4b9e6978b3186980f",
        DisplayName = "SDXS 512 (fast draft)",
        IntendedUse = "Fast 512px draft previews and prompt iteration; distilled for few-step generation.",
        LicenseName = "openrail++",
        Architecture = "SDXS (SDXL distilled)",
        RecommendedSettingsNote = "512x512, 4-8 steps, CFG 1-3 for fast drafts. Use a full SDXL model for final 1024px renders."
    };

    public static readonly IReadOnlyList<SdStarterModel> All = [StableDiffusionXlBase, Sdxs512];

    // DOM-08: shared normalization (trim + OrdinalIgnoreCase), RepoId-only.
    public static SdStarterModel? Find(string? repoId)
    {
        var value = CatalogLookup.NormalizeId(repoId);
        return value is null
            ? null
            : All.FirstOrDefault(m => string.Equals(m.RepoId, value, StringComparison.OrdinalIgnoreCase));
    }
}
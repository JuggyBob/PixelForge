namespace PixelForge.Application.Models;

/// <summary>
/// Pure helper that maps a GPU vendor and a user backend preference to the
/// best available stable-diffusion.cpp backend. Backend ids are the runtime
/// descriptor ids (for example "sd-cpp-cuda12"); bare backend tokens
/// ("cuda12", "vulkan", "rocm", "cpu") are accepted as well. The returned
/// value is always an entry from <paramref name="availableBackendIds"/>, or
/// null when nothing usable is available for that vendor.
/// Selection is hardware-aware: the vendor preference chain is
/// NVIDIA -&gt; CUDA 12, then Vulkan; AMD -&gt; ROCm, then Vulkan;
/// Intel -&gt; Vulkan; unknown vendor -&gt; Vulkan. CPU is always the
/// last-resort fallback. An explicit user preference (anything other than
/// "Auto") is honoured first and only falls back to the vendor chain when
/// the requested backend is not available. Backends that cannot run on
/// the detected vendor (CUDA on AMD/Intel, ROCm on NVIDIA/Intel) are
/// never auto-selected; the user can still request them explicitly.
/// Vendor and backend matching is token-based (whole words separated by
/// non-alphanumerics), so substrings inside unrelated words - "hip" in
/// "Chipset", "rtx" in "Fortx" - never classify a vendor or backend
/// (SDR-19).
/// </summary>
public static class GpuBackendSelector
{
    public const string Cuda12Token = "cuda12";
    public const string VulkanToken = "vulkan";
    public const string RocmToken = "rocm";
    public const string CpuToken = "cpu";

    private static readonly string[] KnownTokens = [Cuda12Token, VulkanToken, RocmToken, CpuToken];

    /// <summary>
    /// Normalizes a vendor string (from DXGI PCI vendor id mapping or a raw
    /// adapter description such as "AMD Radeon RX 7600 XT" or
    /// "Intel(R) UHD Graphics 770") to "NVIDIA", "AMD", "Intel" or
    /// "Unknown". Matching is on whole tokens only.
    /// </summary>
    public static string NormalizeVendor(string? vendor)
    {
        if (string.IsNullOrWhiteSpace(vendor)) return "Unknown";
        var tokens = SplitTokens(vendor);
        if (tokens.Any(t => t is "nvidia" or "geforce" or "quadro" or "rtx" or "gtx"))
            return "NVIDIA";
        if (tokens.Any(t => t is "amd" or "radeon" or "ati" or "firepro") ||
            string.Join(" ", tokens).Contains("advanced micro devices", StringComparison.Ordinal))
            return "AMD";
        if (tokens.Any(t => t is "intel" or "iris" or "uhd"))
            return "Intel";
        return "Unknown";
    }

    /// <summary>
    /// Extracts the canonical backend token ("cuda12"/"vulkan"/"rocm"/"cpu")
    /// from a preference value, a descriptor id, an install directory name,
    /// a release asset name or any other backend-ish string. Matching is on
    /// whole tokens: "hip" only counts as ROCm when it is a token of its
    /// own (never inside "Chipset"), and the CUDA overlay asset token
    /// "cudart" is not the CUDA backend. Returns null when nothing matches.
    /// </summary>
    public static string? ToBackendToken(string? value)
    {
        var tokens = SplitTokens(value);
        if (tokens.Count == 0) return null;
        // CUDA is checked before CPU so an id containing both words (there is
        // none today) resolves to the GPU backend.
        if (tokens.Any(IsCudaToken)) return Cuda12Token;
        if (tokens.Any(t => t is "rocm" or "hip")) return RocmToken;
        if (tokens.Any(t => t == VulkanToken)) return VulkanToken;
        if (tokens.Any(t => t == CpuToken)) return CpuToken;
        return null;
    }

    /// <summary>
    /// The full ordered backend-token preference chain for a vendor and an
    /// optional explicit user preference. A concrete preference (anything
    /// other than "Auto" that resolves to a backend token) comes first;
    /// the vendor chain follows, so an unavailable explicit choice falls
    /// back gracefully instead of failing.
    /// </summary>
    public static IReadOnlyList<string> PreferenceOrder(string? vendor, string? preference)
    {
        var order = new List<string>();
        var explicitToken = ExplicitPreferenceToken(preference);
        if (explicitToken is not null) order.Add(explicitToken);
        foreach (var token in VendorChain(NormalizeVendor(vendor)))
        {
            if (!order.Contains(token, StringComparer.OrdinalIgnoreCase))
                order.Add(token);
        }
        return order;
    }

    public static string? SelectPreferred(string? vendor, string? preference,
        IEnumerable<string> availableBackendIds)
    {
        var available = availableBackendIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();
        if (available.Count == 0) return null;

        foreach (var token in PreferenceOrder(vendor, preference))
        {
            var match = available.FirstOrDefault(id =>
                string.Equals(ToBackendToken(id), token, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return null;
    }

    /// <summary>
    /// Picks the best alternative backend token (different from
    /// <paramref name="preferredToken"/>) present in
    /// <paramref name="availableTokens"/> (backend tokens, descriptor ids
    /// or asset names). For a known vendor the vendor chain decides; for
    /// an unknown vendor the order is Vulkan (works across vendors), then
    /// the vendor-specific GPU backends, then CPU. Returns null when no
    /// acceptable alternative exists.
    /// </summary>
    public static string? SelectAlternativeToken(string? vendor, string? preferredToken,
        IEnumerable<string> availableTokens)
    {
        var preferred = ToBackendToken(preferredToken) ?? preferredToken?.Trim().ToLowerInvariant();
        var available = availableTokens
            .Select(ToBackendToken)
            .Where(token => token is not null &&
                            !string.Equals(token, preferred, StringComparison.OrdinalIgnoreCase))
            .Select(token => token!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (available.Count == 0) return null;

        var chain = NormalizeVendor(vendor) == "Unknown"
            ? new[] { VulkanToken, Cuda12Token, RocmToken, CpuToken }
            : PreferenceOrder(vendor, null);
        foreach (var token in chain)
        {
            if (available.Contains(token, StringComparer.OrdinalIgnoreCase))
                return token;
        }
        return null;
    }

    /// <summary>Human-readable backend name for display ("CUDA 12", "ROCm", ...).</summary>
    public static string BackendDisplayName(string? tokenOrId) =>
        ToBackendToken(tokenOrId) switch
        {
            Cuda12Token => "CUDA 12",
            RocmToken => "ROCm",
            VulkanToken => "Vulkan",
            CpuToken => "CPU",
            _ => string.IsNullOrWhiteSpace(tokenOrId) ? "unknown" : tokenOrId.Trim()
        };

    /// <summary>
    /// The settings <c>RuntimeBackendPreference</c> value matching a
    /// backend token/id ("CUDA", "Vulkan", "ROCm", "CPU"), or null when the
    /// value is not a known backend. Used to record an explicit user
    /// backend choice after a confirmed alternative-backend update.
    /// </summary>
    public static string? ToPreferenceValue(string? tokenOrId) =>
        ToBackendToken(tokenOrId) switch
        {
            Cuda12Token => "CUDA",
            VulkanToken => "Vulkan",
            RocmToken => "ROCm",
            CpuToken => "CPU",
            _ => null
        };

    /// <summary>
    /// The catalog descriptor id for a backend token/id ("sd-cpp-vulkan"),
    /// or null when the token is not one of the known SD backends.
    /// </summary>
    public static string? ToDescriptorId(string? tokenOrId)
    {
        var token = ToBackendToken(tokenOrId);
        return token is not null && KnownTokens.Contains(token, StringComparer.OrdinalIgnoreCase)
            ? $"sd-cpp-{token}"
            : null;
    }

    private static string? ExplicitPreferenceToken(string? preference)
    {
        if (string.IsNullOrWhiteSpace(preference) ||
            preference.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;
        return ToBackendToken(preference);
    }

    private static IReadOnlyList<string> VendorChain(string normalizedVendor) =>
        normalizedVendor switch
        {
            "NVIDIA" => [Cuda12Token, VulkanToken, CpuToken],
            "AMD" => [RocmToken, VulkanToken, CpuToken],
            "Intel" => [VulkanToken, CpuToken],
            // Unknown vendor: Vulkan works across GPU vendors, CPU is the
            // last resort when no GPU backend is available.
            _ => [VulkanToken, CpuToken]
        };

    private static bool IsCudaToken(string token) =>
        token == "cuda" ||
        (token.Length > 4 && token.StartsWith("cuda", StringComparison.Ordinal) &&
         token[4..].All(char.IsDigit));

    private static List<string> SplitTokens(string? value)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(value)) return tokens;
        var lower = value.ToLowerInvariant();
        var start = -1;
        for (var i = 0; i <= lower.Length; i++)
        {
            if (i < lower.Length && char.IsLetterOrDigit(lower[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                tokens.Add(lower[start..i]);
                start = -1;
            }
        }
        return tokens;
    }
}

namespace PixelForge.Domain.Capabilities;

/// <summary>
/// Shared id normalization for every catalog Find* method (DOM-08):
/// surrounding whitespace is trimmed and matching is case-insensitive
/// (StringComparison.OrdinalIgnoreCase at the call sites, whose
/// dictionaries/comparisons already use that comparer). Returns null for
/// null/empty/whitespace input so callers can skip the lookup entirely.
/// </summary>
internal static class CatalogLookup
{
    public static string? NormalizeId(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : id.Trim();
}
namespace PixelForge.Presentation.Services;

/// <summary>
/// Guards shell-open sinks against executing script/executable files named
/// by data (for example an imported history <c>OutputPath</c>, X-01). Kept in
/// sync with the import-side denylist in <c>HistoryRepository</c>.
/// </summary>
public static class SafeFileOpen
{
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".lnk", ".msi", ".msp",
        ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".jar",
        ".dll", ".sys", ".drv", ".ocx", ".cpl", ".inf", ".reg", ".scf", ".gadget",
        ".url", ".application", ".jnlp", ".sct", ".website"
    };

    // X-02: shell-opened URLs must be HTTPS on a public host, checked at
    // the sink (defense in depth behind UpdateService's trusted-URL check).
    public static bool IsSafeExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && !IsPrivateOrLocalHost(uri.Host);
    }

    private static bool IsPrivateOrLocalHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!System.Net.IPAddress.TryParse(host, out var ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) ||
                   bytes[0] == 0;
        }
        return (bytes[0] & 0xFE) == 0xFC || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80);
    }

    public static bool IsExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        // R-01: Win32 strips trailing dots/spaces, so judge the effective
        // extension ("payload.exe." is an executable to the shell).
        var effective = path.Trim().TrimEnd('.', ' ');
        return ExecutableExtensions.Contains(Path.GetExtension(effective));
    }

    /// <summary>
    /// True when the path is an existing local file that is safe to hand to
    /// the shell: fully qualified, not a URI, and not an executable/script.
    /// Directories are opened by callers via their own existence checks.
    /// </summary>
    public static bool IsSafeToOpenFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) &&
        !path.Contains("://", StringComparison.Ordinal) &&
        path.IndexOf(':', 2) < 0 && // drive colon only; no NTFS streams
        !IsExecutablePath(path) &&
        File.Exists(path);
}

using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.FileSystem;

public sealed class OutputPathService : IOutputPathService
{
    private readonly IFileNameService _fileNames;

    public OutputPathService(IFileNameService fileNames)
    {
        _fileNames = fileNames;
    }

    public string BuildOutputPath(string inputPath, string outputDirectory, string extension, string suffix,
        string? relativeDirectory, CollisionPolicy collisionPolicy, out string? adjustmentNote,
        string? preferredBaseName = null)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Choose an output directory.", nameof(outputDirectory));

        var fullInput = Path.GetFullPath(inputPath);
        var fullOutputDirectory = Path.GetFullPath(outputDirectory);
        var relative = SanitizeRelativeDirectory(relativeDirectory);
        var destinationDirectory = string.IsNullOrEmpty(relative)
            ? fullOutputDirectory
            : Path.GetFullPath(Path.Combine(fullOutputDirectory, relative));

        // Containment is checked on the lexical path above reparse resolution in
        // IsPathInside: existing junction/symlink components are resolved to their
        // canonical target and containment is re-checked there, so a link inside
        // the chosen folder cannot redirect writes outside it (while the chosen
        // folder itself being a link still counts as the chosen folder).
        // Residual TOCTOU: this reflects links present at check time only. A
        // component swapped for a junction between this check and the caller's
        // later file creation can still redirect the write; eliminating that
        // race would require handle-based, no-follow creation, which this
        // path-building API cannot provide. This narrows, not eliminates, the window.
        if (!IsPathInside(destinationDirectory, fullOutputDirectory))
            throw new InvalidOperationException("The output path would escape the selected destination folder.");

        var baseName = _fileNames.SanitizeFileName(
            string.IsNullOrWhiteSpace(preferredBaseName)
                ? Path.GetFileNameWithoutExtension(fullInput)
                : Path.GetFileNameWithoutExtension(preferredBaseName));
        var finalName = _fileNames.WithSuffix(baseName, suffix) + _fileNames.NormalizeExtension(extension);
        var desired = Path.Combine(destinationDirectory, finalName);
        adjustmentNote = null;

        if (PathsEqual(desired, fullInput))
        {
            desired = EnsureUniquePath(desired);
            // INFRA-21: generated candidates are re-checked for containment.
            if (!IsPathInside(desired, fullOutputDirectory))
                throw new InvalidOperationException("The output path would escape the selected destination folder.");
            adjustmentNote = "The output would have replaced the source file, so a unique name was used.";
            return desired;
        }

        // File-level reparse check (B8): destination containment above covers
        // directory components, but an existing desired file that is itself a
        // symlink/junction to a target outside the chosen folder would
        // canonicalize outside it. Source-symlink equality was already handled
        // above (unique name), so an escape here is a containment failure.
        // Same residual TOCTOU as above applies to the later write.
        if (!IsPathInside(desired, fullOutputDirectory))
            throw new InvalidOperationException("The output path would escape the selected destination folder.");

        switch (collisionPolicy)
        {
            case CollisionPolicy.Overwrite:
                if (File.Exists(desired))
                    adjustmentNote = "An existing output file will be replaced.";
                break;
            case CollisionPolicy.Skip:
                if (File.Exists(desired))
                    adjustmentNote = "The output file already exists and will be skipped.";
                break;
            default:
                if (File.Exists(desired))
                {
                    var unique = EnsureUniquePath(desired);
                    adjustmentNote = $"A file named {Path.GetFileName(desired)} already exists; using {Path.GetFileName(unique)}.";
                    desired = unique;
                }
                break;
        }

        // INFRA-21: re-run containment on the final candidate (including any
        // uniquified name) before returning it.
        if (!IsPathInside(desired, fullOutputDirectory))
            throw new InvalidOperationException("The output path would escape the selected destination folder.");

        return desired;
    }

    public string EnsureUniquePath(string desiredPath)
    {
        var directory = Path.GetDirectoryName(desiredPath) ?? "";
        var extension = Path.GetExtension(desiredPath);
        var name = Path.GetFileNameWithoutExtension(desiredPath);
        var candidate = desiredPath;
        var index = 1;
        // INFRA-21: broken symlinks/junctions (target does not exist yet, so
        // File.Exists/Directory.Exists are both false) are also occupied
        // names - probe LinkTarget so a unique candidate never names a link.
        while (File.Exists(candidate) || Directory.Exists(candidate) || HasLinkTarget(candidate))
        {
            candidate = Path.Combine(directory, $"{name} ({index}){extension}");
            index++;
            if (index > 100_000)
                throw new IOException("Could not find a unique output filename.");
        }

        return candidate;
    }

    public bool IsPathInside(string childPath, string parentPath)
    {
        try
        {
            var child = Path.GetFullPath(childPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetFullPath(parentPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var lexicalInside = string.Equals(child, parent, StringComparison.OrdinalIgnoreCase)
                || child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

            // Reparse-aware re-check (B8): only when a link is actually involved,
            // so ordinary paths keep the exact lexical result above. Both sides
            // are canonicalized so a chosen folder reached through a link matches
            // children under that same link.
            var (canonicalChild, childHasLink, childFailedClosed) = CanonicalizeExistingPrefix(child);
            var (canonicalParent, parentHasLink, parentFailedClosed) = CanonicalizeExistingPrefix(parent);
            // INFRA-21: fail closed when canonicalization had to give up
            // (link depth beyond the guard, or a link target that could not
            // be resolved) instead of degrading to a lexical approval.
            if (childFailedClosed || parentFailedClosed) return false;
            if (!childHasLink && !parentHasLink) return lexicalInside;
            return IsInsideCanonical(canonicalChild, canonicalParent);
        }
        catch
        {
            return false;
        }
    }

    // INFRA-21: true when the path itself is a symlink/junction even if its
    // target is missing (both Exists probes report false for broken links).
    private static bool HasLinkTarget(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return true;
        }
        catch
        {
            // Not a file link; try directory form below.
        }

        try
        {
            return new DirectoryInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsInsideCanonical(string child, string parent)
    {
        var canonicalChild = child.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var canonicalParent = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(canonicalChild, canonicalParent, StringComparison.OrdinalIgnoreCase)) return true;
        return canonicalChild.StartsWith(canonicalParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Walks the path from its root, resolving each existing component that is a
    // symlink/junction (LinkType set) via ResolveLinkTarget(final: true), and
    // returns the canonical path. Non-existing tail components are appended
    // lexically to the canonicalized existing prefix. Best-effort: any failure
    // for a component keeps its lexical form. The returned path is only used
    // for comparisons; callers keep returning the lexical desired path, so
    // non-link paths are byte-identical to before. Depth guards link cycles.
    private static (string Path, bool FoundReparsePoint, bool FailedClosed) CanonicalizeExistingPrefix(string fullPath) =>
        CanonicalizeExistingPrefix(fullPath, depth: 0);

    private static (string Path, bool FoundReparsePoint, bool FailedClosed) CanonicalizeExistingPrefix(string fullPath, int depth)
    {
        // INFRA-21: past the depth guard we can no longer prove where this
        // path really lands, so signal fail-closed instead of lexical.
        if (depth > 8) return (fullPath, true, true);
        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root)) return (fullPath, false, false);
            var remainder = fullPath[root.Length..];
            if (remainder.Length == 0) return (fullPath, false, false);
            var parts = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            var foundReparsePoint = false;
            var failedClosed = false;
            foreach (var part in parts)
            {
                var candidate = Path.Combine(current, part);
                FileSystemInfo? probe = null;
                try
                {
                    if (Directory.Exists(candidate)) probe = new DirectoryInfo(candidate);
                    else if (File.Exists(candidate)) probe = new FileInfo(candidate);
                }
                catch
                {
                    probe = null;
                }

                if (probe is null)
                {
                    // Broken symlink/junction: target-based Exists checks fail, but
                    // the link itself still exists and a later write would follow it.
                    try
                    {
                        var info = new FileInfo(candidate);
                        if (info.LinkTarget is not null) probe = info;
                    }
                    catch
                    {
                        // Not a (broken) link; treat as a non-existing component.
                    }
                }

                if (probe is null)
                {
                    current = candidate;
                    continue;
                }

                try
                {
                    if (probe.LinkTarget is not null)
                    {
                        foundReparsePoint = true;
                        var target = probe.ResolveLinkTarget(returnFinalTarget: true);
                        if (target is not null)
                        {
                            var targetPath = target.FullName;
                            if (!Path.IsPathFullyQualified(targetPath))
                                targetPath = Path.Combine(Path.GetDirectoryName(candidate) ?? root, targetPath);
                            targetPath = Path.GetFullPath(targetPath);
                            // Re-walk the resolved target: it may itself traverse further links.
                            var (resolved, resolvedHasLink, resolvedFailedClosed) = CanonicalizeExistingPrefix(targetPath, depth + 1);
                            foundReparsePoint = foundReparsePoint || resolvedHasLink;
                            failedClosed = failedClosed || resolvedFailedClosed;
                            current = resolved;
                            continue;
                        }

                        // INFRA-21: a link whose target cannot be resolved
                        // must fail closed, not degrade to lexical compare.
                        failedClosed = true;
                    }
                }
                catch
                {
                    // INFRA-21: keep the lexical candidate for this component,
                    // but fail closed overall (see IsPathInside).
                    failedClosed = true;
                }

                current = candidate;
            }

            return (current, foundReparsePoint, failedClosed);
        }
        catch
        {
            return (fullPath, false, false);
        }
    }

    public static string? SanitizeRelativeDirectory(string? relativeDirectory)
    {
        if (string.IsNullOrWhiteSpace(relativeDirectory)) return null;
        var parts = relativeDirectory
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>();
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (trimmed is "." or ".." || string.IsNullOrWhiteSpace(trimmed)) continue;
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(trimmed.Where(ch => ch >= 32 && Array.IndexOf(invalid, ch) < 0).ToArray()).Trim();
            if (!string.IsNullOrWhiteSpace(cleaned)) safe.Add(cleaned);
        }

        return safe.Count == 0 ? null : Path.Combine(safe.ToArray());
    }

    private static bool PathsEqual(string a, string b)
    {
        string fullA;
        string fullB;
        try
        {
            fullA = Path.GetFullPath(a);
            fullB = Path.GetFullPath(b);
        }
        catch
        {
            return false;
        }

        if (string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase)) return true;

        // Canonical equality (B8): a source reached through a symlinked file or
        // a junction directory must still be recognized as the same file as the
        // desired output, so overwrite protection cannot be bypassed by an alias.
        var (canonicalA, aHasLink, aFailedClosed) = CanonicalizeExistingPrefix(fullA);
        var (canonicalB, bHasLink, bFailedClosed) = CanonicalizeExistingPrefix(fullB);
        // INFRA-21: unprovable canonical forms are treated as the same file
        // (conservative: uniquify instead of ever overwriting the source).
        if (aFailedClosed || bFailedClosed) return true;
        if (!aHasLink && !bHasLink) return false;
        var trimmedA = canonicalA.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var trimmedB = canonicalB.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(trimmedA, trimmedB, StringComparison.OrdinalIgnoreCase);
    }
}

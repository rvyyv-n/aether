namespace Aether.Core.Playback;

/// <summary>
/// Normalizes local file paths for Windows long-path (&gt; 260 chars) interop with native libraries (libmpv/FFmpeg)
/// while keeping persisted/display paths free of Win32 extended-length prefixes.
/// </summary>
public static class MediaPaths
{
    private const int ExtendedPathThreshold = 248;
    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    /// <summary>
    /// Returns a Win32 extended-length path (<c>\\?\</c>) when <paramref name="path"/> is a local fully-qualified
    /// path at or above the legacy MAX_PATH boundary so native Win32 <c>CreateFileW</c> calls succeed even when
    /// OS LongPathsEnabled policy is off. URLs and shorter paths are returned unchanged.
    /// </summary>
    public static string ToNativePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length < ExtendedPathThreshold
            || path.StartsWith(ExtendedPrefix, StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal)
            || path.Contains("://", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(path))
        {
            return path;
        }

        // Win32 disables path normalization when \\?\ is present, so canonicalize '.', '..', and slashes first.
        string normalized;
        try
        {
            normalized = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }

        if (normalized.Length < ExtendedPathThreshold
            || normalized.StartsWith(ExtendedPrefix, StringComparison.Ordinal)
            || normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return normalized;
        }

        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return string.Concat(ExtendedUncPrefix, normalized.AsSpan(2));
        }

        return string.Concat(ExtendedPrefix, normalized);
    }

    /// <summary>Strips a Win32 extended-length prefix (<c>\\?\</c> or <c>\\?\UNC\</c>) for clean UI display and storage keys.</summary>
    public static string ToDisplayPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat(@"\\", path.AsSpan(ExtendedUncPrefix.Length));
        }
        if (path.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
        {
            return path[ExtendedPrefix.Length..];
        }
        return path;
    }
}

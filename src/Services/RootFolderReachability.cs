using Sportarr.Api.Models;

namespace Sportarr.Api.Services;

/// <summary>
/// Decides whether the root folder of a file can show that the file is gone.
///
/// A root folder that is gone, or that is empty, is most likely a share that
/// is down. A mount point stays as an empty folder while its share is down.
/// The state of a file under such a root is unknown, so its grace-period
/// clock must not start, and its record must not be removed.
/// </summary>
public static class RootFolderReachability
{
    /// <summary>The root folder that holds the path, or null.</summary>
    public static string? RootOf(string? path, IEnumerable<string?> rootPaths)
    {
        if (string.IsNullOrEmpty(path)) return null;
        return rootPaths
            .Where(root => !string.IsNullOrEmpty(root))
            .Select(root => root!)
            .Where(root => path.StartsWith(WithSeparator(root), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(root => root.Length)
            .FirstOrDefault();
    }

    /// <summary>True when the root folder is gone or empty.</summary>
    public static bool IsRootUnreachable(string root)
    {
        try
        {
            return !Directory.Exists(root) || !Directory.EnumerateFileSystemEntries(root).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>The root path with one trailing separator.</summary>
    public static string WithSeparator(string root) =>
        root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
}

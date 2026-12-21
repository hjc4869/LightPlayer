using System;
using System.IO;

namespace LightStudio.LightPlayer.Services;

internal static class PlaylistEntryPath
{
    /// <summary>Resolves a playlist entry against the playlist's folder; <c>file:</c> URIs become local paths, URLs are returned unchanged, and rooted or unresolvable paths keep only their separators converted.</summary>
    public static string ResolveRelativeTo(string? baseDirectory, string entry)
    {
        if (entry.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(entry, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            return uri.LocalPath;
        }

        if (entry.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate(entry, UriKind.Absolute, out uri) && !uri.IsFile)
        {
            return entry;
        }

        // Playlists written on Windows separate folders with backslashes.
        if (Path.DirectorySeparatorChar != '\\')
        {
            entry = entry.Replace('\\', '/');
        }

        if (Path.IsPathRooted(entry) || string.IsNullOrEmpty(baseDirectory))
        {
            return entry;
        }

        try
        {
            return Path.GetFullPath(Path.Combine(baseDirectory, entry));
        }
        catch (ArgumentException)
        {
            return entry;
        }
    }
}

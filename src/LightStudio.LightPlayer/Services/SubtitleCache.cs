using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Models;
using LightStudio.Logging;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Keeps a copy of every subtitle file imported off this device, so a video opened again shows
/// the subtitles it was last watched with even when the file the user chose has since moved or was
/// handed over by a picker that gave no path at all (Android, the browser). Each video's copies
/// live in a folder of their own, which is what makes them droppable one video at a time.
/// </summary>
public static class SubtitleCache
{
    private const string DirectoryName = "Subtitles";
    private const int MaxExtensionLength = 8;

    private static readonly object gate = new();
    private static HashSet<string>? importedKeys;
    private static bool listing;
    private static int version;

    /// <summary>Changes whenever an answer of <see cref="HasImports"/> may have: once listed, and on every store or drop.</summary>
    public static int Version => Volatile.Read(ref version);

    /// <summary>Lists the videos with imports off the calling thread, once, so <see cref="HasImports"/> answers from memory.</summary>
    public static void Preload()
    {
        lock (gate)
        {
            if (importedKeys is not null || listing)
            {
                return;
            }

            listing = true;
        }

        _ = AppErrorReporter.GuardAsync(() => Task.Run(ListImports));
    }

    /// <summary>Writes a copy for <paramref name="video"/> and returns where it went.</summary>
    public static string Store(MediaReference video, string? fileName, byte[] content)
    {
        ArgumentException.ThrowIfNullOrEmpty(video.Path);
        ArgumentNullException.ThrowIfNull(content);

        var folder = FolderFor(video);
        Directory.CreateDirectory(folder);
        var (name, extension) = ImportName(fileName);
        for (var copy = 1; ; copy++)
        {
            // A second import within the same second is numbered rather than written over the first.
            var path = Path.Combine(folder, copy == 1 ? name + extension : $"{name}_{copy}{extension}");
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                stream.Write(content);
                Record(KeyOf(video), imported: true);
                return path;
            }
            catch (IOException) when (File.Exists(path))
            {
            }
        }
    }

    /// <summary>
    /// Whether anything has been imported for this video, and so is there to drop. Answered from the listing
    /// <see cref="Preload"/> starts and the stores and drops made since; false until that listing is in.
    /// </summary>
    public static bool HasImports(MediaReference video)
    {
        if (string.IsNullOrEmpty(video.Path))
        {
            return false;
        }

        Preload();
        var key = KeyOf(video);
        lock (gate)
        {
            return importedKeys?.Contains(key) == true;
        }
    }

    /// <summary>Every copy imported for this video, oldest first (the names carry the moment).</summary>
    public static IReadOnlyList<string> Imports(MediaReference video)
    {
        if (string.IsNullOrEmpty(video.Path))
        {
            return [];
        }

        try
        {
            var folder = FolderFor(video);
            return Directory.Exists(folder)
                ? Directory.GetFiles(folder).OrderBy(path => path, StringComparer.Ordinal).ToArray()
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Drops every copy imported for this video.</summary>
    public static void Clear(MediaReference video)
    {
        if (string.IsNullOrEmpty(video.Path))
        {
            return;
        }

        try
        {
            Directory.Delete(FolderFor(video), recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("Video.Subtitles", $"Could not clear imported subtitles for {video.Path}.", exception);
            return;
        }

        Record(KeyOf(video), imported: false);
    }

    private static void Record(string key, bool imported)
    {
        lock (gate)
        {
            if (imported)
            {
                importedKeys?.Add(key);
            }
            else
            {
                importedKeys?.Remove(key);
            }

            version++;
        }
    }

    /// <summary>Lists the import folders, again whenever a store or drop lands while it reads.</summary>
    private static void ListImports()
    {
        while (true)
        {
            var seen = Version;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var root = Path.Combine(AppPaths.CacheDirectory, DirectoryName);
                if (Directory.Exists(root))
                {
                    foreach (var folder in Directory.EnumerateDirectories(root))
                    {
                        keys.Add(Path.GetFileName(folder));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warning("Video.Subtitles", "Could not list imported subtitles.", exception);
            }

            lock (gate)
            {
                if (version == seen)
                {
                    importedKeys = keys;
                    listing = false;
                    version++;
                    return;
                }
            }
        }
    }

    private static string FolderFor(MediaReference video) =>
        Path.Combine(AppPaths.CacheDirectory, DirectoryName, KeyOf(video));

    /// <summary>The video's identifier is not a file name, so it is kept only as a short digest.</summary>
    private static string KeyOf(MediaReference video) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            video.SourceId == LibrarySourceId.Local ? video.Path : MediaReferenceUri.Format(video))))
            .ToLowerInvariant()[..16];

    /// <summary>
    /// Names a copy after the moment it was imported rather than after the file it came from: the
    /// picked name may be anything at all, and this is what the subtitle picker goes on to show.
    /// </summary>
    private static (string Name, string Extension) ImportName(string? fileName)
    {
        // Kept, so the loader still has an extension to fall back on when the contents are a tie.
        var extension = Path.GetExtension(fileName) ?? string.Empty;
        if (extension.Length is < 2 or > MaxExtensionLength || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
        {
            extension = ".srt";
        }

        var label = string.Format(
            CultureInfo.CurrentCulture,
            Strings.Resources.VideoPlayer_SubtitleImportedFormat,
            DateTime.Now.ToString("yyyy-MM-dd HH_mm_ss", CultureInfo.InvariantCulture));
        return (SafeName(label), extension);
    }

    /// <summary>Reduces a label to something every file system will take.</summary>
    private static string SafeName(string label)
    {
        var text = new StringBuilder(label.Length);
        foreach (var character in label)
        {
            text.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), character) < 0 ? character : '_');
        }

        return text.Length == 0 ? "Imported" : text.ToString();
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database.Entities;
using LightStudio.MediaLibraryCore.IO;

namespace LightStudio.RemoteApi;

/// <summary>
/// Which server paths a client may read: indexed tracks and videos with their sidecars, media inside
/// a configured video folder, and photos that remote photo search may return.
/// </summary>
internal sealed class RemoteApiLibraryPaths : IDisposable
{
    private readonly ILocalServices services;
    private readonly bool requiresAuthentication;
    private readonly IndexedPathCache<DbMediaFile> indexedTracks;
    private readonly IndexedPathCache<DbVideoFile> indexedVideos;

    public RemoteApiLibraryPaths(ILocalServices services, bool requiresAuthentication)
    {
        this.services = services;
        this.requiresAuthentication = requiresAuthentication;
        indexedTracks = new IndexedPathCache<DbMediaFile>(services.LibraryQuery.GetLastMediaFileByPathAsync, services.LibraryScan);
        // Sidecar audio and subtitle files resolve to their video, so a client can stream all of a
        // video's tracks without opening up the rest of the server's filesystem.
        indexedVideos = new IndexedPathCache<DbVideoFile>(services.VideoLibraryQuery.GetVideoOwningPathAsync, services.LibraryScan);
    }

    /// <summary>The indexed video at <paramref name="path"/>, or the one it is a sidecar of.</summary>
    public Task<DbVideoFile?> FindVideoAsync(string? path) => indexedVideos.FindAsync(path);

    public async Task<DbMediaFile> RequireIndexedTrackAsync(string requestedPath) =>
        await indexedTracks.FindAsync(requestedPath).ConfigureAwait(false)
        ?? throw new RemoteApiException(
            HttpStatusCode.Forbidden,
            "media_not_indexed",
            "The requested media path is not present in the library index.");

    /// <summary>
    /// Widens the index check used for streaming and for metadata lookups to cover the video
    /// library: a video's own file and the sidecar audio/subtitle files the indexer recorded for it
    /// are all reachable, while anything else on the server's disk stays unreachable.
    /// </summary>
    /// <remarks>
    /// A media file sitting inside a configured video folder is reachable whether or not a scan has
    /// reached it yet, because that is exactly what browsing the library offers the client. What is
    /// served is still confined to media: the roots are shared as a library, not as a file system.
    /// </remarks>
    public async Task<StreamablePath> RequireStreamablePathAsync(string requestedPath)
    {
        if (await indexedTracks.FindAsync(requestedPath).ConfigureAwait(false) is { } track)
        {
            return new StreamablePath(track.Path, track.Id, track.FileLastModifiedDate);
        }

        if (await indexedVideos.FindAsync(requestedPath).ConfigureAwait(false) is { } video)
        {
            return new StreamablePath(requestedPath, video.Id, video.FileLastModifiedDate);
        }

        if ((FindLibraryMediaFile(requestedPath) ?? FindSearchablePhoto(requestedPath)) is { } file)
        {
            return file;
        }

        throw new RemoteApiException(
            HttpStatusCode.Forbidden,
            "media_not_indexed",
            "The requested media path is not present in the library index.");
    }

    /// <summary>
    /// A video or sidecar file inside a configured video folder that the index does not know about,
    /// or null when the path is outside the library, is not media, or does not exist.
    /// </summary>
    public StreamablePath? FindLibraryMediaFile(string requestedPath)
    {
        if (!TryResolveVideoLibraryPath(requestedPath, out var resolved))
        {
            return null;
        }

        var extension = Path.GetExtension(resolved.Path);
        if (!MediaContainerFormats.Video.Contains(extension) &&
            !MediaContainerFormats.Image.Contains(extension) &&
            !MediaContainerFormats.ExternalAudio.Contains(extension) &&
            !MediaContainerFormats.ExternalSubtitle.Contains(extension))
        {
            return null;
        }

        var info = new FileInfo(resolved.Path);
        return info.Exists ? new StreamablePath(resolved.Path, 0, info.LastWriteTimeUtc) : null;
    }

    public bool RemotePhotoSearchAvailable => requiresAuthentication &&
        services.PhotoIndex?.Status is { IsAvailable: true, Options.AllowRemoteSearch: true };

    public StreamablePath? FindSearchablePhoto(string requestedPath)
    {
        if (!RemotePhotoSearchAvailable || !MediaContainerFormats.IsImage(requestedPath))
            return null;
        try
        {
            var full = Path.GetFullPath(requestedPath);
            foreach (var configured in services.LibraryLocation.GetLibraryFolderPaths().Concat(services.LibraryLocation.GetVideoFolderPaths()))
            {
                var root = Path.GetFullPath(configured).TrimEnd(Path.DirectorySeparatorChar);
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, PathComparison()))
                    continue;
                var info = new FileInfo(full);
                if (!info.Exists || info.LinkTarget is not null)
                    return null;
                var parent = info.Directory;
                while (parent is not null && !PathsEqual(parent.FullName, root))
                {
                    if (parent.LinkTarget is not null)
                        return null;
                    parent = parent.Parent;
                }
                return new StreamablePath(full, 0, info.LastWriteTimeUtc);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("PhotoSearch", "Could not resolve a photo inside the configured library roots.", exception);
        }
        return null;
    }

    /// <summary>
    /// Resolves a browsed path and the video library root it belongs to. Normalizing before the
    /// check is what stops a <c>..</c> segment from walking out of the library.
    /// </summary>
    public (string Path, string Root) RequireVideoLibraryPath(string requestedPath) =>
        TryResolveVideoLibraryPath(requestedPath, out var resolved)
            ? resolved
            : throw new RemoteApiException(
                HttpStatusCode.Forbidden,
                "path_outside_library",
                "The requested path is not inside a video library folder.");

    public bool TryResolveVideoLibraryPath(string requestedPath, out (string Path, string Root) resolved)
    {
        string full;
        try
        {
            full = Path.GetFullPath(requestedPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            resolved = default;
            return false;
        }

        foreach (var configured in services.LibraryLocation.GetVideoFolderPaths())
        {
            var root = Path.GetFullPath(configured).TrimEnd(Path.DirectorySeparatorChar);
            if (PathsEqual(full, root) ||
                full.StartsWith(root + Path.DirectorySeparatorChar, PathComparison()))
            {
                resolved = (full, root);
                return true;
            }
        }

        resolved = default;
        return false;
    }

    public static bool PathsEqual(string left, string right) =>
        string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar),
            PathComparison());

    private static StringComparison PathComparison() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    public void Dispose()
    {
        indexedTracks.Dispose();
        indexedVideos.Dispose();
    }

    /// <summary>
    /// Path to library item lookup backing the "is this file in the library?" checks.
    /// </summary>
    /// <remarks>
    /// Every media range request runs that check, and a single track may require hundreds of small
    /// ranges. Each path's answer, found or not, is kept until a scan completes, with a short expiry
    /// for edits made outside a scan.
    /// </remarks>
    private sealed class IndexedPathCache<T> : IDisposable where T : class
    {
        private const int Capacity = 1024;
        private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

        private readonly Func<string, Task<T?>> lookup;
        private readonly ILibraryScanService scan;
        private readonly object gate = new();
        private readonly Dictionary<string, (T? Value, long LoadedAt)> entries = new(StringComparer.Ordinal);
        private long generation;

        public IndexedPathCache(Func<string, Task<T?>> lookup, ILibraryScanService scan)
        {
            this.lookup = lookup;
            this.scan = scan;
            scan.ScanCompleted += OnScanCompleted;
        }

        public async Task<T?> FindAsync(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            long started;
            lock (gate)
            {
                if (entries.TryGetValue(path, out var entry) && !IsExpired(entry.LoadedAt))
                {
                    return entry.Value;
                }

                started = generation;
            }

            var value = await lookup(path).ConfigureAwait(false);
            lock (gate)
            {
                // A scan that completed during the lookup may have changed the answer.
                if (generation == started)
                {
                    if (entries.Count >= Capacity && !entries.ContainsKey(path))
                    {
                        foreach (var key in entries.Where(pair => IsExpired(pair.Value.LoadedAt)).Select(pair => pair.Key).ToArray())
                        {
                            entries.Remove(key);
                        }

                        if (entries.Count >= Capacity)
                        {
                            entries.Clear();
                        }
                    }

                    entries[path] = (value, Environment.TickCount64);
                }
            }

            return value;
        }

        public void Dispose() => scan.ScanCompleted -= OnScanCompleted;

        private static bool IsExpired(long loadedAt) =>
            Environment.TickCount64 - loadedAt > MaxAge.TotalMilliseconds;

        private void OnScanCompleted(object? sender, LibraryScanCompletedEventArgs args)
        {
            lock (gate)
            {
                entries.Clear();
                generation++;
            }
        }
    }
}

/// <summary>A library file a client may read, with what its entity tag is made of.</summary>
internal readonly record struct StreamablePath(string Path, int Id, DateTimeOffset LastModified)
{
    public string EntityTag(long length) => $"\"{Id:x}-{LastModified.UtcTicks:x}-{length:x}\"";
}

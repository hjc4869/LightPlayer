using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Remote;
using LightStudio.LightPlayer.Services;
using LightStudio.MediaLibraryCore.IO;

namespace LightStudio.RemoteApi;

/// <summary>Folder listings of the video library, read from disk inside the configured video folders.</summary>
internal sealed class RemoteApiVideoBrowser
{
    private const int MaximumFolderPreviewPaths = 9;
    private const int MaximumPreviewFolders = 8;

    /// <summary>Lists hidden entries and fails on an unreadable folder, as the <see cref="Directory"/> methods do.</summary>
    private static readonly EnumerationOptions FolderListingOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
    };

    private readonly ILocalServices services;
    private readonly IMultiMediaPlatformIO multimediaPlatform;
    private readonly RemoteApiLibraryPaths libraryPaths;

    public RemoteApiVideoBrowser(
        ILocalServices services,
        IMultiMediaPlatformIO multimediaPlatform,
        RemoteApiLibraryPaths libraryPaths)
    {
        this.services = services;
        this.multimediaPlatform = multimediaPlatform;
        this.libraryPaths = libraryPaths;
    }

    /// <summary>
    /// Lists the subfolders of one video library folder together with either its subtitle files or
    /// its videos, or the library roots themselves when no folder is named. This is the only route
    /// that reads a path the index has never seen, so every path it touches is checked against the
    /// configured roots first.
    /// </summary>
    /// <param name="media">
    /// Whether the client is browsing the library itself, in which case the videos and pictures are
    /// listed with the sidecar tracks lying beside them; otherwise it is picking a subtitle for a
    /// video it has.
    /// </param>
    public async Task<RemoteBrowseResult> BrowseVideoLibraryAsync(
        string? requestedPath,
        bool media,
        CancellationToken cancellationToken)
    {
        var listing = await ListVideoLibraryFolderAsync(requestedPath, media, cancellationToken)
            .ConfigureAwait(false);
        if (!media)
        {
            return listing;
        }

        var listings = new Dictionary<string, RemoteBrowseResult?>
        {
            [listing.Path ?? string.Empty] = listing,
        };

        async Task<RemoteBrowseResult?> ReadFolderAsync(string? path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = path ?? string.Empty;
            if (!listings.TryGetValue(key, out var found))
            {
                try
                {
                    found = await ListVideoLibraryFolderAsync(path, true, cancellationToken).ConfigureAwait(false);
                }
                catch (RemoteApiException exception) when (
                    exception.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                {
                    found = null;
                }

                listings[key] = found;
            }

            return found;
        }

        async Task<string[]> CollectPreviewPathsAsync(string? path)
        {
            var paths = new List<string>(MaximumFolderPreviewPaths);
            var queue = new Queue<string?>();
            queue.Enqueue(path);
            for (var visited = 0; queue.Count > 0 && visited < MaximumPreviewFolders; visited++)
            {
                var current = await ReadFolderAsync(queue.Dequeue()).ConfigureAwait(false);
                if (current is null)
                {
                    continue;
                }

                foreach (var entry in current.Entries)
                {
                    if (entry.IsFolder)
                    {
                        queue.Enqueue(entry.Path);
                    }
                }

                foreach (var entry in current.Entries
                    .Where(entry => !entry.IsFolder)
                    .OrderBy(entry => entry.MediaKind == VideoMediaKind.File &&
                        MediaContainerFormats.IsImage(entry.Path) ? 1 : 0))
                {
                    paths.Add(entry.Path);
                    if (paths.Count == MaximumFolderPreviewPaths)
                    {
                        return paths.ToArray();
                    }
                }
            }

            return paths.ToArray();
        }

        var entries = new RemoteFileEntry[listing.Entries.Length];
        for (var index = 0; index < entries.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = listing.Entries[index];
            entries[index] = entry.IsFolder
                ? entry with
                {
                    PreviewPaths = await CollectPreviewPathsAsync(entry.Path).ConfigureAwait(false),
                    ItemCount = listings[entry.Path]?.Entries.Length,
                }
                : entry;
        }

        return listing with
        {
            Entries = entries,
            PreviewPaths = await CollectPreviewPathsAsync(listing.Path).ConfigureAwait(false),
        };
    }

    private async Task<RemoteBrowseResult> ListVideoLibraryFolderAsync(
        string? requestedPath,
        bool media,
        CancellationToken cancellationToken)
    {
        var discPlatform = multimediaPlatform as IVideoDiscPlatformIO;
        bool supportsDiscImages = discPlatform is not null &&
            (discPlatform.SupportsVideoDisc(VideoMediaKind.Dvd) ||
                discPlatform.SupportsVideoDisc(VideoMediaKind.BluRay));
        if (string.IsNullOrEmpty(requestedPath))
        {
            var roots = services.LibraryLocation.GetVideoFolderPaths()
                .Select(root => Path.GetFullPath(root))
                .Where(Directory.Exists)
                .Select(root => new RemoteFileEntry(root, root, true))
                .ToArray();
            return new RemoteBrowseResult(null, [], roots);
        }

        var (folder, root) = libraryPaths.RequireVideoLibraryPath(requestedPath);
        if (!Directory.Exists(folder))
        {
            throw new RemoteApiException(
                HttpStatusCode.NotFound,
                "folder_not_found",
                "The requested folder no longer exists.");
        }

        var entries = new List<RemoteFileEntry>();
        try
        {
            // One directory read gives the subfolders and, as FileInfo, a picture's size, which is
            // all its tile has to say about it.
            var children = new FileSystemEnumerable<(string? Folder, FileInfo? File)>(
                folder,
                static (ref FileSystemEntry entry) => entry.IsDirectory
                    ? (entry.ToSpecifiedFullPath(), null)
                    : (null, (FileInfo)entry.ToFileSystemInfo()),
                FolderListingOptions).ToArray();
            string[] directories = children.Where(child => child.Folder is not null).Select(child => child.Folder!).ToArray();
            if (media && await VideoDiscStructure
                .DetectAsync(multimediaPlatform, folder, directories, cancellationToken)
                .ConfigureAwait(false) is { } currentDisc)
            {
                return new RemoteBrowseResult(
                    folder,
                    BuildAncestors(folder, root),
                    discPlatform?.SupportsVideoDisc(currentDisc.MediaKind) == true
                        ? [new RemoteFileEntry(
                            Path.GetFileName(folder),
                            folder,
                            false,
                            MediaKind: currentDisc.MediaKind,
                            LastModifiedUtc: currentDisc.MarkerLastModified)]
                        : []);
            }

            foreach (string child in directories)
            {
                VideoDiscStructureInfo? disc = media
                    ? await VideoDiscStructure
                        .DetectAsync(multimediaPlatform, child, cancellationToken: cancellationToken)
                        .ConfigureAwait(false)
                    : null;
                if (disc is not null && discPlatform?.SupportsVideoDisc(disc.MediaKind) != true)
                {
                    continue;
                }

                entries.Add(new RemoteFileEntry(
                    Path.GetFileName(child),
                    child,
                    disc is null,
                    MediaKind: disc?.MediaKind ?? VideoMediaKind.File,
                    LastModifiedUtc: disc?.MarkerLastModified ?? default));
            }

            var files = children.Where(child => child.File is not null).Select(child => child.File!).ToArray();
            var audioSidecars = SidecarCandidates(files, MediaContainerFormats.ExternalAudio);
            var subtitleSidecars = SidecarCandidates(files, MediaContainerFormats.ExternalSubtitle);
            entries.AddRange(files
                .Where(file => media
                    ? (MediaContainerFormats.IsVideo(file.FullName) &&
                            (!MediaContainerFormats.DiscImage.Contains(file.Extension) || supportsDiscImages)) ||
                        MediaContainerFormats.IsImage(file.FullName)
                    : MediaContainerFormats.ExternalSubtitle.Contains(file.Extension))
                .Select(file => new RemoteFileEntry(
                    file.Name,
                    file.FullName,
                    false,
                    media && MediaContainerFormats.IsVideo(file.FullName)
                        ? [.. MediaContainerFormats.FindSidecars(file.Name, audioSidecars, MediaContainerFormats.ExternalAudio)]
                        : null,
                    media && MediaContainerFormats.IsVideo(file.FullName)
                        ? [.. MediaContainerFormats.FindSidecars(file.Name, subtitleSidecars, MediaContainerFormats.ExternalSubtitle)]
                        : null,
                    file.Length,
                    LastModifiedUtc: file.LastWriteTimeUtc,
                    CreatedUtc: file.CreationTimeUtc > DateTime.UnixEpoch ? file.CreationTimeUtc : null)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new RemoteApiException(
                HttpStatusCode.Forbidden,
                "folder_unreadable",
                "The requested folder cannot be read.");
        }

        return new RemoteBrowseResult(
            folder,
            BuildAncestors(folder, root),
            entries
                .OrderBy(entry => entry.IsFolder ? 0 : 1)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray());
    }

    private static (string Name, string Path)[] SidecarCandidates(FileInfo[] files, IReadOnlySet<string> extensions) =>
        files
            .Where(file => extensions.Contains(file.Extension))
            .Select(file => (file.Name, file.FullName))
            .ToArray();

    /// <summary>The chain from <paramref name="root"/> down to <paramref name="folder"/> inclusive.</summary>
    private static RemoteFileEntry[] BuildAncestors(string folder, string root)
    {
        var chain = new List<RemoteFileEntry>();
        for (var step = folder; step is not null; step = Path.GetDirectoryName(step))
        {
            chain.Add(new RemoteFileEntry(
                RemoteApiLibraryPaths.PathsEqual(step, root) ? step : Path.GetFileName(step),
                step,
                true));
            if (RemoteApiLibraryPaths.PathsEqual(step, root))
            {
                break;
            }
        }

        chain.Reverse();
        return chain.ToArray();
    }
}

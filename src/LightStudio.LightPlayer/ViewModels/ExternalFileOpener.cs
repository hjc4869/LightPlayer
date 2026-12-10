using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.Services.Playback;
using LightStudio.LightPlayer.ViewModels.Pages;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.Database.Entities;
using LightStudio.MediaLibraryCore.IO;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels;

/// <summary>
/// Opens files supplied from outside the library (activation, the file picker, drag and drop):
/// videos on the video player, pictures on the photo viewer, and the rest in the music queue.
/// </summary>
internal sealed class ExternalFileOpener
{
    private readonly IVideoLibraryQueryService? videoLibraryQueryService;
    private readonly IClientMediaResolver mediaResolver;
    private readonly IFileQueueExpander fileQueueExpander;
    private readonly PlaybackController playbackController;
    private readonly WarningBannerViewModel warnings;
    private readonly Func<VideoPlayerPageViewModel> openVideoSession;
    private readonly Action<AppRouteId, object?> navigate;

    public ExternalFileOpener(
        IVideoLibraryQueryService? videoLibraryQueryService,
        IClientMediaResolver mediaResolver,
        IFileQueueExpander fileQueueExpander,
        PlaybackController playbackController,
        WarningBannerViewModel warnings,
        Func<VideoPlayerPageViewModel> openVideoSession,
        Action<AppRouteId, object?> navigate)
    {
        this.videoLibraryQueryService = videoLibraryQueryService;
        this.mediaResolver = mediaResolver;
        this.fileQueueExpander = fileQueueExpander;
        this.playbackController = playbackController;
        this.warnings = warnings;
        this.openVideoSession = openVideoSession;
        this.navigate = navigate;
    }

    public async Task OpenActivationFilesAsync(IReadOnlyList<string> paths)
    {
        var (videos, photos, rest) = await ClassifyFilesAsync(paths).ConfigureAwait(false);

        if (videos.Count == 0)
        {
            await AddFilesToQueueAsync(rest, play: true).ConfigureAwait(false);

            // Only where nothing is playing: a picture opening over a video the same activation
            // asked for would take the page away from what the user is far more likely to have
            // meant by opening the two together.
            if (photos.Count > 0)
            {
                await Dispatcher.UIThread.InvokeAsync(
                    () => navigate(AppRouteId.PhotoViewer, LocalPhotoRequest(photos)));
            }

            return;
        }

        // The video engine takes the audio device over, so audio opened alongside a video only
        // lines up in the queue for when the user leaves the player.
        if (rest.Count > 0)
        {
            await AddFilesToQueueAsync(rest, play: false).ConfigureAwait(false);
        }

        await OpenVideoFilesAsync(videos).ConfigureAwait(false);
    }

    /// <summary>
    /// Sorts externally supplied paths (file picker, activation, drag and drop) into the videos to
    /// play, the pictures to show, and everything else, keeping the caller's order within each
    /// group.
    /// </summary>
    private async Task<(List<DbVideoFile> Videos, List<string> Photos, List<string> Others)> ClassifyFilesAsync(
        IReadOnlyList<string> paths)
    {
        var videos = new List<DbVideoFile>();
        var photos = new List<string>();
        var rest = new List<string>();
        foreach (var path in paths)
        {
            var (video, isPhoto) = await ClassifyFileAsync(path).ConfigureAwait(false);
            if (video is not null)
            {
                videos.Add(video);
            }
            else if (isPhoto)
            {
                photos.Add(path);
            }
            else
            {
                rest.Add(path);
            }
        }

        return (videos, photos, rest);
    }

    /// <summary>Starts a video session on the first of <paramref name="videos"/>, the rest as its playlist.</summary>
    private async Task OpenVideoFilesAsync(IReadOnlyList<DbVideoFile> videos)
    {
        var sourcedVideos = videos
            .Select(video => new Sourced<DbVideoFile>(LibrarySourceId.Local, video))
            .ToList();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _ = openVideoSession().OpenAsync(
                sourcedVideos[0], sourcedVideos, resume: false, persistPlaybackState: false);
        });
    }

    /// <summary>
    /// Opens supported image file names as photos and classifies other files by their probed media tracks.
    /// Indexed videos retain their sidecars; audio and unreadable files remain queue items.
    /// </summary>
    private async Task<(DbVideoFile? Video, bool IsPhoto)> ClassifyFileAsync(string path)
    {
        try
        {
            if (MediaContainerFormats.IsImage(path))
                return (null, true);
            if (videoLibraryQueryService is not null)
            {
                var indexed = await videoLibraryQueryService.GetVideoByPathAsync(path).ConfigureAwait(false);
                if (indexed is not null)
                {
                    return (indexed, false);
                }
            }

            var platform = await mediaResolver
                .ResolvePlatformAsync(MediaReference.Local(path))
                .ConfigureAwait(false);
            var probe = await platform
                .ProbeVideoAsync(path, withPreview: false)
                .ConfigureAwait(false);
            if (probe is null)
            {
                return (null, false);
            }

            if (probe.IsStillImage)
            {
                // A picture alongside audio is artwork for it, so the sound is what to play.
                return (null, probe.AudioStreams.Count == 0);
            }

            return (new DbVideoFile
            {
                Path = path,
                MediaKind = probe.MediaKind,
                DiscTitle = probe.DiscTitle,
                FolderPath = Path.GetDirectoryName(path) ?? string.Empty,
                FileName = MediaIdentityNames.FileName(path),
                Title = string.IsNullOrWhiteSpace(probe.Title) ? null : probe.Title,
                Duration = probe.Duration,
                Width = probe.Width,
                Height = probe.Height,
                FrameRate = probe.FrameRate,
                VideoCodec = probe.VideoCodec,
                VideoStreamIndex = probe.VideoStreamIndex,
            }, false);
        }
        catch (Exception exception)
        {
            // A file that cannot be probed is left to the queue, which reports its own failures.
            AppLog.Warning("Library.Query", $"Could not probe {path} to choose how to open it.", exception);
            return (null, false);
        }
    }

    private async Task AddFilesToQueueAsync(IReadOnlyList<string> paths, bool play)
    {
        // Parse cue sheets / probe tags off the UI thread, then apply the queue mutation on the
        // UI thread where the playback controller's queue projection is owned.
        var expansion = await fileQueueExpander.ExpandAsync(paths).ConfigureAwait(false);
        if (expansion.Items.Count == 0 && expansion.Failures.Count == 0)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ReportCueFailures(expansion.Failures);

            if (expansion.Items.Count == 0)
            {
                return;
            }

            if (play)
            {
                playbackController.PlayAll(expansion.Items, shuffle: false);
            }
            else
            {
                playbackController.EnqueueRange(expansion.Items);
            }
        });
    }

    /// <summary>
    /// Resolves dropped external files into the queue items to insert, expanding CUE sheets into
    /// their tracks. Called on the drag-drop path. Files carrying moving footage leave the drop here
    /// and open on the video player instead -- the music queue cannot play them -- exactly as if they
    /// had been opened from the file manager, and dropped pictures open on the photo viewer. Cue
    /// sheets that cannot be resolved to a playable audio file surface in the warning banner rather
    /// than failing silently.
    /// </summary>
    public async Task<IReadOnlyList<MusicPlaybackItemModel>> BuildFileItemsWithMetadataAsync(IReadOnlyList<string> paths)
    {
        var (videos, photos, rest) = await ClassifyFilesAsync(paths).ConfigureAwait(false);
        if (videos.Count > 0)
        {
            await OpenVideoFilesAsync(videos).ConfigureAwait(false);
        }
        else if (photos.Count > 0)
        {
            await Dispatcher.UIThread.InvokeAsync(
                () => navigate(AppRouteId.PhotoViewer, LocalPhotoRequest(photos)));
        }

        if (rest.Count == 0)
        {
            return [];
        }

        var expansion = await fileQueueExpander.ExpandAsync(rest).ConfigureAwait(false);
        if (expansion.Failures.Count > 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() => ReportCueFailures(expansion.Failures));
        }

        return expansion.Items;
    }

    /// <summary>Pictures opened from outside the library: the first is shown, the rest page from it.</summary>
    private static PhotoViewerRequest LocalPhotoRequest(IReadOnlyList<string> paths) =>
        new(paths.Select(MediaReference.Local).ToList(), 0);

    /// <summary>
    /// Surfaces cue sheets that could not be resolved to a playable audio file in the same warning
    /// banner used for playback/decode errors. When a sheet lives outside the sandbox-readable music
    /// folder, its audio file is reachable only if opened alongside the sheet, so the message tells
    /// the user to open both together.
    /// </summary>
    private void ReportCueFailures(IReadOnlyList<CueResolutionFailure> failures)
    {
        if (failures.Count == 0)
        {
            return;
        }

        var messages = failures.Select(failure =>
        {
            var cueName = Path.GetFileName(failure.CueFilePath);
            var referenced = string.IsNullOrWhiteSpace(failure.ReferencedFileName)
                ? Strings.Resources.Shell_CueItsAudioFile
                : $"\"{failure.ReferencedFileName}\"";
            return string.Format(Strings.Resources.Shell_CueFailureFormat, cueName, referenced);
        });

        warnings.HasWarnings = true;
        warnings.WarningText = Strings.Resources.Shell_WarnCueOpen;
        warnings.WarningDetailsText = string.Join(Environment.NewLine, messages);
    }
}

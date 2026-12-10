using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.ViewModels.Pages;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database.Entities;
using LightStudio.MediaLibraryCore.IO;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels;

public partial class ShellViewModel
{
    // The session currently on the video sheet, followed so the address tracks the video it plays.
    private VideoPlayerPageViewModel? videoSession;

    // Whether the platform was last told that a photo or video covers the shell.
    private bool isPresentingMedia;

    private MediaPageCallbacks CreateVideoCallbacks() =>
        new()
        {
            ChangeViewSettings = ChangeMediaViewSettings,
            OpenVideo = OpenVideoPlayer,
            OpenPhoto = (photo, siblings) => Navigate(
                AppRouteId.PhotoViewer,
                BuildPhotoRequest(photo, siblings)),
            ShowPhotoProperties = dialogService is null
                ? null
                : photo => ShowProperties(photo.Media, photo.FileName),
            OpenPhotoContainingFolder = photo => RevealPhotoInFileManager(photo),
            OpenFolder = value => Navigate(AppRouteId.Videos, value),
            OpenAncestorFolder = value => NavigateOrGoBackTo(AppRouteId.Videos, value),
            ShowProperties = dialogService is null
                ? null
                : video => ShowProperties(
                    new MediaReference(video.SourceId, video.Value.Path),
                    video.Value.DisplayName ?? video.Value.FileName),
            OpenContainingFolder = video => RevealVideoInFileManager(video),
            OpenContainingFolderOfFolder = RevealVideoFolderInFileManager,
            AddToPlaylist = AddVideoToPlaylist,
            AddVideosToPlaylistAsync = AddVideosToPlaylistAsync,
            ClearSubtitleCache = ClearVideoSubtitleCache,
            ClearPlaybackProgress = ClearVideoPlaybackProgress,
            MarkWatched = MarkVideosWatched,
        };

    /// <summary>Appends a video to a video playlist the user picks; music playlists are not offered.</summary>
    private async void AddVideoToPlaylist(Sourced<DbVideoFile> video) =>
        await AppErrorReporter.GuardAsync(() => AddVideosToPlaylistAsync([video]));

    private async Task AddVideosToPlaylistAsync(IReadOnlyList<Sourced<DbVideoFile>> videos)
    {
        if (videoPlaylistService is null || playlistDialogService is null)
        {
            return;
        }

        var target = await playlistDialogService.PickPlaylistAsync(PlaylistKind.Video);
        if (target is not null)
        {
            await videoPlaylistService.AddItemsAsync(
                target.Id,
                videos.Select(video => PlaylistItemModel.FromVideo(video.SourceId, video.Value)));
        }
    }

    /// <summary>Drops a video's imported subtitles, and the saved choice that pointed at them.</summary>
    private void ClearVideoSubtitleCache(Sourced<DbVideoFile> video)
    {
        var media = new MediaReference(video.SourceId, video.Value.Path);
        SubtitleCache.Clear(media);

        if (videoPlaybackStates.Get(media) is { SubtitleSourceKind: SubtitleSourceKind.Cached } state)
        {
            state.SubtitleSource = null;
            state.SubtitleStreamIndex = null;
            state.SubtitleSourceKind = SubtitleSourceKind.Indexed;
            videoPlaybackStates.Save(media, state);
        }
    }

    /// <summary>Drops the videos' display progress without disturbing their audio or subtitle choices.</summary>
    private void ClearVideoPlaybackProgress(IReadOnlyList<Sourced<DbVideoFile>> videos)
    {
        var updates = new List<(MediaReference Video, VideoPlaybackState State)>(videos.Count);
        foreach (var video in videos)
        {
            var media = new MediaReference(video.SourceId, video.Value.Path);
            if (videoPlaybackStates.Get(media) is not { } state)
            {
                continue;
            }

            state.ClearProgress();
            updates.Add((media, state));
        }

        videoPlaybackStates.SaveAll(updates);
    }

    /// <summary>Marks videos watched without playing them, keeping their track choices intact.</summary>
    private void MarkVideosWatched(IReadOnlyList<Sourced<DbVideoFile>> videos)
    {
        var updates = new List<(MediaReference Video, VideoPlaybackState State)>(videos.Count);
        foreach (var video in videos)
        {
            var media = new MediaReference(video.SourceId, video.Value.Path);
            var state = videoPlaybackStates.Get(media) ?? new VideoPlaybackState();

            // The indexed duration is the one the tile measures against; a state carrying its own
            // only wins when the index has none.
            var duration = video.Value.Duration > TimeSpan.Zero
                ? video.Value.Duration.TotalSeconds
                : state.DurationSeconds;
            if (VideoPlaybackProgressPolicy.MarkWatched(state, duration))
            {
                updates.Add((media, state));
            }
        }

        videoPlaybackStates.SaveAll(updates);
    }

    /// <summary>
    /// Puts a video on the sheet, starting a session when there is none. Music playback is stood
    /// down for as long as the sheet lives: the video pipeline opens the same audio device, and the
    /// queue is kept so the user can pick it up again afterwards.
    /// </summary>
    private void OpenVideoPlayer(
        Sourced<DbVideoFile> video,
        IReadOnlyList<Sourced<DbVideoFile>> siblings,
        bool resume)
    {
        var player = OpenVideoSession();
        _ = player.OpenAsync(video, siblings, resume);
    }

    private async Task OpenStreamLinkAsync()
    {
        if (dialogService is null || await dialogService.PromptForStreamUrlAsync() is not { } streamLink)
            return;

        await OpenStreamAsync(streamLink).ConfigureAwait(true);
    }

    private Task OpenStreamAsync(StreamLink streamLink) => OpenVideoSession().OpenStreamAsync(streamLink);

    private Task OpenStreamAsync(Uri streamUri) => OpenVideoSession().OpenStreamAsync(streamUri);

    /// <summary>Asks before a browser extension pairs, and plays what it redirects on the video sheet.</summary>
    private sealed class BrowserLinkPresenter(ShellViewModel shell) : IBrowserLinkPresenter
    {
        public async Task<bool> ConfirmPairingAsync(BrowserLinkPairingRequest request, CancellationToken cancellationToken)
        {
            if (shell.dialogService is not { } dialogs)
                return false;

            string browser = string.IsNullOrWhiteSpace(request.Browser)
                ? Strings.Resources.Common_Unknown
                : request.Browser;
            return await dialogs.ConfirmAsync(
                Strings.Resources.BrowserLink_PairTitle,
                string.Format(Strings.Resources.BrowserLink_PairMessageFormat, browser, request.Origin, request.Code),
                Strings.Resources.BrowserLink_PairConfirm,
                cancellationToken).ConfigureAwait(true);
        }

        public Task OpenSessionAsync(IBrowserVideoSession session) =>
            shell.OpenVideoSession().OpenBrowserSessionAsync(session);
    }

    /// <summary>
    /// The live video session, maximized. Creating one takes the audio device and the OS transport
    /// controls off the music queue: suspending is not enough on its own, because the OS session
    /// would still name the stopped track and a play from the lock screen would start music up
    /// behind the video.
    /// </summary>
    private VideoPlayerPageViewModel OpenVideoSession()
    {
        if (VideoSheet.Content is { } existing)
        {
            if (!VideoSheet.IsClosing)
            {
                VideoSheet.IsExpanded = true;
                return existing;
            }

            // The card is on its way out: that session ends now, and the new one gets a player of its own.
            CloseVideoSheet();
        }

        playbackController.SuspendForVideo();

        var player = new VideoPlayerPageViewModel(
            appSettingsStore,
            playbackController,
            videoPlaybackStates,
            dialogService,
            subtitleFileBrowser,
            mediaResolver,
            SetHostFullScreen,
            RequestPreferredOrientation,
            RequestKeepScreenOn,
            () => VideoSheet.MinimizeCommand.Execute(null),
            () => VideoSheet.CloseCommand.Execute(null))
        {
            IsNarrow = IsNarrow,
            GoToLocation = videoLibraryQueryService is null ? null : video =>
            {
                VideoSheet.Content?.MinimizeCommand.Execute(null);
                GoToVideoLocation(video);
            },
            OpenContainingFolder = RevealVideoInFileManager,
            AddToPlaylist = videoPlaylistService is not null && playlistDialogService is not null
                ? AddVideoToPlaylist : null,
            ShowProperties = dialogService is null ? null : video => ShowProperties(
                new MediaReference(video.SourceId, video.Value.Path),
                video.Value.DisplayName ?? video.Value.FileName),
        };

        player.TakeSystemMediaControls(playbackController.AcquireSystemMediaSession());
        Queue.IsOpen = false;
        VideoSheet.Attach(player);
        return player;
    }

    /// <summary>
    /// Ends the video session and hands the audio device, the OS transport controls and the shell's
    /// own chrome back to music. Also the handler for a play command arriving while the sheet holds
    /// the device, so starting a track anywhere in the app tears the video down first.
    /// </summary>
    private void CloseVideoSheet()
    {
        if (VideoSheet.Detach() is not { } player)
        {
            return;
        }

        playbackController.DeferPlaybackUntil(player.DisposeAsync().AsTask());
        playbackController.ResumeAfterVideo();
        NotifyBackAffordanceChanged();

        // The visible video rows carry a resume marker that the session just moved.
        RefreshVideoPlaybackProgress(CurrentPage);
    }

    private static void RefreshVideoPlaybackProgress(PageViewModelBase? page)
    {
        switch (page)
        {
            case HomePageViewModel home:
                home.RefreshPlaybackProgress();
                break;
            case MediaPageViewModel videos:
                videos.RefreshPlaybackProgress();
                break;
            case VideoPlaylistDetailPageViewModel playlist:
                playlist.RefreshPlaybackProgress();
                break;
            case PlaylistsPageViewModel { SelectedDetail: VideoPlaylistDetailPageViewModel playlist }:
                playlist.RefreshPlaybackProgress();
                break;
        }
    }

    /// <param name="fromHistory">
    /// Whether the location being restored already addresses this video, in which case the sheet
    /// arriving rewrites the current history entry rather than adding one.
    /// </param>
    private async Task ReopenVideoAsync(MediaReference media, bool fromHistory = false)
    {
        try
        {
            var video = await unifiedVideoLibraryQueryService.GetVideoByPathAsync(media).ConfigureAwait(true);
            if (video is null)
            {
                return;
            }

            var siblings = await unifiedVideoLibraryQueryService
                .GetVideosInFolderAsync(video.SourceId, video.Value.FolderPath)
                .ConfigureAwait(true);

            isRestoringVideoSheet = fromHistory;
            OpenVideoPlayer(video, siblings, resume: false);
        }
        catch (Exception exception)
        {
            // A video that is no longer indexed simply leaves the sheet closed.
            AppLog.Warning("Library.Query", $"Could not reopen the video {media.Path}.", exception);
        }
        finally
        {
            isRestoringVideoSheet = false;
        }
    }

    private static void SetHostFullScreen(bool value)
    {
        if (PlatformServices.FullScreenRequested is { } hook)
        {
            hook(value);
            return;
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } window })
        {
            if (value)
            {
                stateBeforeFullScreen = window.WindowState;
                window.WindowState = WindowState.FullScreen;
            }
            else if (window.WindowState == WindowState.FullScreen)
            {
                window.WindowState = stateBeforeFullScreen;
            }
        }
    }

    private static WindowState stateBeforeFullScreen = WindowState.Normal;

    private static void RequestPreferredOrientation(double aspectRatio) =>
        PlatformServices.PreferredOrientationRequested?.Invoke(aspectRatio);

    private static void RequestKeepScreenOn(bool value) =>
        PlatformServices.KeepScreenOnRequested?.Invoke(value);

    private void OnVideoSheetPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(VideoSheetViewModel.IsFullScreen):
                OnPropertyChanged(nameof(SafeAreaPadding));
                OnPropertyChanged(nameof(SafeAreaBackgroundMargin));
                OnPropertyChanged(nameof(SafeAreaContentMargin));
                OnPropertyChanged(nameof(SafeAreaOutsetMargin));
                OnPropertyChanged(nameof(VideoSheetMargin));
                OnPropertyChanged(nameof(QueueSafeAreaContentMargin));
                OnPropertyChanged(nameof(WindowControlsInset));
                OnPropertyChanged(nameof(NarrowTopBarMargin));
                break;

            case nameof(VideoSheetViewModel.IsShellChromeHidden):
                // Driven by the card's travel rather than by its logical state, so the navigation
                // and playback chrome only stands down once the card that replaces it has arrived.
                NotifyChromeVisibilityChanged();
                break;

            case nameof(VideoSheetViewModel.IsPictureDetached):
                // The picture left for a window of its own, or came back: the sheet stops or starts
                // covering the shell, so the host history follows it exactly like a maximize would.
                OnPropertyChanged(nameof(WindowPageTitle));
                NotifyBackAffordanceChanged();
                SyncHistory(HistorySync.StateChanged);
                UpdateMediaPresentation();
                break;

            case nameof(VideoSheetViewModel.IsExpanded):
                // The maximized card is dismissed by a back gesture, exactly like the now-playing
                // sheet, so the shell's back affordances have to reflect it.
                OnPropertyChanged(nameof(WindowPageTitle));
                NotifyBackAffordanceChanged();

                // It also covers the shell outright, so it is a host history entry of its own: the
                // browser's back drops it into its corner before the page underneath is touched. A
                // card put back by a history entry is already what that entry addresses, so it
                // rewrites the entry instead of adding one.
                SyncHistory(isRestoringVideoSheet ? HistorySync.Rearranged : HistorySync.StateChanged);
                UpdateMediaPresentation();
                break;

            case nameof(VideoSheetViewModel.Content):
                SubscribeVideoSession(VideoSheet.Content);
                UpdateNowPlayingPresentation();
                UpdateMediaPresentation();
                break;
        }
    }

    // Tells the platform whether a photo or the maximized video covers the shell, which lets a small
    // display turn with the device instead of keeping the shell's pages upright.
    private void UpdateMediaPresentation()
    {
        var presenting = CurrentPage is PhotoViewerPageViewModel || VideoSheet is { IsExpanded: true, IsVisible: true };
        if (presenting == isPresentingMedia)
        {
            return;
        }

        isPresentingMedia = presenting;
        PlatformServices.MediaPresentationChanged?.Invoke(presenting);
    }

    // Follows the session on the sheet so the address names the video actually playing, including
    // the ones the player moves to on its own at the end of a file.
    private void SubscribeVideoSession(VideoPlayerPageViewModel? player)
    {
        if (videoSession is not null)
        {
            videoSession.PropertyChanged -= OnVideoSessionPropertyChanged;
        }

        videoSession = player;

        if (videoSession is not null)
        {
            videoSession.PropertyChanged += OnVideoSessionPropertyChanged;
        }
    }

    private void OnVideoSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The sheet moved to another video by itself. The entry it was opened on is rewritten rather
        // than added to, so the address stays copyable without the history growing a step per file.
        if (e.PropertyName == nameof(INavigationParameterSource.NavigationParameter) && IsVideoSheetAddressed)
        {
            SyncHistory(HistorySync.Replaced);
        }
        else if (e.PropertyName == nameof(VideoPlayerPageViewModel.AreControlsVisible))
        {
            OnPropertyChanged(nameof(IsSystemBarHidden));
        }
    }

    private void RevealVideoInFileManager(Sourced<DbVideoFile> video)
    {
        if (mediaResolver.GetCapabilities(video.SourceId).SupportsFileReveal)
        {
            RevealInFileManager(video.Value.Path);
        }
    }

    private async void GoToVideoLocation(Sourced<DbVideoFile> video) =>
        await AppErrorReporter.GuardAsync(async () =>
        {
            var folder = await VideoFolderPaths.GetLocationAsync(
                new MediaReference(video.SourceId, video.Value.Path), sourceRegistry,
                video.Value.FolderPath, video.Value.MediaKind != VideoMediaKind.File);
            if (folder is not null)
            {
                Navigate(AppRouteId.Videos, folder);
            }
        });

    private void RevealVideoFolderInFileManager(VideoFolderReference folder)
    {
        if (folder.Path is { Length: > 0 } path &&
            mediaResolver.GetCapabilities(folder.SourceId).SupportsFileReveal)
        {
            RevealInFileManager(path);
        }
    }

    private void RevealPhotoInFileManager(PhotoFileReference photo)
    {
        if (mediaResolver.GetCapabilities(photo.Source).SupportsFileReveal)
        {
            RevealInFileManager(photo.Path);
        }
    }

    /// <summary>
    /// The picture that was opened, together with the rest of the page it came from so the viewer
    /// can be paged sideways through them.
    /// </summary>
    private static PhotoViewerRequest BuildPhotoRequest(
        PhotoFileReference photo,
        IReadOnlyList<PhotoFileReference> siblings)
    {
        var references = new List<MediaReference>(siblings.Count);
        var index = -1;
        foreach (var sibling in siblings)
        {
            if (sibling.Source == photo.Source && sibling.Path == photo.Path)
            {
                index = references.Count;
            }

            references.Add(sibling.Media);
        }

        // A page that has moved on since the tile was built may no longer list the picture at all.
        return (index < 0 ? PhotoViewerRequest.ForOne(photo.Media) : new PhotoViewerRequest(references, index)) with
        {
            PixelSize = new Size(photo.PixelWidth, photo.PixelHeight),
        };
    }
}

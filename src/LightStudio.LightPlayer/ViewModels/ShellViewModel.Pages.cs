using System;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.ViewModels.Pages;
using LightStudio.MediaLibraryCore.Database;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels;

public partial class ShellViewModel
{
    // Builds a page for the narrow layout's library pager, matching what navigating to the same
    // route would produce.
    private PageViewModelBase CreateLibraryPage(AppRouteId routeId)
    {
        var page = CreatePage(routesById[routeId], null);
        ApplyLayout(page);
        return page;
    }

    private PageViewModelBase CreatePage(AppRoute route, object? parameter)
    {
        if (route.Id == AppRouteId.Settings)
        {
            var settings = new SettingsPageViewModel(
                appSettingsStore,
                themeService,
                dialogService,
                RefreshLibraryCommand,
                lyricSourceService,
                rate => playbackController.PreferredSampleRate = rate,
                alwaysResample => playbackController.AlwaysResample = alwaysResample,
                systemSampleRateProvider,
                audioOutputSettings,
                ClearPlaybackHistoriesAsync,
                lyricsService)
            {
                IsSidebarLayout = UsesSettingsSidebar,
            };

            // A section key parameter deep-links straight to that section (see OpenRemoteAccessSettings).
            if (parameter is string sectionKey)
            {
                settings.RestoreDetail(sectionKey);
            }

            return settings;
        }

        return route.Id switch
        {
            AppRouteId.Songs => CreateSongsPage(parameter),
            AppRouteId.Albums => CreateAlbumsPage(),
            AppRouteId.Artists => CreateArtistsPage(),
            AppRouteId.AlbumDetail => CreateAlbumDetailPage(parameter, route),
            AppRouteId.ArtistDetail => CreateArtistDetailPage(parameter, route),
            AppRouteId.Search => CreateSearchPage(parameter),
            AppRouteId.Playlists => CreatePlaylistsPage(route),
            AppRouteId.PlaylistDetail => CreatePlaylistDetailPage(parameter, route),
            AppRouteId.Home => CreateHomePage(),
            AppRouteId.NowPlaying => CreateNowPlayingPage(),
            AppRouteId.Videos => CreateVideoPage(parameter),
            AppRouteId.PhotoViewer => CreatePhotoPage(parameter, route),
            _ => PlaceholderPageViewModel.Placeholder(route),
        };
    }

    /// <summary>
    /// The photo viewer receives the current photo and its ordered neighboring file references.
    /// </summary>
    private PageViewModelBase CreatePhotoPage(object? parameter, AppRoute route) => parameter switch
    {
        PhotoViewerRequest { Photos.Count: > 0 } request => CreatePhotoPage(request),
        MediaReference media when media.Path.Length > 0 =>
            CreatePhotoPage(PhotoViewerRequest.ForOne(media)),
        string path when path.Length > 0 =>
            CreatePhotoPage(PhotoViewerRequest.ForOne(MediaReference.Local(path))),
        _ => PlaceholderPageViewModel.Placeholder(route),
    };

    private PhotoViewerPageViewModel CreatePhotoPage(PhotoViewerRequest request) =>
        new(
            appSettingsStore,
            mediaResolver,
            request,
            new PhotoViewerCallbacks
            {
                LoadPreview = (media, token) => media.SourceId == LibrarySourceId.Local
                    ? photoFolderService.GetThumbnailAsync(media.Path, token)
                    : videoPreviewService?.GetPreviewAsync(media, token) ?? Task.FromResult<IImage?>(null),
                Close = NavigateBack,
                SetFullScreen = SetHostFullScreen,
                RequestPreferredOrientation = RequestPreferredOrientation,
                TryOpenInNewWindow = PlatformServices.TryOpenInNewWindow,
                ShowProperties = dialogService is null ? null : ShowProperties,
                RevealInFileManager = RevealInFileManager,
            });

    // Each folder of the video library is its own page: the parameter is the folder to show, or null
    // for the library root. The flat/folder choice only applies to the root; a folder page is always
    // browsing folders.
    private PageViewModelBase CreateVideoPage(object? parameter)
    {
        if (videoLibraryQueryService is null || videoPreviewService is null)
        {
            return PlaceholderPageViewModel.Placeholder(routesById[AppRouteId.Videos]);
        }

        var folder = parameter as VideoFolderReference;
        var page = new MediaPageViewModel(
            unifiedVideoLibraryQueryService,
            videoPreviewService,
            photoFolderService,
            videoPlaybackStates,
            CreateVideoCallbacks(),
            sourceRegistry,
            folder is null
                ? appSettingsStore.GetLibraryLayout(LibraryItemKind.Video)
                : LibraryLayoutMode.Folders,
            folder,
            videoPlaylistService,
            videoHistory)
        {
            NarrowPresentation = appSettingsStore.VideoNarrowPresentation,
        };
        if (CurrentPage is MediaPageViewModel previous)
        {
            page.SeedBreadcrumb(previous);
        }

        return CreateBrowsePage(page);
    }

    /// <summary>
    /// Drops everything the playback history setting covers, music and video alike, when the user
    /// turns it off.
    /// </summary>
    private async Task ClearPlaybackHistoriesAsync()
    {
        videoHistory.Clear();
        if (playbackHistoryService is not null)
        {
            await playbackHistoryService.ClearHistoryAsync();
        }
    }

    private PageViewModelBase CreateAlbumsPage()
    {
        var inner = new AlbumsPageViewModel(musicActions.AlbumTileActions, albumArtService, unifiedLibraryQueryService);
        MultiSelectionActions.AddMusicActions(inner.Selection, musicActions.Commands, musicActions.ResolveSelectedMusicAsync);
        return appSettingsStore.GetLibraryLayout(LibraryItemKind.Album) == LibraryLayoutMode.List
            ? CreateBrowsePage(new ListItemsPageViewModel(
                inner,
                CreateInlineAlbumDetail,
                nameof(Strings.Resources.Library_SelectAlbumHeader),
                nameof(Strings.Resources.Library_SelectItemDescription)))
            : CreateBrowsePage(inner);
    }

    private PageViewModelBase CreateArtistsPage()
    {
        var inner = new ArtistsPageViewModel(musicActions.ArtistTileActions, albumArtService, unifiedLibraryQueryService);
        MultiSelectionActions.AddMusicActions(inner.Selection, musicActions.Commands, musicActions.ResolveSelectedMusicAsync);
        return appSettingsStore.GetLibraryLayout(LibraryItemKind.Artist) == LibraryLayoutMode.List
            ? CreateBrowsePage(new ListItemsPageViewModel(
                inner,
                CreateInlineArtistDetail,
                nameof(Strings.Resources.Library_SelectArtistHeader),
                nameof(Strings.Resources.Library_SelectItemDescription)))
            : CreateBrowsePage(inner);
    }

    // Builds the album/artist detail hosted inline in the list layout's detail pane. Back returns to
    // the list (clearing the selection) instead of popping the shell's navigation stack.
    private PageViewModelBase? CreateInlineAlbumDetail(LibraryTileModel tile, Action back)
    {
        if (tile.Identifier is not { } id)
        {
            return null;
        }

        var page = new AlbumDetailPageViewModel(id, musicActions.Commands, albumArtService, unifiedLibraryQueryService, back);
        _ = LoadDetailPageAsync(page.LoadAsync());
        return page;
    }

    private PageViewModelBase? CreateInlineArtistDetail(LibraryTileModel tile, Action back)
    {
        if (tile.Identifier is not { } id)
        {
            return null;
        }

        var page = new ArtistDetailPageViewModel(id, musicActions.Commands, albumArtService, unifiedLibraryQueryService, back);
        _ = LoadDetailPageAsync(page.LoadAsync());
        return page;
    }

    private PageViewModelBase CreateAlbumDetailPage(object? parameter, AppRoute route)
    {
        if (parameter is MediaLibraryItemIdentifier id)
        {
            var page = new AlbumDetailPageViewModel(id, musicActions.Commands, albumArtService, unifiedLibraryQueryService);
            _ = LoadDetailPageAsync(page.LoadAsync());
            return page;
        }

        return PlaceholderPageViewModel.Placeholder(route);
    }

    private PageViewModelBase CreateArtistDetailPage(object? parameter, AppRoute route)
    {
        if (parameter is MediaLibraryItemIdentifier id)
        {
            var page = new ArtistDetailPageViewModel(id, musicActions.Commands, albumArtService, unifiedLibraryQueryService);
            _ = LoadDetailPageAsync(page.LoadAsync());
            return page;
        }

        return PlaceholderPageViewModel.Placeholder(route);
    }

    private PageViewModelBase CreateSearchPage(object? parameter)
    {
        var page = new SearchPageViewModel(
            parameter as SearchRequest ?? new SearchRequest(parameter as string ?? string.Empty),
            musicActions.Commands,
            albumArtService,
            unifiedLibraryQueryService,
            sourceRegistry,
            recentSearches,
            CreateVideoSearchServices(),
            CreatePhotoSearchServices());
        _ = LoadDetailPageAsync(page.LoadAsync());
        return page;
    }

    private PhotoSearchServices? CreatePhotoSearchServices() => videoPreviewService is null
        ? null
        : new PhotoSearchServices(sourceRegistry, photoFolderService, videoPreviewService, CreateVideoCallbacks(), videoHistory);

    // Null on heads with no video library, which keeps the video section off the search page there.
    private VideoSearchServices? CreateVideoSearchServices() =>
        videoLibraryQueryService is null || videoPreviewService is null
            ? null
            : new VideoSearchServices(
                unifiedVideoLibraryQueryService,
                videoPreviewService,
                videoPlaybackStates,
                CreateVideoCallbacks());

    private PageViewModelBase CreateHomePage()
    {
        var page = new HomePageViewModel(
            playbackController,
            albumArtService,
            musicActions.TrackActions,
            unifiedLibraryQueryService,
            new HomePageCallbacks
            {
                OpenAlbum = identifier => Navigate(AppRouteId.AlbumDetail, identifier),
                AlbumTileActions = musicActions.AlbumTileActions,
                ShowAllAlbums = () => Navigate(AppRouteId.Albums),
                ShowNowPlaying = ToggleNowPlaying,
            },
            CreateHomeMediaServices(),
            playbackHistoryService);
        _ = LoadDetailPageAsync(page.LoadAsync());
        return page;
    }

    // Null on heads with no video library, which keeps the video and picture rows off the home page
    // there and leaves it showing music alone.
    private HomeMediaServices? CreateHomeMediaServices() =>
        videoLibraryQueryService is null || videoPreviewService is null
            ? null
            : new HomeMediaServices(
                unifiedVideoLibraryQueryService,
                videoPreviewService,
                photoFolderService,
                videoPlaybackStates,
                sourceRegistry,
                CreateVideoCallbacks(),
                videoHistory);

    private PageViewModelBase CreateNowPlayingPage() => CreateNowPlayingContent();

    // The now-playing surface used by both presentations: the wide layout's page and the narrow
    // layout's sheet build the same view model, so lyrics, artwork and up-next behave identically.
    private NowPlayingPageViewModel CreateNowPlayingContent() =>
        new NowPlayingPageViewModel(
            playbackController,
            albumArtService,
            lyricsService,
            dialogService,
            musicActions.NavigateToArtist,
            musicActions.NavigateToAlbum);

    private PageViewModelBase CreatePlaylistsPage(AppRoute route)
    {
        if (playlistService is null || videoPlaylistService is null || playlistDialogService is null)
        {
            return PlaceholderPageViewModel.ForEmpty(route, nameof(Strings.Resources.Playlists_NoPlaylists), nameof(Strings.Resources.Playlists_SaveQueueToCreate));
        }

        return new PlaylistsPageViewModel(
            playlistService,
            videoPlaylistService,
            playlistDialogService,
            // The inline detail's header back button is shown only in the adaptive Playlists view's
            // narrow single-pane layout; PlaylistsPageViewModel drives its visibility.
            (playlist, back) => playlist.IsVideo
                ? CreateVideoPlaylistDetail(playlist.Id, back)
                : new PlaylistDetailPageViewModel(
                    playlist.Id,
                    playlistService,
                    playlistDialogService,
                    musicActions.TrackActions,
                    musicActions.PlayPlaylistItems,
                    musicActions.EnqueuePlaylistItems,
                    back,
                    musicActions.Commands),
            musicActions.PlayPlaylistItems,
            musicActions.PlayPlaylistItemsNext,
            musicActions.EnqueuePlaylistItems);
    }

    /// <summary>
    /// The video playlist detail page, or a placeholder on heads without a video library behind it.
    /// </summary>
    private PageViewModelBase CreateVideoPlaylistDetail(string playlistId, Action back)
    {
        if (videoPlaylistService is null || playlistDialogService is null || videoPreviewService is null)
        {
            return PlaceholderPageViewModel.Placeholder(routesById[AppRouteId.PlaylistDetail]);
        }

        return new VideoPlaylistDetailPageViewModel(
            playlistId,
            videoPlaylistService,
            playlistDialogService,
            unifiedVideoLibraryQueryService,
            videoPreviewService,
            videoPlaybackStates,
            new VideoPlaylistCallbacks
            {
                OpenVideo = OpenVideoPlayer,
                GoToLocation = GoToVideoLocation,
                OpenContainingFolder = RevealVideoInFileManager,
                AddToPlaylist = AddVideoToPlaylist,
                AddVideosToPlaylistAsync = AddVideosToPlaylistAsync,
                ClearPlaybackProgress = ClearVideoPlaybackProgress,
                MarkWatched = MarkVideosWatched,
            },
            back);
    }

    private PageViewModelBase CreatePlaylistDetailPage(object? parameter, AppRoute route)
    {
        if (playlistDialogService is not null && parameter is string playlistId)
        {
            if (videoPlaylistService?.GetById(playlistId) is not null)
            {
                return CreateVideoPlaylistDetail(playlistId, NavigateBack);
            }

            if (playlistService is not null)
            {
                return new PlaylistDetailPageViewModel(
                    playlistId,
                    playlistService,
                    playlistDialogService,
                    musicActions.TrackActions,
                    musicActions.PlayPlaylistItems,
                    musicActions.EnqueuePlaylistItems,
                    NavigateBack,
                    musicActions.Commands);
            }
        }

        return PlaceholderPageViewModel.Placeholder(route);
    }

    private PageViewModelBase CreateBrowsePage<TPage>(TPage page)
        where TPage : PageViewModelBase, ILibraryBrowsePageViewModel
    {
        page.ApplyViewSettings(appSettingsStore.GetLibraryViewSettings(page.Kind));
        _ = LoadBrowsePageAsync(page);
        return page;
    }

    private PageViewModelBase CreateSongsPage(object? parameter)
    {
        var folder = parameter as MusicFolderReference;
        var page = new SongsPageViewModel(musicActions.TrackActions, unifiedLibraryQueryService, sourceRegistry,
            folder is null ? appSettingsStore.GetLibraryLayout(LibraryItemKind.Song) : LibraryLayoutMode.Folders,
            folder,
            value => Navigate(AppRouteId.Songs, value),
            value => NavigateOrGoBackTo(AppRouteId.Songs, value));
        if (CurrentPage is SongsPageViewModel previous)
        {
            page.SeedBreadcrumb(previous);
        }
        MultiSelectionActions.AddMusicActions(page.Selection, musicActions.Commands);
        return CreateBrowsePage(page);
    }

    private async Task LoadDetailPageAsync(Task load)
    {
        try
        {
            await load;
        }
        catch (Exception ex)
        {
            string message = AppErrorReporter.LogAndGetMessage(
                "Library",
                "Could not load a library detail page.",
                ex);
            Dispatcher.UIThread.Post(() =>
            {
                warnings.HasWarnings = true;
                warnings.WarningText = Strings.Resources.Shell_WarnLoadPage;
                warnings.WarningDetailsText = message;
            });
        }
    }

    private async Task LoadBrowsePageAsync(ILibraryBrowsePageViewModel page)
    {
        try
        {
            await page.LoadAsync();
        }
        catch (Exception ex)
        {
            string message = AppErrorReporter.LogAndGetMessage(
                "Library",
                "Could not load a library browse page.",
                ex);
            Dispatcher.UIThread.Post(() =>
            {
                warnings.HasWarnings = true;
                warnings.WarningText = Strings.Resources.Shell_WarnLoadLibrary;
                warnings.WarningDetailsText = message;
            });
        }
    }
}

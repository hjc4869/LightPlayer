using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.Services.Playback;
using LightStudio.LightPlayer.ViewModels.Pages;
using LightStudio.MediaLibraryCore.Database;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels;

/// <summary>
/// The music library's play, queue, playlist and open actions behind track rows, album and artist
/// tiles, multi-selection, the now-playing views and the queue.
/// </summary>
internal sealed class MusicLibraryActions
{
    private readonly IUnifiedLibraryQueryService unifiedLibraryQueryService;
    private readonly ILibrarySourceRegistry sourceRegistry;
    private readonly IAppSettingsStore appSettingsStore;
    private readonly PlaybackController playbackController;
    private readonly IPlaylistService? playlistService;
    private readonly IPlaylistDialogService? playlistDialogService;
    private readonly Action<AppRouteId, object?> navigate;
    private readonly Action<string> revealInFileManager;
    private readonly TrackActionCallbacks trackActions;

    public MusicLibraryActions(
        IUnifiedLibraryQueryService unifiedLibraryQueryService,
        ILibrarySourceRegistry sourceRegistry,
        IAppSettingsStore appSettingsStore,
        PlaybackController playbackController,
        IPlaylistService? playlistService,
        IPlaylistDialogService? playlistDialogService,
        Action<AppRouteId, object?> navigate,
        Action navigateBack,
        Action<MediaReference, string> showProperties,
        Action<string> revealInFileManager)
    {
        this.unifiedLibraryQueryService = unifiedLibraryQueryService;
        this.sourceRegistry = sourceRegistry;
        this.appSettingsStore = appSettingsStore;
        this.playbackController = playbackController;
        this.playlistService = playlistService;
        this.playlistDialogService = playlistDialogService;
        this.navigate = navigate;
        this.revealInFileManager = revealInFileManager;

        trackActions = new TrackActionCallbacks
        {
            Play = PlayTrack,
            PlayNext = InsertTrackNext,
            AddToQueue = AddTrackToQueue,
            AddToPlaylist = AddTrackToPlaylist,
            OpenAlbum = OpenAlbumForTrack,
            OpenArtist = OpenArtistForTrack,
            ShowProperties = track => showProperties(track.Media, track.Title),
            OpenContainingFolder = OpenTrackFolder,
            PlayFolder = PlayMusicFolderAsync,
            PlayFolderNext = PlayMusicFolderNextAsync,
            AddFolderToQueue = AddMusicFolderToQueueAsync,
            AddFolderToPlaylist = AddMusicFolderToPlaylistAsync,
        };

        AlbumTileActions = new TileActionCallbacks
        {
            Open = OpenAlbumTile,
            Play = PlayAlbumTile,
            PlayNext = PlayAlbumTileNext,
            AddToQueue = AddAlbumTileToQueue,
            AddToPlaylist = AddAlbumTileToPlaylist,
            OpenArtist = OpenArtistForAlbumTile,
            OpenContainingFolder = OpenAlbumTileFolder,
        };

        ArtistTileActions = new TileActionCallbacks
        {
            Open = OpenArtistTile,
            Play = PlayArtistTile,
            PlayNext = PlayArtistTileNext,
            AddToQueue = AddArtistTileToQueue,
            AddToPlaylist = AddArtistTileToPlaylist,
            OpenContainingFolder = OpenArtistTileFolder,
        };

        Commands = new LibraryCommands
        {
            TrackActions = trackActions,
            AlbumTileActions = AlbumTileActions,
            ArtistTileActions = ArtistTileActions,
            PlayTracks = PlayTracks,
            ShuffleTracks = ShuffleTracks,
            PlayTracksNext = tracks => playbackController.InsertNextRange(tracks.Select(ToQueueItem).ToList()),
            AddTracksToQueue = AddTracksToQueue,
            AddTracksToPlaylist = AddTracksToPlaylist,
            AddTracksToPlaylistAsync = AddTracksToPlaylistAsync,
            OpenAlbum = id => navigate(AppRouteId.AlbumDetail, id),
            OpenArtist = id => navigate(AppRouteId.ArtistDetail, id),
            GoBack = navigateBack,
        };
    }

    public TrackActionCallbacks TrackActions => trackActions;

    public TileActionCallbacks AlbumTileActions { get; }

    public TileActionCallbacks ArtistTileActions { get; }

    public LibraryCommands Commands { get; }

    // Menu, tile and navigation handlers are `async void`, so an exception escaping one is
    // unhandled and takes the process down. In client mode every library or playlist lookup can
    // fail on the wire (e.g. the server went away), so those failures land in the warning banner.
    private static void ReportActionFailure(string warning, Exception ex) => AppErrorReporter.Report(warning, ex);

    public async void NavigateToArtist(MusicPlaybackItemModel item)
    {
        if (string.IsNullOrWhiteSpace(item.Artist))
        {
            return;
        }

        try
        {
            var selected = await unifiedLibraryQueryService.GetArtistByTrackAsync(item.Media);
            var results = await unifiedLibraryQueryService.SearchAsync(selected.DisplayName);
            var artist = results.Artists.FirstOrDefault(candidate => string.Equals(
                    candidate.NormalizedName,
                    selected.NormalizedName,
                    StringComparison.OrdinalIgnoreCase))
                ?? selected;
            navigate(AppRouteId.ArtistDetail, LibraryItemReference.Artist(artist));
        }
        catch (ArgumentException)
        {
            // The now-playing track is not in the library; nothing to navigate to.
        }
        catch (Exception ex)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnLoadPage, ex);
        }
    }

    public async void NavigateToAlbum(MusicPlaybackItemModel item)
    {
        if (string.IsNullOrWhiteSpace(item.FilePath))
        {
            return;
        }

        try
        {
            var album = await unifiedLibraryQueryService.GetAlbumByTrackAsync(item.Media);
            navigate(AppRouteId.AlbumDetail, LibraryItemReference.Album(album.SourceId, album.Value));
        }
        catch (ArgumentException)
        {
            // The now-playing track is not in the library; nothing to navigate to.
        }
        catch (Exception ex)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnLoadPage, ex);
        }
    }

    /// <summary>
    /// Shuffles every track in the library into a random order and replaces the
    /// playback queue with it, then plays from the start. The playback mode is
    /// left untouched (this only reorders the queue).
    /// </summary>
    public async Task ShuffleAllAsync()
    {
        try
        {
            var items = await LoadShuffledLibraryItemsAsync();

            playbackController.ShuffleAll(items);
        }
        catch (Exception ex)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnLoadLibrary, ex);
        }
    }

    private async Task<IReadOnlyList<MusicPlaybackItemModel>> LoadShuffledLibraryItemsAsync()
    {
        var seed = Random.Shared.NextInt64();
        for (var attempt = 0; ; attempt++)
        {
            var items = new List<MusicPlaybackItemModel>();
            string? cursor = null;
            try
            {
                do
                {
                    var page = await unifiedLibraryQueryService.GetShuffledMediaFilesPageAsync(
                        new ShuffledMediaFilePageRequest(
                            seed,
                            MediaFilePageRequest.MaxPageSize,
                            cursor));
                    items.AddRange(page.Items
                        .Select(file => TrackRowFactory.CreateRow(file, trackActions))
                        .Select(ToQueueItem));
                    // An empty page with failures means only unreachable sources are left to read.
                    cursor = page.Items.Length == 0 && page.SourceFailures is { Count: > 0 } ? null : page.NextCursor;
                }
                while (cursor is not null);

                return items;
            }
            catch (UnifiedQueryInvalidatedException) when (attempt == 0)
            {
            }
        }
    }

    private void OpenAlbumTile(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            navigate(AppRouteId.AlbumDetail, id);
        }
    }

    private void OpenArtistTile(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            navigate(AppRouteId.ArtistDetail, id);
        }
    }

    public async Task<IReadOnlyList<TrackRowModel>> ResolveSelectedMusicAsync(IReadOnlyList<SelectionItemModel> items)
    {
        var tracks = new List<TrackRowModel>();
        foreach (var tile in items.Cast<LibraryTileModel>())
        {
            if (tile.Track is { } track)
            {
                tracks.Add(track);
            }
            else if (tile.Identifier is { } identifier)
            {
                tracks.AddRange(tile.ThumbnailKind == ThumbnailKind.Artist
                    ? await ResolveArtistTracksAsync(identifier)
                    : await ResolveAlbumTracksAsync(identifier));
            }
        }

        return tracks.DistinctBy(track => track.MediaKey).ToArray();
    }

    private async void PlayAlbumTile(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                PlayTracks(await ResolveAlbumTracksAsync(id));
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void PlayAlbumTileNext(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                var tracks = await ResolveAlbumTracksAsync(id);
                playbackController.InsertNextRange(tracks.Select(ToQueueItem).ToList());
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void AddAlbumTileToQueue(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                AddTracksToQueue(await ResolveAlbumTracksAsync(id));
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void AddAlbumTileToPlaylist(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                AddTracksToPlaylist(await ResolveAlbumTracksAsync(id));
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void OpenArtistForAlbumTile(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                var reference = LibraryItemReference.Normalize(id);
                var album = await unifiedLibraryQueryService.GetAlbumAsync(
                    reference.SourceId,
                    reference.ArtistName,
                    reference.AlbumName,
                    albumGroupingKey: reference.AlbumGroupingKey);
                var tracks = string.IsNullOrWhiteSpace(album.Value.ArtistForQuery)
                    ? await unifiedLibraryQueryService.GetAlbumTracksAsync(
                        reference.SourceId,
                        album.Value.Title,
                        album.Value.ArtistForQuery,
                        albumGroupingKey: album.Value.AlbumGroupingKey)
                    : [];
                if (LibraryItemReference.HasArtistPage(album.Value, tracks.Select(track => track.Value)))
                {
                    var artistName = album.Value.Artist;
                    var artist = new UnifiedArtistReference(
                        FederatedLibraryOrdering.NormalizeArtistName(artistName),
                        artistName,
                        [reference.SourceId],
                        new Dictionary<LibrarySourceId, string> { [reference.SourceId] = artistName });
                    navigate(AppRouteId.ArtistDetail, LibraryItemReference.Artist(artist));
                }
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnLoadPage, ex);
            }
        }
    }

    private void OpenAlbumTileFolder(LibraryTileModel tile)
    {
        if (tile.CanOpenContainingFolder && tile.Media is { } media)
        {
            revealInFileManager(media.Path);
        }
    }

    private async void PlayArtistTile(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                PlayTracks(await ResolveArtistTracksAsync(id));
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void PlayArtistTileNext(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                var tracks = await ResolveArtistTracksAsync(id);
                playbackController.InsertNextRange(tracks.Select(ToQueueItem).ToList());
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void AddArtistTileToQueue(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                AddTracksToQueue(await ResolveArtistTracksAsync(id));
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void AddArtistTileToPlaylist(LibraryTileModel tile)
    {
        if (tile.Identifier is { } id)
        {
            try
            {
                AddTracksToPlaylist(await ResolveArtistTracksAsync(id));
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async void OpenArtistTileFolder(LibraryTileModel tile)
    {
        if (tile.CanOpenContainingFolder && tile.Identifier is { } id)
        {
            try
            {
                var tracks = await ResolveArtistTracksAsync(id);
                if (tracks.FirstOrDefault(track => track.CanOpenContainingFolder) is { } track)
                {
                    OpenTrackFolder(track);
                }
            }
            catch (Exception ex)
            {
                ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            }
        }
    }

    private async Task<IReadOnlyList<TrackRowModel>> ResolveAlbumTracksAsync(MediaLibraryItemIdentifier id)
    {
        var reference = LibraryItemReference.Normalize(id);
        var album = await unifiedLibraryQueryService.GetAlbumAsync(
            reference.SourceId,
            reference.ArtistName,
            reference.AlbumName,
            albumGroupingKey: reference.AlbumGroupingKey);
        var files = await unifiedLibraryQueryService.GetAlbumTracksAsync(
            reference.SourceId,
            album.Value.Title,
            album.Value.ArtistForQuery,
            albumGroupingKey: album.Value.AlbumGroupingKey);
        return files
            .Select(file => TrackRowFactory.CreateRow(file, trackActions))
            .OrderBy(row => row.DiscNumber)
            .ThenBy(row => row.TrackNumber)
            .ToList();
    }

    private async Task<IReadOnlyList<TrackRowModel>> ResolveArtistTracksAsync(MediaLibraryItemIdentifier id)
    {
        var reference = LibraryItemReference.Normalize(id);
        var artist = reference.UnifiedArtist ?? new UnifiedArtistReference(
            reference.ArtistName ?? string.Empty,
            reference.ArtistName ?? string.Empty,
            [reference.SourceId],
            new Dictionary<LibrarySourceId, string>
            {
                [reference.SourceId] = reference.ArtistName ?? string.Empty,
            });
        var files = await unifiedLibraryQueryService.GetArtistTracksAsync(artist);
        return TrackRowFactory.OrderByAlbumThenTrack(
            files.Items.Select(file => TrackRowFactory.CreateRow(file, trackActions)));
    }

    private void PlayTrack(TrackRowModel track)
    {
        if (track.AsyncPlaybackContext is { } asyncContext)
        {
            _ = PlayTrackAsync(track, asyncContext);
            return;
        }

        // Activating a row replaces the now-playing queue with the whole list it is
        // shown in and starts at the tapped track. Rows without a list context fall
        // back to single-track play.
        var context = track.PlaybackContext?.Invoke();
        if (context is { Count: > 0 })
        {
            var ordered = context.ToList();
            var index = ordered.IndexOf(track);
            if (index >= 0)
            {
                playbackController.PlayAllFrom(ordered.Select(ToQueueItem).ToList(), index);
                return;
            }
        }

        playbackController.PlayNow(ToQueueItem(track));
    }

    private async Task PlayTrackAsync(
        TrackRowModel track,
        Func<Task<IReadOnlyList<TrackRowModel>>> contextProvider)
    {
        try
        {
            var ordered = await contextProvider();
            var index = -1;
            for (var itemIndex = 0; itemIndex < ordered.Count; itemIndex++)
            {
                var item = ordered[itemIndex];
                if (item.SourceId == track.SourceId &&
                    item.MediaFileId == track.MediaFileId &&
                    item.StartTimeMs == track.StartTimeMs)
                {
                    index = itemIndex;
                    break;
                }
            }

            if (index >= 0)
            {
                playbackController.PlayAllFrom(ordered.Select(ToQueueItem).ToList(), index);
            }
            else
            {
                playbackController.PlayNow(ToQueueItem(track));
            }
        }
        catch (Exception exception)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnLoadLibrary, exception);
        }
    }

    private void AddTrackToQueue(TrackRowModel track) =>
        playbackController.Enqueue(ToQueueItem(track));

    private void InsertTrackNext(TrackRowModel track) =>
        playbackController.InsertNext(ToQueueItem(track));

    private void OpenTrackFolder(TrackRowModel track) => revealInFileManager(track.FilePath);

    // Resolve the album/artist for a track from its backing file, then navigate. The lookup
    // runs off the UI thread; a track that isn't in the library (e.g. an ad-hoc dropped file, or
    // one whose artist has no page) throws, which we swallow so the menu action is a safe no-op.
    private void OpenAlbumForTrack(TrackRowModel track) => OpenAlbumForMedia(track.Media);

    public async void OpenAlbumForMedia(MediaReference media)
    {
        if (string.IsNullOrEmpty(media.Path))
        {
            return;
        }

        try
        {
            var album = await unifiedLibraryQueryService.GetAlbumByTrackAsync(media);
            navigate(AppRouteId.AlbumDetail, LibraryItemReference.Album(album.SourceId, album.Value));
        }
        catch (ArgumentException)
        {
        }
        catch (Exception ex)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnLoadPage, ex);
        }
    }

    private void OpenArtistForTrack(TrackRowModel track) => OpenArtistForMedia(track.Media);

    public async void OpenArtistForMedia(MediaReference media)
    {
        if (string.IsNullOrEmpty(media.Path))
        {
            return;
        }

        try
        {
            var artist = await unifiedLibraryQueryService.GetArtistByTrackAsync(media);
            navigate(AppRouteId.ArtistDetail, LibraryItemReference.Artist(artist));
        }
        catch (ArgumentException)
        {
        }
        catch (Exception ex)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnLoadPage, ex);
        }
    }

    private static MusicPlaybackItemModel ToQueueItem(TrackRowModel track) =>
        new(
            track.Title,
            track.Artist,
            track.Album,
            track.DurationTime,
            track.FilePath,
            track.StartTimeMs,
            track.SourceId);

    private void PlayTracks(IReadOnlyList<TrackRowModel> tracks)
    {
        if (tracks.Count > 0)
        {
            playbackController.PlayAll(tracks.Select(ToQueueItem).ToList(), shuffle: false);
        }
    }

    private void ShuffleTracks(IReadOnlyList<TrackRowModel> tracks)
    {
        if (tracks.Count > 0)
        {
            playbackController.PlayAll(tracks.Select(ToQueueItem).ToList(), shuffle: true);
        }
    }

    private void AddTracksToQueue(IReadOnlyList<TrackRowModel> tracks)
    {
        if (tracks.Count > 0)
        {
            playbackController.EnqueueRange(tracks.Select(ToQueueItem).ToList());
        }
    }

    private Task PlayMusicFolderAsync(MusicFolderReference folder) =>
        ApplyToMusicFolderAsync(folder, tracks =>
        {
            PlayTracks(tracks);
            return Task.CompletedTask;
        });

    private Task PlayMusicFolderNextAsync(MusicFolderReference folder) =>
        ApplyToMusicFolderAsync(folder, tracks =>
        {
            playbackController.InsertNextRange(tracks.Select(ToQueueItem).ToList());
            return Task.CompletedTask;
        });

    private Task AddMusicFolderToQueueAsync(MusicFolderReference folder) =>
        ApplyToMusicFolderAsync(folder, tracks =>
        {
            AddTracksToQueue(tracks);
            return Task.CompletedTask;
        });

    private Task AddMusicFolderToPlaylistAsync(MusicFolderReference folder) =>
        ApplyToMusicFolderAsync(folder, AddTracksToPlaylistAsync);

    private async Task ApplyToMusicFolderAsync(
        MusicFolderReference folder,
        Func<IReadOnlyList<TrackRowModel>, Task> action)
    {
        try
        {
            var tracks = await ResolveMusicFolderTracksAsync(folder);
            if (tracks.Count > 0)
            {
                await action(tracks);
            }
        }
        catch (Exception exception)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, exception);
        }
    }

    private async Task<IReadOnlyList<TrackRowModel>> ResolveMusicFolderTracksAsync(MusicFolderReference folder)
    {
        if (!sourceRegistry.TryGetSource(folder.SourceId, out var source) || !source.LoadMusic)
        {
            return [];
        }

        var settings = appSettingsStore.GetLibraryViewSettings(LibraryItemKind.Song)
            .Normalized(LibraryItemKind.Song);
        var files = await MusicFolderTrackResolver.ResolveAsync(
            source, folder, settings.Sort, settings.Ascending);
        return files.Select(file => TrackRowFactory.CreateRow(file, trackActions)).ToArray();
    }

    /// <summary>
    /// Resolves a library item dragged onto the now-playing queue into the ordered
    /// playback items to insert, mirroring the order they would have if added through
    /// their normal play/queue actions (albums and artists in disc/track order, a
    /// playlist in its stored order, a single track as itself).
    /// </summary>
    public async Task<IReadOnlyList<MusicPlaybackItemModel>> ResolveInsertPayloadAsync(LibraryInsertPayload payload)
    {
        try
        {
            switch (payload.Kind)
            {
                case LibraryInsertKind.Album when payload.Identifier is { } albumId:
                    return (await ResolveAlbumTracksAsync(albumId)).Select(ToQueueItem).ToList();
                case LibraryInsertKind.Artist when payload.Identifier is { } artistId:
                    return (await ResolveArtistTracksAsync(artistId)).Select(ToQueueItem).ToList();
                case LibraryInsertKind.Track when payload.Track is { } track:
                    return new[] { ToQueueItem(track) };
                case LibraryInsertKind.Playlist when payload.Playlist is { } playlist:
                    return playlist.Items.Select(item => item.ToPlaybackItem()).ToList();
                case LibraryInsertKind.MusicFolder when payload.MusicFolder is { } folder:
                    return (await ResolveMusicFolderTracksAsync(folder)).Select(ToQueueItem).ToList();
                default:
                    return Array.Empty<MusicPlaybackItemModel>();
            }
        }
        catch (Exception ex)
        {
            // The drop handler is `async void`; dropping nothing beats tearing the app down.
            ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
            return Array.Empty<MusicPlaybackItemModel>();
        }
    }

    private async void AddTrackToPlaylist(TrackRowModel track)
    {
        if (playlistService is null || playlistDialogService is null)
        {
            return;
        }

        try
        {
            var target = await playlistDialogService.PickPlaylistAsync();
            if (target is not null)
            {
                await playlistService.AddItemsAsync(target.Id, new[] { ToPlaylistItem(track) });
            }
        }
        catch (Exception ex)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
        }
    }

    private async void AddTracksToPlaylist(IReadOnlyList<TrackRowModel> tracks) =>
        await AppErrorReporter.GuardAsync(() => AddTracksToPlaylistAsync(tracks));

    private async Task AddTracksToPlaylistAsync(IReadOnlyList<TrackRowModel> tracks)
    {
        if (playlistService is null || playlistDialogService is null || tracks.Count == 0)
        {
            return;
        }

        var target = await playlistDialogService.PickPlaylistAsync();
        if (target is not null)
        {
            await playlistService.AddItemsAsync(target.Id, tracks.Select(ToPlaylistItem).ToList());
        }
    }

    public void PlayPlaylistItems(IReadOnlyList<PlaylistItemModel> items, bool shuffle)
    {
        if (items.Count > 0)
        {
            playbackController.PlayAll(items.Select(item => item.ToPlaybackItem()).ToList(), shuffle);
        }
    }

    public void EnqueuePlaylistItems(IReadOnlyList<PlaylistItemModel> items)
    {
        if (items.Count > 0)
        {
            playbackController.EnqueueRange(items.Select(item => item.ToPlaybackItem()).ToList());
        }
    }

    public void PlayPlaylistItemsNext(IReadOnlyList<PlaylistItemModel> items) =>
        playbackController.InsertNextRange(items.Select(item => item.ToPlaybackItem()).ToList());

    public async Task SaveQueueAsPlaylistAsync(string name)
    {
        if (playlistService is null)
        {
            return;
        }

        var items = playbackController.QueueItems.Select(PlaylistItemModel.FromPlaybackItem).ToList();
        try
        {
            var playlist = await playlistService.CreateAsync(name);
            if (items.Count > 0)
            {
                await playlistService.AddItemsAsync(playlist.Id, items);
            }
        }
        catch (Exception ex)
        {
            ReportActionFailure(Strings.Resources.Shell_WarnActionFailed, ex);
        }
    }

    public async Task SaveQueueAsPlaylistFromMenuAsync()
    {
        if (playlistService is null || playlistDialogService is null)
        {
            return;
        }

        var name = await playlistDialogService.PromptForTitleAsync(
            Strings.Resources.QueuePane_SaveAsPlaylist,
            Strings.Resources.Common_Save);
        if (!string.IsNullOrWhiteSpace(name))
        {
            await SaveQueueAsPlaylistAsync(name);
        }
    }

    private static PlaylistItemModel ToPlaylistItem(TrackRowModel track) =>
        new(
            track.Title,
            track.Artist,
            track.Album,
            track.FilePath,
            track.DurationTime,
            track.StartTimeMs,
            track.SourceId);
}

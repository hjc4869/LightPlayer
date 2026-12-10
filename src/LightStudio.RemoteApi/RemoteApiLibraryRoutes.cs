using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Remote;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.Database.Entities;
using LightStudio.MediaLibraryCore.IO;
using static LightStudio.RemoteApi.RemoteApiJson;
using static LightStudio.RemoteApi.RemoteApiQuery;

namespace LightStudio.RemoteApi;

/// <summary>
/// The library routes, each answered by method and exact path: server info, music, video and photo
/// queries, browse indexes, scans, media metadata, and the byte resources of library files.
/// </summary>
internal sealed class RemoteApiLibraryRoutes
{
    private readonly ILocalServices services;
    private readonly IMultiMediaPlatformIO multimediaPlatform;
    private readonly RemoteApiAccess access;
    private readonly RemoteApiLibraryPaths libraryPaths;
    private readonly RemoteApiStreamRoutes streamRoutes;
    private readonly ScanEventBuffer scanEvents;
    private readonly RemoteApiVideoBrowser videoBrowser;
    private readonly RemoteApiMediaResponses mediaResponses;
    private readonly RemoteApiPreviews previews;

    public RemoteApiLibraryRoutes(
        ILocalServices services,
        IMultiMediaPlatformIO multimediaPlatform,
        RemoteApiAccess access,
        RemoteApiLibraryPaths libraryPaths,
        RemoteApiStreamRoutes streamRoutes,
        ScanEventBuffer scanEvents,
        RemoteApiVideoBrowser videoBrowser,
        RemoteApiMediaResponses mediaResponses,
        RemoteApiPreviews previews)
    {
        this.services = services;
        this.multimediaPlatform = multimediaPlatform;
        this.access = access;
        this.libraryPaths = libraryPaths;
        this.streamRoutes = streamRoutes;
        this.scanEvents = scanEvents;
        this.videoBrowser = videoBrowser;
        this.mediaResponses = mediaResponses;
        this.previews = previews;
    }

    public async Task<bool> TryHandleFixedRouteAsync(
        HttpListenerContext context,
        string path,
        CancellationToken cancellationToken)
    {
        var method = context.Request.HttpMethod;

        if (method == "GET" && path == "/api/v1/server")
        {
            RemoteTranscodeCapabilities? transcoding = streamRoutes.AdvertisedTranscoding();
            var capabilities = new List<string> { RemoteStreamDefaults.PacketStreamCapability, RemoteApiDefaults.MediaBrowseCapability };
            if (transcoding is not null)
                capabilities.Add(RemoteStreamDefaults.TranscodeCapability);
            if (libraryPaths.RemotePhotoSearchAvailable)
                capabilities.Add(RemoteApiDefaults.PhotoSearchCapability);
            await WriteJsonAsync(
                context,
                new RemoteServerInfo(
                    "LightPlayer",
                    "1",
                    access.RequiresAuthentication,
                    capabilities.ToArray(),
                    transcoding))
                .ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/photos/search")
        {
            if (!libraryPaths.RemotePhotoSearchAvailable)
            {
                await WriteJsonAsync(context, new PhotoSearchPage([], null, false)).ConfigureAwait(false);
                return true;
            }
            var query = RequiredQuery(context, "q");
            var limitText = context.Request.QueryString["limit"];
            var limit = limitText is null ? 20
                : int.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            if (query.Length > 2048 || limit is < 1 or > 100)
                throw new RemoteApiException(HttpStatusCode.BadRequest, "invalid_photo_query", "Photo search accepts up to 2048 query characters and 1-100 results per page.");
            PhotoSearchPage page;
            try
            {
                page = await services.PhotoIndex!.SearchAsync(query, limit, context.Request.QueryString["cursor"], cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                throw new RemoteApiException(HttpStatusCode.BadRequest, "invalid_photo_query", exception.Message);
            }
            page = libraryPaths.RemotePhotoSearchAvailable
                ? page with { Items = page.Items.Where(item => libraryPaths.FindSearchablePhoto(item.Path) is not null).ToArray() }
                : new PhotoSearchPage([], null, false);
            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/library/folders")
        {
            await WriteJsonAsync(context, services.LibraryLocation.GetLibraryFolderPaths().ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/library/video-folders")
        {
            await WriteJsonAsync(context, services.LibraryLocation.GetVideoFolderPaths().ToArray()).ConfigureAwait(false);
            return true;
        }

        if (path is "/api/v1/tracks/index" or "/api/v1/tracks/index/items")
        {
            return await HandleBrowseIndexAsync(context, path,
                services.LibraryQuery as ILibraryBrowseIndexQuery<DbMediaFile>, cancellationToken).ConfigureAwait(false);
        }

        if (path is "/api/v1/albums/index" or "/api/v1/albums/index/items")
        {
            return await HandleBrowseIndexAsync(context, path,
                services.LibraryQuery as ILibraryBrowseIndexQuery<MediaLibraryAlbum>, cancellationToken).ConfigureAwait(false);
        }

        if (path is "/api/v1/artists/index" or "/api/v1/artists/index/items")
        {
            return await HandleBrowseIndexAsync(context, path,
                services.LibraryQuery as ILibraryBrowseIndexQuery<MediaLibraryArtistBrowseItem>, cancellationToken).ConfigureAwait(false);
        }

        if (path is "/api/v1/videos/index" or "/api/v1/videos/index/items")
        {
            return await HandleBrowseIndexAsync(context, path,
                services.VideoLibraryQuery as ILibraryBrowseIndexQuery<DbVideoFile>, cancellationToken).ConfigureAwait(false);
        }

        if (path is "/api/v1/media/index" or "/api/v1/media/index/items")
        {
            return await HandleBrowseIndexAsync(context, path,
                services.VideoLibraryQuery as ILibraryBrowseIndexQuery<IndexedMediaFile>, cancellationToken).ConfigureAwait(false);
        }

        if (method == "GET" && path == "/api/v1/media")
        {
            var page = await ExecutePageQueryAsync(() => LibraryBrowseIndexes.GetMediaItemsPageAsync(
                services.VideoLibraryQuery, ParsePageRequest(context), cancellationToken)).ConfigureAwait(false);
            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/images/by-folder")
        {
            IReadOnlyList<DbImageFile> values = services.VideoLibraryQuery is IMediaLibraryQueryService media
                ? await media.GetImagesInFolderAsync(RequiredQuery(context, "path"), cancellationToken).ConfigureAwait(false)
                : [];
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/images/search")
        {
            IReadOnlyList<DbImageFile> values = services.VideoLibraryQuery is IMediaLibraryQueryService media
                ? await media.SearchImagesAsync(RequiredQuery(context, "q"), cancellationToken).ConfigureAwait(false)
                : [];
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/videos")
        {
            var page = await ExecutePageQueryAsync(() => services.VideoLibraryQuery
                .GetVideosPageAsync(ParsePageRequest(context), cancellationToken)).ConfigureAwait(false);
            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/videos/by-folder")
        {
            var values = await services.VideoLibraryQuery
                .GetVideosInFolderAsync(RequiredQuery(context, "path"), cancellationToken)
                .ConfigureAwait(false);
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/videos/picks")
        {
            var limit = ParsePageSize(context);
            if (limit is < 1 or > MediaFilePageRequest.MaxPageSize)
            {
                throw new RemoteApiException(
                    HttpStatusCode.BadRequest,
                    "invalid_limit",
                    $"Pick limit must be from 1 through {MediaFilePageRequest.MaxPageSize}.");
            }

            var values = await services.VideoLibraryQuery
                .GetVideoPicksAsync(ParseVideoPickOrder(context), limit, cancellationToken)
                .ConfigureAwait(false);
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/videos/folders")
        {
            var values = await services.VideoLibraryQuery.GetVideoFolderCountsAsync().ConfigureAwait(false);
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/videos/search")
        {
            var values = await services.VideoLibraryQuery
                .SearchVideosAsync(RequiredQuery(context, "q"), cancellationToken)
                .ConfigureAwait(false);
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/video")
        {
            var value = await services.VideoLibraryQuery
                .GetVideoByPathAsync(RequiredQuery(context, "path"))
                .ConfigureAwait(false);
            await WriteJsonAsync(context, value).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/videos/browse")
        {
            await WriteJsonAsync(
                context,
                await videoBrowser.BrowseVideoLibraryAsync(
                    context.Request.QueryString["path"],
                    context.Request.QueryString["kind"] == RemoteApiDefaults.MediaBrowseKind,
                    cancellationToken).ConfigureAwait(false))
                .ConfigureAwait(false);
            return true;
        }

        if ((method == "GET" || method == "HEAD") && path == "/api/v1/videos/subtitle")
        {
            await mediaResponses.WriteSubtitleFileAsync(context, RequiredQuery(context, "path"), cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if ((method == "GET" || method == "HEAD") && path == "/api/v1/video/preview")
        {
            await previews.WriteVideoPreviewAsync(context, RequiredQuery(context, "path"), cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (method == "POST" && path == "/api/v1/library/scan")
        {
            // A scan can outlast any request timeout, so it is only started here and its progress
            // and result are reported through scan events after this cursor.
            var cursor = scanEvents.Current().Cursor;
            _ = services.LibraryScan.ScanAsync().ContinueWith(
                scan => AppLog.Warning("RemoteApi.Scan", "A library scan requested by a client failed.", scan.Exception),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            context.Response.StatusCode = (int)HttpStatusCode.Accepted;
            await WriteJsonAsync(context, new RemoteScanStarted(cursor)).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/library/scan/events")
        {
            var afterText = context.Request.QueryString["after"];
            var page = long.TryParse(afterText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var after)
                ? await scanEvents.WaitAsync(after, cancellationToken).ConfigureAwait(false)
                : scanEvents.Current();
            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/albums")
        {
            var page = await ExecutePageQueryAsync(() => services.LibraryQuery
                .GetAlbumsPageAsync(ParseAlbumPageRequest(context), cancellationToken)).ConfigureAwait(false);
            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/albums/by-artist")
        {
            var values = await services.LibraryQuery
                .GetAlbumsAsync(RequiredQuery(context, "artist"))
                .ConfigureAwait(false);
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/album")
        {
            var value = await services.LibraryQuery.GetAlbumByNameAsync(
                context.Request.QueryString["artist"],
                context.Request.QueryString["name"],
                context.Request.QueryString["group"]).ConfigureAwait(false);
            await WriteJsonAsync(context, value).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/album/by-track")
        {
            var value = await services.LibraryQuery
                .GetAlbumByTrackPathAsync(RequiredQuery(context, "path"))
                .ConfigureAwait(false);
            await WriteJsonAsync(context, value).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/artists")
        {
            var page = await ExecutePageQueryAsync(() => services.LibraryQuery
                .GetArtistsPageAsync(ParseArtistPageRequest(context), cancellationToken)).ConfigureAwait(false);
            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/artist")
        {
            var value = await services.LibraryQuery
                .GetArtistByNameAsync(context.Request.QueryString["name"])
                .ConfigureAwait(false);
            await WriteJsonAsync(context, value).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/artist/by-track")
        {
            var value = await services.LibraryQuery
                .GetArtistByTrackPathAsync(RequiredQuery(context, "path"))
                .ConfigureAwait(false);
            await WriteJsonAsync(context, value).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/artist/exists")
        {
            var value = await services.LibraryQuery
                .ArtistExistsAsync(context.Request.QueryString["name"])
                .ConfigureAwait(false);
            await WriteJsonAsync(context, value).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/tracks")
        {
            PagedResult<DbMediaFile> page;
            try
            {
                page = await services.LibraryQuery
                    .GetMediaFilesPageAsync(ParseMediaFilePageRequest(context), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                throw new RemoteApiException(
                    HttpStatusCode.BadRequest,
                    "invalid_page",
                    exception.Message);
            }

            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/music/browse")
        {
            var browser = new IndexedMusicFolderBrowser(services.LibraryQuery,
                _ => Task.FromResult(services.LibraryLocation.GetLibraryFolderPaths()),
                services.MultimediaPlatform, PlatformServices.LibraryFolderAccess);
            var listing = await browser.ListAsync(context.Request.QueryString["path"], cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(context, listing).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/tracks/folders")
        {
            var folders = await services.LibraryQuery.GetMediaFolderPathsAsync(cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(context, folders.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/tracks/shuffled")
        {
            var seedText = RequiredQuery(context, "seed");
            if (!long.TryParse(seedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seed))
            {
                throw new RemoteApiException(
                    HttpStatusCode.BadRequest,
                    "invalid_seed",
                    "Shuffle seed must be an integer.");
            }

            var pageRequest = ParsePageRequest(context);
            var page = await ExecutePageQueryAsync(() => services.LibraryQuery
                .GetShuffledMediaFilesPageAsync(
                    new ShuffledMediaFilePageRequest(seed, pageRequest.PageSize, pageRequest.Cursor),
                    cancellationToken)).ConfigureAwait(false);
            await WriteJsonAsync(context, page).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/tracks/by-album")
        {
            var values = await services.LibraryQuery.GetMediaFilesByAlbumAsync(
                context.Request.QueryString["album"],
                context.Request.QueryString["artist"],
                context.Request.QueryString["group"]).ConfigureAwait(false);
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/tracks/by-artist")
        {
            var artist = await services.LibraryQuery
                .GetArtistByNameAsync(context.Request.QueryString["name"])
                .ConfigureAwait(false);
            var values = await services.LibraryQuery.GetMediaFilesByArtistAsync(artist).ConfigureAwait(false);
            await WriteJsonAsync(context, values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (method == "GET" && path == "/api/v1/search")
        {
            var value = await services.LibraryQuery
                .SearchAsync(RequiredQuery(context, "q"))
                .ConfigureAwait(false);
            await WriteJsonAsync(context, value).ConfigureAwait(false);
            return true;
        }

        if (method == "POST" && path == "/api/v1/media/info")
        {
            var request = await ReadJsonAsync<RemotePathRequest>(context, cancellationToken).ConfigureAwait(false);
            var indexed = await libraryPaths.RequireStreamablePathAsync(request.Path).ConfigureAwait(false);
            var info = await multimediaPlatform.GetMediaInfoAsync(indexed.Path).ConfigureAwait(false);
            await WriteJsonAsync(context, RemoteMediaInfo.FromModel(info)).ConfigureAwait(false);
            return true;
        }

        if (method == "POST" && path == "/api/v1/media/properties")
        {
            var request = await ReadJsonAsync<RemotePathRequest>(context, cancellationToken).ConfigureAwait(false);
            var indexed = await libraryPaths.RequireStreamablePathAsync(request.Path).ConfigureAwait(false);
            var properties = await multimediaPlatform
                .GetMediaFilePropertiesAsync(indexed.Path, cancellationToken)
                .ConfigureAwait(false);
            await WriteJsonAsync(context, properties).ConfigureAwait(false);
            return true;
        }

        if (method == "POST" && path == "/api/v1/media/inspect")
        {
            var request = await ReadJsonAsync<RemotePathRequest>(context, cancellationToken).ConfigureAwait(false);
            var indexed = await libraryPaths.RequireStreamablePathAsync(request.Path).ConfigureAwait(false);
            var report = await multimediaPlatform
                .InspectMediaAsync(indexed.Path, cancellationToken)
                .ConfigureAwait(false);
            await WriteJsonAsync(context, report).ConfigureAwait(false);
            return true;
        }

        if ((method == "GET" || method == "HEAD") && path == "/api/v1/media/file")
        {
            await mediaResponses.WriteMediaAsync(context, RequiredQuery(context, "path"), cancellationToken).ConfigureAwait(false);
            return true;
        }

        if ((method == "GET" || method == "HEAD") && path == "/api/v1/media/artwork")
        {
            await mediaResponses.WriteArtworkAsync(context, RequiredQuery(context, "path"), cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private static async Task<bool> HandleBrowseIndexAsync<T>(HttpListenerContext context, string path,
        ILibraryBrowseIndexQuery<T>? query, CancellationToken cancellationToken)
    {
        var batch = path.EndsWith("/items", StringComparison.Ordinal);
        if (context.Request.HttpMethod != (batch ? "POST" : "GET"))
        {
            return false;
        }
        if (query is null)
        {
            throw new RemoteApiException(HttpStatusCode.NotImplemented, "browse_index_unavailable",
                "This library does not provide browse indexes.");
        }
        try
        {
            if (batch)
            {
                var request = await ReadJsonAsync<LibraryBrowseItemsRequest>(context, cancellationToken).ConfigureAwait(false);
                request.Validate();
                await WriteJsonAsync(context, await query.GetBrowseItemsAsync(request, cancellationToken)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            }
            else
            {
                var request = new LibraryBrowseIndexRequest(context.Request.QueryString["folder"]);
                await WriteJsonAsync(context, await query.GetBrowseIndexAsync(request, cancellationToken)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            }
        }
        catch (LibraryBrowseIndexExpiredException exception)
        {
            throw new RemoteApiException(HttpStatusCode.Gone, "browse_index_expired", exception.Message);
        }
        catch (ArgumentException exception)
        {
            throw new RemoteApiException(HttpStatusCode.BadRequest, "invalid_browse_index", exception.Message);
        }
        return true;
    }
}

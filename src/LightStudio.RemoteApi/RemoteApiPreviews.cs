using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.IO;

namespace LightStudio.RemoteApi;

/// <summary>Preview images of library videos, discs and photos, as a client's browse tiles show them.</summary>
internal sealed class RemoteApiPreviews
{
    private readonly ILocalServices services;
    private readonly IMultiMediaPlatformIO multimediaPlatform;
    private readonly RemoteApiLibraryPaths libraryPaths;

    public RemoteApiPreviews(
        ILocalServices services,
        IMultiMediaPlatformIO multimediaPlatform,
        RemoteApiLibraryPaths libraryPaths)
    {
        this.services = services;
        this.multimediaPlatform = multimediaPlatform;
        this.libraryPaths = libraryPaths;
    }

    /// <summary>
    /// Resolves media accepted by the preview route but not the raw-file route: a disc image or a
    /// recognized DVD/Blu-ray folder that this server's FFmpeg build can open.
    /// </summary>
    private async Task<StreamablePath?> FindLibraryDiscPreviewSourceAsync(
        string requestedPath,
        CancellationToken cancellationToken)
    {
        if (!libraryPaths.TryResolveVideoLibraryPath(requestedPath, out var resolved) ||
            multimediaPlatform is not IVideoDiscPlatformIO discPlatform)
        {
            return null;
        }

        var file = new FileInfo(resolved.Path);
        if (file.Exists && MediaContainerFormats.DiscImage.Contains(file.Extension))
        {
            bool supportsDiscImages = discPlatform.SupportsVideoDisc(VideoMediaKind.Dvd) ||
                discPlatform.SupportsVideoDisc(VideoMediaKind.BluRay);
            return supportsDiscImages
                ? new StreamablePath(file.FullName, 0, file.LastWriteTimeUtc)
                : null;
        }

        if (!Directory.Exists(resolved.Path))
        {
            return null;
        }

        VideoDiscStructureInfo? disc = await VideoDiscStructure
            .DetectAsync(multimediaPlatform, resolved.Path, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return disc is not null && discPlatform.SupportsVideoDisc(disc.MediaKind)
            ? new StreamablePath(resolved.Path, 0, disc.MarkerLastModified)
            : null;
    }

    public async Task WriteVideoPreviewAsync(
        HttpListenerContext context,
        string requestedPath,
        CancellationToken cancellationToken)
    {
        StreamablePath source;
        if (await libraryPaths.FindVideoAsync(requestedPath).ConfigureAwait(false) is { } video)
        {
            source = new StreamablePath(video.Path, video.Id, video.FileLastModifiedDate);
        }
        else if ((libraryPaths.FindLibraryMediaFile(requestedPath) ?? libraryPaths.FindSearchablePhoto(requestedPath)) is { } file)
        {
            source = file;
        }
        else if (await FindLibraryDiscPreviewSourceAsync(requestedPath, cancellationToken)
            .ConfigureAwait(false) is { } disc)
        {
            source = disc;
        }
        else
        {
            throw new RemoteApiException(
                HttpStatusCode.Forbidden,
                "media_not_indexed",
                "The requested media path is not present in the library index.");
        }

        var bytes = MediaContainerFormats.Image.Contains(Path.GetExtension(source.Path))
            ? await CreatePhotoPreviewAsync(source.Path, cancellationToken).ConfigureAwait(false)
            : await services.VideoLibraryQuery
                .GetVideoPreviewAsync(source.Path, cancellationToken)
                .ConfigureAwait(false);
        if (bytes is { Length: > 0 } && VideoPreviewFactory.IsJpegXl(bytes) &&
            !string.Equals(context.Request.QueryString["jxl"], "1", StringComparison.Ordinal))
        {
            bytes = await ConvertPreviewToJpegAsync(bytes, source.Path, cancellationToken).ConfigureAwait(false);
        }

        if (bytes is null || bytes.Length == 0)
        {
            // Nothing could be made of it, which the client draws its placeholder for; not an error
            // worth failing the tile over.
            context.Response.StatusCode = (int)HttpStatusCode.NoContent;
            context.Response.Headers["Cache-Control"] = "private, max-age=300";
            return;
        }

        var etag = source.EntityTag(bytes.LongLength);
        context.Response.Headers["ETag"] = etag;
        context.Response.Headers["Cache-Control"] = "private, max-age=86400";
        context.Response.ContentType = RemoteApiMediaResponses.DetectImageContentType(bytes);
        context.Response.ContentLength64 = bytes.LongLength;
        if (string.Equals(context.Request.Headers["If-None-Match"], etag, StringComparison.Ordinal))
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotModified;
            return;
        }

        if (context.Request.HttpMethod != "HEAD")
        {
            await context.Response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]?> CreatePhotoPreviewAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var thumbnails = ThumbnailMemoryCache.Shared;
        var cached = await thumbnails.TryGetAsync(ThumbnailCacheKind.Photo, path, cancellationToken)
            .ConfigureAwait(false);
        if (cached.Found)
        {
            return cached.Thumbnail;
        }

        byte[]? preview;
        bool remember = true;
        try
        {
            preview = await Task.Run(
                async () =>
                {
                    await using var stream = File.OpenRead(path);
                    return await VideoPreviewFactory.CreatePhotoPreviewAsync(stream, cancellationToken).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLog.Warning("Photo", $"Could not create preview for {path}.", exception);
            preview = null;
            remember = !VideoPreviewFactory.IsTransientFailure(exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (remember)
        {
            await thumbnails.SetAsync(ThumbnailCacheKind.Photo, path, preview, cancellationToken)
                .ConfigureAwait(false);
        }

        return preview;
    }

    /// <summary>
    /// A JPEG XL preview as JPEG with its HDR kept as a gain map, for clients that did not ask for JPEG XL, or null
    /// when it cannot be converted.
    /// </summary>
    private static async Task<byte[]?> ConvertPreviewToJpegAsync(byte[] preview, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => VideoPreviewFactory.ConvertToJpegAsync(preview, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLog.Warning("Preview", $"Could not convert the preview of {path} to JPEG.", exception);
            return null;
        }
    }
}

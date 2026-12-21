using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database.Entities;
using LightStudio.MediaLibraryCore.IO;

namespace LightStudio.RemoteApi;

/// <summary>
/// Library files sent as bytes: media with single or multiple byte ranges, embedded artwork, and the
/// subtitle files beside a video.
/// </summary>
internal sealed class RemoteApiMediaResponses
{
    /// <summary>Ceiling on a browsed subtitle file, which is streamed but read whole by clients.</summary>
    private const long MaximumSubtitleBytes = 128 * 1024 * 1024;

    /// <summary>Most byte ranges one media request may name.</summary>
    private const int MaximumByteRanges = 64;

    private const int CopyBufferSize = 64 * 1024;

    private readonly RemoteApiLibraryPaths libraryPaths;
    private readonly IMultiMediaPlatformIO multimediaPlatform;

    public RemoteApiMediaResponses(RemoteApiLibraryPaths libraryPaths, IMultiMediaPlatformIO multimediaPlatform)
    {
        this.libraryPaths = libraryPaths;
        this.multimediaPlatform = multimediaPlatform;
    }

    public async Task WriteSubtitleFileAsync(
        HttpListenerContext context,
        string requestedPath,
        CancellationToken cancellationToken)
    {
        var (file, _) = libraryPaths.RequireVideoLibraryPath(requestedPath);
        if (!MediaContainerFormats.ExternalSubtitle.Contains(Path.GetExtension(file)) || !File.Exists(file) ||
            !RemoteApiLibraryPaths.LinkKeepsExtension(file))
        {
            throw new RemoteApiException(
                HttpStatusCode.NotFound,
                "subtitle_not_found",
                "The requested subtitle file does not exist.");
        }

        if (new FileInfo(file).Length > MaximumSubtitleBytes)
        {
            throw new RemoteApiException(
                HttpStatusCode.RequestEntityTooLarge,
                "subtitle_too_large",
                "The requested subtitle file is too large.");
        }

        await using var stream = new FileStream(
            file,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 0,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength64 = length;
        if (context.Request.HttpMethod == "HEAD")
        {
            return;
        }

        try
        {
            await CopyRangeAsync(stream, context.Response.OutputStream, length, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException exception)
        {
            AppLog.Warning("RemoteApi.Subtitle", $"Aborted the response for {file}.", exception);
            context.Response.Abort();
        }
    }

    public async Task WriteMediaAsync(
        HttpListenerContext context,
        string requestedPath,
        CancellationToken cancellationToken)
    {
        var indexed = await libraryPaths.RequireStreamablePathAsync(requestedPath).ConfigureAwait(false);
        await using var stream = await multimediaPlatform
            .OpenMediaFileAsync(indexed.Path, cancellationToken)
            .ConfigureAwait(false);
        if (!stream.CanSeek)
        {
            throw new RemoteApiException(HttpStatusCode.ServiceUnavailable, "media_unavailable", "The media stream is not seekable.");
        }

        var length = stream.Length;
        var etag = indexed.EntityTag(length);
        var contentType = MediaContentType(indexed.Path);
        context.Response.Headers["Accept-Ranges"] = "bytes";
        context.Response.Headers["ETag"] = etag;
        context.Response.ContentType = contentType;

        if (string.Equals(context.Request.Headers["If-None-Match"], etag, StringComparison.Ordinal))
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotModified;
            return;
        }

        // A range asked for against another revision gets the whole file (RFC 9110 13.1.5); with no
        // Last-Modified sent, an If-Range date never matches.
        var ifRange = context.Request.Headers["If-Range"];
        var rangeHeader = ifRange is null || string.Equals(ifRange.Trim(), etag, StringComparison.Ordinal)
            ? context.Request.Headers["Range"]
            : null;
        List<ByteRange>? ranges;
        try
        {
            ranges = ParseRanges(rangeHeader, length);
        }
        catch (RemoteApiException ex) when (ex.Status == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            context.Response.Headers["Content-Range"] = $"bytes */{length}";
            throw;
        }

        try
        {
            if (ranges is { Count: > 1 })
            {
                await WriteMediaRangesAsync(context, stream, ranges, length, contentType, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var range = ranges?[0];
            var start = range?.Start ?? 0;
            var end = range?.End ?? (length - 1);
            var count = Math.Max(0, end - start + 1);
            if (range is not null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{length}";
            }

            context.Response.ContentLength64 = count;
            if (context.Request.HttpMethod == "HEAD" || count == 0)
            {
                return;
            }

            stream.Seek(start, SeekOrigin.Begin);
            await CopyRangeAsync(stream, context.Response.OutputStream, count, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpListenerException) when (!cancellationToken.IsCancellationRequested)
        {
            // Clients close a media response early whenever they seek elsewhere or stop reading ahead.
            context.Response.Abort();
        }
        catch (EndOfStreamException exception)
        {
            // The file shrank after its length was announced; a short body must not pass as complete.
            AppLog.Warning("RemoteApi.Media", $"Aborted the response for {indexed.Path}.", exception);
            context.Response.Abort();
        }
    }

    /// <summary>Writes ascending, non-overlapping ranges as a <c>multipart/byteranges</c> response.</summary>
    private static async Task WriteMediaRangesAsync(
        HttpListenerContext context,
        Stream stream,
        IReadOnlyList<ByteRange> ranges,
        long length,
        string contentType,
        CancellationToken cancellationToken)
    {
        var boundary = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var partHeaders = new byte[ranges.Count][];
        long contentLength = 0;
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            partHeaders[i] = Encoding.ASCII.GetBytes(
                $"{(i == 0 ? "" : "\r\n")}--{boundary}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Range: bytes {range.Start}-{range.End}/{length}\r\n\r\n");
            contentLength += partHeaders[i].Length + range.End - range.Start + 1;
        }

        var closing = Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");
        contentLength += closing.Length;

        context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
        context.Response.ContentType = $"multipart/byteranges; boundary={boundary}";
        context.Response.ContentLength64 = contentLength;
        if (context.Request.HttpMethod == "HEAD")
        {
            return;
        }

        var output = context.Response.OutputStream;
        for (var i = 0; i < ranges.Count; i++)
        {
            await output.WriteAsync(partHeaders[i], cancellationToken).ConfigureAwait(false);
            stream.Seek(ranges[i].Start, SeekOrigin.Begin);
            await CopyRangeAsync(stream, output, ranges[i].End - ranges[i].Start + 1, cancellationToken)
                .ConfigureAwait(false);
        }

        await output.WriteAsync(closing, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteArtworkAsync(
        HttpListenerContext context,
        string requestedPath,
        CancellationToken cancellationToken)
    {
        var indexed = await libraryPaths.RequireIndexedTrackAsync(requestedPath).ConfigureAwait(false);
        byte[]? bytes;
        try
        {
            bytes = await multimediaPlatform
                .GetAlbumCoverAsync(indexed.Path, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            bytes = null;
        }

        if (bytes is null || bytes.Length == 0)
        {
            context.Response.StatusCode = (int)HttpStatusCode.NoContent;
            context.Response.Headers["Cache-Control"] = "private, max-age=300";
            return;
        }

        var etag = CreateEntityTag(indexed, bytes.LongLength);
        context.Response.Headers["ETag"] = etag;
        context.Response.Headers["Cache-Control"] = "private, max-age=86400";
        context.Response.ContentType = DetectImageContentType(bytes);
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

    private static async Task CopyRangeAsync(
        Stream source,
        Stream destination,
        long count,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            while (count > 0)
            {
                var read = await source.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(CopyBufferSize, count)),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The media file ended before the announced length was sent.");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Parses a byte-range header into ascending, non-overlapping ranges, merging adjacent ones.
    /// </summary>
    private static List<ByteRange>? ParseRanges(string? header, long length)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "Only byte ranges are supported.");
        }

        if (length <= 0)
        {
            throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "The media file is empty.");
        }

        var specs = header[6..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (specs.Length == 0)
        {
            throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "The byte range is invalid.");
        }

        if (specs.Length > MaximumByteRanges)
        {
            throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "Too many byte ranges were requested.");
        }

        var ranges = new List<ByteRange>(specs.Length);
        foreach (var spec in specs)
        {
            var range = ParseRange(spec, length);
            if (ranges.Count > 0 && range.Start <= ranges[^1].End)
            {
                throw new RemoteApiException(
                    HttpStatusCode.RequestedRangeNotSatisfiable,
                    "invalid_range",
                    "Byte ranges must be in ascending order without overlap.");
            }

            if (ranges.Count > 0 && range.Start == ranges[^1].End + 1)
            {
                ranges[^1] = ranges[^1] with { End = range.End };
            }
            else
            {
                ranges.Add(range);
            }
        }

        return ranges;
    }

    private static ByteRange ParseRange(string spec, long length)
    {
        var parts = spec.Split('-', count: 2);
        if (parts.Length != 2)
        {
            throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "The byte range is invalid.");
        }

        long start;
        long end;
        if (parts[0].Length == 0)
        {
            if (!TryParseBytePosition(parts[1], out var suffixLength) || suffixLength <= 0)
            {
                throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "The byte range is invalid.");
            }

            suffixLength = Math.Min(suffixLength, length);
            start = length - suffixLength;
            end = length - 1;
        }
        else
        {
            if (!TryParseBytePosition(parts[0], out start) || start < 0 || start >= length)
            {
                throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "The byte range is outside the media file.");
            }

            if (parts[1].Length == 0)
            {
                end = length - 1;
            }
            else if (!TryParseBytePosition(parts[1], out end) || end < start)
            {
                throw new RemoteApiException(HttpStatusCode.RequestedRangeNotSatisfiable, "invalid_range", "The byte range is invalid.");
            }

            end = Math.Min(end, length - 1);
        }

        return new ByteRange(start, end);
    }

    /// <summary>A byte position is digits only: no sign, no spaces, no culture-specific form.</summary>
    private static bool TryParseBytePosition(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static string CreateEntityTag(DbMediaFile file, long length) =>
        $"\"{file.Id:x}-{file.FileLastModifiedDate.UtcTicks:x}-{length:x}\"";

    private static string MediaContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg",
        ".flac" => "audio/flac",
        ".m4a" or ".mp4" => "audio/mp4",
        ".ogg" or ".oga" => "audio/ogg",
        ".opus" => "audio/opus",
        ".wav" => "audio/wav",
        ".aac" => "audio/aac",
        ".mka" => "audio/x-matroska",
        ".mkv" => "video/x-matroska",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo",
        ".m4v" => "video/mp4",
        ".ts" or ".m2ts" or ".mts" => "video/mp2t",
        ".flv" => "video/x-flv",
        ".wmv" => "video/x-ms-wmv",
        ".mpg" or ".mpeg" => "video/mpeg",
        ".ogv" => "video/ogg",
        ".rmvb" => "application/vnd.rn-realmedia-vbr",
        ".rv" or ".rvx" => "video/vnd.rn-realvideo",
        ".3gp" => "video/3gpp",
        ".3g2" or ".3gp2" or ".3gpp2" => "video/3gpp2",
        ".dv" => "video/dv",
        ".fli" or ".flc" => "video/fli",
        ".m1u" or ".m4u" or ".mxu" => "video/vnd.mpegurl",
        ".asf" => "video/x-ms-asf",
        ".asx" or ".wax" or ".wmx" or ".wvx" => "video/x-ms-wmx",
        ".ass" or ".ssa" or ".srt" or ".vtt" or ".sub" or ".lrc" => "text/plain; charset=utf-8",

        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".heic" => "image/heic",
        ".heif" or ".hif" => "image/heif",
        ".jxl" => "image/jxl",
        ".jxr" => "image/jxr",
        ".wdp" or ".hdp" => "image/vnd.ms-photo",
        ".dng" => "image/x-adobe-dng",
        ".bmp" or ".dib" => "image/bmp",
        ".gif" => "image/gif",
        ".tif" or ".tiff" => "image/tiff",
        ".ppm" or ".pgm" or ".pnm" => "image/x-portable-pixmap",
        ".tga" => "image/x-targa",
        ".exr" => "image/x-exr",
        ".hdr" => "image/vnd.radiance",
        _ => "application/octet-stream",
    };

    public static string DetectImageContentType(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4e && bytes[3] == 0x47)
        {
            return "image/png";
        }

        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "image/webp";
        }

        if (VideoPreviewFactory.IsJpegXl(bytes))
        {
            return "image/jxl";
        }

        return "image/jpeg";
    }

    private sealed record ByteRange(long Start, long End);
}

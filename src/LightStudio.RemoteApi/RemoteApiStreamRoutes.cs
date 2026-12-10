using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.FfmpegShim.Transcoding;
using LightStudio.LightPlayer.Remote;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.IO;
using LightStudio.RemoteApi.Streaming;
using static LightStudio.RemoteApi.HttpListenerHosting;
using static LightStudio.RemoteApi.RemoteApiJson;

namespace LightStudio.RemoteApi;

/// <summary>
/// The packet stream: its HTTP routes, the packet sockets with their slots, and the stream sessions
/// both open on indexed videos.
/// </summary>
internal sealed class RemoteApiStreamRoutes
{
    private readonly RemoteApiAccess access;
    private readonly RemoteApiLibraryPaths libraryPaths;
    private readonly IMultiMediaPlatformIO multimediaPlatform;
    private readonly RemoteApiRequestSlots requestSlots;
    private readonly TranscodeOptions transcodeOptions;

    public RemoteApiStreamRoutes(
        RemoteApiAccess access,
        RemoteApiLibraryPaths libraryPaths,
        IMultiMediaPlatformIO multimediaPlatform,
        RemoteApiRequestSlots requestSlots,
        TranscodeOptions transcodeOptions)
    {
        this.access = access;
        this.libraryPaths = libraryPaths;
        this.multimediaPlatform = multimediaPlatform;
        this.requestSlots = requestSlots;
        this.transcodeOptions = transcodeOptions;
    }

    /// <summary>
    /// A socket holds a video and its sidecars open for as long as it lives, so a client that cannot
    /// have one is told at once rather than left waiting: it can go and read the file for itself.
    /// </summary>
    public async Task HandlePacketSocketInSlotAsync(
        HttpListenerContext context,
        long requestId,
        CancellationToken cancellationToken)
    {
        // Browsers apply no CORS to a WebSocket handshake. Without a token to check, only native
        // clients and listed origins may open one, so an arbitrary page cannot stream from this host.
        var origin = context.Request.Headers["Origin"];
        if (!access.RequiresAuthentication && !string.IsNullOrEmpty(origin) && !access.AllowsOrigin(origin))
        {
            AppLog.Warning("RemoteApi.Socket", $"#{requestId} rejected the packet socket from origin {origin}.");
            await WriteProblemAsync(
                context,
                HttpStatusCode.Forbidden,
                "origin_not_allowed",
                "This origin may not open a packet stream.").ConfigureAwait(false);
            TryClose(context.Response);
            return;
        }

        if (!RequestsPacketSubProtocol(context.Request))
        {
            AppLog.Warning(
                "RemoteApi.Socket",
                $"#{requestId} rejected a packet socket that did not request {PacketStreamProtocol.SubProtocol}.");
            await WriteProblemAsync(
                context,
                HttpStatusCode.BadRequest,
                "unsupported_subprotocol",
                $"A packet socket must request the {PacketStreamProtocol.SubProtocol} subprotocol.").ConfigureAwait(false);
            TryClose(context.Response);
            return;
        }

        if (!await requestSlots.PacketStreams.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            AppLog.Warning("RemoteApi.Socket", $"#{requestId} rejected because all packet stream slots are occupied.");
            await WriteProblemAsync(
                context,
                HttpStatusCode.ServiceUnavailable,
                "too_many_streams",
                "This server is already streaming as much as it can.").ConfigureAwait(false);
            TryClose(context.Response);
            return;
        }

        try
        {
            await HandlePacketSocketAsync(context, requestId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Error("RemoteApi.Socket", $"#{requestId} packet socket failed.", exception);
            TryClose(context.Response);
        }
        finally
        {
            requestSlots.PacketStreams.Release();
        }
    }

    /// <summary>
    /// Routes of the packet stream: the server demuxes and sends only the tracks a client asked
    /// for, instead of handing over a whole file for the client to demux itself.
    /// </summary>
    /// <remarks>
    /// Playback itself runs over the socket accepted in <see cref="HandlePacketSocketAsync"/>. What
    /// is left here is the one thing a socket cannot serve: a subtitle track has to be walked end to
    /// end, which would leave the containers feeding playback somewhere else entirely.
    /// </remarks>
    public async Task<bool> TryHandleStreamRouteAsync(
        HttpListenerContext context,
        string path,
        CancellationToken cancellationToken)
    {
        if (!path.StartsWith("/api/v1/stream/", StringComparison.Ordinal))
        {
            return false;
        }

        if (context.Request.HttpMethod == "POST" && path == "/api/v1/" + RemoteStreamDefaults.DescribePath)
        {
            var request = await ReadJsonAsync<RemotePathRequest>(context, cancellationToken).ConfigureAwait(false);
            using StreamSession session = await OpenStreamSessionAsync(request.Path).ConfigureAwait(false);
            await WriteJsonAsync(context, session.Manifest with { Transcoding = AdvertisedTranscoding() }).ConfigureAwait(false);
            return true;
        }

        if (context.Request.HttpMethod == "POST" && path == "/api/v1/" + RemoteStreamDefaults.OpenPath)
        {
            var request = await ReadJsonAsync<RemoteStreamHello>(context, cancellationToken).ConfigureAwait(false);
            using StreamSession session = await OpenStreamSessionAsync(request).ConfigureAwait(false);
            await WriteJsonAsync(context, session.Manifest).ConfigureAwait(false);
            return true;
        }

        if (context.Request.HttpMethod == "POST" && path == "/api/v1/" + RemoteStreamDefaults.PacketsPath)
        {
            var request = await ReadJsonAsync<RemotePacketStreamRequest>(context, cancellationToken).ConfigureAwait(false);
            using StreamSession session = await OpenStreamSessionAsync(
                new RemoteStreamHello(request.Path, Transcode: request.Transcode, SourceRevision: request.SourceRevision)).ConfigureAwait(false);

            // Checked before the response starts, while the failure can still be its status.
            try
            {
                session.ValidateSelection(request.TrackIds);
            }
            catch (ArgumentException exception)
            {
                throw new RemoteApiException(HttpStatusCode.BadRequest, "invalid_tracks", exception.Message);
            }

            context.Response.ContentType = RemoteStreamDefaults.PacketStreamContentType;
            context.Response.SendChunked = true;
            context.Response.KeepAlive = false;
            context.Response.Headers["Connection"] = "close";
            context.Response.Headers.Remove("Keep-Alive");
            var writer = new HttpPacketStreamWriter(context.Response.OutputStream, cancellationToken);
            var credit = new PacketCreditGate();
            credit.Reset(long.MaxValue);
            await writer.WritePreambleAsync().ConfigureAwait(false);
            try
            {
                await session
                    .WritePacketsAsync(writer, credit, request.TrackIds, request.StartSeconds, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is not HttpListenerException)
            {
                AppLog.Error("RemoteApi.PacketStream", "The HTTP packet stream failed.", exception);
                await writer.WriteErrorAsync("stream_failed", exception.Message).ConfigureAwait(false);
            }

            return true;
        }

        if (context.Request.HttpMethod == "POST" && path == "/api/v1/" + RemoteStreamDefaults.SubtitlePath)
        {
            var request = await ReadJsonAsync<RemoteStreamSubtitleRequest>(context, cancellationToken).ConfigureAwait(false);
            using StreamSession session = await OpenStreamSessionAsync(request.Path).ConfigureAwait(false);
            try
            {
                session.ValidateSelection([request.TrackId]);
            }
            catch (ArgumentException exception)
            {
                throw new RemoteApiException(HttpStatusCode.BadRequest, "invalid_tracks", exception.Message);
            }

            // Reading a subtitle stream walks a container end to end, which must not sit on the
            // thread accepting requests.
            var script = await Task
                .Run(() => session.ReadSubtitleScript(request.TrackId, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            await WriteJsonAsync(context, new RemoteStreamSubtitle(script)).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private static bool RequestsPacketSubProtocol(HttpListenerRequest request) =>
        request.Headers.GetValues("Sec-WebSocket-Protocol")?
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Contains(PacketStreamProtocol.SubProtocol, StringComparer.OrdinalIgnoreCase) == true;

    public static bool IsPacketSocketRequest(HttpListenerRequest request) =>
        request.IsWebSocketRequest &&
        request.Url?.AbsolutePath.TrimEnd('/') == "/api/v1/" + RemoteStreamDefaults.SocketPath;

    /// <summary>
    /// Accepts a packet socket. The token arrives in the socket's opening message instead of a
    /// header, which a browser cannot set on a WebSocket handshake.
    /// </summary>
    private async Task HandlePacketSocketAsync(
        HttpListenerContext context,
        long requestId,
        CancellationToken cancellationToken)
    {
        HttpListenerWebSocketContext accepted;
        try
        {
            accepted = await context.AcceptWebSocketAsync(PacketStreamProtocol.SubProtocol).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Error("RemoteApi.Socket", $"#{requestId} WebSocket handshake failed.", exception);
            TryClose(context.Response);
            return;
        }

        using var connection = new PacketSocketConnection(
            requestId,
            accepted.WebSocket,
            OpenStreamSessionAsync,
            access.AuthorizePacketSocket,
            context.Response.Abort);
        await connection.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What clients are told this server can re-encode to, or null when it will not re-encode
    /// anything. A client offers the user nothing it cannot actually be given.
    /// </summary>
    public RemoteTranscodeCapabilities? AdvertisedTranscoding()
    {
        if (!transcodeOptions.Enabled)
        {
            return null;
        }

        TranscodeCapabilities capabilities = FfmpegTranscodeCapabilities.Describe(transcodeOptions);
        if (!capabilities.IsAvailable)
        {
            return null;
        }

        return new RemoteTranscodeCapabilities(
            capabilities.VideoEncoders.Select(encoder => encoder.CodecName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            capabilities.AudioEncoders.Select(encoder => encoder.CodecName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            capabilities.IsHardware,
            capabilities.DeviceType);
    }

    /// <summary>
    /// Opens the video at <paramref name="mediaPath"/> together with its sidecars, passing nothing
    /// through a transcoder. Used by the routes that only need to read the media, not stream it.
    /// </summary>
    private Task<StreamSession> OpenStreamSessionAsync(string? mediaPath) =>
        OpenStreamSessionAsync(new RemoteStreamHello(mediaPath ?? string.Empty));

    /// <summary>
    /// Opens the video the socket named together with its sidecars. Being in the library index is
    /// what makes a path readable at all.
    /// </summary>
    private async Task<StreamSession> OpenStreamSessionAsync(RemoteStreamHello hello)
    {
        var video = await libraryPaths.FindVideoAsync(hello.Path).ConfigureAwait(false)
            ?? throw new RemoteApiException(
                HttpStatusCode.Forbidden,
                "media_not_indexed",
                "The requested media path is not present in the library index.");

        var sidecars = video.ExternalAudioList.Concat(video.ExternalSubtitleList).ToArray();
        var revision = $"{video.MediaKind}:{video.DiscTitle}";
        string[] requestedCodecs = (hello.Transcode?.Tracks ?? [])
            .SelectMany(track => string.IsNullOrWhiteSpace(track.CodecName)
                ? track.CodecCandidates ?? []
                : [track.CodecName])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return await StreamSession.CreateAsync(
            video.Path,
            sidecars,
            revision,
            OpenStreamSourceAsync,
            video.MediaKind,
            video.DiscTitle,
            hello.Transcode,
            () => requestedCodecs.Length > 0
                ? FfmpegTranscodeCapabilities.Probe(transcodeOptions, requestedCodecs)
                : TranscodeCapabilities.None,
            transcodeOptions,
            hello.SourceRevision).ConfigureAwait(false);
    }

    /// <summary>Resolves a library path the index already vouched for to readable bytes.</summary>
    private Task<Stream> OpenStreamSourceAsync(string path) => multimediaPlatform.OpenMediaFileAsync(path);
}

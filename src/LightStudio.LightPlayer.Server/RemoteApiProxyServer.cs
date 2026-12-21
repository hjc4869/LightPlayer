using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Remote;
using LightStudio.Logging;
using LightStudio.RemoteApi;
using static LightStudio.RemoteApi.HttpListenerHosting;

namespace LightStudio.LightPlayer.Server;

/// <summary>Hosts the browser client and relays its same-origin API calls to a selected server.</summary>
internal sealed class RemoteApiProxyServer : IDisposable
{
    public const string ForwardTargetHeader = "X-LightPlayer-Forward-To";
    public const string ForwardedResponseHeader = "X-LightPlayer-Forwarded";

    private const int MaximumProbeResponseBytes = 16 * 1024;

    /// <summary>Most validated targets remembered at once; past it, the one closest to expiring is dropped.</summary>
    private const int MaximumWhitelistedTargets = 64;

    private static readonly TimeSpan ForwardTargetProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan UpstreamConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ForwardTargetWhitelistLifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long a relayed closing handshake may wait for the other end to answer it.</summary>
    private static readonly TimeSpan SocketCloseTimeout = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade",
    };

    /// <summary>Cookies belong to the relay's own site, so none pass between it and a target.</summary>
    private static readonly HashSet<string> CookieHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookie",
        "Set-Cookie",
    };

    private readonly string? staticFilesPath;
    private readonly HttpListener listener = new();
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource shutdown = new();
    private readonly HttpListenerRequestLoop requestLoop = new();
    private readonly RemoteApiRequestSlots requestSlots = new();
    private readonly object targetValidationLock = new();
    private readonly Dictionary<ForwardTargetKey, DateTimeOffset> targetWhitelist = [];
    private readonly Dictionary<ForwardTargetKey, Task> targetValidationTasks = [];
    private Task? listenTask;
    private long nextRequestId;
    private bool disposed;

    public RemoteApiProxyServer(string listenerPrefix, string? staticFilesPath)
    {
        this.staticFilesPath = staticFilesPath is null ? null : Path.GetFullPath(staticFilesPath);
        listener.Prefixes.Add(listenerPrefix);
        listener.IgnoreWriteExceptions = false;
        httpClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = UpstreamConnectTimeout,
            ConnectCallback = ConnectUpstreamAsync,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(10),
            UseCookies = false,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>
    /// Opens a target connection with TCP keep-alive, so a target that goes away mid-request, such as
    /// a host that sleeps, fails the relay instead of holding its slot for good.
    /// </summary>
    private static async ValueTask<Stream> ConnectUpstreamAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (listener.IsListening)
        {
            return;
        }

        listener.Start();
        AppLog.Information(
            "RemoteApi.Proxy",
            $"Listening on {string.Join(", ", listener.Prefixes)}; staticFiles={staticFilesPath ?? "none"}.");
        listenTask = requestLoop.RunAsync(
            listener,
            context => HandleRequestSafelyAsync(context, shutdown.Token),
            shutdown.Token);
    }

    private async Task HandleRequestSafelyAsync(
        HttpListenerContext context,
        CancellationToken cancellationToken)
    {
        long requestId = Interlocked.Increment(ref nextRequestId);
        var elapsed = Stopwatch.StartNew();
        AppLog.Information("RemoteApi.ProxyRequest", $"#{requestId} --> {DescribeRequest(context.Request)}");

        try
        {
            await HandleRequestAsync(context, requestId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Error("RemoteApi.ProxyRequest", $"#{requestId} failed outside proxy handling.", exception);
            TryClose(context.Response);
        }
        finally
        {
            elapsed.Stop();
            AppLog.Information(
                "RemoteApi.ProxyRequest",
                $"#{requestId} <-- {DescribeResponse(context.Response, elapsed.Elapsed)}");
        }
    }

    private async Task HandleRequestAsync(
        HttpListenerContext context,
        long requestId,
        CancellationToken cancellationToken)
    {
        var hijacked = false;
        SemaphoreSlim? slots = null;
        try
        {
            var path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
            if (path.Length == 0)
            {
                path = "/";
            }

            if (context.Request.IsWebSocketRequest && IsApiPath(path))
            {
                // As on the server, a socket that cannot have a slot is refused before the upgrade.
                if (!await requestSlots.PacketStreams.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
                {
                    throw new ProxyRequestException(
                        HttpStatusCode.ServiceUnavailable,
                        "too_many_streams",
                        "This proxy is already relaying as many streams as it can.");
                }

                slots = requestSlots.PacketStreams;
                hijacked = await ForwardWebSocketAsync(context, requestId, cancellationToken).ConfigureAwait(false);
                return;
            }

            var waiting = requestSlots.For(context.Request);
            await waiting.WaitAsync(cancellationToken).ConfigureAwait(false);
            slots = waiting;

            context.Response.Headers["Connection"] = "keep-alive";
            context.Response.Headers["Keep-Alive"] = KeepAliveWindow;

            if (IsApiPath(path))
            {
                if (IsSelfProbe(context.Request, path))
                {
                    await WriteSelfInfoAsync(context).ConfigureAwait(false);
                }
                else
                {
                    await ForwardApiRequestAsync(context, requestId, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await StaticFileHost.WriteAsync(
                    context,
                    staticFilesPath,
                    path,
                    "This proxy does not have a browser client to serve.",
                    (status, code, message) => new ProxyRequestException(status, code, message),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ProxyRequestException ex)
        {
            AppLog.Warning(
                "RemoteApi.ProxyRequest",
                $"#{requestId} rejected with {(int)ex.Status} {ex.Code}: {ex.Message}");
            await WriteProblemAsync(context, ex.Status, ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            AppLog.Warning("RemoteApi.ProxyRequest", $"#{requestId} could not reach the upstream server.", ex);
            await WriteProblemAsync(
                context,
                HttpStatusCode.BadGateway,
                "upstream_unavailable",
                ex.GetBaseException().Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AppLog.Debug("RemoteApi.ProxyRequest", $"#{requestId} was canceled during shutdown.");
        }
        catch (HttpListenerException ex)
        {
            AppLog.Warning("RemoteApi.ProxyRequest", $"#{requestId} client connection failed.", ex);
        }
        catch (Exception ex)
        {
            AppLog.Error("RemoteApi.ProxyRequest", $"#{requestId} proxy handling failed.", ex);
            await WriteProblemAsync(
                context,
                HttpStatusCode.InternalServerError,
                "proxy_error",
                ex.GetBaseException().Message).ConfigureAwait(false);
        }
        finally
        {
            if (!hijacked)
            {
                TryClose(context.Response);
            }

            slots?.Release();
        }
    }

    /// <summary>
    /// Relays a packet socket to the selected server, copying messages both ways until either end
    /// closes.
    /// </summary>
    /// <remarks>
    /// The target is named in the query string rather than <see cref="ForwardTargetHeader"/> because
    /// a browser sets no headers on a WebSocket handshake. It is checked exactly as the header is:
    /// nothing is relayed to an origin that has not answered a Light Player server probe.
    /// </remarks>
    private async Task<bool> ForwardWebSocketAsync(
        HttpListenerContext context,
        long requestId,
        CancellationToken cancellationToken)
    {
        if (!IsSameOriginOrNonBrowser(context.Request))
        {
            throw new ProxyRequestException(
                HttpStatusCode.Forbidden,
                "origin_not_allowed",
                "This origin may not open a packet stream.");
        }

        var targetOrigin = ParseTargetOrigin(
            context.Request.QueryString[RemoteStreamDefaults.ForwardTargetQuery]);
        await EnsureTargetWhitelistedAsync(targetOrigin, cancellationToken).ConfigureAwait(false);

        var destination = new UriBuilder(new Uri(targetOrigin, context.Request.Url?.AbsolutePath ?? "/"))
        {
            Scheme = targetOrigin.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
        }.Uri;

        AppLog.Information("RemoteApi.ProxySocket", $"#{requestId} connecting to {destination}.");

        using var upstream = new ClientWebSocket();
        upstream.Options.AddSubProtocol(PacketStreamProtocol.SubProtocol);

        // Connected before the client's own handshake is answered, so a target that refuses can
        // still be reported as an ordinary HTTP failure.
        try
        {
            await upstream.ConnectAsync(destination, httpClient, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException exception)
        {
            throw new ProxyRequestException(
                HttpStatusCode.BadGateway,
                "upstream_unavailable",
                exception.GetBaseException().Message,
                exception);
        }

        HttpListenerWebSocketContext accepted = await context
            .AcceptWebSocketAsync(PacketStreamProtocol.SubProtocol)
            .ConfigureAwait(false);
        using WebSocket downstream = accepted.WebSocket;
        AppLog.Information("RemoteApi.ProxySocket", $"#{requestId} relay connected.");

        using var bridge = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await Task.WhenAll(
                CopyMessagesAsync(downstream, upstream, bridge),
                CopyMessagesAsync(upstream, downstream, bridge)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Either end going away ends the relay; there is nobody left to tell.
            AppLog.Warning("RemoteApi.ProxySocket", $"#{requestId} relay ended with an error.", exception);
        }

        AppLog.Information(
            "RemoteApi.ProxySocket",
            $"#{requestId} relay closed: clientState={downstream.State}; upstreamState={upstream.State}.");

        return true;
    }

    /// <summary>
    /// Copies one direction of the relay. A close is passed on rather than ending the relay, so the
    /// other direction carries the answer back and both ends complete their closing handshakes.
    /// </summary>
    private static async Task CopyMessagesAsync(
        WebSocket source,
        WebSocket destination,
        CancellationTokenSource bridge)
    {
        var buffer = new byte[64 * 1024];
        var closed = false;
        try
        {
            while (!bridge.IsCancellationRequested)
            {
                WebSocketReceiveResult result = await source
                    .ReceiveAsync(buffer, bridge.Token)
                    .ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    bridge.CancelAfter(SocketCloseTimeout);
                    var status = result.CloseStatus ?? WebSocketCloseStatus.Empty;
                    await destination.CloseOutputAsync(
                        status,
                        status == WebSocketCloseStatus.Empty ? null : result.CloseStatusDescription,
                        bridge.Token).ConfigureAwait(false);
                    closed = true;
                    return;
                }

                await destination.SendAsync(
                    buffer.AsMemory(0, result.Count),
                    result.MessageType,
                    result.EndOfMessage,
                    bridge.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!closed)
            {
                bridge.Cancel();
            }
        }
    }

    private async Task ForwardApiRequestAsync(
        HttpListenerContext context,
        long requestId,
        CancellationToken cancellationToken)
    {
        var targetOrigin = ParseTargetOrigin(context.Request.Headers[ForwardTargetHeader]);
        await EnsureTargetWhitelistedAsync(targetOrigin, cancellationToken).ConfigureAwait(false);

        var pathAndQuery = context.Request.Url?.PathAndQuery ?? "/api/v1";
        var destination = new Uri(targetOrigin, pathAndQuery);
        AppLog.Information(
            "RemoteApi.ProxyRequest",
            $"#{requestId} forwarding to origin={targetOrigin}; target={DescribeRequestTarget(context.Request)}.");

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), destination);
        if (context.Request.HasEntityBody)
        {
            request.Content = new StreamContent(context.Request.InputStream);
        }

        CopyRequestHeaders(context.Request, request);

        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        AppLog.Information(
            "RemoteApi.ProxyRequest",
            $"#{requestId} upstream returned {(int)response.StatusCode} {response.StatusCode}; " +
            $"contentType={response.Content.Headers.ContentType?.ToString() ?? "none"}; " +
            $"contentLength={response.Content.Headers.ContentLength?.ToString() ?? "unknown"}.");

        context.Response.StatusCode = (int)response.StatusCode;
        CopyResponseHeaders(response, context.Response);
        context.Response.Headers[ForwardedResponseHeader] = "1";
        AppendVary(context.Response, ForwardTargetHeader);

        if (response.Content.Headers.ContentType?.MediaType == RemoteStreamDefaults.PacketStreamContentType)
        {
            context.Response.KeepAlive = false;
            context.Response.Headers["Connection"] = "close";
            context.Response.Headers.Remove("Keep-Alive");
        }

        if (response.Content.Headers.ContentLength is long contentLength)
        {
            context.Response.ContentLength64 = contentLength;
        }
        else if (HasResponseBody(context.Request.HttpMethod, response.StatusCode))
        {
            context.Response.SendChunked = true;
        }
        else
        {
            context.Response.ContentLength64 = 0;
        }

        if (HasResponseBody(context.Request.HttpMethod, response.StatusCode))
        {
            await response.Content.CopyToAsync(context.Response.OutputStream, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureTargetWhitelistedAsync(Uri targetOrigin, CancellationToken cancellationToken)
    {
        var key = ForwardTargetKey.FromUri(targetOrigin);
        Task validationTask;
        lock (targetValidationLock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expiredKey in targetWhitelist
                .Where(entry => entry.Value <= now)
                .Select(entry => entry.Key)
                .ToArray())
            {
                targetWhitelist.Remove(expiredKey);
            }

            if (targetWhitelist.ContainsKey(key))
            {
                return;
            }

            if (!targetValidationTasks.TryGetValue(key, out validationTask!))
            {
                validationTask = ProbeAndWhitelistTargetAsync(targetOrigin, key);
                targetValidationTasks.Add(key, validationTask);
                _ = validationTask.ContinueWith(
                    completed => RemoveTargetValidation(key, completed),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        await validationTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ProbeAndWhitelistTargetAsync(Uri targetOrigin, ForwardTargetKey key)
    {
        using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        probeTimeout.CancelAfter(ForwardTargetProbeTimeout);

        var probeUri = new Uri(targetOrigin, $"/api/v1/{RemoteApiDefaults.ServerInfoPath}");
        using var request = new HttpRequestMessage(HttpMethod.Get, probeUri);
        try
        {
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                probeTimeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new ProxyRequestException(
                    HttpStatusCode.BadGateway,
                    "forward_target_probe_failed",
                    $"The forward target probe returned HTTP {(int)response.StatusCode}.");
            }

            var info = await ReadProbeResponseAsync(response.Content, probeTimeout.Token).ConfigureAwait(false);
            // Another relay or a host without the API has no library to forward to.
            if (info is null ||
                !string.Equals(info.Name, "LightPlayer", StringComparison.Ordinal) ||
                !string.Equals(info.ApiVersion, "1", StringComparison.Ordinal) ||
                info.ProxyOnly ||
                !info.ApiImplemented)
            {
                throw InvalidForwardTarget();
            }

            lock (targetValidationLock)
            {
                if (targetWhitelist.Count >= MaximumWhitelistedTargets && !targetWhitelist.ContainsKey(key))
                {
                    targetWhitelist.Remove(targetWhitelist.MinBy(entry => entry.Value).Key);
                }

                targetWhitelist[key] = DateTimeOffset.UtcNow.Add(ForwardTargetWhitelistLifetime);
            }
        }
        catch (JsonException)
        {
            throw InvalidForwardTarget();
        }
        catch (OperationCanceledException) when (!shutdown.IsCancellationRequested)
        {
            throw new ProxyRequestException(
                HttpStatusCode.GatewayTimeout,
                "forward_target_probe_timeout",
                "The forward target did not answer its Light Media Center server probe in time.");
        }
    }

    private static async Task<RemoteServerInfo?> ReadProbeResponseAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaximumProbeResponseBytes)
        {
            throw InvalidForwardTarget();
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaximumProbeResponseBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        if (length > MaximumProbeResponseBytes)
        {
            throw InvalidForwardTarget();
        }

        return JsonSerializer.Deserialize(
            buffer.AsSpan(0, length),
            RemoteApiJsonContext.Default.RemoteServerInfo);
    }

    private void RemoveTargetValidation(ForwardTargetKey key, Task completed)
    {
        lock (targetValidationLock)
        {
            if (targetValidationTasks.TryGetValue(key, out var current) && ReferenceEquals(current, completed))
            {
                targetValidationTasks.Remove(key);
            }
        }
    }

    private static ProxyRequestException InvalidForwardTarget() => new(
        HttpStatusCode.BadGateway,
        "invalid_forward_target",
        "The forward target did not return a valid Light Media Center API v1 server response.");

    /// <summary>
    /// Browsers apply no CORS to a WebSocket handshake, so a page from another site could otherwise
    /// relay sockets through this proxy to any server it reaches. The proxy's own page is identified
    /// by the host it was requested from, directly or through a reverse proxy.
    /// </summary>
    private static bool IsSameOriginOrNonBrowser(HttpListenerRequest request)
    {
        var origin = request.Headers["Origin"];
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
        {
            return false;
        }

        return string.Equals(parsed.Authority, request.UserHostName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parsed.Authority, request.Headers["X-Forwarded-Host"]?.Split(',')[0].Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static Uri ParseTargetOrigin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ProxyRequestException(
                HttpStatusCode.BadRequest,
                "missing_forward_target",
                $"The {ForwardTargetHeader} header is required.");
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var target) ||
            target.Scheme is not ("http" or "https") ||
            target.UserInfo.Length > 0 ||
            target.AbsolutePath != "/" ||
            target.Query.Length > 0 ||
            target.Fragment.Length > 0)
        {
            throw new ProxyRequestException(
                HttpStatusCode.BadRequest,
                "invalid_forward_target",
                $"The {ForwardTargetHeader} header must contain an HTTP or HTTPS origin.");
        }

        return target;
    }

    private static void CopyRequestHeaders(HttpListenerRequest source, HttpRequestMessage destination)
    {
        var nominated = ConnectionOptions(source.Headers.GetValues("Connection"));
        foreach (var name in source.Headers.AllKeys)
        {
            if (name is null ||
                HopByHopHeaders.Contains(name) ||
                CookieHeaders.Contains(name) ||
                nominated.Contains(name) ||
                string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ForwardTargetHeader, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var values = source.Headers.GetValues(name);
            if (values is null)
            {
                continue;
            }

            if (!destination.Headers.TryAddWithoutValidation(name, values))
            {
                destination.Content?.Headers.TryAddWithoutValidation(name, values);
            }
        }
    }

    private static void CopyResponseHeaders(HttpResponseMessage source, HttpListenerResponse destination)
    {
        var nominated = ConnectionOptions(source.Headers.Connection);
        foreach (var header in source.Headers.Concat(source.Content.Headers))
        {
            if (HopByHopHeaders.Contains(header.Key) ||
                CookieHeaders.Contains(header.Key) ||
                nominated.Contains(header.Key) ||
                string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in header.Value)
            {
                destination.Headers.Add(header.Key, value);
            }
        }

        if (source.Content.Headers.ContentType is not null)
        {
            destination.ContentType = source.Content.Headers.ContentType.ToString();
        }
    }

    /// <summary>Header names a <c>Connection</c> header marks as meant for this hop only.</summary>
    private static HashSet<string> ConnectionOptions(IEnumerable<string>? values)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values ?? [])
        {
            names.UnionWith(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return names;
    }

    /// <summary>
    /// Whether this is the browser client asking what its own origin is, rather than a call meant
    /// for a library: the probe is the one route that arrives without a forward target.
    /// </summary>
    private static bool IsSelfProbe(HttpListenerRequest request, string path) =>
        request.HttpMethod is "GET" or "HEAD" &&
        path == $"/api/v1/{RemoteApiDefaults.ServerInfoPath}" &&
        string.IsNullOrWhiteSpace(request.Headers[ForwardTargetHeader]);

    private static async Task WriteSelfInfoAsync(HttpListenerContext context)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new RemoteServerInfo("LightPlayer", "1", ProxyOnly: true),
            RemoteApiJsonContext.Default.RemoteServerInfo);
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.LongLength;
        AppendVary(context.Response, ForwardTargetHeader);
        if (context.Request.HttpMethod == "HEAD")
        {
            return;
        }

        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private static bool HasResponseBody(string method, HttpStatusCode status) =>
        method != "HEAD" &&
        (int)status >= 200 &&
        status is not (HttpStatusCode.NoContent or HttpStatusCode.NotModified);

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        AppLog.Information("RemoteApi.Proxy", "Stopping proxy server.");
        shutdown.Cancel();
        listener.Close();
        try
        {
            listenTask?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            requestLoop.WhenIdleAsync().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }

        httpClient.Dispose();
        requestSlots.Dispose();
        shutdown.Dispose();
    }

    private sealed class ProxyRequestException(
        HttpStatusCode status,
        string code,
        string message,
        Exception? innerException = null)
        : Exception(message, innerException)
    {
        public HttpStatusCode Status { get; } = status;

        public string Code { get; } = code;
    }

    private readonly record struct ForwardTargetKey(string Scheme, string Host, int Port)
    {
        public static ForwardTargetKey FromUri(Uri value) => new(
            value.Scheme.ToLowerInvariant(),
            value.IdnHost.ToLowerInvariant(),
            value.Port);
    }
}

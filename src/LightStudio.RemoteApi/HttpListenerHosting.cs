using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Remote;
using LightStudio.Logging;

namespace LightStudio.RemoteApi;

/// <summary>Request handling shared by the remote API server and the browser client's API relay.</summary>
public static class HttpListenerHosting
{
    /// <summary>
    /// Idle window advertised on every response.
    /// </summary>
    /// <remarks>
    /// The managed <see cref="HttpListener"/> used on Unix drops a reused connection after 15 s of
    /// idling and tells the client nothing, so a browser that pools connections for far longer
    /// (Firefox: 115 s) eventually writes a request into a socket the server has already dropped and
    /// then waits for a reply that can never arrive. Naming a shorter window makes the client retire
    /// the connection first.
    /// </remarks>
    public const string KeepAliveWindow = "timeout=10";

    public static bool IsApiPath(string path) =>
        path == "/api/v1" || path.StartsWith("/api/v1/", StringComparison.Ordinal);

    /// <summary>Adds <paramref name="headerName"/> to the response's <c>Vary</c> unless it is listed.</summary>
    public static void AppendVary(HttpListenerResponse response, string headerName)
    {
        var existing = response.Headers["Vary"];
        if (string.IsNullOrWhiteSpace(existing))
        {
            response.Headers["Vary"] = headerName;
            return;
        }

        if (!existing.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(headerName, StringComparer.OrdinalIgnoreCase))
        {
            response.Headers["Vary"] = existing + ", " + headerName;
        }
    }

    public static async Task WriteProblemAsync(
        HttpListenerContext context,
        HttpStatusCode status,
        string code,
        string detail)
    {
        if (!context.Response.OutputStream.CanWrite)
        {
            return;
        }

        var problem = new RemoteProblem(code, status.ToString(), (int)status, detail);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, RemoteApiJsonContext.Default.RemoteProblem);
        try
        {
            context.Response.ContentLength64 = bytes.LongLength;
        }
        catch (InvalidOperationException)
        {
            // The body has started, so closing it normally would pass a truncated body off as
            // complete. Cutting the connection is what tells the client it is not.
            context.Response.Abort();
            return;
        }

        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "application/problem+json; charset=utf-8";
        if (context.Request.HttpMethod != "HEAD")
        {
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
    }

    /// <summary>One log line's worth of a request, with credential-like query values redacted.</summary>
    public static string DescribeRequest(HttpListenerRequest request)
    {
        string target = DescribeRequestTarget(request);
        return $"{request.HttpMethod} {target} HTTP/{request.ProtocolVersion} " +
            $"remote={request.RemoteEndPoint?.ToString() ?? "unknown"} " +
            $"contentType={request.ContentType ?? "none"} contentLength={request.ContentLength64} " +
            $"range={request.Headers["Range"] ?? "none"} origin={request.Headers["Origin"] ?? "none"} " +
            $"userAgent={request.UserAgent ?? "none"} websocket={request.IsWebSocketRequest}.";
    }

    public static string DescribeRequestTarget(HttpListenerRequest request)
    {
        string path = request.Url?.AbsolutePath ?? request.RawUrl?.Split('?', 2)[0] ?? "/";
        if (request.QueryString.Count == 0)
        {
            return path;
        }

        var target = new StringBuilder(path).Append('?');
        bool first = true;
        foreach (string? name in request.QueryString.AllKeys)
        {
            string displayName = name ?? "unnamed";
            string[] values = request.QueryString.GetValues(name) ?? [string.Empty];
            foreach (string value in values)
            {
                if (!first)
                {
                    target.Append('&');
                }

                first = false;
                target.Append(Uri.EscapeDataString(displayName)).Append('=');
                target.Append(IsSensitiveQueryName(displayName)
                    ? "<redacted>"
                    : Uri.EscapeDataString(value.Length <= 512 ? value : value[..512] + "..."));
            }
        }

        return target.ToString();
    }

    /// <summary>One log line's worth of how a request was answered.</summary>
    public static string DescribeResponse(HttpListenerResponse response, TimeSpan elapsed) =>
        $"status={ResponseStatus(response)} bytes={ResponseLength(response)} " +
        $"elapsedMs={elapsed.TotalMilliseconds:F1}.";

    public static void TryClose(HttpListenerResponse response)
    {
        try
        {
            response.Close();
        }
        catch
        {
        }
    }

    private static bool IsSensitiveQueryName(string name)
    {
        string normalized = name.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        return normalized.Contains("password", StringComparison.Ordinal) ||
            normalized.Contains("passwd", StringComparison.Ordinal) ||
            normalized.Contains("token", StringComparison.Ordinal) ||
            normalized.Contains("secret", StringComparison.Ordinal) ||
            normalized.Contains("credential", StringComparison.Ordinal) ||
            normalized.Contains("authorization", StringComparison.Ordinal) ||
            normalized.Contains("signature", StringComparison.Ordinal) ||
            normalized.Contains("username", StringComparison.Ordinal) ||
            normalized is "user" or "login" or "key" or "apikey" or "accesskey" or "code" or "cursor";
    }

    private static int ResponseStatus(HttpListenerResponse response)
    {
        try
        {
            return response.StatusCode;
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
    }

    private static long ResponseLength(HttpListenerResponse response)
    {
        try
        {
            return response.ContentLength64;
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
    }
}

/// <summary>Accepts an <see cref="HttpListener"/>'s requests and keeps track of the handlers still running.</summary>
public sealed class HttpListenerRequestLoop
{
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly object handlersLock = new();
    private readonly HashSet<Task> handlers = [];

    /// <summary>Accepts until <paramref name="cancellationToken"/> is canceled or the listener closes.</summary>
    public async Task RunAsync(
        HttpListener listener,
        Func<HttpListenerContext, Task> handle,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException exception) when (!cancellationToken.IsCancellationRequested && listener.IsListening)
                {
                    // One connection failing to be received, such as a client that went away,
                    // must not stop the listener accepting the next.
                    AppLog.Warning("RemoteApi.Listener", "Receiving a request failed.", exception);
                    await Task.Delay(AcceptRetryDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Handlers must not start inline: their synchronous prologue (library lookup, file
                // open) would stall accepting, so a burst of media range reads would serialize and
                // leave later requests (especially a range probe for the next track) queued for as
                // long as the whole burst takes.
                var handler = Task.Run(() => handle(context), CancellationToken.None);
                lock (handlersLock)
                {
                    handlers.Add(handler);
                }

                _ = handler.ContinueWith(
                    completed =>
                    {
                        lock (handlersLock)
                        {
                            handlers.Remove(completed);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (HttpListenerException) when (cancellationToken.IsCancellationRequested || !listener.IsListening)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Completes once every handler started so far has ended.</summary>
    public Task WhenIdleAsync()
    {
        Task[] running;
        lock (handlersLock)
        {
            running = handlers.ToArray();
        }

        return Task.WhenAll(running);
    }
}

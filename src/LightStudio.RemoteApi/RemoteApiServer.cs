using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.FfmpegShim.Transcoding;
using LightStudio.LightPlayer.Remote;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.IO;
using static LightStudio.RemoteApi.HttpListenerHosting;

namespace LightStudio.RemoteApi;

/// <summary>
/// HTTP host exposing an <see cref="ILocalServices"/> instance as the remote API, optionally
/// alongside the published browser client. Shared by the desktop head (API only) and the
/// standalone server head (API plus static files).
/// </summary>
public sealed class RemoteApiServer : IDisposable
{
    private readonly string? staticFilesPath;
    private readonly RemoteApiAccess access;
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly RemoteApiRequestSlots requestSlots = new();
    private readonly HttpListenerRequestLoop requestLoop = new();
    private readonly ScanEventBuffer scanEvents;
    private readonly RemoteApiLibraryPaths libraryPaths;
    private readonly TranscodeOptions transcodeOptions;
    private readonly RemoteApiStreamRoutes streamRoutes;
    private readonly RemoteApiLibraryRoutes libraryRoutes;

    private Task? listenTask;
    private Task? stopTask;
    private long nextRequestId;
    private bool disposed;

    public RemoteApiServer(
        ILocalServices services,
        IMultiMediaPlatformIO multimediaPlatform,
        RemoteApiHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(multimediaPlatform);
        staticFilesPath = options.StaticFilesPath is null ? null : Path.GetFullPath(options.StaticFilesPath);
        access = new RemoteApiAccess(options);
        listener.Prefixes.Add(options.ListenerPrefix);
        // A write failure is how HttpListener reports that nginx or the browser abandoned a
        // response. Surface it so a superseded media transfer stops copying and releases its slot.
        listener.IgnoreWriteExceptions = false;
        scanEvents = new ScanEventBuffer(services.LibraryScan);
        libraryPaths = new RemoteApiLibraryPaths(services, access.RequiresAuthentication);
        transcodeOptions = options.Transcoding ?? TranscodeOptions.Disabled;
        streamRoutes = new RemoteApiStreamRoutes(access, libraryPaths, multimediaPlatform, requestSlots, transcodeOptions);
        libraryRoutes = new RemoteApiLibraryRoutes(
            services,
            multimediaPlatform,
            access,
            libraryPaths,
            streamRoutes,
            scanEvents,
            new RemoteApiVideoBrowser(services, multimediaPlatform, libraryPaths),
            new RemoteApiMediaResponses(libraryPaths, multimediaPlatform),
            new RemoteApiPreviews(services, multimediaPlatform, libraryPaths));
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
            "RemoteApi.Server",
            $"Listening on {string.Join(", ", listener.Prefixes)}; authentication={access.RequiresAuthentication}; " +
            $"staticFiles={staticFilesPath ?? "none"}; allowedOrigins={access.DescribeAllowedOrigins()}; " +
            $"transcoding={transcodeOptions.Enabled}; " +
            $"hardware={transcodeOptions.EnableHardware}; encoderInterface={transcodeOptions.HardwareEncoder ?? "auto"}.");
        listenTask = requestLoop.RunAsync(
            listener,
            context => HandleRequestInSlotAsync(context, shutdown.Token),
            shutdown.Token);
    }

    internal (string Token, long ExpiresAtUnixSeconds) IssuePairingToken()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!listener.IsListening)
        {
            throw new InvalidOperationException("The remote API server is not running.");
        }

        return access.IssuePairingToken();
    }

    private async Task HandleRequestInSlotAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        long requestId = Interlocked.Increment(ref nextRequestId);
        var elapsed = Stopwatch.StartNew();
        AppLog.Information("RemoteApi.Request", $"#{requestId} --> {DescribeRequest(context.Request)}");

        SemaphoreSlim? slots = null;
        var entered = false;
        try
        {
            if (RemoteApiStreamRoutes.IsPacketSocketRequest(context.Request))
            {
                await streamRoutes.HandlePacketSocketInSlotAsync(context, requestId, cancellationToken).ConfigureAwait(false);
                return;
            }

            slots = requestSlots.For(context.Request);
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            await HandleRequestAsync(context, requestId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && IsShutdownFailure(exception))
        {
            await AnswerStoppingAsync(context, requestId, exception).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AppLog.Error("RemoteApi.Request", $"#{requestId} failed outside route handling.", exception);
            TryClose(context.Response);
        }
        finally
        {
            if (entered)
            {
                slots!.Release();
            }

            elapsed.Stop();
            AppLog.Information(
                "RemoteApi.Request",
                $"#{requestId} <-- {DescribeResponse(context.Response, elapsed.Elapsed)}");
        }
    }

    private async Task HandleRequestAsync(
        HttpListenerContext context,
        long requestId,
        CancellationToken cancellationToken)
    {
        try
        {
            context.Response.Headers["Connection"] = "keep-alive";
            context.Response.Headers["Keep-Alive"] = KeepAliveWindow;
            access.ApplyCorsHeaders(context);
            if (access.TryAnswerPreflight(context))
            {
                return;
            }

            var path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
            if (path.Length == 0)
            {
                path = "/";
            }

            if (!IsApiPath(path))
            {
                await StaticFileHost.WriteAsync(
                    context,
                    staticFilesPath,
                    path,
                    "This server hosts the API only.",
                    (status, code, message) => new RemoteApiException(status, code, message),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            access.Authorize(context, path);

            if (await access.TryHandleAuthRouteAsync(context, path, cancellationToken).ConfigureAwait(false) ||
                await streamRoutes.TryHandleStreamRouteAsync(context, path, cancellationToken).ConfigureAwait(false) ||
                await libraryRoutes.TryHandleFixedRouteAsync(context, path, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            throw new RemoteApiException(HttpStatusCode.NotFound, "not_found", "Route not found.");
        }
        catch (RemoteApiException ex)
        {
            AppLog.Warning(
                "RemoteApi.Request",
                $"#{requestId} rejected with {(int)ex.Status} {ex.Code}: {ex.Message}");
            await WriteProblemAsync(context, ex.Status, ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (RemoteStreamNegotiationException ex)
        {
            await WriteProblemAsync(context,
                ex.Code == "source_changed" ? HttpStatusCode.Conflict : HttpStatusCode.UnprocessableEntity,
                ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (LibraryItemNotFoundException ex)
        {
            await WriteProblemAsync(context, HttpStatusCode.NotFound, "item_not_found", ex.Message).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            AppLog.Warning("RemoteApi.Request", $"#{requestId} contained invalid JSON.", ex);
            await WriteProblemAsync(context, HttpStatusCode.BadRequest, "invalid_json", ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && IsShutdownFailure(ex))
        {
            await AnswerStoppingAsync(context, requestId, ex).ConfigureAwait(false);
        }
        catch (HttpListenerException ex)
        {
            // The client is gone and the response may already have started, so no problem is written.
            AppLog.Warning("RemoteApi.Request", $"#{requestId} client connection failed.", ex);
        }
        catch (Exception ex)
        {
            AppLog.Error("RemoteApi.Request", $"#{requestId} route handling failed.", ex);
            await WriteProblemAsync(
                context,
                HttpStatusCode.InternalServerError,
                "server_error",
                ex.Message).ConfigureAwait(false);
        }
        finally
        {
            TryClose(context.Response);
        }
    }

    private static bool IsShutdownFailure(Exception exception) =>
        exception is OperationCanceledException or ObjectDisposedException or IOException or HttpListenerException;

    /// <summary>
    /// Answers a request the stopping server ended. One whose response already started, or whose
    /// connection the closed listener already cut, cannot be answered.
    /// </summary>
    private static async Task AnswerStoppingAsync(HttpListenerContext context, long requestId, Exception reason)
    {
        AppLog.Information("RemoteApi.Request", $"#{requestId} ended by the server stopping: {reason.GetType().Name}.");
        try
        {
            context.Response.KeepAlive = false;
            context.Response.Headers["Connection"] = "close";
            context.Response.Headers.Remove("Keep-Alive");
            await WriteProblemAsync(
                context,
                HttpStatusCode.ServiceUnavailable,
                "server_stopping",
                "The server is stopping.").ConfigureAwait(false);
        }
        catch (Exception exception) when (IsShutdownFailure(exception) || exception is InvalidOperationException)
        {
        }

        TryClose(context.Response);
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    /// <summary>
    /// Stops accepting and releases the listening address before returning. The task completes once
    /// the requests in flight have ended and everything they use has been released.
    /// </summary>
    internal Task StopAsync() => stopTask ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        disposed = true;
        AppLog.Information("RemoteApi.Server", "Stopping remote API server.");
        shutdown.Cancel();
        listener.Close();
        try
        {
            if (listenTask is not null)
            {
                await listenTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            await requestLoop.WhenIdleAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        scanEvents.Dispose();
        libraryPaths.Dispose();
        requestSlots.Dispose();
        shutdown.Dispose();
    }
}

using System;
using System.Net;
using System.Threading;
using LightStudio.LightPlayer.Remote;

namespace LightStudio.RemoteApi;

/// <summary>
/// How many requests of each kind are handled at once. The browser client's API relay applies the
/// same budgets as the server, so it never passes on more than one server would take.
/// </summary>
public sealed class RemoteApiRequestSlots : IDisposable
{
    private const int MaximumConcurrentRequests = 8;
    private const int MaximumConcurrentLongPollRequests = 16;

    /// <summary>
    /// Packet sockets live for as long as something is being watched, so they get slots of their own:
    /// counting them against the ordinary request budget would let a few viewers shut the API down.
    /// Each slot holds a video and its sidecars open.
    /// </summary>
    private const int MaximumConcurrentPacketStreams = 8;

    /// <summary>
    /// A media read can stay open for as long as a client reads ahead through it, so media reads
    /// get slots of their own instead of holding the ordinary request budget.
    /// </summary>
    private const int MaximumConcurrentMediaFileRequests = 32;

    /// <summary>
    /// Sign-in hashes the password slowly on purpose, so it gets slots of its own: a burst of
    /// attempts must hold neither the ordinary request budget nor every core.
    /// </summary>
    private const int MaximumConcurrentLogins = 2;

    private readonly SemaphoreSlim requestSlots = new(MaximumConcurrentRequests);
    private readonly SemaphoreSlim longPollRequestSlots = new(MaximumConcurrentLongPollRequests);
    private readonly SemaphoreSlim mediaFileSlots = new(MaximumConcurrentMediaFileRequests);
    private readonly SemaphoreSlim loginSlots = new(MaximumConcurrentLogins);

    /// <summary>Slots shared by packet sockets and HTTP packet streams.</summary>
    public SemaphoreSlim PacketStreams { get; } = new(MaximumConcurrentPacketStreams);

    /// <summary>The slots an HTTP request waits for before it is handled.</summary>
    public SemaphoreSlim For(HttpListenerRequest request)
    {
        if (IsLongPollRequest(request))
        {
            return longPollRequestSlots;
        }

        var path = request.Url?.AbsolutePath.TrimEnd('/');
        if (request.HttpMethod is "GET" or "HEAD" && path == "/api/v1/media/file")
        {
            return mediaFileSlots;
        }

        if (request.HttpMethod == "POST" && path == "/api/v1/" + RemoteApiDefaults.LoginPath)
        {
            return loginSlots;
        }

        return request.HttpMethod == "POST" &&
            path == "/api/v1/" + RemoteStreamDefaults.PacketsPath
            ? PacketStreams
            : requestSlots;
    }

    private static bool IsLongPollRequest(HttpListenerRequest request)
    {
        if (request.HttpMethod != "GET")
        {
            return false;
        }

        var path = request.Url?.AbsolutePath.TrimEnd('/');
        return path is "/api/v1/library/scan/events";
    }

    public void Dispose()
    {
        requestSlots.Dispose();
        longPollRequestSlots.Dispose();
        PacketStreams.Dispose();
        mediaFileSlots.Dispose();
        loginSlots.Dispose();
    }
}

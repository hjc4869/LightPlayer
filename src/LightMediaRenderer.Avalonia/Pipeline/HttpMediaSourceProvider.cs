using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LightMediaRenderer.Contracts;
using LightStudio.FfmpegShim.Demuxing;
using LightStudio.FfmpegShim.Subtitles;

namespace LightMediaRenderer.Avalonia.Pipeline;

/// <summary>Opens one or more ordinary HTTP media files through managed range requests.</summary>
public sealed class HttpMediaSourceProvider : IMediaSourceProvider, IStreamingMediaSourceProvider
{
    private readonly Uri[] sources;
    private readonly HttpClient client;
    private readonly CancellationTokenSource lifetime = new();
    private Uri[] additionalSources = [];
    private Uri? mainSource;
    private StreamingTimeline timeline;
    private StreamingLoadStage loadStage = StreamingLoadStage.Connecting;
    private bool disposed;

    /// <param name="requestHeaders">Sent with every request, such as the <c>Referer</c> of the page the media came from.</param>
    public HttpMediaSourceProvider(
        IReadOnlyList<Uri> sources,
        IReadOnlyDictionary<string, string>? requestHeaders = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
            throw new ArgumentException("At least one HTTP media URL is required.", nameof(sources));

        client = new HttpClient(new AccessObserver(this)) { Timeout = Timeout.InfiniteTimeSpan };
        foreach ((string name, string value) in requestHeaders ?? new Dictionary<string, string>())
        {
            if (!client.DefaultRequestHeaders.TryAddWithoutValidation(name, value))
                throw new ArgumentException($"'{name}' cannot be sent as a request header.", nameof(requestHeaders));
        }

        this.sources = new Uri[sources.Count];
        for (var index = 0; index < sources.Count; index++)
        {
            Uri source = sources[index] ?? throw new ArgumentException("A media URL cannot be null.", nameof(sources));
            if (!IsHttp(source))
                throw new ArgumentException("Every media URL must use HTTP or HTTPS.", nameof(sources));
            this.sources[index] = source;
        }
    }

    public string Description => "HTTP media stream";

    public IReadOnlyList<Uri> AdditionalSources => additionalSources;

    public StreamingTimeline Timeline => timeline;

    public event EventHandler? TimelineChanged;

    public StreamingLoadStage LoadStage => loadStage;

    public event EventHandler? LoadStageChanged;

    /// <summary>Raised on a request thread when a media server answers 401 or 403.</summary>
    public event EventHandler<HttpStatusCode>? AccessDenied;

    public IPacketSource OpenMain()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lifetime.Token.ThrowIfCancellationRequested();

        IPacketSource? fallback = null;
        var fallbackIndex = -1;
        try
        {
            for (var index = 0; index < sources.Length; index++)
            {
                IPacketSource candidate = OpenSource(sources[index]);
                if (candidate.VideoStreamIndex >= 0)
                {
                    fallback?.Dispose();
                    SetMainSource(index, candidate);
                    return candidate;
                }

                if (fallback is null)
                {
                    fallback = candidate;
                    fallbackIndex = index;
                }
                else
                {
                    candidate.Dispose();
                }
            }

            if (fallback is null)
                throw new InvalidDataException("The HTTP sources contain no playable media.");

            SetMainSource(fallbackIndex, fallback);
            IPacketSource result = fallback;
            fallback = null;
            return result;
        }
        finally
        {
            fallback?.Dispose();
        }
    }

    public IPacketSource OpenSidecar(string path)
    {
        Uri source = FindSource(path);
        return OpenSource(source);
    }

    public string ReadSubtitleScript(int streamIndex, string? sidecarPath, CancellationToken token = default)
    {
        using FfmpegDemuxer reader = OpenDemuxer(sidecarPath is not null
            ? FindSource(sidecarPath)
            : mainSource ?? throw new InvalidOperationException("The main HTTP source is not open."));
        return FfmpegSubtitleReader.Read(reader, streamIndex, token);
    }

    public BitmapSubtitleDocument ReadBitmapSubtitles(
        int streamIndex,
        string? sidecarPath,
        CancellationToken token = default)
    {
        using FfmpegDemuxer reader = OpenDemuxer(sidecarPath is not null
            ? FindSource(sidecarPath)
            : mainSource ?? throw new InvalidOperationException("The main HTTP source is not open."));
        return FfmpegSubtitleReader.ReadBitmaps(
            reader,
            streamIndex,
            token,
            preserveContainerTimestamps: sidecarPath is not null);
    }

    public Stream OpenFile(string path) => HttpMediaStream.Open(client, FindSource(path), lifetime.Token);

    public void CancelPendingOperations()
    {
        if (!disposed)
            lifetime.Cancel();
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        // Cancelled but not disposed: other threads may still cancel it or read its token.
        lifetime.Cancel();
        client.Dispose();
    }

    private IPacketSource OpenSource(Uri source)
        => new PacketHistorySource(OpenDemuxer(source));

    private FfmpegDemuxer OpenDemuxer(Uri source)
    {
        SetLoadStage(StreamingLoadStage.Connecting);
        Stream stream = HttpMediaStream.Open(client, source, lifetime.Token);
        try
        {
            SetLoadStage(StreamingLoadStage.ReadingStreamInformation);
            return FfmpegDemuxer.Open(stream, source.AbsoluteUri, leaveOpen: false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private Uri FindSource(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!Uri.TryCreate(path, UriKind.Absolute, out Uri? requested) || !IsHttp(requested))
            throw new ArgumentException("An absolute HTTP or HTTPS URL is required.", nameof(path));

        return sources.FirstOrDefault(source => source.Equals(requested))
            ?? throw new ArgumentException("The URL does not belong to this media session.", nameof(path));
    }

    private void SetMainSource(int mainIndex, IPacketSource source)
    {
        mainSource = sources[mainIndex];
        additionalSources = sources.Where((_, index) => index != mainIndex).ToArray();
        timeline = new StreamingTimeline(
            IsLive: false,
            StartSeconds: 0,
            EndSeconds: source.Info.Duration.TotalSeconds,
            TargetDurationSeconds: 0,
            CanSeekBack: source.CanSeek);
        TimelineChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetLoadStage(StreamingLoadStage value)
    {
        if (loadStage == value)
            return;
        loadStage = value;
        LoadStageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Reports refusals as they arrive, before the open path's retries give up on them.</summary>
    private sealed class AccessObserver(HttpMediaSourceProvider owner) : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                owner.AccessDenied?.Invoke(owner, response.StatusCode);
            return response;
        }
    }

    private static bool IsHttp(Uri uri) =>
        uri.IsAbsoluteUri &&
        (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
}
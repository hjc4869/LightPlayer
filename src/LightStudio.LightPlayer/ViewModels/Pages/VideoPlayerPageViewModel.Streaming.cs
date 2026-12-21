using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using LightMediaRenderer.Avalonia.Pipeline;
using LightStudio.FfmpegShim.Media;
using LightStudio.LightPlayer.Services;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>Opens HTTP media and adaptive streams, and follows a live stream's window and a stream's loading stage.</summary>
public sealed partial class VideoPlayerPageViewModel
{
    private IStreamingMediaSourceProvider? currentStreamProvider;
    private Uri? currentStreamUri;
    private int streamOpenInProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSeek))]
    [NotifyPropertyChangedFor(nameof(SeekMinimumSeconds))]
    [NotifyPropertyChangedFor(nameof(SeekMaximumSeconds))]
    [NotifyPropertyChangedFor(nameof(IsAtLiveEdge))]
    [NotifyPropertyChangedFor(nameof(TimeText))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistAvailable))]
    private bool isLiveStream;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeekMinimumSeconds))]
    [NotifyPropertyChangedFor(nameof(IsAtLiveEdge))]
    private double liveWindowStartSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeekMaximumSeconds))]
    [NotifyPropertyChangedFor(nameof(IsAtLiveEdge))]
    [NotifyPropertyChangedFor(nameof(TimeText))]
    private double liveWindowEndSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAtLiveEdge))]
    private double liveTargetDurationSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSeek))]
    private bool canSeekBackWithinLiveWindow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaybackBusy))]
    private bool isStreamLoading;

    [ObservableProperty]
    private string streamLoadingText = string.Empty;

    /// <summary>Opens one HTTP media URL without attaching it to library history or saved playback state.</summary>
    public Task OpenStreamAsync(Uri streamUri)
    {
        ArgumentNullException.ThrowIfNull(streamUri);
        return OpenStreamAsync(new StreamLink([streamUri]));
    }

    /// <summary>
    /// Opens adaptive media or ordinary HTTP video and audio URLs without adding library history.
    /// </summary>
    public async Task OpenStreamAsync(StreamLink streamLink)
    {
        ArgumentNullException.ThrowIfNull(streamLink);
        stoppedByUser = false;
        ReleaseBrowserSession();
        subtitleWait?.TrySetResult(false);
        await OpenStreamCoreAsync(streamLink, browser: null).ConfigureAwait(true);
    }

    /// <param name="browser">The redirect that asked for the stream, which then decides when playback starts.</param>
    private async Task OpenStreamCoreAsync(StreamLink streamLink, IBrowserVideoSession? browser)
    {
        if (streamLink.Sources.Count == 0)
            throw new ArgumentException("At least one HTTP media URL is required.", nameof(streamLink));

        Uri streamUri = streamLink.Sources[0];
        await openSync.WaitAsync().ConfigureAwait(true);
        try
        {
            PrepareStreamOpen(string.IsNullOrWhiteSpace(streamLink.Title) ? streamUri.Host : streamLink.Title);

            // A redirected file was classified by the browser, so its address is not second-guessed.
            bool isDash = browser is null && streamLink.Sources.Count == 1 &&
                streamUri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
            bool isHls = browser is null && streamLink.Sources.Count == 1 &&
                (streamUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                 streamUri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase));
            string streamKind = isDash ? "DASH" : isHls ? "HLS" : "HTTP media";
            IStreamingMediaSourceProvider? streamingProvider = null;
            HttpMediaSourceProvider? httpProvider = null;
            var playerOpened = false;
            Volatile.Write(ref streamOpenInProgress, 1);
            IsStreamLoading = true;
            UpdateStreamingLoadStage(StreamingLoadStage.Connecting);
            try
            {
                await playbackController.MusicOutputReleased.ConfigureAwait(true);
                if (disposed)
                    return;
                if (MediaDecodeSessionFactory.IsRegistered)
                {
                    if (isDash || isHls)
                        throw new NotSupportedException("This browser media session does not play adaptive streams.");
                    currentStreamUri = streamUri;
                    Uri main = streamLink.Sources[0];
                    foreach (Uri source in streamLink.Sources)
                    {
                        await Player.OpenAsync(MediaDecodeSessionFactory.Create(new(source.AbsoluteUri, playerOptions)))
                            .ConfigureAwait(true);
                        playerOpened = true;
                        if (Player.HasVideo)
                        {
                            main = source;
                            break;
                        }
                    }

                    if (!Player.HasVideo && streamLink.Sources.Count > 1)
                        await Player.OpenAsync(MediaDecodeSessionFactory.Create(new(main.AbsoluteUri, playerOptions)))
                            .ConfigureAwait(true);
                    await AttachHttpAudioAsync(streamLink.Sources.Where(source => source != main)).ConfigureAwait(true);
                }
                else
                {
                IMediaSourceProvider provider;
                if (isDash)
                {
                    provider = new DashMediaSourceProvider(streamUri.AbsoluteUri);
                }
                else if (isHls)
                {
                    provider = new HlsMediaSourceProvider(streamUri.AbsoluteUri);
                }
                else
                {
                    httpProvider = new HttpMediaSourceProvider(streamLink.Sources, streamLink.Headers);
                    provider = httpProvider;
                    if (browser is not null)
                        WatchBrowserFile(httpProvider);
                }

                streamingProvider = (IStreamingMediaSourceProvider)provider;
                currentStreamProvider = streamingProvider;
                currentStreamUri = streamUri;
                streamingProvider.TimelineChanged += OnStreamingTimelineChanged;
                streamingProvider.LoadStageChanged += OnStreamingLoadStageChanged;
                UpdateStreamingLoadStage(streamingProvider.LoadStage);
                await Player
                    .OpenOwnedAsync(provider)
                    .ConfigureAwait(true);
                playerOpened = true;
                if (httpProvider is not null)
                    await AttachHttpAudioAsync(httpProvider.AdditionalSources).ConfigureAwait(true);
                }
            }
            catch (OperationCanceledException)
            {
                DetachStreamProvider();
                currentStreamUri = null;
                if (playerOpened)
                    await Player.StopAsync().ConfigureAwait(true);
                return;
            }
            catch (Exception exception)
            {
                DetachStreamProvider();
                currentStreamUri = null;
                if (playerOpened)
                    await Player.StopAsync().ConfigureAwait(true);
                string detail = AppErrorReporter.LogAndGetMessage(
                    "Video.Playback",
                    $"Could not open {streamKind} stream {streamUri.AbsoluteUri}.",
                    exception);
                ErrorMessage = string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.Resources.VideoPlayer_StreamOpenFailedFormat,
                    streamKind,
                    detail);
                if (browser is not null && ReferenceEquals(browserSession, browser))
                    EndBrowserSession(BrowserSessionEndReason.Error, detail);
                return;
            }
            finally
            {
                Volatile.Write(ref streamOpenInProgress, 0);
                if (streamingProvider is not null)
                    streamingProvider.LoadStageChanged -= OnStreamingLoadStageChanged;
                IsStreamLoading = false;
                StreamLoadingText = string.Empty;
            }

            FinishStreamOpen(streamingProvider?.Timeline ?? default);

            if (browser is not null)
            {
                if (ReferenceEquals(browserSession, browser))
                    StartBrowserPlayback(streamLink.StartSeconds);
            }
            else if (await WaitForSubtitlesAsync().ConfigureAwait(true) && !disposed &&
                (PlatformServices.CanStartPlayback?.Invoke() ?? true))
            {
                Player.Play();
            }
        }
        finally
        {
            openSync.Release();
        }
    }

    /// <summary>Clears what the previous video left on the page; a stream has no library entry, sidecars or transcoding.</summary>
    private void PrepareStreamOpen(string title)
    {
        SavePlaybackPosition();
        DetachStreamProvider();
        ResetStreamingTimeline();
        currentVideo = null;
        RefreshFileActions();
        externalTracks.SubtitleFiles = null;
        ErrorMessage = null;
        ScalingQuality = settingsStore.PreferredVideoScaling;
        DownscalingQuality = settingsStore.PreferredVideoDownscaling;
        DebandingQuality = settingsStore.VideoDebanding;
        PreferHardwareProcessing = settingsStore.PreferHardwareVideoProcessing;
        EnableHdrPassthrough = settingsStore.EnableHdrPassthrough;
        DisplayPanelBitDepth = settingsStore.DisplayPanelBitDepth;
        ToneProfiles.Reload(settingsStore.ToneMapping);
        SubtitleStyle.ApplySubtitleBrightness(saved: null);
        ShaderPackages.RebuildShaderPackageOptions(video: null, selectedOverride: null);
        externalTracks.ClearSubtitleSourceKinds();
        DropSubtitleLoad();
        SubtitleBrowser.IsSubtitleBrowserOpen = false;
        Transcode.ResetTranscodeMenu();
        Transcode.IsTranscodeOffered = false;
        MediaTitle = title;
        Playlist = [];
        NavigationParameter = null;
        OnPropertyChanged(nameof(CanBrowseServerSubtitles));
    }

    /// <summary>Brings the page in step with a stream the player just opened.</summary>
    private void FinishStreamOpen(StreamingTimeline timeline)
    {
        ApplyStreamingTimeline(timeline);
        DurationSeconds = PlayerDurationSeconds;
        Player.Volume = (float)Volume;
        Player.Speed = Speed;
        RefreshTracks();
        RefreshVideoRenditions();
        UpdatePictureAspectRatio();
        UpdatePreferredOrientation();
        OfferPictureInPicture();
        ApplyDefaultSubtitle(saved: null);
    }

    private async Task AttachHttpAudioAsync(IEnumerable<Uri> sources)
    {
        AudioTrack? firstTrack = null;
        foreach (Uri source in sources)
        {
            IReadOnlyList<AudioTrack> tracks = await Player
                .AddExternalAudioAsync(source.AbsoluteUri)
                .ConfigureAwait(true);
            firstTrack ??= tracks.FirstOrDefault(track => track.IsDefault) ?? tracks.FirstOrDefault();
        }

        if (Player.ActiveAudioTrack is null && firstTrack is not null)
            Player.SelectAudioTrack(firstTrack);
    }

    private async Task GoLiveAsync()
    {
        if (!IsLiveStream || currentStreamUri is not { } streamUri)
            return;

        if (CanSeek)
        {
            Seek(Math.Max(LiveWindowStartSeconds, LiveWindowEndSeconds - 0.1));
            Player.Play();
            return;
        }

        await OpenStreamAsync(streamUri).ConfigureAwait(true);
    }

    private void OnStreamingTimelineChanged(object? sender, EventArgs e) => Post(() =>
    {
        if (currentStreamProvider is { } provider)
            ApplyStreamingTimeline(provider.Timeline);
    });

    private void OnStreamingLoadStageChanged(object? sender, EventArgs e)
    {
        if (sender is not IStreamingMediaSourceProvider provider)
            return;

        Post(() =>
        {
            if (IsStreamLoading && ReferenceEquals(provider, currentStreamProvider))
                UpdateStreamingLoadStage(provider.LoadStage);
        });
    }

    private void UpdateStreamingLoadStage(StreamingLoadStage stage) => StreamLoadingText = stage switch
    {
        StreamingLoadStage.Connecting => Strings.Resources.VideoPlayer_StreamConnecting,
        StreamingLoadStage.LoadingManifest => Strings.Resources.VideoPlayer_StreamLoadingManifest,
        StreamingLoadStage.ReadingStreamInformation => Strings.Resources.VideoPlayer_StreamReadingInformation,
        _ => Strings.Resources.Common_Loading,
    };

    private void ApplyStreamingTimeline(StreamingTimeline timeline)
    {
        if (!timeline.IsLive)
        {
            ResetStreamingTimeline();
            return;
        }

        IsLiveStream = true;
        LiveWindowStartSeconds = timeline.StartSeconds;
        LiveWindowEndSeconds = timeline.EndSeconds;
        LiveTargetDurationSeconds = timeline.TargetDurationSeconds;
        CanSeekBackWithinLiveWindow = timeline.CanSeekBack;
        OnPropertyChanged(nameof(CanSeek));
        systemMedia.PushProgress();
    }

    private void ResetStreamingTimeline()
    {
        IsLiveStream = false;
        LiveWindowStartSeconds = 0;
        LiveWindowEndSeconds = 0;
        LiveTargetDurationSeconds = 0;
        CanSeekBackWithinLiveWindow = false;
    }

    private void DetachStreamProvider()
    {
        if (currentStreamProvider is { } provider)
        {
            provider.TimelineChanged -= OnStreamingTimelineChanged;
            provider.LoadStageChanged -= OnStreamingLoadStageChanged;
        }
        currentStreamProvider = null;
        IsStreamLoading = false;
        StreamLoadingText = string.Empty;
    }
}

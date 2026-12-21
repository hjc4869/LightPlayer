using LightMediaRenderer.Avalonia.Audio;
using LightStudio.LightPlayer.Video.Pipeline;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightMediaRenderer.Contracts;
using LightStudio.FfmpegShim.Core;
using LightStudio.FfmpegShim.Decoding;
using LightStudio.FfmpegShim.Demuxing;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.Services.Playback;
using LightMediaRenderer.Avalonia.Pipeline;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database.Entities;

using LibrarySourceId = LightStudio.LightPlayer.Models.LibrarySourceId;
using MediaReference = LightStudio.LightPlayer.Models.MediaReference;
using SourcedVideo = LightStudio.LightPlayer.Models.Sourced<LightStudio.MediaLibraryCore.Database.Entities.DbVideoFile>;
using Strings = LightStudio.LightPlayer.Strings;
using VideoPlaybackRequest = LightStudio.LightPlayer.Models.VideoPlaybackRequest;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>One entry of the playback page's own video list (never the music queue).</summary>
public sealed class VideoListItemViewModel(SourcedVideo item, IRelayCommand<VideoListItemViewModel> playCommand, bool isCurrent)
{
    public SourcedVideo Item { get; } = item;

    public DbVideoFile Video => Item.Value;

    /// <summary>Whether this is the entry on screen; the list is rebuilt whenever that changes.</summary>
    public bool IsCurrent { get; } = isCurrent;

    public string Title { get; } = item.Value.DisplayName ?? string.Empty;

    public string Duration { get; } = item.Value.Duration > TimeSpan.Zero
        ? item.Value.Duration.TotalHours >= 1
            ? item.Value.Duration.ToString(@"h\:mm\:ss")
            : item.Value.Duration.ToString(@"m\:ss")
        : string.Empty;

    public IRelayCommand<VideoListItemViewModel> PlayCommand { get; } = playCommand;
}

/// <summary>One entry of the subtitle picker; the entry with no track turns subtitles off.</summary>
public sealed class SubtitleOption(SubtitleTrack? track)
{
    public SubtitleTrack? Track { get; } = track;

    public string DisplayName { get; } = track?.DisplayName ?? Strings.Resources.VideoPlayer_SubtitlesOff;
}

/// <summary>One entry of the picture size picker.</summary>
public sealed class StretchOption(Stretch mode, string resourceKey) : ViewModelBase
{
    public Stretch Mode { get; } = mode;

    public string DisplayName => Localized(resourceKey);
}

/// <summary>One entry of the playback speed picker.</summary>
public sealed class SpeedOption(double value)
{
    public double Value { get; } = value;

    public string DisplayName { get; } = value.ToString("0.##", CultureInfo.CurrentCulture) + "×";
}

/// <summary>One resolution and bandwidth represented by one or more camera renditions.</summary>
public sealed class VideoQualityOption(IReadOnlyList<VideoRendition> renditions)
{
    internal IReadOnlyList<VideoRendition> Renditions { get; } = renditions;

    public string DisplayName { get; } = BuildDisplayName(renditions[0]);

    private static string BuildDisplayName(VideoRendition rendition)
    {
        string resolution = rendition.Width > 0 && rendition.Height > 0
            ? $"{rendition.Width} x {rendition.Height}"
            : $"#{rendition.StreamIndex}";
        return rendition.Bandwidth > 0
            ? $"{resolution} ({rendition.Bandwidth / 1_000_000d:0.##} Mbps)"
            : resolution;
    }
}

/// <summary>One named HLS alternate video rendition.</summary>
public sealed class VideoAngleOption(string name)
{
    public string Name { get; } = name;
}

/// <summary>
/// The dedicated video playback page. Owns its own <see cref="MediaPlayer"/> and its own list of
/// videos, so nothing here ever reaches the music queue.
/// </summary>
public sealed partial class VideoPlayerPageViewModel : PageViewModelBase, INavigationParameterSource, IDisposable, IAsyncDisposable
{
    /// <summary>Multiple of the chosen rate the picture runs at while a finger is held on it.</summary>
    private const double HoldSpeedMultiplier = 2.0;

    private readonly IAppSettingsStore settingsStore;
    private readonly PlaybackController playbackController;
    private readonly IVideoPlaybackStateStore playbackStates;
    private readonly IDialogService? dialogService;
    private readonly IClientMediaResolver mediaResolver;
    private readonly MediaPlayerOptions playerOptions;
    private readonly SemaphoreSlim openSync = new(1, 1);
    private readonly VideoExternalTrackLoader externalTracks;
    private readonly Action<bool> setFullScreen;
    private readonly Action<double> setPreferredOrientation;
    private readonly Action<bool> setKeepScreenOn;

    /// <summary>Where the volume goes back to when the mute is lifted.</summary>
    private double volumeBeforeMute = 0.8;

    // Set while taking in a volume the player reported, which it already plays.
    private bool adoptingPlayerVolume;

    private DbVideoFile? currentVideo;
    private LibrarySourceId currentSourceId = LibrarySourceId.Local;
    private bool persistPlaybackState = true;

    /// <summary>Set by Stop and cleared when anything starts opening, so Play reopens only what the user stopped.</summary>
    private bool stoppedByUser;
    private readonly VideoSystemMediaControls systemMedia;
    private bool disposed;

    [ObservableProperty]
    private string mediaTitle = string.Empty;

    /// <summary>Reopens the page on the video it is playing now; see <see cref="INavigationParameterSource"/>.</summary>
    [ObservableProperty]
    private object? navigationParameter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText))]
    [NotifyPropertyChangedFor(nameof(TimeText))]
    [NotifyPropertyChangedFor(nameof(IsAtLiveEdge))]
    private double positionSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DurationText))]
    [NotifyPropertyChangedFor(nameof(TimeText))]
    [NotifyPropertyChangedFor(nameof(CanSeek))]
    [NotifyPropertyChangedFor(nameof(SeekMaximumSeconds))]
    private double durationSeconds;

    /// <summary>How far a network source has fetched ahead; 0 for one that reads on demand.</summary>
    [ObservableProperty]
    private double bufferedSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseIconKey))]
    private bool isPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaybackBusy))]
    private bool isBuffering;

    [ObservableProperty]
    private string? errorMessage;

    /// <summary>
    /// What this player plays at: the application's own volume, or the volume a browser session's
    /// page set, which applies until the session ends or the volume is set in the application.
    /// </summary>
    public double Volume
    {
        get => browserPageVolume is { } page ? (page.Muted ? 0d : page.Level) : playbackController.Volume;
        set
        {
            if (browserPageVolume is null)
            {
                playbackController.SetVolume(value);
                return;
            }

            // A control that writes back the volume it shows changes nothing.
            if (Math.Abs(Volume - value) < 0.0001d)
                return;
            browserPageVolume = null;
            playbackController.SetVolume(value);
            ApplyVolumeToPlayer();
        }
    }

    [ObservableProperty]
    private double speed = 1.0;

    /// <summary>Whether the picture is running fast because a finger is being held on it.</summary>
    [ObservableProperty]
    private bool isSpeedBoosted;

    /// <summary>Whether reaching the end of a video opens the next entry of the list by itself.</summary>
    [ObservableProperty]
    private bool isAutoPlayNextEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreDeckControlsVisible))]
    private bool areControlsVisible = true;

    /// <summary>
    /// Whether the picture is showing in the sheet's small corner card rather than filling the
    /// shell. Everything drawn over the picture is unreadable at that size, so the deck and the
    /// panels step aside and the card's own overlay takes their place.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreDeckControlsVisible))]
    [NotifyPropertyChangedFor(nameof(IsStatisticsPanelVisible))]
    private bool isMinimized;

    [ObservableProperty]
    private bool isPlaylistOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatisticsPanelVisible))]
#if DEBUG
    private bool areStatisticsVisible = true;
#else
    private bool areStatisticsVisible;
#endif

    /// <summary>Whether the list of keyboard shortcuts is covering the picture.</summary>
    [ObservableProperty]
    private bool areShortcutsVisible;

    /// <summary>Formatted pipeline and decoder diagnostics, refreshed only while they are on show.</summary>
    [ObservableProperty]
    private string statisticsText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaylistAvailable))]
    private IReadOnlyList<VideoListItemViewModel> playlist = [];

    [ObservableProperty]
    private bool isExtendedRangeOutput;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Stretch))]
    private StretchOption selectedStretchOption = null!;

    [ObservableProperty]
    private VideoScalingQuality scalingQuality;

    [ObservableProperty]
    private VideoScalingQuality downscalingQuality;

    [ObservableProperty]
    private VideoDebandingQuality debandingQuality;

    [ObservableProperty]
    private bool preferHardwareProcessing;

    [ObservableProperty]
    private bool enableHdrPassthrough;

    [ObservableProperty]
    private int displayPanelBitDepth;

    /// <summary>The active tone mapping options, or null for the built-in mapping.</summary>
    [ObservableProperty]
    private VideoSdrToneMappingOptions? toneMapping;

    public PhotoToneMappingViewModel ToneProfiles { get; }

    [ObservableProperty]
    private SpeedOption? selectedSpeedOption;

    /// <param name="setFullScreen">Asks the host window to enter or leave platform full screen.</param>
    /// <param name="setPreferredOrientation">
    /// Requests a screen orientation for the given picture aspect ratio; ignored on platforms that
    /// do not rotate (a value of 0 releases any earlier request).
    /// </param>
    /// <param name="setKeepScreenOn">
    /// Holds the display awake while the picture is running. Driven by playback rather than by the
    /// page being open, so a video left paused does not keep the screen lit.
    /// </param>
    /// <param name="playbackStates">Holds each video's resume point and track choices.</param>
    /// <param name="dialogService">Asks whether to resume; without one a video always starts over.</param>
    /// <param name="subtitleFiles">
    /// Browses subtitles where the media lives. Non-null only when that is a server, which is what
    /// puts the choice between this device and the server in front of the file picker.
    /// </param>
    /// <param name="minimize">Drops the sheet back to its corner card without ending playback.</param>
    /// <param name="close">Ends the video session and takes the sheet away altogether.</param>
    public VideoPlayerPageViewModel(
        IAppSettingsStore settingsStore,
        PlaybackController playbackController,
        IVideoPlaybackStateStore playbackStates,
        IDialogService? dialogService,
        ISubtitleFileBrowser? subtitleFiles,
        IClientMediaResolver mediaResolver,
        Action<bool> setFullScreen,
        Action<double> setPreferredOrientation,
        Action<bool> setKeepScreenOn,
        Action? minimize,
        Action close,
        bool persistSubtitleImports = true)
    {
        this.settingsStore = settingsStore;
        this.playbackController = playbackController;
        this.playbackStates = playbackStates;
        this.dialogService = dialogService;
        this.mediaResolver = mediaResolver;
        this.setFullScreen = setFullScreen;
        this.setPreferredOrientation = setPreferredOrientation;
        this.setKeepScreenOn = setKeepScreenOn;
        CanMinimize = minimize is not null;
        TitleKey = nameof(Strings.Resources.Nav_VideoPlayer);

        scalingQuality = settingsStore.PreferredVideoScaling;
        downscalingQuality = settingsStore.PreferredVideoDownscaling;
        debandingQuality = settingsStore.VideoDebanding;
        preferHardwareProcessing = settingsStore.PreferHardwareVideoProcessing;
        enableHdrPassthrough = settingsStore.EnableHdrPassthrough;
        VideoSurfaceTransfers.Bt709Preference = settingsStore.VideoBt709Interpretation;
        displayPanelBitDepth = settingsStore.DisplayPanelBitDepth;
        ToneProfiles = new PhotoToneMappingViewModel(settingsStore, forVideo: true);
        toneMapping = ToneProfiles.Options;
        ToneProfiles.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(PhotoToneMappingViewModel.Options))
                ToneMapping = ToneProfiles.Options;
        };
        isAutoPlayNextEnabled = settingsStore.AutoPlayNextVideo;
        Player = new MediaPlayer(playerOptions = new MediaPlayerOptions
        {
            SourceProviderFactory = MediaSourceProviders.Create,
            OpenFile = MediaSourceProviders.OpenFile,
            VideoDecoderOptionsProvider = () => VideoDecoderOptions.Default with
            {
                EnableHardwareDecoding = settingsStore.EnableHardwareDecoding,
                HardwareDeviceType = string.IsNullOrWhiteSpace(settingsStore.PreferredHardwareDecoder)
                    ? null : settingsStore.PreferredHardwareDecoder,
                HardwareSettings = HardwareDecoderProfiles.Compose(settingsStore),
            },
            VideoBufferDurationProvider = () => settingsStore.VideoBufferDuration,
            AudioSampleRateProvider = () => !settingsStore.AlwaysResample ? 0
                : settingsStore.PreferredSampleRate > 0 ? settingsStore.PreferredSampleRate
                : AudioOutputDeviceFactory.SystemSampleRateProvider.GetSystemSampleRate(),
            DefaultTrackNameProvider = () => Strings.Resources.VideoPlayer_TrackDefault,
        }) { Volume = (float)Volume };
        systemMedia = new VideoSystemMediaControls(
            TogglePlayback,
            StepPlaylist,
            position => Seek(SeekMinimumSeconds + position.TotalSeconds),
            () => MediaTitle,
            () => IsPlaying,
            () => TimeSpan.FromSeconds(Math.Max(0, PositionSeconds - SeekMinimumSeconds)),
            () => TimeSpan.FromSeconds(Math.Max(0, SeekMaximumSeconds - SeekMinimumSeconds)));
        externalTracks = new VideoExternalTrackLoader(Player, subtitleFiles, persistSubtitleImports, RefreshTracks);
        SubtitleBrowser = new VideoSubtitleBrowserViewModel(
            externalTracks,
            () => currentVideo,
            () => IsPlaylistOpen = false,
            track => SelectedSubtitleTrack = track,
            message => ErrorMessage = message);
        playbackController.PropertyChanged += OnPlaybackControllerPropertyChanged;
        Player.StateChanged += OnStateChanged;
        Player.StallChanged += OnStallChanged;
        Player.ErrorOccurred += OnErrorOccurred;
        Player.EndReached += OnEndReached;
        Player.AudioTracksChanged += OnAudioTracksChanged;
        Player.AudioTrackChanged += OnAudioTrackChanged;
        Player.VideoRenditionsChanged += OnVideoRenditionsChanged;
        Player.VideoRenditionChanged += OnVideoRenditionChanged;
        Player.SubtitleTracksChanged += OnSubtitleTracksChanged;
        Player.SubtitleTrackChanged += OnSubtitleTrackChanged;
        Player.ChaptersChanged += OnChaptersChanged;
        Player.VolumeChanged += OnPlayerVolumeChanged;

        PlayPauseCommand = new RelayCommand(TogglePlayback);
        StopCommand = new RelayCommand(Stop);
        SkipBackCommand = new RelayCommand(() => SeekRelative(-10));
        SkipForwardCommand = new RelayCommand(() => SeekRelative(10));
        PreviousChapterCommand = new RelayCommand(() => StepChapter(-1), () => Chapters.Count > 1);
        NextChapterCommand = new RelayCommand(() => StepChapter(1), () => Chapters.Count > 1);
        PreviousVideoCommand = new RelayCommand(() => StepPlaylist(-1));
        NextVideoCommand = new RelayCommand(() => StepPlaylist(1));
        GoLiveCommand = new AsyncRelayCommand(GoLiveAsync);
        ToggleFullScreenCommand = new RelayCommand(() => IsFullScreen = !IsFullScreen);
        TogglePictureInPictureCommand = new RelayCommand(
            () => IsPictureInPicture = !IsPictureInPicture,
            () => CanUsePictureInPicture);
        ToggleSubtitlesCommand = new RelayCommand(ToggleSubtitles);
        CycleSubtitleTrackCommand = new RelayCommand(CycleSubtitleTrack, () => SubtitleTracks.Count > 0);
        CancelSubtitleLoadCommand = new RelayCommand(CancelSubtitleLoad);
        SkipSubtitleWaitCommand = new RelayCommand(() => subtitleWait?.TrySetResult(true));
        CycleAudioTrackCommand = new RelayCommand(CycleAudioTrack, () => AudioTracks.Count > 1);
        ToggleMuteCommand = new RelayCommand(ToggleMute);
        GoToLocationCommand = new RelayCommand(() => GoToLocation?.Invoke(new(currentSourceId, currentVideo!)),
            () => CanGoToLocation);
        OpenContainingFolderCommand = new RelayCommand(() => OpenContainingFolder?.Invoke(new(currentSourceId, currentVideo!)),
            () => CanOpenContainingFolder);
        AddToPlaylistCommand = new RelayCommand(() => AddToPlaylist?.Invoke(new(currentSourceId, currentVideo!)),
            () => CanAddToPlaylist);
        PropertiesCommand = new RelayCommand(() => ShowProperties?.Invoke(new(currentSourceId, currentVideo!)),
            () => CanShowProperties);
        TogglePlaylistCommand = new RelayCommand(() =>
        {
            SubtitleBrowser.IsSubtitleBrowserOpen = false;
            IsPlaylistOpen = !IsPlaylistOpen;
        });
        ToggleShortcutsCommand = new RelayCommand(() => AreShortcutsVisible = !AreShortcutsVisible);
        PlayVideoCommand = new RelayCommand<VideoListItemViewModel>(entry =>
        {
            if (entry is not null)
            {
                _ = OpenAsync(
                    entry.Item,
                    Playlist.Select(sibling => sibling.Item).ToList(),
                    resume: false,
                    persistPlaybackState: persistPlaybackState);
            }
        });
        DismissErrorCommand = new RelayCommand(() => ErrorMessage = null);
        AddLocalSubtitleCommand = new AsyncRelayCommand(AddLocalSubtitleAsync);
        MinimizeCommand = new RelayCommand(() =>
        {
            IsFullScreen = false;
            minimize?.Invoke();
        }, () => CanMinimize);
        CloseCommand = new RelayCommand(() =>
        {
            IsFullScreen = false;
            close();
        });

        StretchOptions =
        [
            new(Stretch.Uniform, nameof(Strings.Resources.VideoPlayer_StretchFit)),
            new(Stretch.UniformToFill, nameof(Strings.Resources.VideoPlayer_StretchFill)),
        ];
        selectedStretchOption = StretchOptions[0];

        SpeedOptions = [new(0.5), new(0.75), new(1.0), new(1.25), new(1.5), new(2.0)];
        selectedSpeedOption = SpeedOptions.First(option => Math.Abs(option.Value - Speed) < 0.01);

        SubtitleStyle = new VideoSubtitleStyleViewModel(settingsStore, SaveSubtitleBrightnessPreference);

        ShaderPackages = new VideoShaderPackageMenuViewModel(
            PlatformServices.VideoShaderPackages,
            () => currentVideo,
            SaveShaderPackagePreference);

        Transcode = new VideoTranscodeMenuViewModel(OnTranscodeOverrideApplied);
        settingsStore.RemoteTranscodeSettingsChanged += OnTranscodeChanged;

        // The window can also be closed from its own frame, which the page has to hear about.
        if (PlatformServices.PictureInPicture is { } pictureInPicture)
        {
            pictureInPicture.ActiveChanged += OnPictureInPictureHostChanged;
        }
    }

    public IReadOnlyList<StretchOption> StretchOptions { get; }

    /// <summary>How the picture fills the page; chosen for this page and never saved.</summary>
    public Stretch Stretch => SelectedStretchOption?.Mode ?? Stretch.Uniform;

    public IReadOnlyList<SpeedOption> SpeedOptions { get; }

    /// <summary>The font and brightness the picture's subtitles are drawn with.</summary>
    public VideoSubtitleStyleViewModel SubtitleStyle { get; }

    /// <summary>The re-encoding menu, offered for media whose source re-encodes.</summary>
    public VideoTranscodeMenuViewModel Transcode { get; }

    /// <summary>The custom scaling filter the picture is drawn with.</summary>
    public VideoShaderPackageMenuViewModel ShaderPackages { get; }

    /// <summary>Whether the subtitle on screen has no authored styles, so its font is the player's.</summary>
    public bool CanSetSubtitleFont => SelectedSubtitleTrack?.IsPlainText == true;

    /// <summary>The engine the view's <c>VideoView</c> renders.</summary>
    public MediaPlayer Player { get; }

    public IRelayCommand PlayPauseCommand { get; }

    public IRelayCommand StopCommand { get; }

    public IRelayCommand SkipBackCommand { get; }

    public IRelayCommand SkipForwardCommand { get; }

    public IRelayCommand PreviousChapterCommand { get; }

    public IRelayCommand NextChapterCommand { get; }

    /// <summary>Opens the entry before this one in the page's own video list.</summary>
    public IRelayCommand PreviousVideoCommand { get; }

    public IRelayCommand NextVideoCommand { get; }

    public IAsyncRelayCommand GoLiveCommand { get; }

    public IRelayCommand ToggleFullScreenCommand { get; }

    /// <summary>Detaches the picture into the host's own window, or brings it back.</summary>
    public IRelayCommand TogglePictureInPictureCommand { get; }

    public IRelayCommand ToggleSubtitlesCommand { get; }

    /// <summary>Steps to the next subtitle track, counting "off" as one of them.</summary>
    public IRelayCommand CycleSubtitleTrackCommand { get; }

    /// <summary>Stops reading the selected subtitle and goes back to the one shown before.</summary>
    public IRelayCommand CancelSubtitleLoadCommand { get; }

    /// <summary>Starts playback without waiting for the subtitle, which goes on loading behind it.</summary>
    public IRelayCommand SkipSubtitleWaitCommand { get; }

    public IRelayCommand CycleAudioTrackCommand { get; }

    public IRelayCommand ToggleMuteCommand { get; }

    public Action<SourcedVideo>? GoToLocation { get; init; }

    public Action<SourcedVideo>? OpenContainingFolder { get; init; }

    public Action<SourcedVideo>? AddToPlaylist { get; init; }

    public Action<SourcedVideo>? ShowProperties { get; init; }

    public IRelayCommand GoToLocationCommand { get; }

    public IRelayCommand OpenContainingFolderCommand { get; }

    public IRelayCommand AddToPlaylistCommand { get; }

    public IRelayCommand PropertiesCommand { get; }

    public bool CanGoToLocation => currentVideo is not null && GoToLocation is not null;

    public bool CanOpenContainingFolder => currentVideo is not null && OpenContainingFolder is not null &&
        currentSourceId.IsLocal && PlatformServices.SupportsLocalFileAccess &&
        mediaResolver.GetCapabilities(currentSourceId).SupportsFileReveal;

    public bool CanAddToPlaylist => currentVideo is not null && AddToPlaylist is not null;

    public bool CanShowProperties => currentVideo is not null && ShowProperties is not null;

    public bool HasLocationActions => CanGoToLocation || CanOpenContainingFolder;

    public bool HasFileActions => CanAddToPlaylist || CanShowProperties;

    private void RefreshFileActions()
    {
        OnPropertyChanged(nameof(CanGoToLocation));
        OnPropertyChanged(nameof(CanOpenContainingFolder));
        OnPropertyChanged(nameof(CanAddToPlaylist));
        OnPropertyChanged(nameof(CanShowProperties));
        OnPropertyChanged(nameof(HasLocationActions));
        OnPropertyChanged(nameof(HasFileActions));
        GoToLocationCommand.NotifyCanExecuteChanged();
        OpenContainingFolderCommand.NotifyCanExecuteChanged();
        AddToPlaylistCommand.NotifyCanExecuteChanged();
        PropertiesCommand.NotifyCanExecuteChanged();
    }

    public IRelayCommand TogglePlaylistCommand { get; }

    /// <summary>Whether the frame on screen can be saved as an image file on this platform.</summary>
    public bool CanSaveScreenshot => PlatformServices.VideoScreenshotEncoder is not null;

    public string ScreenshotShortcutText => OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? "\u2318 + S" : "Ctrl + S";

    public IRelayCommand ToggleShortcutsCommand { get; }

    public IRelayCommand<VideoListItemViewModel> PlayVideoCommand { get; }

    public IRelayCommand DismissErrorCommand { get; }

    /// <summary>Picks a subtitle file off this device and shows it.</summary>
    public IAsyncRelayCommand AddLocalSubtitleCommand { get; }

    /// <summary>The server's subtitle browser, drawn over the picture while it is open.</summary>
    public VideoSubtitleBrowserViewModel SubtitleBrowser { get; }

    /// <summary>Whether the media lives on a server, which is the only place there is to browse.</summary>
    public bool CanBrowseServerSubtitles => externalTracks.SubtitleFiles is not null;

    public bool CanMinimize { get; }

    /// <summary>Drops the sheet to its corner card; the deck's own "down" arrow.</summary>
    public IRelayCommand MinimizeCommand { get; }

    /// <summary>Ends playback and takes the sheet away; the deck's own close button.</summary>
    public IRelayCommand CloseCommand { get; }

    public bool CanSeek => IsLiveStream
        ? CanSeekBackWithinLiveWindow && Player.CanSeek && SeekMaximumSeconds > SeekMinimumSeconds
        : DurationSeconds > 0;

    public double SeekMinimumSeconds => IsLiveStream ? LiveWindowStartSeconds : 0;

    public double SeekMaximumSeconds => IsLiveStream ? LiveWindowEndSeconds : DurationSeconds;

    public bool IsAtLiveEdge => IsLiveStream &&
        PositionSeconds >= LiveWindowEndSeconds - Math.Max(1, LiveTargetDurationSeconds * 1.5);

    /// <summary>Whether the deck and the title bar are drawn over the picture.</summary>
    public bool AreDeckControlsVisible => AreControlsVisible && !IsMinimized;

    /// <summary>Diagnostics are unreadable on the corner card, so they wait for the full picture.</summary>
    public bool IsStatisticsPanelVisible => AreStatisticsVisible && !IsMinimized;

    public bool IsPlaylistAvailable => Playlist.Count > 1 && !IsLiveStream;

    public bool IsMuted => Volume <= 0.0001d;

    public bool IsPlaybackBusy => IsBuffering || IsStreamLoading || IsWaitingForSubtitles;

    public string PlayPauseIconKey => IsPlaying ? "IconPause" : "IconPlay";

    public string VolumeIconKey => IsMuted ? "IconVolumeMute" : "IconVolumeHigh";

    public string PositionText => Format(TimeSpan.FromSeconds(PositionSeconds));

    public string DurationText => Format(TimeSpan.FromSeconds(DurationSeconds));

    /// <summary>Elapsed and total time as one label, so the deck holds a single fixed-width field.</summary>
    public string TimeText => IsLiveStream
        ? IsAtLiveEdge
            ? string.Empty
            : $"-{Format(TimeSpan.FromSeconds(Math.Max(0, LiveWindowEndSeconds - PositionSeconds)))}"
        : $"{PositionText} / {DurationText}";

    /// <summary>Opens a video together with the list it was picked from.</summary>
    public async Task OpenAsync(
        SourcedVideo sourcedVideo,
        IReadOnlyList<SourcedVideo> siblings,
        bool resume,
        bool persistPlaybackState = true)
    {
        stoppedByUser = false;
        ReleaseBrowserSession();
        // A video still waiting for its subtitles gives way instead of holding this one back.
        subtitleWait?.TrySetResult(false);
        await openSync.WaitAsync().ConfigureAwait(true);
        try
        {
            await OpenCoreAsync(sourcedVideo, siblings, resume, persistPlaybackState).ConfigureAwait(true);
        }
        finally
        {
            openSync.Release();
        }
    }

    /// <summary>Replaces the list around the open video without reopening or interrupting it.</summary>
    public void ReplaceSiblings(IReadOnlyList<SourcedVideo> siblings)
    {
        if (currentVideo is null || NavigationParameter is not VideoPlaybackRequest request)
        {
            return;
        }

        Playlist = BuildPlaylist(siblings, currentVideo);
        NavigationParameter = request with { Siblings = siblings };
    }

    private List<VideoListItemViewModel> BuildPlaylist(IReadOnlyList<SourcedVideo> siblings, DbVideoFile current) =>
        siblings
            .Select(item => new VideoListItemViewModel(
                item,
                PlayVideoCommand,
                item.SourceId == currentSourceId && string.Equals(item.Value.Path, current.Path, StringComparison.Ordinal)))
            .ToList();

    private async Task OpenCoreAsync(
        SourcedVideo sourcedVideo,
        IReadOnlyList<SourcedVideo> siblings,
        bool resume,
        bool persistPlaybackState)
    {
        // The page is reused when another entry of its list is picked, so the video being replaced
        // gets its resume point written before currentVideo moves on.
        SavePlaybackPosition();
        this.persistPlaybackState = persistPlaybackState;
        DetachStreamProvider();
        currentStreamUri = null;
        ResetStreamingTimeline();

        ErrorMessage = null;
        ScalingQuality = settingsStore.PreferredVideoScaling;
        DownscalingQuality = settingsStore.PreferredVideoDownscaling;
        DebandingQuality = settingsStore.VideoDebanding;
        PreferHardwareProcessing = settingsStore.PreferHardwareVideoProcessing;
        EnableHdrPassthrough = settingsStore.EnableHdrPassthrough;
        DisplayPanelBitDepth = settingsStore.DisplayPanelBitDepth;
        ToneProfiles.Reload(settingsStore.ToneMapping);
        var video = sourcedVideo.Value;
        currentVideo = video;
        currentSourceId = sourcedVideo.SourceId;
        RefreshFileActions();
        var media = new MediaReference(currentSourceId, video.Path);
        var saved = persistPlaybackState ? playbackStates.Get(media) : null;
        SubtitleStyle.ApplySubtitleBrightness(saved);
        ShaderPackages.ApplyShaderPackageOverride(video, saved?.ShaderPackageOverride);
        externalTracks.ClearSubtitleSourceKinds();
        DropSubtitleLoad();
        SubtitleBrowser.IsSubtitleBrowserOpen = false;
        Transcode.ResetTranscodeMenu(saved?.TranscodeOverride);
        MediaTitle = video.DisplayName ?? string.Empty;
        Playlist = BuildPlaylist(siblings, video);
        NavigationParameter = new VideoPlaybackRequest(sourcedVideo, siblings);

        try
        {
            await playbackController.MusicOutputReleased.ConfigureAwait(true);
            if (disposed)
                return;
            var platform = await mediaResolver.ResolvePlatformAsync(media).ConfigureAwait(true);
            externalTracks.SubtitleFiles = mediaResolver.ResolveSubtitleBrowser(currentSourceId);
            Transcode.IsTranscodeOffered = platform is IMediaSourceProviderFactory { SupportsTranscoding: true };
            OnPropertyChanged(nameof(CanBrowseServerSubtitles));
            await Player
                .OpenAsync(MediaSourceProviders.CreateDecodeSession(playerOptions, media, mediaResolver, video.MediaKind, video.DiscTitle,
                    new RemoteTranscodeIntent(settingsStore.RemoteTranscodeSettings, Transcode.TranscodeOverride)))
                .ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = AppErrorReporter.LogAndGetMessage(
                "Video.Playback",
                $"Could not open video {video.Path}.",
                exception);
            return;
        }

        await externalTracks.AttachSidecarsAsync(video).ConfigureAwait(true);

        DurationSeconds = Player.Duration.TotalSeconds;
        Player.Volume = (float)Volume;
        Player.Speed = Speed;
        RefreshTracks();
        RefreshVideoRenditions();
        UpdatePictureAspectRatio();
        UpdatePreferredOrientation();

        // The picture this page offers has the shape of whichever video is open.
        OfferPictureInPicture();

        await externalTracks.RestoreSubtitlesAsync(new MediaReference(currentSourceId, video.Path), saved)
            .ConfigureAwait(true);
        if (disposed || !ReferenceEquals(currentVideo, video))
        {
            return;
        }

        ApplySavedTracks(saved);
        ApplyDefaultSubtitle(saved);
        if (!await WaitForSubtitlesAsync().ConfigureAwait(true) || disposed || !ReferenceEquals(currentVideo, video))
        {
            return;
        }

        var resumeTo = resume && VideoPlaybackProgressPolicy.ShouldOfferResume(saved, DurationSeconds)
            ? saved!.PositionSeconds
            : 0;

        // Play first, then seek: a seek that overlaps the move to Playing captures the state it
        // finds, so the other order can leave the engine parked at the resume point.
        if (PlatformServices.CanStartPlayback?.Invoke() ?? true)
        {
            Player.Play();
        }

        if (resumeTo > 0)
        {
            Seek(resumeTo);
        }
    }

    /// <summary>
    /// Writes the display progress of the video on screen. Completing a video stores its full
    /// duration so the library can show it as watched; resume prompting filters that state out.
    /// </summary>
    private void SavePlaybackPosition(bool reachedEnd = false)
    {
        if (!persistPlaybackState || currentVideo is null)
        {
            return;
        }

        var position = Player.Position.TotalSeconds;
        var duration = Player.Duration.TotalSeconds;
        if (!double.IsFinite(duration) || duration <= 0)
        {
            duration = currentVideo.Duration.TotalSeconds;
        }

        var media = new MediaReference(currentSourceId, currentVideo.Path);
        var state = playbackStates.Get(media) ?? new VideoPlaybackState();
        VideoPlaybackProgressPolicy.Record(
            state,
            position,
            duration,
            reachedEnd || Player.State == PlaybackState.EndOfStream);
        WriteSubtitleBrightness(state);
        playbackStates.Save(media, state);
    }

    private void SaveShaderPackagePreference()
    {
        if (!persistPlaybackState || currentVideo is null)
            return;

        var media = new MediaReference(currentSourceId, currentVideo.Path);
        VideoPlaybackState state = playbackStates.Get(media) ?? new VideoPlaybackState();
        state.ShaderPackageOverride = ShaderPackages.ShaderPackageOverride;
        WriteSubtitleBrightness(state);
        playbackStates.Save(media, state);
    }

    private void SaveSubtitleBrightnessPreference()
    {
        if (!persistPlaybackState || currentVideo is null)
            return;

        var media = new MediaReference(currentSourceId, currentVideo.Path);
        VideoPlaybackState state = playbackStates.Get(media) ?? new VideoPlaybackState();
        WriteSubtitleBrightness(state);
        playbackStates.Save(media, state);
    }

    private void WriteSubtitleBrightness(VideoPlaybackState state)
    {
        state.SubtitleBrightnessMode = SubtitleStyle.SubtitleBrightnessMode;
    }

    public override void OnLocalizedTextChanged()
    {
        base.OnLocalizedTextChanged();
        ShaderPackages.RebuildShaderPackageOptions(currentVideo, ShaderPackages.ShaderPackageOverride);
        if (IsStreamLoading && currentStreamProvider is { } provider)
            UpdateStreamingLoadStage(provider.LoadStage);
        OnPropertyChanged(nameof(TimeText));
    }

    /// <summary>
    /// Picks a subtitle file off this device and attaches it to the current session.
    /// </summary>
    private async Task AddLocalSubtitleAsync()
    {
        if (dialogService is null || currentVideo is not { } video)
        {
            return;
        }

        try
        {
            if (await dialogService.PickSubtitleFileAsync().ConfigureAwait(true) is not { } picked)
            {
                return;
            }

            if (!ReferenceEquals(currentVideo, video))
            {
                return;
            }

            SelectedSubtitleTrack = await externalTracks.AttachPickedSubtitleAsync(
                new MediaReference(currentSourceId, video.Path),
                picked).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = AppErrorReporter.LogAndGetMessage(
                "Video.Subtitles",
                "Could not add subtitles from this device.",
                exception);
        }
    }

    /// <summary>Polled by the view's UI timer; keeps the transport in step with the engine.</summary>
    public void Tick(bool isScrubbing)
    {
        if (disposed)
        {
            return;
        }

        if (!isScrubbing)
        {
            PositionSeconds = Player.Position.TotalSeconds;
        }

        // The engine is the authority on whether it is running: a state change that raced the open
        // (the resume seek against the first Play) would otherwise leave the button showing the
        // wrong glyph until it was pressed twice.
        UpdateIsPlaying(Player.State);

        if (Math.Abs(DurationSeconds - PlayerDurationSeconds) > 0.01)
        {
            DurationSeconds = PlayerDurationSeconds;
        }

        BufferedSeconds = Player.BufferedSeconds;

        var chapter = Player.CurrentChapter;
        if (!ReferenceEquals(chapter, SelectedChapter))
        {
            suppressTrackSync = true;
            try
            {
                SelectedChapter = chapter;
            }
            finally
            {
                suppressTrackSync = false;
            }
        }

        if (AreStatisticsVisible)
        {
            StatisticsText = (Player.GetStatistics() with { Duration = TimeSpan.FromSeconds(DurationSeconds) }).ToDisplayString();
        }
    }

    public void Seek(double seconds) =>
        Player.Seek(TimeSpan.FromSeconds(Math.Clamp(seconds, SeekMinimumSeconds, SeekMaximumSeconds)));

    /// <summary>Moves the given number of seconds along the video, without running off either end.</summary>
    public void SeekRelative(double seconds) =>
        Seek(Math.Clamp(Player.Position.TotalSeconds + seconds, SeekMinimumSeconds, SeekMaximumSeconds));

    /// <summary>Nudges the volume, and remembers where it was so the mute has somewhere to return to.</summary>
    public void AdjustVolume(double delta)
    {
        Volume = Math.Clamp(Volume + delta, 0d, 1d);
        if (!IsMuted)
        {
            volumeBeforeMute = Volume;
        }
    }

    /// <summary>Moves to the next entry of the picture size menu, wrapping at the end.</summary>
    public void CycleStretch() =>
        SelectedStretchOption = StretchOptions[(IndexOf(StretchOptions, SelectedStretchOption) + 1) % StretchOptions.Count];

    /// <summary>Steps the given number of places along the speed menu, stopping at either end.</summary>
    public void StepSpeed(int delta)
    {
        var index = SelectedSpeedOption is { } current ? IndexOf(SpeedOptions, current) : -1;
        if (index < 0)
        {
            index = SpeedOptions.Count / 2;
        }

        SelectedSpeedOption = SpeedOptions[Math.Clamp(index + delta, 0, SpeedOptions.Count - 1)];
    }

    /// <summary>
    /// Runs the picture fast while a finger rests on it, as a phone player does, and puts it back on
    /// the chosen rate when the finger lifts. The speed menu is left alone: this is not a choice.
    /// </summary>
    public void SetSpeedBoost(bool boosted)
    {
        if (IsSpeedBoosted == boosted)
        {
            return;
        }

        IsSpeedBoosted = boosted;
        Player.Speed = boosted ? Speed * HoldSpeedMultiplier : Speed;
    }

    /// <summary>
    /// Takes over the OS transport controls for as long as the page is on screen, so the lock
    /// screen, the notification and the media keys drive the video instead of the music queue that
    /// was stood down to make room for it.
    /// </summary>
    public void TakeSystemMediaControls(SystemMediaSession session)
    {
        ReleaseSystemMediaControls();
        systemMedia.Take(session);
        OfferPictureInPicture();
    }

    /// <summary>Gives the OS transport controls back to the music transport.</summary>
    public void ReleaseSystemMediaControls()
    {
        if (!systemMedia.Release())
        {
            return;
        }

        OfferPictureInPicture();
    }

    partial void OnMediaTitleChanged(string value) => systemMedia.PushMetadata();

    partial void OnIsPlayingChanged(bool value)
    {
        systemMedia.PushState();
        setKeepScreenOn(value);
        OfferPictureInPicture();
    }

    partial void OnPositionSecondsChanged(double value) => systemMedia.PushProgress();

    partial void OnDurationSecondsChanged(double value) => systemMedia.PushProgress();

    /// <summary>Keeps the terms applied in the menu with the video, then asks the server on them.</summary>
    private void OnTranscodeOverrideApplied(RemoteTranscodeOverride next)
    {
        if (persistPlaybackState && currentVideo is { } video)
        {
            var media = new MediaReference(currentSourceId, video.Path);
            var state = playbackStates.Get(media) ?? new VideoPlaybackState();
            state.TranscodeOverride = next.IsEmpty ? null : next;
            playbackStates.Save(media, state);
        }

        OnTranscodeChanged(this, EventArgs.Empty);
    }

    /// <remarks>
    /// A source that will not re-encode would be reopened on the terms it already has, so a change
    /// meant for another library leaves the video on screen alone.
    /// </remarks>
    private void OnTranscodeChanged(object? sender, EventArgs e)
    {
        if (Transcode.IsTranscodeOffered)
        {
            _ = RestartStreamAsync();
        }
    }

    /// <summary>
    /// Opens the video again so the server is asked on the new terms.
    /// </summary>
    /// <remarks>
    /// Nothing about a stream already in flight can be changed: what a track is was settled when the
    /// socket named it. Reopening costs the buffered picture and nothing else, because the position
    /// and the chosen tracks are restored behind it.
    /// </remarks>
    private async Task RestartStreamAsync()
    {
        await openSync.WaitAsync().ConfigureAwait(true);
        try
        {
            await RestartStreamCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            openSync.Release();
        }
    }

    private async Task RestartStreamCoreAsync()
    {
        if (disposed || currentVideo is not { } video)
        {
            return;
        }

        double position = Player.Position.TotalSeconds;
        bool wasPlaying = IsPlaying;
        DropSubtitleLoad();

        try
        {
            var media = new MediaReference(currentSourceId, video.Path);
            await mediaResolver.ResolvePlatformAsync(media).ConfigureAwait(true);
            await Player
                .OpenAsync(MediaSourceProviders.CreateDecodeSession(playerOptions, media, mediaResolver, video.MediaKind, video.DiscTitle,
                    new RemoteTranscodeIntent(settingsStore.RemoteTranscodeSettings, Transcode.TranscodeOverride)))
                .ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = AppErrorReporter.LogAndGetMessage(
                "Video.Playback",
                $"Could not restart video {video.Path}.",
                exception);
            return;
        }

        if (disposed || !ReferenceEquals(currentVideo, video))
        {
            return;
        }

        await externalTracks.AttachSidecarsAsync(video).ConfigureAwait(true);
        DurationSeconds = Player.Duration.TotalSeconds;
        Player.Volume = (float)Volume;
        Player.Speed = Speed;
        RefreshTracks();

        var saved = persistPlaybackState
            ? playbackStates.Get(new MediaReference(currentSourceId, video.Path))
            : null;
        externalTracks.ClearSubtitleSourceKinds();
        await externalTracks.RestoreSubtitlesAsync(new MediaReference(currentSourceId, video.Path), saved)
            .ConfigureAwait(true);
        if (disposed || !ReferenceEquals(currentVideo, video))
        {
            return;
        }

        ApplySavedTracks(saved);
        ApplyDefaultSubtitle(saved);

        if (position > 0)
        {
            Seek(position);
        }

        if (wasPlaying && await WaitForSubtitlesAsync().ConfigureAwait(true) && !disposed &&
            ReferenceEquals(currentVideo, video))
        {
            Player.Play();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        SavePlaybackPosition();
        ReleaseBrowserSession();
        DetachStreamProvider();
        disposed = true;
        ReleaseSystemMediaControls();
        setFullScreen(false);
        if (PlatformServices.PictureInPicture is { } pictureInPicture)
        {
            pictureInPicture.ActiveChanged -= OnPictureInPictureHostChanged;
            pictureInPicture.Offer(null);
            if (IsPictureInPicture)
            {
                pictureInPicture.Exit();
            }
        }

        setPreferredOrientation(0);
        setKeepScreenOn(false);
        playbackController.PropertyChanged -= OnPlaybackControllerPropertyChanged;
        settingsStore.RemoteTranscodeSettingsChanged -= OnTranscodeChanged;
        ShaderPackages.Dispose();
        Player.StateChanged -= OnStateChanged;
        Player.StallChanged -= OnStallChanged;
        Player.ErrorOccurred -= OnErrorOccurred;
        Player.EndReached -= OnEndReached;
        Player.AudioTracksChanged -= OnAudioTracksChanged;
        Player.AudioTrackChanged -= OnAudioTrackChanged;
        Player.VideoRenditionsChanged -= OnVideoRenditionsChanged;
        Player.VideoRenditionChanged -= OnVideoRenditionChanged;
        Player.SubtitleTracksChanged -= OnSubtitleTracksChanged;
        Player.SubtitleTrackChanged -= OnSubtitleTrackChanged;
        Player.ChaptersChanged -= OnChaptersChanged;
        Player.VolumeChanged -= OnPlayerVolumeChanged;
        Player.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Player.DisposeAsync().ConfigureAwait(true);
    }

    private void OnPlaybackControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaybackController.Volume))
        {
            // The application's own volume changed, so it replaces what a page set.
            browserPageVolume = null;
            ApplyVolumeToPlayer();
        }
    }

    private void OnPlayerVolumeChanged(object? sender, float level) => Post(() =>
    {
        // A volume set outside the application (e.g. the system mixer) counts as one set here.
        adoptingPlayerVolume = true;
        try
        {
            Volume = level;
        }
        finally
        {
            adoptingPlayerVolume = false;
        }
    });

    private void ApplyVolumeToPlayer()
    {
        if (!adoptingPlayerVolume)
        {
            Player.Volume = (float)Volume;
        }

        OnPropertyChanged(nameof(Volume));
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(VolumeIconKey));
        ReportBrowserState();
    }

    partial void OnSpeedChanged(double value) =>
        Player.Speed = IsSpeedBoosted ? value * HoldSpeedMultiplier : value;

    partial void OnSelectedSpeedOptionChanged(SpeedOption? value) => Speed = value?.Value ?? 1.0;

    // The corner card has no room for anything but the picture, and the panels would come back with
    // the full view still covering it.
    partial void OnIsMinimizedChanged(bool value)
    {
        if (value)
        {
            IsPlaylistOpen = false;
            SubtitleBrowser.IsSubtitleBrowserOpen = false;
            AreShortcutsVisible = false;
            IsFullScreen = false;
        }
        else
        {
            // The deck was last left hidden by the idle timer; a card just maximized has to come
            // back with its controls up.
            AreControlsVisible = true;
        }
    }

    partial void OnIsAutoPlayNextEnabledChanged(bool value) => settingsStore.AutoPlayNextVideo = value;

    private void Stop()
    {
        EndBrowserSession(BrowserSessionEndReason.Stopped);
        Player.Stop();
        stoppedByUser = true;
        IsPlaying = false;
        PositionSeconds = 0;
    }

    /// <summary>Stopping closes the video, so playing a stopped library video opens it again from the start.</summary>
    private void TogglePlayback()
    {
        if (stoppedByUser && Player.State == PlaybackState.Stopped && NavigationParameter is VideoPlaybackRequest request)
        {
            _ = OpenAsync(request.Video, request.Siblings, resume: false, persistPlaybackState);
            return;
        }

        Player.TogglePause();
    }

    private void ToggleMute()
    {
        // Over a page's volume, the application's own volume takes over: unmuting returns to it, and
        // muting mutes it.
        if (browserPageVolume is not null)
        {
            bool wasMuted = IsMuted;
            double own = playbackController.Volume;
            browserPageVolume = null;
            if (wasMuted)
            {
                Volume = own > 0.0001d ? own : volumeBeforeMute <= 0.0001d ? 0.8d : volumeBeforeMute;
            }
            else
            {
                if (own > 0.0001d)
                    volumeBeforeMute = own;
                Volume = 0d;
            }

            ApplyVolumeToPlayer();
            return;
        }

        if (IsMuted)
        {
            Volume = volumeBeforeMute <= 0.0001d ? 0.8d : volumeBeforeMute;
            return;
        }

        volumeBeforeMute = Volume;
        Volume = 0d;
    }

    private static int IndexOf<T>(IReadOnlyList<T> items, T value)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], value))
            {
                return i;
            }
        }

        return -1;
    }

    private void OnStateChanged(object? sender, PlaybackState state) => Post(() =>
    {
        UpdateIsPlaying(state);
        OnBrowserPlayerStateChanged(state);
    });

    /// <summary>
    /// Maps an engine state onto the transport button. Opening and seeking say nothing about what
    /// the user asked for, so the button is left as it was rather than flickering through them.
    /// </summary>
    private void UpdateIsPlaying(PlaybackState state)
    {
        if (state is PlaybackState.Opening or PlaybackState.Seeking)
        {
            return;
        }

        IsPlaying = state is PlaybackState.Playing or PlaybackState.Buffering;
    }

    private void OnStallChanged(object? sender, PlaybackStallReason reason) => Post(() =>
    {
        IsBuffering = reason != PlaybackStallReason.None;
        ReportBrowserState();
    });

    private void OnErrorOccurred(object? sender, string message)
    {
        if (Volatile.Read(ref streamOpenInProgress) == 0)
            Post(() => ErrorMessage = message);
    }

    private void OnEndReached(object? sender, EventArgs e) => Post(() =>
    {
        if (IsLiveStream && currentStreamUri is { } streamUri)
        {
            string protocol = streamUri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)
                ? "DASH"
                : "HLS";
            AppLog.Error(
                "Video.Playback",
                $"Live {protocol} stream ended unexpectedly: {streamUri.AbsoluteUri}.");
            IsBuffering = false;
            ErrorMessage = string.Format(
                CultureInfo.CurrentCulture,
                Strings.Resources.VideoPlayer_LiveStreamEndedFormat,
                protocol);
            return;
        }

        OnBrowserEndReached();
        SavePlaybackPosition(reachedEnd: true);
        PlayNextInList();
    });

    private void PlayNextInList()
    {
        IsPlaying = false;
        if (!IsAutoPlayNextEnabled)
        {
            return;
        }

        StepPlaylist(1);
    }

    /// <summary>Moves through the video list or restarts the current video when stepping back.</summary>
    private void StepPlaylist(int delta)
    {
        if (currentVideo is null)
        {
            return;
        }

        if (delta < 0 && CanSeek && Player.Position.TotalSeconds - SeekMinimumSeconds >= 3)
        {
            Seek(SeekMinimumSeconds);
            return;
        }

        var index = -1;
        for (var i = 0; i < Playlist.Count; i++)
        {
            if (Playlist[i].IsCurrent)
            {
                index = i;
                break;
            }
        }

        var next = index + delta;
        if (index >= 0 && next >= 0 && next < Playlist.Count)
        {
            PlayVideoCommand.Execute(Playlist[next]);
        }
    }

    // Player events queued before Dispose land afterwards and must not act on a closed page.
    private void Post(Action action) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (!disposed)
        {
            action();
        }
    });

    private static string Format(TimeSpan value) => value.TotalHours >= 1
        ? value.ToString(@"h\:mm\:ss")
        : value.ToString(@"m\:ss");
}

using LightMediaRenderer.Avalonia.Controls;
using LightMediaRenderer.Avalonia.Audio;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightStudio.LightPlayer.Controls;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.Services.Playback;
using LightStudio.LightPlayer.ViewModels.Pages;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.IO;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels;

/// <summary>
/// Root view model for the application shell. Owns navigation, the
/// playback bar, the now-playing queue, the more-menu commands, and library refresh status.
/// </summary>
public partial class ShellViewModel : ViewModelBase, IShellOverlayHost
{
    private readonly IReadOnlyDictionary<AppRouteId, AppRoute> routesById;
    private readonly IShellStateStore stateStore;
    private readonly IAppSettingsStore appSettingsStore;
    private readonly IThemeService themeService;
    private readonly ILibraryQueryService libraryQueryService;
    private readonly IVideoLibraryQueryService? videoLibraryQueryService;
    private readonly IUnifiedLibraryQueryService unifiedLibraryQueryService;
    private readonly IUnifiedVideoLibraryQueryService unifiedVideoLibraryQueryService;
    private readonly IClientMediaResolver mediaResolver;
    private readonly ILibrarySourceRegistry sourceRegistry;
    private readonly RecentSearchList recentSearches;
    private readonly ISubtitleFileBrowser? subtitleFileBrowser;
    private readonly VideoPreviewService? videoPreviewService;
    private readonly PhotoFolderService photoFolderService = new();
    private readonly PlaybackController playbackController;
    private readonly ISystemSampleRateProvider systemSampleRateProvider;
    private readonly IAudioOutputSettings audioOutputSettings;
    private readonly IPlaybackHistoryService? playbackHistoryService;
    private readonly IPlaylistService? playlistService;
    private readonly IPlaylistService? videoPlaylistService;
    private readonly IPlaylistDialogService? playlistDialogService;
    private readonly IDialogService? dialogService;
    private readonly ILyricSourceService lyricSourceService;
    private readonly ILyricsService lyricsService;
    private readonly IFileRevealService fileRevealService;

    private readonly MusicLibraryActions musicActions;
    private readonly ExternalFileOpener fileOpener;
    private readonly AlbumArtService albumArtService;
    private readonly IVideoPlaybackStateStore videoPlaybackStates;
    private readonly IVideoHistoryStore videoHistory;

    private readonly UpdateStatusViewModel updateStatus;
    private readonly WarningBannerViewModel warnings = new();
    private readonly LibraryScanStatusViewModel libraryStatus;
    private EventHandler? remoteServerStateChanged;

    public PageAddressBarService AddressBar { get; } = new();

    public bool IsScanActive => libraryStatus.IsScanActive;

    public string ScanStatusText => libraryStatus.ScanStatusText;

    public bool IsUpdateCheckActive => updateStatus.IsUpdateCheckActive;

    public string UpdateStatusText => updateStatus.UpdateStatusText;

    public string UpdateIconKey => updateStatus.UpdateIconKey;

    public bool IsUpdateAvailable => updateStatus.IsUpdateAvailable;

    public bool HasWarnings => warnings.HasWarnings;

    /// <summary>Whether this head is currently serving its library over HTTP.</summary>
    [ObservableProperty]
    private bool isServerRunning;

    [ObservableProperty]
    private string serverStatusText = string.Empty;

    public string WarningText => warnings.WarningText;

    public string WarningDetailsText => warnings.WarningDetailsText;

    /// <summary>
    /// Content of the in-shell modal overlay (single-view/mobile dialogs). Null when no overlay is
    /// showing. Bound by <c>ShellView</c> to a scrim + centered card layered above the shell.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverlayOpen))]
    private Control? overlayContent;

    private TaskCompletionSource? overlayClosed;

    public ShellViewModel(
        IReadOnlyList<AppRoute> routes,
        IShellStateStore stateStore,
        IAppSettingsStore appSettingsStore,
        IThemeService themeService,
        ILibraryLocationService? libraryLocationService = null,
        ILibraryScanService? libraryScanService = null,
        IPlaylistService? playlistService = null,
        IPlaylistDialogService? playlistDialogService = null,
        IDialogService? dialogService = null,
        ILyricSourceService? lyricSourceService = null,
        IUpdateCheckService? updateCheckService = null,
        IPlaybackHistoryServiceFactory? playbackHistoryServiceFactory = null,
        ILibraryQueryService? libraryQueryService = null,
        ILyricsService? lyricsService = null,
        IFileQueueExpander? fileQueueExpander = null,
        IFileRevealService? fileRevealService = null,
        IVideoLibraryQueryService? videoLibraryQueryService = null,
        ISubtitleFileBrowser? subtitleFileBrowser = null,
        IClientMediaResolver? mediaResolver = null,
        IUnifiedLibraryQueryService? unifiedLibraryQueryService = null,
        IUnifiedVideoLibraryQueryService? unifiedVideoLibraryQueryService = null,
        IPlaylistService? videoPlaylistService = null)
    {
        this.stateStore = stateStore;
        this.appSettingsStore = appSettingsStore;
        this.themeService = themeService;
        isAppleChromeEnabled = themeService.IsAppleChromeEnabled;
        libraryStatus = new LibraryScanStatusViewModel(
            libraryLocationService ?? throw new ArgumentNullException(nameof(libraryLocationService)),
            libraryScanService,
            PlatformServices.RemoteLibraryManager,
            warnings,
            ReloadActiveBrowsePage);
        libraryStatus.PropertyChanged += (_, e) => OnPropertyChanged(e);
        this.libraryQueryService = libraryQueryService
            ?? throw new ArgumentNullException(nameof(libraryQueryService));
        this.playlistService = playlistService;
        this.videoPlaylistService = videoPlaylistService;
        this.playlistDialogService = playlistDialogService;
        this.dialogService = dialogService;
        this.lyricSourceService = lyricSourceService
            ?? throw new ArgumentNullException(nameof(lyricSourceService));
        this.lyricsService = lyricsService
            ?? throw new ArgumentNullException(nameof(lyricsService));
        fileQueueExpander = fileQueueExpander
            ?? throw new ArgumentNullException(nameof(fileQueueExpander));
        this.fileRevealService = fileRevealService ?? new DesktopFileRevealService();
        this.videoLibraryQueryService = videoLibraryQueryService;
        this.subtitleFileBrowser = subtitleFileBrowser;
        videoPlaybackStates = PlatformServices.VideoPlaybackStateStore ?? new JsonVideoPlaybackStateStore();
        videoHistory = PlatformServices.VideoHistoryStore ?? new JsonVideoHistoryStore(appSettingsStore);
        mediaResolver ??= new CapturedPlatformMediaResolver(IMultiMediaPlatformIO.Instance);
        this.mediaResolver = mediaResolver;
        albumArtService = new AlbumArtService(mediaResolver, PlatformServices.MaxConcurrentArtworkLoads);
        sourceRegistry = PlatformServices.LibrarySources
            ?? throw new InvalidOperationException("A library source registry must be configured before the shell is created.");
        this.unifiedLibraryQueryService = unifiedLibraryQueryService
            ?? new UnifiedLibraryQueryService(sourceRegistry);
        this.unifiedVideoLibraryQueryService = unifiedVideoLibraryQueryService
            ?? new UnifiedVideoLibraryQueryService(sourceRegistry);
        videoPreviewService = new VideoPreviewService(this.unifiedVideoLibraryQueryService);

        warnings.PropertyChanged += (_, e) => OnPropertyChanged(e);

        // Command handlers and background work across the app report failures here; the banner is
        // the only surface that can show them. Assigning replaces an earlier shell (server switch).
        AppErrorReporter.Handler = ShowFailureBanner;

        Routes = routes;
        routesById = routes.ToDictionary(route => route.Id);
        SortOptions = LibrarySortOptions.All;
        selectedSort = SortOptions[0];

        Navigation = new NavigationViewModel(routes) { IsExpanded = false };
        Navigation.NavigationRequested += OnNavigationRequested;

        // The narrow layout presents the library sections as one swipeable pager instead of four
        // separate destinations; it owns their pages for as long as that layout lasts.
        LibraryPager = new LibraryPagerViewModel(LibrarySectionRoutes, CreateLibraryPage);
        LibraryPager.PageSelected += OnLibraryPageSelected;

        recentSearches = new RecentSearchList(stateStore);

        // Publishes "now playing" / transport to the OS (MPRIS on Linux, no-op placeholders elsewhere).
        audioOutputSettings = AudioOutputDeviceFactory.Settings;
        foreach (var option in appSettingsStore.AudioOutputOptions)
        {
            audioOutputSettings.SetOption(option.Key, option.Value);
        }
        audioOutputSettings.SetDevice(appSettingsStore.AudioOutputDeviceId);

        playbackController = new PlaybackController(SystemMediaControlsFactory.Create(), mediaResolver);
        systemSampleRateProvider = AudioOutputDeviceFactory.SystemSampleRateProvider;
        playbackController.PreferredSampleRate = appSettingsStore.PreferredSampleRate;
        playbackController.AlwaysResample = appSettingsStore.AlwaysResample;
        playbackController.SystemSampleRateProvider = systemSampleRateProvider;
        playbackController.AlbumArtContentResolver = albumArtService.GetTrackArtContentAsync;
        playbackController.PlaybackError += OnPlaybackError;
        playbackController.PersistRequested += PersistPlaybackQueue;
        playbackController.PropertyChanged += OnPlaybackControllerPropertyChanged;
        playbackController.QueueItems.CollectionChanged += OnPlaybackQueueChanged;

        // Records played library tracks to the playback history shown on the home page.
        playbackHistoryService = playbackHistoryServiceFactory?.Create(() => libraryStatus.IsLocalScanActive);

        musicActions = new MusicLibraryActions(
            this.unifiedLibraryQueryService,
            sourceRegistry,
            appSettingsStore,
            playbackController,
            playlistService,
            playlistDialogService,
            Navigate,
            NavigateBack,
            ShowProperties,
            RevealInFileManager);
        fileOpener = new ExternalFileOpener(
            videoLibraryQueryService,
            mediaResolver,
            fileQueueExpander,
            playbackController,
            warnings,
            OpenVideoSession,
            Navigate);

        PlaybackBar = new PlaybackBarViewModel(playbackController, albumArtService, playlistService, playlistDialogService);
        PlaybackBar.OpenNowPlaying = ToggleNowPlaying;
        PlaybackBar.PropertyChanged += OnPlaybackBarPropertyChanged;

        Queue = new QueuePaneViewModel(playbackController)
        {
            IsOpen = stateStore.IsQueuePaneOpen,
            PinnedWidth = QueuePinnedWidth,
        };
        Queue.PropertyChanged += OnQueuePropertyChanged;
        Queue.EnsureOpen = EnsureQueueOpen;
        Queue.SaveAsPlaylist = musicActions.SaveQueueAsPlaylistAsync;
        Queue.ResolveInsertItems = musicActions.ResolveInsertPayloadAsync;
        Queue.BuildFileItems = fileOpener.BuildFileItemsWithMetadataAsync;
        Queue.ShowProperties = item => ShowProperties(item.Media, item.Title);
        Queue.OpenContainingFolder = item => RevealInFileManager(item.FilePath);
        Queue.OpenAlbum = item => musicActions.OpenAlbumForMedia(item.Media);
        Queue.OpenArtist = item => musicActions.OpenArtistForMedia(item.Media);

        // The narrow layout replaces the docked playback bar and the Now Playing page with a
        // draggable bottom sheet layered over the current page; the two presentations hand off to
        // each other in SetViewportWidth.
        NowPlayingSheet = new NowPlayingSheetViewModel(PlaybackBar, Queue, CreateNowPlayingContent);
        NowPlayingSheet.PropertyChanged += OnNowPlayingSheetPropertyChanged;

        // Video is a sheet of its own, layered over every layout rather than navigated to: it
        // covers the shell while maximized and shrinks to a corner card while the library is
        // browsed behind it. Music is stood down for as long as it exists.
        VideoSheet = new VideoSheetViewModel(CloseVideoSheet, stateStore);
        VideoSheet.PropertyChanged += OnVideoSheetPropertyChanged;

        // Starting music while a video is on the sheet ends the video: the two cannot share the
        // audio device, and the user has plainly asked for the queue back.
        playbackController.PlaybackRequestedWhileSuspended += CloseVideoSheet;

        if (PlatformServices.BrowserLink is { } browserLink)
            browserLink.Presenter = new BrowserLinkPresenter(this);

        ShuffleAllCommand = new AsyncRelayCommand(musicActions.ShuffleAllAsync);
        SaveQueueAsPlaylistCommand = new AsyncRelayCommand(musicActions.SaveQueueAsPlaylistFromMenuAsync);
        RecentlyAddedCommand = new RelayCommand(RecentlyAdded);
        ToggleQueueCommand = new RelayCommand(ToggleQueue);
        OpenStreamLinkCommand = new AsyncRelayCommand(OpenStreamLinkAsync, () => dialogService is not null);
        AboutCommand = new RelayCommand(() => _ = dialogService?.ShowAboutAsync());
        updateStatus = new UpdateStatusViewModel(updateCheckService, url => _ = OpenExternalUrl?.Invoke(url));
        updateStatus.PropertyChanged += (_, e) => OnPropertyChanged(e);
        ViewWarningsCommand = new RelayCommand(() => { });
        SetSortCommand = new RelayCommand<LibrarySortField>(SetSort);
        SortByColumnCommand = new RelayCommand<LibrarySortField>(SortByColumn);
        SortAscendingCommand = new RelayCommand(() => SortAscending = true);
        SortDescendingCommand = new RelayCommand(() => SortAscending = false);
        SetLayoutCommand = new RelayCommand<LibraryLayoutMode>(SetLayout);
        SetVideoNarrowPresentationCommand = new RelayCommand<LibraryItemPresentation>(SetVideoNarrowPresentation);
        GoHomeCommand = new RelayCommand(() => NavigateTopLevel(AppRouteId.Home));
        OpenSearchCommand = new RelayCommand(OpenSearch);
        OpenLibraryCommand = new RelayCommand(OpenLibrary);
        OpenVideoLibraryCommand = new RelayCommand(() => NavigateTopLevel(AppRouteId.Videos));
        OpenPlaylistsCommand = new RelayCommand(() => NavigateTopLevel(AppRouteId.Playlists));
        OpenSettingsCommand = new RelayCommand(() => NavigateTopLevel(AppRouteId.Settings));
        CloseSettingsSheetCommand = new RelayCommand(() => CloseSettingsSheet());
        NarrowBackCommand = new RelayCommand(() => TryGoBack());
        GoBackCommand = new RelayCommand(() => TryGoBack(), () => CanNavigateBack);
        GoForwardCommand = new RelayCommand(GoForward, () => CanGoForward);
        GoToRouteCommand = new RelayCommand<AppRouteId>(NavigateTopLevel);

        PlatformServices.FullScreenChanged = value =>
        {
            if (CurrentPage is PhotoViewerPageViewModel photo && !VideoSheet.IsFullScreen)
            {
                photo.IsFullScreen = value;
            }
            else if (VideoSheet.Content is { } video)
            {
                video.IsFullScreen = value;
            }
        };

        RestorePlaybackQueue();

        themeService.ApplyFromSettings();
        themeService.BackdropStyleChanged += OnBackdropStyleChanged;
        libraryStatus.Subscribe();
        sourceRegistry.CatalogChanged += OnCatalogChanged;
        SubscribeToRemoteServerState();
        RestoreNavigation();
    }

    /// <summary>
    /// Mirrors the head's HTTP server state into the pinned shell indicator, so the user always
    /// sees when this machine is sharing its library over the network.
    /// </summary>
    private void SubscribeToRemoteServerState()
    {
        if (PlatformServices.RemoteApiServerController is not { } serverController)
        {
            return;
        }

        UpdateRemoteServerState(serverController.State);
        remoteServerStateChanged = (_, _) =>
        {
            var state = serverController.State;
            if (Dispatcher.UIThread.CheckAccess())
            {
                UpdateRemoteServerState(state);
            }
            else
            {
                Dispatcher.UIThread.Post(() => UpdateRemoteServerState(state));
            }
        };
        serverController.StateChanged += remoteServerStateChanged;
    }

    private void UpdateRemoteServerState(RemoteApiServerState state)
    {
        IsServerRunning = state.IsRunning;
        ServerStatusText = state.IsRunning
            ? string.Format(Strings.Resources.Shell_ServerRunning, state.Address)
            : string.Empty;
    }

    public IReadOnlyList<AppRoute> Routes { get; }

    public NavigationViewModel Navigation { get; }

    /// <summary>The narrow (mobile) layout's swipeable library-section pager.</summary>
    public LibraryPagerViewModel LibraryPager { get; }

    public PlaybackBarViewModel PlaybackBar { get; }

    public QueuePaneViewModel Queue { get; }

    /// <summary>The narrow (mobile) now-playing bottom sheet that stands in for the playback bar.</summary>
    public NowPlayingSheetViewModel NowPlayingSheet { get; }

    /// <summary>The video player sheet layered over the shell, on every layout.</summary>
    public VideoSheetViewModel VideoSheet { get; }

    public IReadOnlyList<LibrarySortOption> SortOptions { get; }

    public IRelayCommand ShuffleAllCommand { get; }

    public IAsyncRelayCommand SaveQueueAsPlaylistCommand { get; }

    public IRelayCommand RecentlyAddedCommand { get; }

    public IAsyncRelayCommand RefreshLibraryCommand => libraryStatus.RefreshLibraryCommand;

    public IRelayCommand ToggleQueueCommand { get; }

    public IAsyncRelayCommand OpenStreamLinkCommand { get; }

    public IRelayCommand AboutCommand { get; }

    public IAsyncRelayCommand CheckForUpdatesCommand => updateStatus.CheckForUpdatesCommand;

    public IRelayCommand DownloadUpdateCommand => updateStatus.DownloadUpdateCommand;

    public IRelayCommand ViewWarningsCommand { get; }

    public IRelayCommand<LibrarySortField> SetSortCommand { get; }

    public IRelayCommand<LibrarySortField> SortByColumnCommand { get; }

    public IRelayCommand SortAscendingCommand { get; }

    public IRelayCommand SortDescendingCommand { get; }

    public IRelayCommand<LibraryLayoutMode> SetLayoutCommand { get; }

    public IRelayCommand<LibraryItemPresentation> SetVideoNarrowPresentationCommand { get; }

    /// <summary>Narrow-layout bottom navigation: opens the Home page.</summary>
    public IRelayCommand GoHomeCommand { get; }

    /// <summary>Opens the search page, or moves keyboard focus to its field when it is already showing.</summary>
    public IRelayCommand OpenSearchCommand { get; }

    /// <summary>Narrow-layout bottom navigation: opens the library section (last-viewed tab).</summary>
    public IRelayCommand OpenLibraryCommand { get; }

    /// <summary>Narrow-layout bottom navigation: opens the video library.</summary>
    public IRelayCommand OpenVideoLibraryCommand { get; }

    /// <summary>Narrow-layout bottom navigation: opens the Playlists page.</summary>
    public IRelayCommand OpenPlaylistsCommand { get; }

    /// <summary>Narrow-layout bottom navigation: opens the Settings page.</summary>
    public IRelayCommand OpenSettingsCommand { get; }

    /// <summary>Native menu "Go &gt; Back": steps back one navigation entry when possible.</summary>
    public IRelayCommand GoBackCommand { get; }

    /// <summary>Native menu "Go &gt; Forward": returns to the entry a prior Back stepped away from.</summary>
    public IRelayCommand GoForwardCommand { get; }

    /// <summary>Native menu "Go": navigates to a top-level route (a no-op when already active).</summary>
    public IRelayCommand<AppRouteId> GoToRouteCommand { get; }

    public bool HasScanStatusText => libraryStatus.HasScanStatusText;

    public bool IsUpdateCheckSupported => updateStatus.IsUpdateCheckSupported;

    public bool IsBrowserUpdateCheckSupported => updateStatus.IsBrowserUpdateCheckSupported;

    public IBrowserUpdateService? BrowserUpdates => updateStatus.BrowserUpdates;

    /// <summary>
    /// Visibility of the non-interactive update status row (checking / up-to-date / failed). The
    /// "update available" state is presented by a separate clickable row, so it is excluded here.
    /// </summary>
    public bool ShowUpdateStatus => updateStatus.ShowUpdateStatus;

    /// <summary>
    /// Presents Settings in a window of its own over the main window, completing once it closes, or
    /// brings forward the window already showing the page. Assigned by the macOS main window; the
    /// Apple layout opens Settings there instead of navigating to it.
    /// </summary>
    public Func<SettingsPageViewModel, Task>? ShowSettingsWindow { get; set; }

    /// <summary>Whether the video library is reachable at all on this head.</summary>
    public bool HasVideoLibrary => videoLibraryQueryService is not null;

    /// <summary>
    /// Opens an external URI in the platform browser. Assigned by the view, which owns the
    /// <c>TopLevel</c> needed to reach the platform launcher (works on desktop and Android).
    /// </summary>
    public Func<string, Task>? OpenExternalUrl { get; set; }

    /// <summary>Invokes the shell's simulated global back key (the narrow-layout back button).</summary>
    public IRelayCommand NarrowBackCommand { get; }

    private void OnPlaybackBarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaybackBarViewModel.HasItem))
        {
            UpdateNowPlayingPresentation();
        }
    }

    private void OnNowPlayingSheetPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NowPlayingSheetViewModel.IsExpanded))
        {
            // The expanded sheet covers the bottom navigation and stands in for a navigation entry,
            // so the shell's back affordances must reflect that it can be dismissed.
            NotifyBackAffordanceChanged();
            SyncHistory(HistorySync.StateChanged);
        }
    }

    private void OnQueuePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueuePaneViewModel.IsOpen))
        {
            // Only the wide layout can dock the panel, so only it decides the persisted state: the
            // narrow layout force-closes the panel, which must not be remembered as a user choice.
            if (!IsNarrow)
            {
                stateStore.IsQueuePaneOpen = Queue.IsOpen;
            }
        }
    }

    private void OnPlaybackError(string message)
    {
        warnings.HasWarnings = true;
        warnings.WarningText = Strings.Resources.Shell_WarnPlaybackError;
        warnings.WarningDetailsText = message;
    }

    // Menu, tile and navigation handlers are `async void`, so an exception escaping one is
    // unhandled and takes the process down. In client mode every library or playlist lookup can
    // fail on the wire (e.g. the server went away), so those failures land in the warning banner.
    private void ReportActionFailure(string warning, Exception ex) => AppErrorReporter.Report(warning, ex);

    private void ShowFailureBanner(string warning, string details)
    {
        Dispatcher.UIThread.Post(() =>
        {
            warnings.HasWarnings = true;
            warnings.WarningText = warning;
            warnings.WarningDetailsText = details;
        });
    }

    // Reading a track's properties goes to the server in client mode, so the dialog can fail.
    private void ShowProperties(MediaReference media, string fallbackTitle)
    {
        if (dialogService is { } dialogs)
        {
            _ = AppErrorReporter.GuardAsync(() =>
                dialogs.ShowPropertiesAsync(media, fallbackTitle, mediaResolver));
        }
    }

    /// <summary>Clears the warning/error banner once the user has reviewed it.</summary>
    public void ClearWarnings() => warnings.Clear();

    /// <summary>
    /// Shows the full warning or error text in the platform dialog surface, then clears the banner.
    /// </summary>
    public async Task ShowWarningDetailsAsync()
    {
        if (dialogService is null || string.IsNullOrWhiteSpace(WarningDetailsText))
        {
            return;
        }

        await dialogService.ShowWarningDetailsAsync(WarningText, WarningDetailsText);
        ClearWarnings();
    }

    /// <inheritdoc />
    public bool IsOverlayOpen => OverlayContent is not null;

    /// <inheritdoc />
    public Task ShowOverlayAsync(Control content)
    {
        // Replace any overlay already showing so a new dialog never stacks behind an old one.
        CloseOverlay();
        OverlayContent = content;
        overlayClosed = new TaskCompletionSource();
        return overlayClosed.Task;
    }

    /// <inheritdoc />
    public bool CloseOverlay()
    {
        if (OverlayContent is null)
        {
            return false;
        }

        OverlayContent = null;
        var pending = overlayClosed;
        overlayClosed = null;
        pending?.TrySetResult();
        return true;
    }

    private void PersistPlaybackQueue()
    {
        var snapshot = playbackController.CreatePersistedState();
        stateStore.PlaybackQueue = snapshot;
        // Saved apart from the queue, which is not saved at all while it is empty.
        stateStore.PlaybackVolume = playbackController.Volume;
        if (PlatformServices.PlaybackStateObserver is { } observer)
        {
            _ = observer.UpdateSnapshotAsync(snapshot, playbackController.State == PlaybackState.Playing);
        }
    }

    private void RestorePlaybackQueue()
    {
        var saved = stateStore.PlaybackQueue;
        if (saved is not null)
        {
            playbackController.RestorePersistedState(saved);
        }

        // The volume's own entry wins over the one the queue carries.
        if (stateStore.PlaybackVolume is { } volume)
        {
            playbackController.SetVolume(volume);
        }
    }

    /// <summary>
    /// Opens launch activation targets. HTTP(S) targets are opened together as one streaming media
    /// session; otherwise the local files are handled as a regular file activation.
    /// </summary>
    public void OpenActivationTargets(IReadOnlyList<string> targets)
    {
        var streamUris = new List<Uri>();
        foreach (var target in targets)
        {
            if (StreamUrl.TryParse(target, out var streamUri))
            {
                streamUris.Add(streamUri);
            }
        }

        if (streamUris.Count > 0)
        {
            _ = OpenStreamAsync(new StreamLink(streamUris));
            return;
        }

        OpenActivationFiles(targets);
    }

    /// <summary>
    /// Opens externally activated files (file picker, file-manager "Open with", command line, or a
    /// request forwarded from a secondary instance). Files carrying moving footage open on the video
    /// player page, lone pictures on the photo viewer, and the rest go to the music queue.
    /// </summary>
    public void OpenActivationFiles(IReadOnlyList<string> paths)
    {
        _ = fileOpener.OpenActivationFilesAsync(paths);
    }

    /// <summary>Flushes persisted playback state and tears down the audio engine.</summary>
    public void Shutdown()
    {
        themeService.BackdropStyleChanged -= OnBackdropStyleChanged;
        sourceRegistry.CatalogChanged -= OnCatalogChanged;
        if (PlatformServices.RemoteApiServerController is { } serverController)
        {
            serverController.StateChanged -= remoteServerStateChanged;
        }

        libraryStatus.Unsubscribe();

        // Ending the session is what writes the video's resume point.
        VideoSheet.Detach()?.Dispose();
        PersistPlaybackQueue();
        playbackController.Dispose();
    }

    private void OnCatalogChanged(object? sender, LibrarySourceChangedEventArgs eventArgs)
    {
        // Local scan completion already drives the existing scan status/reload path. Remote scans
        // have no shell-wide progress state, so their catalog event reloads live aggregate pages.
        if (eventArgs.SourceId == LibrarySourceId.Local)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            RefreshLibraryCommand.NotifyCanExecuteChanged();
            if (eventArgs.SourceId is null)
            {
                InvalidateCachedLibraryPages(backStack);
                InvalidateCachedLibraryPages(forwardStack);
            }

            ReloadActiveBrowsePage();
        });
    }

    private static void InvalidateCachedLibraryPages(
        Stack<(AppRouteId Id, object? Parameter, PageViewModelBase? Page)> history)
    {
        var entries = history.ToArray();
        history.Clear();
        foreach (var entry in entries.Reverse())
        {
            (entry.Page as IDisposable)?.Dispose();
            history.Push((entry.Id, entry.Parameter, null));
        }
    }

    private void OnPlaybackControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaybackController.CurrentItem))
        {
            UpdateNowPlayingHighlight();
            RecordPlaybackHistory();
            SynchronizePlaybackSnapshot();
            return;
        }

        if (e.PropertyName is nameof(PlaybackController.Mode) or nameof(PlaybackController.Volume))        {
            if (playbackController.QueueItems.Count > 0)
            {
                SynchronizePlaybackSnapshot();
            }

            return;
        }

        if (e.PropertyName is nameof(PlaybackController.State)
            or nameof(PlaybackController.PositionMs)
            or nameof(PlaybackController.DurationMs))
        {
            SynchronizePlaybackProgress();
        }
    }

    private void OnPlaybackQueueChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        SynchronizePlaybackSnapshot();

    private void SynchronizePlaybackSnapshot()
    {
        if (PlatformServices.PlaybackStateObserver is { } observer)
        {
            _ = observer.UpdateSnapshotAsync(
                playbackController.CreatePersistedState(),
                playbackController.State == PlaybackState.Playing);
        }
    }

    private void SynchronizePlaybackProgress()
    {
        if (PlatformServices.PlaybackStateObserver is { } observer)
        {
            _ = AppErrorReporter.GuardAsync(() => observer.UpdateProgressAsync(
                playbackController.State == PlaybackState.Playing,
                playbackController.PositionMs,
                playbackController.DurationMs));
        }
    }

    private void RecordPlaybackHistory()
    {
        var item = playbackController.CurrentItem;
        if (playbackHistoryService is not null && item is not null && !string.IsNullOrWhiteSpace(item.FilePath))
        {
            _ = AppErrorReporter.GuardAsync(() => playbackHistoryService.AddHistoryAsync(item));
        }
    }

    private void UpdateNowPlayingHighlight()
    {
        var current = playbackController.CurrentItem;
        (CurrentPage as INowPlayingHighlightTarget)?.SetNowPlaying(
            current is null ? null : new MediaItemKey(current.Media, current.StartTimeMs));
    }

    // How a file's folder is shown differs per platform (a filesystem path handed to the OS file
    // manager on desktop, a document URI handed to a provider on Android), so the head supplies the
    // implementation. Failures are reported in a dialog rather than swallowed: the action is
    // otherwise silent, leaving the user with no way to tell that nothing could open the folder.
    private async void RevealInFileManager(string filePath)
    {
        try
        {
            await fileRevealService.RevealAsync(filePath);
        }
        catch (Exception ex)
        {
            string loggedMessage = AppErrorReporter.LogAndGetMessage(
                "Application",
                $"Could not reveal {filePath} in the file manager.",
                ex);
            var message = ex is FileRevealException ? ex.Message : loggedMessage;
            if (dialogService is not null)
            {
                await dialogService.ShowWarningDetailsAsync(Strings.Resources.Shell_OpenFolderFailed, message);
            }
        }
    }

    private void ReloadActiveBrowsePage()
    {
        if (activeBrowsePage is not null)
        {
            _ = LoadBrowsePageAsync(activeBrowsePage);
        }

        // The narrow layout's pager keeps the neighboring library sections alive off screen, so
        // refresh them too; otherwise a swipe lands on results from before the scan.
        foreach (var page in LibraryPager.LivePages)
        {
            if (page is ILibraryBrowsePageViewModel browse && !ReferenceEquals(browse, activeBrowsePage))
            {
                _ = LoadBrowsePageAsync(browse);
            }
        }

        // Home is not a browse page, but its all-music grid must also refresh
        // when a scan finishes.
        if (CurrentPage is HomePageViewModel home)
        {
            _ = home.LoadAsync();
        }
    }
}

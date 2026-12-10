using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Animation;
using CommunityToolkit.Mvvm.ComponentModel;
using LightStudio.LightPlayer.Animations;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.ViewModels.Pages;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels;

public partial class ShellViewModel
{
    private readonly Stack<(AppRouteId Id, object? Parameter, PageViewModelBase? Page)> backStack = new();

    // Entries a Back navigation stepped away from, enabling a matching Forward. Cleared by any fresh
    // navigation (standard back/forward semantics). Forward targets are rebuilt from their route, so
    // these entries never carry a live page.
    private readonly Stack<(AppRouteId Id, object? Parameter, PageViewModelBase? Page)> forwardStack = new();
    private AppRouteId currentRouteId;
    private object? currentParameter;

    // Library tabs surfaced by the narrow layout's top tab strip and bottom "Library" section.
    private static readonly AppRouteId[] LibrarySectionRoutes =
    {
        AppRouteId.Songs,
        AppRouteId.Albums,
        AppRouteId.Artists,
    };

    // Last library tab the user viewed, so the narrow layout's bottom "Library" button returns to it.
    private AppRouteId lastLibraryRouteId = AppRouteId.Albums;

    // The page shown by the settings window while one is open.
    private SettingsPageViewModel? settingsWindowPage;

    private readonly DrillInPageTransition hierarchicalPageTransition = new();
    private readonly EntrancePageTransition rootPageTransition = new();

    // Narrow (mobile) layout transitions: hierarchical navigations slide horizontally like a
    // left/right swipe, and switching between top-level views is instant (no animation).
    private readonly SlidePageTransition narrowHierarchicalTransition = new();
    private readonly NoPageTransition narrowRootTransition = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoutedPage))]
    [NotifyPropertyChangedFor(nameof(WindowPageTitle))]
    [NotifyPropertyChangedFor(nameof(SettingsSidebar))]
    [NotifyPropertyChangedFor(nameof(UsesGroupedPage))]
    private PageViewModelBase currentPage = null!;

    /// <summary>The page label shown in the main window title.</summary>
    public string WindowPageTitle => IsVideoSheetAddressed
        ? Strings.Resources.Nav_VideoPlayer
        : (backPresentation?.To ?? CurrentPage)?.Title ?? string.Empty;

    /// <summary>
    /// True while the active navigation is a back navigation, so the page transition plays in
    /// reverse. Bound to <c>PageTransitionHost.IsTransitionReversed</c>.
    /// </summary>
    [ObservableProperty]
    private bool isBackNavigation;

    /// <summary>
    /// Transition the content host plays for the active navigation. Hierarchical (drill) navigations
    /// use the scale + fade; root-to-root navigations use the lighter entrance slide-up + fade.
    /// Bound to <c>PageTransitionHost.PageTransition</c>.
    /// </summary>
    [ObservableProperty]
    private IPageTransition currentPageTransition = null!;

    /// <summary>
    /// Library grid the current page was opened from, whose view the content host keeps so going
    /// back to it reuses the realized tiles. Bound to <c>PageTransitionHost.RetainedContent</c>.
    /// </summary>
    [ObservableProperty]
    private PageViewModelBase? retainedPage;

    internal Func<PageViewModelBase?, PageViewModelBase, IPageTransition, IPageTransition>? PreparePageTransition { get; set; }

    /// <summary>True when the active route is one of the library tabs (music / albums / artists).</summary>
    public bool IsLibrarySection => currentParameter is not MusicFolderReference &&
        Array.IndexOf(LibrarySectionRoutes, currentRouteId) >= 0;

    /// <summary>Narrow-layout bottom-navigation highlight for "Home".</summary>
    public bool IsHomeSelected => currentRouteId == AppRouteId.Home;

    /// <summary>Narrow-layout bottom-navigation highlight for "Library" (any library tab is active).</summary>
    public bool IsLibrarySelected => Array.IndexOf(LibrarySectionRoutes, currentRouteId) >= 0;

    /// <summary>Narrow-layout bottom-navigation highlight for "Settings".</summary>
    public bool IsSettingsSelected => currentRouteId == AppRouteId.Settings;

    /// <summary>Whether the search page is showing, which highlights the navigation pane's search entry.</summary>
    public bool IsSearchSelected => currentRouteId == AppRouteId.Search;

    /// <summary>Narrow-layout bottom-navigation highlight for "Video".</summary>
    public bool IsVideoSelected => currentRouteId == AppRouteId.Videos;

    /// <summary>Narrow-layout bottom-navigation highlight for "Playlists".</summary>
    public bool IsPlaylistsSelected => currentRouteId == AppRouteId.Playlists;

    /// <summary>
    /// Shows the narrow layout's library sub-tab strip: only while the shell is narrow, a library
    /// tab is active, and the page is showing its list rather than a drilled-in detail. A
    /// master-detail library page (songs / albums-or-artists-as-list) that has opened
    /// its inline detail in the compact single-pane layout hides the tabs so the detail owns the
    /// full height, matching the shell back button that stands in for the tab strip while drilled in.
    /// </summary>
    public bool ShowLibraryTabs => backPresentation?.ShowsLibraryTabs ?? (IsNarrow && IsLibrarySection && !IsInPageDetailOpen);

    /// <summary>
    /// Whether the narrow layout is presenting the library sections through the swipe pager. While
    /// it is, the shell's routed content host stands down (see <see cref="RoutedPage"/>) and the
    /// pager hosts the current page instead, so the neighboring sections can be swiped into view.
    /// </summary>
    public bool ShowLibraryPager => IsNarrow && IsLibrarySection;

    /// <summary>
    /// Page shown by the shell's routed content host. Null while the library pager is showing, which
    /// hosts <see cref="CurrentPage"/> itself: a page view model can only be presented in one place.
    /// </summary>
    public PageViewModelBase? RoutedPage => ShowLibraryPager ? null : CurrentPage;

    /// <summary>
    /// True when the active page is a master-detail page currently showing its detail in the compact
    /// single-pane layout (its inline detail is open). Mirrors
    /// <see cref="IInPageBackHandler.CanHandleBack"/>.
    /// </summary>
    private bool IsInPageDetailOpen => CurrentPage is IInPageBackHandler handler && handler.CanHandleBack;

    public void Navigate(AppRouteId routeId, object? parameter = null) =>
        NavigateInternal(routeId, parameter, recordHistory: true);

    /// <summary>True when there is a previous page to return to (the back stack is non-empty).</summary>
    public bool CanGoBack => navigationHistory is null ? backStack.Count > 0 : historyIndex > 0;

    /// <summary>True when a prior Back can be reversed with Forward (the forward stack is non-empty).</summary>
    public bool CanGoForward => navigationHistory is null ? forwardStack.Count > 0 : historyIndex < historyMaxIndex;

    /// <summary>
    /// Whether any back action is currently available: either the shell can pop its navigation stack,
    /// or the active page can consume a back internally (a master-detail page collapsing its open
    /// detail on the narrow single-pane layout).
    /// </summary>
    public bool CanNavigateBack =>
        IsVideoSheetAddressed
        || IsSettingsSheetOpen
        || NowPlayingSheet.IsExpanded
        || CanGoBack
        || (CurrentPage is IInPageBackHandler handler && handler.CanHandleBack);

    /// <summary>
    /// Whether the shell shows its own back button in the top-left of the narrow layout. Desktop
    /// narrow layouts have no global back gesture, so the shell supplies one that stands in for the
    /// platform back key; Android keeps its system back and the wide layout uses the per-page back
    /// buttons instead. Hidden when there is nothing to go back to.
    /// </summary>
    public bool ShowNarrowBackButton =>
        IsNarrow && !PlatformServices.HostProvidesBackNavigation && CanNavigateBack;

    /// <summary>
    /// Navigates back one entry when possible, returning true if a back navigation occurred. Lets
    /// platform back gestures (Android system back, desktop mouse back button, and the in-page back
    /// buttons on detail / now-playing pages) share one code path and decide whether to consume the
    /// gesture or defer to the platform default (minimize / exit) when there is nothing to pop.
    /// </summary>
    public bool TryGoBack()
    {
        // The video sheet is layered over everything and is not part of the shell's page, so a back
        // gesture drops it into its corner card before any history is consulted. Playback goes on
        // there; only the close button ends it. On a head with a host history the collapse is
        // reported to it, so the address and the app stay in step.
        if (IsVideoSheetAddressed)
        {
            VideoSheet.IsExpanded = false;
            return true;
        }

        // The settings sheet is layered over the page: a back gesture returns from its open section
        // to its section list, and closes it from there.
        if (SettingsSheet is { } sheet)
        {
            if (!sheet.TryHandleBack())
            {
                CloseSettingsSheet();
            }

            return true;
        }

        // With a host history the shell is not the source of truth: stepping the host back raises
        // LocationChanged, and applying that entry unwinds whatever it recorded (a layered surface
        // or a whole page) in the same order this method would.
        if (navigationHistory is not null)
        {
            if (!CanNavigateBack)
            {
                return false;
            }

            navigationHistory.Go(-1);
            return true;
        }

        // The narrow now-playing sheet is layered over the current page rather than being a
        // navigation entry, so a back gesture minimizes it before anything else is considered.
        if (NowPlayingSheet.IsExpanded)
        {
            NowPlayingSheet.IsExpanded = false;
            return true;
        }

        // Give the active page a chance to consume the gesture first. Master-detail pages (playlists,
        // settings) collapse their open detail back to their own list on narrow layouts, so the first
        // back returns to the page menu and only a subsequent back pops the shell's navigation stack.
        if (CurrentPage is IInPageBackHandler handler && handler.TryHandleBack())
        {
            return true;
        }

        if (backStack.Count == 0)
        {
            return false;
        }

        GoBack();
        return true;
    }

    /// <summary>
    /// Back entry point for page chrome (the detail pages' header buttons). Steps the host history
    /// when there is one so the address bar and the app stay in step; otherwise pops the shell's own
    /// stack directly.
    /// </summary>
    private void NavigateBack()
    {
        if (navigationHistory is not null)
        {
            navigationHistory.Go(-1);
            return;
        }

        GoBack();
    }

    internal PageViewModelBase? PreviewPhotoBack(PhotoViewerPageViewModel photo)
    {
        if (!ReferenceEquals(CurrentPage, photo) || !backStack.TryPeek(out var entry))
            return null;

        var page = ResolvePage(routesById[entry.Id], entry.Parameter, entry.Page);
        ApplyLayout(page);
        backStack.Pop();
        backStack.Push((entry.Id, entry.Parameter, page));
        return page;
    }

    private void NavigateInternal(AppRouteId routeId, object? parameter, bool recordHistory, PageViewModelBase? page = null)
    {
        if (!routesById.TryGetValue(routeId, out var route))
        {
            throw new ArgumentOutOfRangeException(nameof(routeId), routeId, "Route is not registered.");
        }

        if (routeId == AppRouteId.Settings && IsAppleLayout && ShowSettingsWindow is { } showSettingsWindow)
        {
            // The window leaves the page in the main window as it is, so the rail keeps its highlight.
            Navigation.SetActive(currentRouteId);
            _ = AppErrorReporter.GuardAsync(() => OpenSettingsWindowAsync(showSettingsWindow, route, parameter));
            return;
        }

        if (routeId == AppRouteId.Settings && UsesSettingsSheet)
        {
            // The page beneath stays as it is, so the navigation pane keeps its highlight.
            Navigation.SetActive(currentRouteId);
            OpenSettingsSheet(route, parameter);
            return;
        }

        if (route.NavigationSlot == AppNavigationSlot.Primary)
        {
            appSettingsStore.LastUsedRouteId = routeId;
        }

        ReleaseMusicRootForFolder(parameter);

        // Keep browse and search pages alive on Back to preserve loaded results and scroll positions.
        // The narrow layout's library pager owns its pages, so the stack must not retain them.
        PageViewModelBase? retained = null;
        if (recordHistory && CurrentPage is not null)
        {
            retained = (CurrentPage is ILibraryBrowsePageViewModel || IsSearchPage(CurrentPage)) && !LibraryPager.Owns(CurrentPage)
                ? CurrentPage
                : null;
            backStack.Push((currentRouteId, currentParameter, retained));
        }

        // A fresh navigation invalidates any forward history (standard back/forward behavior).
        ClearForwardStack();

        ShowPage(routeId, parameter, ResolvePage(route, parameter, page), isBack: false, retained);
        SyncHistory(HistorySync.Navigated);
    }

    // Shows Settings in its window, or brings the open one forward at the requested section.
    private async Task OpenSettingsWindowAsync(Func<SettingsPageViewModel, Task> show, AppRoute route, object? parameter)
    {
        if (settingsWindowPage is { } open)
        {
            if (parameter is string sectionKey)
            {
                open.RestoreDetail(sectionKey);
            }

            await show(open);
            return;
        }

        var page = (SettingsPageViewModel)CreatePage(route, parameter);
        settingsWindowPage = page;
        try
        {
            await show(page);
        }
        finally
        {
            settingsWindowPage = null;
            page.Dispose();
        }
    }

    /// <summary>
    /// Picks the page instance a navigation should show: the library pager's live page when it
    /// already holds one for the route (so swiping and navigating land on the same, already loaded
    /// page), otherwise the page cached on the navigation stack, otherwise a fresh one.
    /// </summary>
    private PageViewModelBase ResolvePage(AppRoute route, object? parameter, PageViewModelBase? cached = null)
    {
        if (IsNarrow && parameter is not MusicFolderReference && LibraryPager.GetPage(route.Id) is { } paged)
        {
            if (cached is not null && !ReferenceEquals(cached, paged))
            {
                (cached as IDisposable)?.Dispose();
            }

            return paged;
        }

        return cached ?? CreatePage(route, parameter);
    }

    private void ReleaseMusicRootForFolder(object? parameter)
    {
        if (parameter is MusicFolderReference && currentRouteId == AppRouteId.Songs &&
            currentParameter is null && LibraryPager.Owns(CurrentPage))
        {
            LibraryPager.Remove(AppRouteId.Songs);
        }
    }

    // Syncs a page to the shell's layout so it renders with the matching insets and chrome.
    internal void ApplyLayout(PageViewModelBase page)
    {
        page.IsNarrow = IsNarrow;
        page.HasShellBackButton = HasShellBackButton;
        page.HasShellPathMenu = isAppleChromeEnabled;
    }

    // Pops <paramref name="steps"/> entries and shows the one landed on. Steps beyond the first are
    // passed over without being shown, so a jump out of a chain (a breadcrumb step) is one
    // transition rather than one per level.
    private void GoBack(int steps = 1)
    {
        if (backStack.Count == 0 || steps <= 0)
        {
            return;
        }

        var retained = IsSearchPage(CurrentPage) ? CurrentPage : null;
        forwardStack.Push((currentRouteId, currentParameter, retained));

        var entry = backStack.Pop();
        for (var i = 1; i < steps && backStack.Count > 0; i++)
        {
            var forwardPage = IsSearchPage(entry.Page) ? entry.Page : null;
            forwardStack.Push((entry.Id, entry.Parameter, forwardPage));
            if (forwardPage is null)
                (entry.Page as IDisposable)?.Dispose();
            entry = backStack.Pop();
        }

        // Reuse the cached browse page when one was kept; otherwise rebuild it from the stored route.
        var page = ResolvePage(routesById[entry.Id], entry.Parameter, entry.Page);
        ShowPage(entry.Id, entry.Parameter, page, isBack: true, retained);
    }

    /// <summary>
    /// Navigates to a location, or steps back to it when the back stack already holds it. Lets a
    /// move up a hierarchy (a video breadcrumb step, Go up) leave the chain the way it was entered:
    /// the drill-out transition plays and the page returns with its items and scroll position,
    /// instead of the history growing a second copy of a folder the user came from.
    /// </summary>
    private void NavigateOrGoBackTo(AppRouteId routeId, object? parameter)
    {
        var steps = FindBackDepth(routeId, parameter);
        if (steps == 0)
        {
            Navigate(routeId, parameter);
            return;
        }

        // Layered surfaces are host entries of their own, and the navigation collapses them, so they
        // are part of the jump as far as the host is concerned.
        var overlayDepth = PageOverlayDepth;

        GoBack(steps);

        // Keep a host history in step: it holds one entry per shell navigation, so the same jump
        // back lands on the entry just shown. Applying it once the host reports the move is a no-op.
        navigationHistory?.Go(-(steps + overlayDepth));
    }

    // How many back steps away the nearest entry addressing the given location is, or 0 when the
    // back stack holds none.
    private int FindBackDepth(AppRouteId routeId, object? parameter)
    {
        var depth = 0;
        foreach (var entry in backStack)
        {
            depth++;
            if (entry.Id == routeId && Equals(entry.Parameter, parameter))
            {
                return depth;
            }
        }

        return 0;
    }

    // Returns to the entry a prior Back stepped away from. Records the page being left on the back
    // stack exactly like a fresh navigation (retaining browse pages so a later Back reuses their
    // loaded state) and resolves the forward target from its cached page or route.
    private void GoForward()
    {
        // The host history owns the forward entries when there is one; stepping it forward raises
        // LocationChanged, which reapplies the entry (page or layered surface) the user left.
        if (navigationHistory is not null)
        {
            if (CanGoForward)
            {
                navigationHistory.Go(1);
            }

            return;
        }

        GoForwardCore();
    }

    private void GoForwardCore()
    {
        if (forwardStack.Count == 0)
        {
            return;
        }

        var entry = forwardStack.Pop();

        ReleaseMusicRootForFolder(entry.Parameter);

        var retained = (CurrentPage is ILibraryBrowsePageViewModel || IsSearchPage(CurrentPage)) && !LibraryPager.Owns(CurrentPage)
            ? CurrentPage
            : null;
        backStack.Push((currentRouteId, currentParameter, retained));

        var page = ResolvePage(routesById[entry.Id], entry.Parameter, entry.Page);
        ShowPage(entry.Id, entry.Parameter, page, isBack: false, retained);
    }

    private static bool IsSearchPage(PageViewModelBase? page) => page is SearchPageViewModel;

    // Discards the forward history. A fresh navigation invalidates any pages queued for Forward;
    // dispose any that carried a live page so none are leaked.
    private void ClearForwardStack()
    {
        if (forwardStack.Count == 0)
        {
            return;
        }

        foreach (var entry in forwardStack)
        {
            (entry.Page as IDisposable)?.Dispose();
        }

        forwardStack.Clear();
    }

    private void ShowPage(AppRouteId routeId, object? parameter, PageViewModelBase page, bool isBack, PageViewModelBase? retained,
        IPageTransition? transitionOverride = null)
    {
        // A navigation collapses layered surfaces and swaps the page in one go; the host history is
        // synced once for the finished state instead of once per intermediate change.
        SuspendHistorySync(() => ShowPageCore(routeId, parameter, page, isBack, retained, transitionOverride));
    }

    private void ShowPageCore(AppRouteId routeId, object? parameter, PageViewModelBase page, bool isBack, PageViewModelBase? retained,
        IPageTransition? transitionOverride)
    {
        // Drill in or out when either endpoint is hierarchical; slide up between root pages.
        var isHierarchical = (CurrentPage is not null && IsHierarchicalRoute(currentRouteId, currentParameter))
                             || IsHierarchicalRoute(routeId, parameter);

        // The narrow now-playing sheet is layered over the routed content, so it would otherwise
        // hide whatever a navigation it started (its own "go to artist / album", or the same actions
        // on a queue item's menu) just brought up. Closing it here covers every entry point,
        // including the asynchronous album/artist lookups that navigate well after the tap.
        NowPlayingSheet.IsExpanded = false;

        currentRouteId = routeId;
        currentParameter = parameter;

        var previous = CurrentPage;

        // Back navigation plays the transition in reverse. Both transition flags must be set before
        // CurrentPage so the content host picks them up for this swap.
        IsBackNavigation = isBack;
        IPageTransition transition = !IsNarrow && previous is SongsPageViewModel && page is SongsPageViewModel && isHierarchical
            ? narrowRootTransition
            : SelectPageTransition(isHierarchical);
        CurrentPageTransition = transitionOverride ?? PreparePageTransition?.Invoke(previous, page, transition) ?? transition;
        bool retainedForTransition = previous is IDisposable && CurrentPageTransition is ConnectedPageTransition &&
            !ReferenceEquals(previous, retained) && !LibraryPager.Owns(previous);
        if (retainedForTransition)
            ((ConnectedPageTransition)CurrentPageTransition).RetainOutgoingPage(previous!);

        // The narrow layout hosts the library sections in the swipe pager rather than in the routed
        // content host, so hand the page over before it is published as the current page.
        if (IsNarrow && IsLibrarySection)
        {
            LibraryPager.Adopt(routeId, page);
        }

        // Set ahead of CurrentPage: the content host decides whether to keep the outgoing view as
        // the page changes.
        RetainedPage = !isBack && previous is GridItemsPageViewModelBase &&
            backStack.TryPeek(out var returnEntry) && ReferenceEquals(returnEntry.Page, previous)
            ? previous
            : null;
        CurrentPage = page;
        // Sync the new page to the shell's current layout so it renders with the correct (wide vs.
        // narrow) content insets and chrome from its first frame; later resizes flow through
        // OnIsNarrowChanged.
        ApplyLayout(page);
        // Dispose the page we navigated away from unless it was retained on the back stack for a
        // later return, or is held by the library pager (both are reused, so disposing them would
        // tear down live state).
        if (!retainedForTransition && !ReferenceEquals(previous, retained) && !LibraryPager.Owns(previous))
        {
            (previous as IDisposable)?.Dispose();
        }

        AfterPageShown(routeId, page);
    }

    // Derived shell state that follows whichever page is on screen, whether it arrived through a
    // navigation or by swiping the narrow layout's library pager.
    private void AfterPageShown(AppRouteId routeId, PageViewModelBase page)
    {
        RefreshVideoPlaybackProgress(page);

        SetActiveBrowsePage(page as ILibraryBrowsePageViewModel);
        Navigation.SetActive(routeId);
        NotifyBackAffordanceChanged();

        // Remember the active library tab so the narrow "Library" button returns to it.
        if (Array.IndexOf(LibrarySectionRoutes, routeId) >= 0)
        {
            lastLibraryRouteId = routeId;
        }

        LibraryPager.CanSwipe = !IsInPageDetailOpen;

        // Refresh the narrow layout's derived selection/highlight state for the new route.
        OnPropertyChanged(nameof(IsLibrarySection));
        OnPropertyChanged(nameof(IsHomeSelected));
        OnPropertyChanged(nameof(IsLibrarySelected));
        OnPropertyChanged(nameof(IsSettingsSelected));
        OnPropertyChanged(nameof(IsSearchSelected));
        OnPropertyChanged(nameof(IsVideoSelected));
        OnPropertyChanged(nameof(IsPlaylistsSelected));
        OnPropertyChanged(nameof(ShowLibraryTabs));
        OnPropertyChanged(nameof(ShowLibraryPager));
        OnPropertyChanged(nameof(RoutedPage));
    }

    // The user changed library section by swiping the pager (or by tapping a tab while it is
    // showing). The pages are already built and hosted side by side, so this is not a navigation:
    // the new section is adopted as the current route in place, with no transition and no history
    // entry of its own.
    private void OnLibraryPageSelected(AppRouteId routeId)
    {
        if (routeId == currentRouteId || LibraryPager.GetPage(routeId) is not { } page)
        {
            return;
        }

        appSettingsStore.LastUsedRouteId = routeId;
        currentRouteId = routeId;
        currentParameter = null;
        ApplyLayout(page);
        CurrentPage = page;

        AfterPageShown(routeId, page);

        // Swiping the pager is not a navigation (the sections are already live side by side), so the
        // host history records the new section in place instead of gaining a back step.
        SyncHistory(HistorySync.StateChanged);
    }

    /// <summary>
    /// Picks the page transition for the pending navigation. The wide layout keeps the drill-in
    /// (detail) and entrance slide-up (root) transitions. The narrow (mobile) layout instead slides
    /// hierarchical navigations horizontally like a left/right swipe and switches between top-level
    /// views instantly with no animation.
    /// </summary>
    private IPageTransition SelectPageTransition(bool isHierarchical)
    {
        if (IsNarrow)
        {
            return isHierarchical ? narrowHierarchicalTransition : narrowRootTransition;
        }

        return isHierarchical ? hierarchicalPageTransition : rootPageTransition;
    }

    /// <summary>
    /// Pages that sit below a root page in the navigation hierarchy. Navigating to or from one of
    /// these plays the drill-in/out transition; every other navigation is treated as a root switch.
    /// </summary>
    private bool IsHierarchicalRoute(AppRouteId routeId, object? parameter) =>
        routeId == AppRouteId.NowPlaying
        // A video library folder is a level below the library root rather than a root of its own,
        // so descending into one drills in (and Back out of it plays the same transition reversed).
        || (routeId == AppRouteId.Videos && parameter is VideoFolderReference)
        || (routeId == AppRouteId.Songs && parameter is MusicFolderReference)
        || (routesById.TryGetValue(routeId, out var route) && route.Kind == AppRouteKind.Detail);

    // Navigates to a top-level route unless it is already the active page, mirroring the navigation
    // rail's "re-selecting the active destination is a no-op" behavior for the bottom navigation.
    // A parameterized instance of the route (a video library folder) is not its root, so
    // re-selecting it there returns to the root.
    private void NavigateTopLevel(AppRouteId routeId)
    {
        if (currentRouteId != routeId || currentParameter is not null)
        {
            Navigate(routeId);
        }
    }

    // Opens the library section from the narrow bottom navigation, returning to the last library tab
    // viewed. When a library tab is already active this stays put so the top tab strip owns switching.
    private void OpenLibrary()
    {
        if (!IsLibrarySection)
        {
            Navigate(lastLibraryRouteId);
        }
    }

    // Opens the search page, or moves keyboard focus to its field when it is already showing.
    private void OpenSearch()
    {
        // Collapse the overlay navigation pane so it stops covering the page.
        Navigation.CollapseOverlay();
        if (CurrentPage is SearchPageViewModel page)
        {
            page.RequestFocus();
            return;
        }

        Navigate(AppRouteId.Search);
    }

    private void ToggleNowPlaying()
    {
        // Narrow layouts open the bottom sheet over the current page; wide layouts navigate to the
        // full Now Playing page.
        if (IsNarrow && PlaybackBar.HasItem)
        {
            NowPlayingSheet.IsExpanded = !NowPlayingSheet.IsExpanded;
            return;
        }

        if (currentRouteId == AppRouteId.NowPlaying)
        {
            GoBack();
        }
        else
        {
            Navigate(AppRouteId.NowPlaying);
        }
    }

    /// <summary>
    /// Toggles the now-playing queue side panel from the navigation rail. Below the queue overlay
    /// breakpoint it floats over the page; the narrow layout uses the now-playing sheet instead.
    /// </summary>
    private void ToggleQueue() => Queue.IsOpen = !Queue.IsOpen;

    // Makes sure the queue is visible before an action that operates on it (e.g. "Select all"). Only
    // the wide layout can dock the panel; on narrow layouts the queue lives in the now-playing sheet,
    // which the user opens themselves.
    private void EnsureQueueOpen()
    {
        if (!IsNarrow)
        {
            Queue.IsOpen = true;
        }
    }

    // Follow the active page so the shell's narrow back button reflects whether that page can consume
    // a back itself (a master-detail page with an open detail). Re-raise the affordance on every page
    // swap and subscribe to the new page so opening/collapsing its detail toggles the button live.
    partial void OnCurrentPageChanged(PageViewModelBase? oldValue, PageViewModelBase newValue)
    {
        AddressBar.SetPage(newValue);

        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnCurrentPageTitleChanged;
        }

        if (oldValue is IInPageBackHandler or IInPageDetailState or INavigationParameterSource)
        {
            oldValue.PropertyChanged -= OnCurrentPageBackStateChanged;
        }

        newValue.PropertyChanged += OnCurrentPageTitleChanged;

        if (newValue is IInPageBackHandler or IInPageDetailState or INavigationParameterSource)
        {
            newValue.PropertyChanged += OnCurrentPageBackStateChanged;
        }

        OnPropertyChanged(nameof(CanNavigateBack));
        OnPropertyChanged(nameof(ShowNarrowBackButton));
        GoBackCommand.NotifyCanExecuteChanged();
        NotifyChromeVisibilityChanged();
        UpdateMediaPresentation();
    }

    private void OnCurrentPageTitleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PageViewModelBase.Title))
        {
            OnPropertyChanged(nameof(WindowPageTitle));
        }
        else if (e.PropertyName == nameof(PhotoViewerPageViewModel.AreControlsVisible))
        {
            OnPropertyChanged(nameof(IsSystemBarHidden));
        }
    }

    private void OnCurrentPageBackStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(INavigationParameterSource.NavigationParameter)
            && sender is INavigationParameterSource source)
        {
            // The page moved to something else on its own (the video player picking up the next
            // video). The location follows it in place so the address stays copyable at any moment,
            // while the entry the page was opened on is rewritten rather than added to.
            currentParameter = source.NavigationParameter;
            SyncHistory(HistorySync.Replaced);
            return;
        }

        if (e.PropertyName == nameof(IInPageDetailState.DetailKey))
        {
            // The open detail is part of the shell's location even where it is not a back step (the
            // wide two-pane layout), so the address follows the selection either way.
            SyncHistory(HistorySync.StateChanged);
            return;
        }

        if (e.PropertyName == nameof(IInPageBackHandler.CanHandleBack))
        {
            OnPropertyChanged(nameof(CanNavigateBack));
            OnPropertyChanged(nameof(ShowNarrowBackButton));
            GoBackCommand.NotifyCanExecuteChanged();
            // A library master-detail page opening/collapsing its inline detail also toggles the
            // narrow tab strip and the pager swipe: both step aside while the detail owns the
            // single pane.
            OnPropertyChanged(nameof(ShowLibraryTabs));
            LibraryPager.CanSwipe = !IsInPageDetailOpen;
        }
    }

    // Raises every property derived from the back stack after it is pushed/popped/trimmed, so the
    // shell's back affordances (CanGoBack and the narrow back button) refresh together.
    private void NotifyBackAffordanceChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanNavigateBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(ShowNarrowBackButton));
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    // Remove routes whose presentation is replaced during a layout switch.
    private void RemoveRouteHistory(AppRouteId routeId)
    {
        var trimmed = TrimRouteEntries(backStack, routeId);
        trimmed |= TrimRouteEntries(forwardStack, routeId);

        if (trimmed)
        {
            NotifyBackAffordanceChanged();
        }
    }

    private static bool TrimRouteEntries(Stack<(AppRouteId Id, object? Parameter, PageViewModelBase? Page)> stack, AppRouteId routeId)
    {
        if (!stack.Any(entry => entry.Id == routeId))
        {
            return false;
        }

        // A Stack enumerates top-first, so reverse the kept entries before rebuilding it.
        var kept = stack.Where(entry => entry.Id != routeId).Reverse().ToList();
        stack.Clear();
        foreach (var entry in kept)
        {
            stack.Push(entry);
        }

        return true;
    }

    private void OnNavigationRequested(AppRouteId routeId)
    {
        // While the narrow layout's pager is showing, the library tabs move the pager instead of
        // navigating: the sections are already live side by side, so switching is a slide rather
        // than a rebuilt page with its own history entry.
        if (ShowLibraryPager && LibraryPager.Contains(routeId))
        {
            LibraryPager.SelectRoute(routeId);
            return;
        }

        Navigate(routeId);
    }
}

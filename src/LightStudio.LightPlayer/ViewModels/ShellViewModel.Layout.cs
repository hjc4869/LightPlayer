using System;
using Avalonia;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.ViewModels.Pages;

namespace LightStudio.LightPlayer.ViewModels;

public partial class ShellViewModel
{
    // Below this shell width the shell switches to the narrow (mobile) adaptive layout: the
    // navigation rail is replaced by a top bar plus bottom navigation, and the now-playing queue is
    // presented as a full navigation page instead of a docked side panel.
    public const double NarrowWidthThreshold = 530d;
    private const double QueueOverlayWidthThreshold = 1100d;
    private const double SplitViewCompactInlineThreshold = 1750d;

    // Whether the docked queue side panel was open when the shell last narrowed. The narrow layout
    // has no room for it, so it is closed on the way in and re-docked on the way back out.
    private bool queueWasOpenWhenWide;

    private bool isAppleChromeEnabled;
    private double viewportWidth;
    private double viewportHeight;

    // Whether the shell is currently narrower than NarrowWidthThreshold. Drives the narrow/wide
    // adaptive layout switch and whether opening the queue docks a side panel or navigates to a page.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLibraryTabs))]
    [NotifyPropertyChangedFor(nameof(ShowLibraryPager))]
    [NotifyPropertyChangedFor(nameof(RoutedPage))]
    [NotifyPropertyChangedFor(nameof(NavRailCompactWidth))]
    [NotifyPropertyChangedFor(nameof(IsNavPaneVisible))]
    [NotifyPropertyChangedFor(nameof(IsNarrowChromeVisible))]
    [NotifyPropertyChangedFor(nameof(ShowNarrowTopBar))]
    [NotifyPropertyChangedFor(nameof(ShowNarrowBackButton))]
    [NotifyPropertyChangedFor(nameof(ShowPlaybackBar))]
    private bool isNarrow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SafeAreaPadding))]
    [NotifyPropertyChangedFor(nameof(SafeAreaBackgroundMargin))]
    [NotifyPropertyChangedFor(nameof(SafeAreaContentMargin))]
    [NotifyPropertyChangedFor(nameof(SafeAreaOutsetMargin))]
    [NotifyPropertyChangedFor(nameof(QueueSafeAreaContentMargin))]
    [NotifyPropertyChangedFor(nameof(BottomNavSafeAreaPadding))]
    [NotifyPropertyChangedFor(nameof(BottomNavSafeAreaMargin))]
    [NotifyPropertyChangedFor(nameof(BottomNavItemPadding))]
    [NotifyPropertyChangedFor(nameof(BottomNavItemMargin))]
    [NotifyPropertyChangedFor(nameof(MediaSafeAreaInsets))]
    [NotifyPropertyChangedFor(nameof(VideoSheetMargin))]
    private Thickness deviceSafeAreaPadding;

    // The regions the platform reserves around the shell: window controls (iPadOS), the band for
    // vertical bars, occlusions, and divisions (iOS).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceWindowControls))]
    [NotifyPropertyChangedFor(nameof(WindowControlsInset))]
    [NotifyPropertyChangedFor(nameof(NavWindowControlsHeight))]
    [NotifyPropertyChangedFor(nameof(NarrowTopBarMargin))]
    [NotifyPropertyChangedFor(nameof(UsesVerticalToolbar))]
    [NotifyPropertyChangedFor(nameof(UsesVerticalTabBar))]
    [NotifyPropertyChangedFor(nameof(ShowNarrowTopBar))]
    [NotifyPropertyChangedFor(nameof(ShowBottomChromeFade))]
    [NotifyPropertyChangedFor(nameof(ShowHorizontalToolbarControls))]
    [NotifyPropertyChangedFor(nameof(ShowToolbarTitle))]
    [NotifyPropertyChangedFor(nameof(OmitsToolbarBand))]
    [NotifyPropertyChangedFor(nameof(OmitsToolbarTitle))]
    [NotifyPropertyChangedFor(nameof(ShowToolbarBand))]
    private DeviceRegions deviceRegions = DeviceRegions.Empty;

    /// <summary>The system window controls over the top-left corner where the platform measures them (iPadOS).</summary>
    public Thickness DeviceWindowControls => DeviceRegions.WindowControls;

    // Touch heads keep the shell inside the safe area; their pictures cover the window on their own.
    public Thickness SafeAreaPadding =>
        VideoSheet.IsFullScreen && !PlatformServices.UsesTouchChrome ? default : DeviceSafeAreaPadding;

    public Thickness SafeAreaBackgroundMargin => new(
        -SafeAreaPadding.Left, -SafeAreaPadding.Top, 0, -SafeAreaPadding.Bottom);

    public Thickness SafeAreaContentMargin => new(SafeAreaPadding.Left, 0, 0, 0);

    public Thickness SafeAreaOutsetMargin => new(
        -SafeAreaPadding.Left, -SafeAreaPadding.Top, -SafeAreaPadding.Right, -SafeAreaPadding.Bottom);

    public Thickness QueueSafeAreaContentMargin => new(0, 0, SafeAreaPadding.Right, 0);

    /// <summary>
    /// The safe area insets the photo and video views keep their controls within while their picture
    /// covers the window, which it does on touch heads.
    /// </summary>
    public Thickness MediaSafeAreaInsets => PlatformServices.UsesTouchChrome ? DeviceSafeAreaPadding : default;

    /// <summary>The margin that lets the video sheet cover the bands beside the safe area on touch heads.</summary>
    public Thickness VideoSheetMargin => PlatformServices.UsesTouchChrome ? SafeAreaOutsetMargin : default;

    /// <summary>
    /// Whether the status bar stands down with the controls of the photo or video covering the window,
    /// on touch heads.
    /// </summary>
    public bool IsSystemBarHidden =>
        PlatformServices.UsesTouchChrome && !IsChromeVisible &&
        (VideoSheet.IsShellChromeHidden
            ? VideoSheet.Content is { AreControlsVisible: false }
            : (backPresentation?.To ?? CurrentPage) is PhotoViewerPageViewModel { AreControlsVisible: false });

    public Thickness BottomNavSafeAreaPadding => new(
        DeviceSafeAreaPadding.Left, 0, DeviceSafeAreaPadding.Right, DeviceSafeAreaPadding.Bottom);

    public Thickness BottomNavSafeAreaMargin => new(
        -DeviceSafeAreaPadding.Left, 0, -DeviceSafeAreaPadding.Right, -DeviceSafeAreaPadding.Bottom);

    // A docked bar on iOS shares its bottom spacing with the home indicator's band; the floating bar
    // of the Apple chrome keeps clear of the band instead.
    private double BottomNavItemBottomSpacing => OperatingSystem.IsIOS() && !isAppleChromeEnabled
        ? Math.Max(0, 6 - DeviceSafeAreaPadding.Bottom)
        : 6;

    public Thickness BottomNavItemPadding => new(0, 6, 0, BottomNavItemBottomSpacing);

    public Thickness BottomNavItemMargin => new(2, 6, 2, BottomNavItemBottomSpacing);

    // Keep these widths linked to PhotoViewerPageView.GetBackPreviewMargin.
    /// <summary>Compact navigation-rail width for the wide layout; collapses to 0 in the narrow layout.</summary>
    public double NavRailCompactWidth => IsNarrow || !IsChromeVisible ? 0d : NavRailWidth;

    /// <summary>
    /// Width of the collapsed navigation rail. The touch sidebar's rail centers its 48-DIP entry capsules
    /// and the sidebar button over them.
    /// </summary>
    public double NavRailWidth => IsAppleLayout && PlatformServices.UsesTouchChrome ? AppleTouchRailWidth : 56d;

    public const double AppleTouchRailWidth = 72d;

    /// <summary>Whether the Apple layout's sidebar collapses to a rail of its entries rather than away entirely.</summary>
    public bool HasSidebarRail =>
        IsAppleLayout && Navigation.DisplayMode is SplitViewDisplayMode.CompactOverlay or SplitViewDisplayMode.CompactInline;

    /// <summary>Width of the expanded navigation pane, collapsed while another surface owns it.</summary>
    public double NavPaneOpenWidth => IsChromeVisible ? (IsAppleLayout ? SidebarWidth : 320d) : 0d;

    public const double AppleSidebarWidth = 220d;

    /// <summary>
    /// The Apple layout's sidebar width. Touch chrome follows the iPadOS sidebar column, which takes
    /// up to 320 DIPs and narrows with the shell.
    /// </summary>
    public double SidebarWidth => PlatformServices.UsesTouchChrome
        ? Math.Clamp(Math.Round(viewportWidth * 0.3), 260d, 320d)
        : AppleSidebarWidth;

    // The Apple layout's docked queue matches its sidebar.
    private double QueuePinnedWidth => IsAppleLayout ? SidebarWidth : QueuePaneViewModel.DefaultWidth;

    // Clears the native macOS window controls over the shell's top-left corner.
    private const double WindowControlsWidth = 80d;

    /// <summary>
    /// Height of the Apple layout's toolbar. Touch chrome leaves room for 48-DIP glass buttons, as
    /// UIKit bars do.
    /// </summary>
    public static double AppleToolbarHeight => PlatformServices.UsesTouchChrome ? 60d : 52d;

    /// <summary>
    /// Whether the wide layout takes its Apple form: a sidebar with a toolbar over the page, and the
    /// playback bar floating over the page bottom. See <see cref="IThemeService.IsAppleChromeEnabled"/>.
    /// </summary>
    public bool IsAppleLayout => isAppleChromeEnabled && !IsNarrow;

    /// <summary>Whether the Apple layout's sidebar stays expanded, as macOS and iPadOS sidebars do.</summary>
    public bool IsSidebarPinned => IsAppleLayout;

    public bool UseCustomWindowControls => PlatformServices.SupportsClientSideWindowControls && isAppleChromeEnabled;

    /// <summary>
    /// Whether the window's title bar is merged into the shell, leaving the window controls over the
    /// sidebar. Video and photo views clear <see cref="WindowControlsInset"/> while they cover it.
    /// </summary>
    public bool ExtendsIntoTitleBar => (IsSidebarPinned && OperatingSystem.IsMacOS()) || UseCustomWindowControls;

    /// <summary>
    /// Space the window controls take at the shell's top-left corner. Desktop hides them in full
    /// screen; iPadOS keeps them over the window whatever the shell shows.
    /// </summary>
    public Thickness WindowControlsInset => ExtendsIntoTitleBar
        ? (VideoSheet.IsFullScreen ? default : new Thickness(UseCustomWindowControls ? 104d : WindowControlsWidth, 0, 0, 0))
        : new Thickness(DeviceWindowControls.Left, 0, 0, 0);

    /// <summary>The narrow top bar's margin, clear of the window controls.</summary>
    public Thickness NarrowTopBarMargin => new(8 + WindowControlsInset.Left, 0, 8, 0);

    /// <summary>
    /// Height the navigation pane leaves clear above its entries for the window controls and, on touch
    /// heads, for the sidebar button: atop a rail below the window controls or the rounded corner, or level
    /// with the toolbar's row unless that row shares a corner status bar's row above the pane.
    /// </summary>
    public double NavWindowControlsHeight =>
        HasSidebarRail ? DeviceWindowControls.Top + AppleToolbarHeight :
        ExtendsIntoTitleBar || DeviceWindowControls.Top > 0 ||
        (IsAppleLayout && PlatformServices.UsesTouchChrome && DeviceRegions.HorizontalBar.Height <= 0)
            ? AppleToolbarHeight
            : 0;

    /// <summary>
    /// Whether the shell offers the back affordance itself (the narrow top bar or the Apple toolbar),
    /// so pages leave out their own back buttons.
    /// </summary>
    public bool HasShellBackButton => IsNarrow || IsAppleLayout;

    /// <summary>Whether the Apple layout's toolbar is shown over the page.</summary>
    public bool ShowAppleTopBar => IsAppleLayout && IsChromeVisible;

    /// <summary>
    /// Whether the Apple layout's toolbar buttons stand in a vertical bar in the band the system
    /// offers beside the safe area, leaving the page title in the toolbar.
    /// </summary>
    public bool UsesVerticalToolbar => ShowAppleTopBar && DeviceRegions.VerticalBarEdge is not null;

    /// <summary>Whether the toolbar shows its buttons in a row.</summary>
    public bool ShowHorizontalToolbarControls => ShowAppleTopBar && !UsesVerticalToolbar;

    /// <summary>
    /// Whether the toolbar leaves its band over the page out: beside a sidebar rail, which holds the
    /// sidebar button, and a vertical bar's band, which holds its buttons, the band would hold only the title.
    /// </summary>
    public bool OmitsToolbarBand => HasSidebarRail && DeviceRegions.VerticalBarEdge is not null;

    /// <summary>Whether the toolbar's band shows over the page.</summary>
    public bool ShowToolbarBand => ShowAppleTopBar && !OmitsToolbarBand;

    /// <summary>
    /// Whether the toolbar leaves the page title out where it would take room of its own: with the band,
    /// or beside a corner status bar, whose row takes the buttons and leaves the title a row below. A
    /// go-up button then offers the title's folder path menu.
    /// </summary>
    public bool OmitsToolbarTitle => OmitsToolbarBand ||
        (IsAppleLayout && PlatformServices.UsesTouchChrome && DeviceRegions is { VerticalBarEdge: null, HorizontalBar.Height: > 0 });

    /// <summary>
    /// Whether the shell offers the button that shows and hides the sidebar, as iPadOS split views do. It
    /// tops a rail's column and stays there as the sidebar opens; where the sidebar slides away entirely, it
    /// stands at the start of the toolbar and at the open sidebar's top-right corner, level with the toolbar's row.
    /// </summary>
    public bool ShowSidebarToggle => ShowAppleTopBar && PlatformServices.UsesTouchChrome;

    /// <summary>Whether the toolbar's row starts with the sidebar button, for a sidebar that slides away entirely.</summary>
    public bool ShowToolbarSidebarToggle => ShowSidebarToggle && !HasSidebarRail;

    /// <summary>Whether the toolbar shows the page title.</summary>
    public bool ShowToolbarTitle => !OmitsToolbarTitle;

    /// <summary>Whether the playback bar is docked below the shell.</summary>
    public bool ShowDockedPlaybackBar => ShowPlaybackBar && !IsAppleLayout;

    /// <summary>Whether the playback bar floats over the bottom of the page.</summary>
    public bool ShowFloatingPlaybackBar => ShowPlaybackBar && IsAppleLayout;

    /// <summary>
    /// Whether the narrow layout's tab bar and now-playing card float over the page, as iOS bars do,
    /// rather than standing below it.
    /// </summary>
    public bool ShowFloatingNarrowChrome => IsNarrowChromeVisible && isAppleChromeEnabled && PlatformServices.UsesTouchChrome;

    /// <summary>
    /// Whether the narrow layout's floating tab bar stands in the band the system offers vertical bars
    /// beside the safe area, such as the iPhone Duo's status bar rail, instead of below the page.
    /// </summary>
    public bool UsesVerticalTabBar =>
        IsNarrow && isAppleChromeEnabled && PlatformServices.UsesTouchChrome && DeviceRegions.VerticalBarEdge is not null;

    /// <summary>
    /// Whether the narrow layout's top bar is shown. Beside a vertical tab bar the page takes its height,
    /// and its buttons stand in the tab bar's band.
    /// </summary>
    public bool ShowNarrowTopBar => IsNarrowChromeVisible && !UsesVerticalTabBar;

    /// <summary>
    /// Whether the page fades out toward the bottom edge, under the chrome floating there. Beside a vertical
    /// tab bar only the compact now-playing card floats there.
    /// </summary>
    public bool ShowBottomChromeFade => ShowFloatingPlaybackBar ||
        (ShowFloatingNarrowChrome && (!UsesVerticalTabBar || NowPlayingSheet.IsAvailable));

    /// <summary>Whether the page is laid out above the compact now-playing card rather than running under it.</summary>
    public bool ReservesNowPlayingSheetSpace => NowPlayingSheet.IsAvailable && !ShowFloatingNarrowChrome;

    /// <summary>
    /// Whether the shell's navigation chrome is visible. A photo owns the page surface outright,
    /// while a maximized video owns the whole window; either can remain active behind the other.
    /// </summary>
    public bool IsChromeVisible =>
        (backPresentation?.To ?? CurrentPage) is not PhotoViewerPageViewModel && !VideoSheet.IsShellChromeHidden;

    /// <summary>Whether the wide layout's navigation rail is shown.</summary>
    public bool IsNavPaneVisible => !IsNarrow && IsChromeVisible;

    /// <summary>
    /// The Settings page whose sections the Apple layout's sidebar lists in place of the destinations
    /// while the page is open, or null.
    /// </summary>
    public SettingsPageViewModel? SettingsSidebar => UsesSettingsSidebar ? CurrentPage as SettingsPageViewModel : null;

    // Whether a Settings page in the shell hands its section list to the sidebar.
    private bool UsesSettingsSidebar => IsAppleLayout && !UsesSettingsSheet;

    /// <summary>Whether the navigation pane shows its destinations and status rows.</summary>
    public bool ShowNavEntries => IsNavPaneVisible && SettingsSidebar is null;

    /// <summary>
    /// Whether the page stands on the grouped list background, as Settings does with touch chrome
    /// in the Apple UI style.
    /// </summary>
    public bool UsesGroupedPage =>
        PlatformServices.UsesTouchChrome && isAppleChromeEnabled && CurrentPage is SettingsPageViewModel;

    /// <summary>Whether the narrow layout's top bar and bottom navigation are shown.</summary>
    public bool IsNarrowChromeVisible => IsNarrow && IsChromeVisible;

    /// <summary>
    /// Whether the docked playback bar is shown. The narrow layout presents playback through the
    /// now-playing sheet instead, so the bar is wide-layout only.
    /// </summary>
    public bool ShowPlaybackBar =>
        !IsNarrow && IsChromeVisible && !VideoSheet.IsActive && PlaybackBar.HasItem;

    // Keep the active page's narrow flag in step with the shell as the viewport crosses the narrow
    // breakpoint in place, so its content insets and wide-only chrome (e.g. the songs column header)
    // follow the resize. Newly navigated pages are synced in ShowPage instead.
    partial void OnIsNarrowChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChooseVideoPresentation));
        if (CurrentPage is not null)
        {
            CurrentPage.IsNarrow = value;
        }

        // The video sheet is layered outside the routed content, so it never passes through
        // ShowPage and has to be told about the layout itself.
        if (VideoSheet.Content is { } player)
        {
            player.IsNarrow = value;
        }

        // Tell the queue which of its two presentations is live: the docked side panel on wide
        // layouts, the now-playing sheet's "Up next" page on narrow ones. Both are instantiated at
        // once, so the shared view model uses this to address the one actually on screen.
        Queue.IsSheetHosted = value;

        // The library sections swap presentation with the layout. Entering narrow hands the current
        // library page to the pager -- the very same instance, so the user stays exactly where they
        // were -- and leaving narrow takes it back as a plain routed page, dropping the neighboring
        // sections the pager had built alongside it.
        if (value)
        {
            if (IsLibrarySection && CurrentPage is not null)
            {
                LibraryPager.Adopt(currentRouteId, CurrentPage);
            }
        }
        else
        {
            LibraryPager.Release(currentRouteId);
        }

        UpdateNowPlayingPresentation();
    }

    // The sheet exists only on the narrow layout, and only while there is something to play; the
    // wide layout uses the docked playback bar and the Now Playing page instead.
    private void UpdateNowPlayingPresentation()
    {
        NowPlayingSheet.IsAvailable =
            IsNarrow && IsChromeVisible && !VideoSheet.IsActive && PlaybackBar.HasItem;
        OnPropertyChanged(nameof(ShowPlaybackBar));
        OnPropertyChanged(nameof(ShowDockedPlaybackBar));
        OnPropertyChanged(nameof(ShowFloatingPlaybackBar));
        OnPropertyChanged(nameof(ShowFloatingNarrowChrome));
        OnPropertyChanged(nameof(ShowBottomChromeFade));
        OnPropertyChanged(nameof(ReservesNowPlayingSheetSpace));
    }

    private void NotifyChromeVisibilityChanged()
    {
        OnPropertyChanged(nameof(IsChromeVisible));
        OnPropertyChanged(nameof(IsSystemBarHidden));
        OnPropertyChanged(nameof(NavRailCompactWidth));
        OnPropertyChanged(nameof(NavPaneOpenWidth));
        OnPropertyChanged(nameof(IsNavPaneVisible));
        OnPropertyChanged(nameof(IsNarrowChromeVisible));
        OnPropertyChanged(nameof(ShowNarrowTopBar));
        NotifyAppleToolbarChanged();
        OnPropertyChanged(nameof(ShowNavEntries));
        OnPropertyChanged(nameof(UsesGroupedPage));
        UpdateNowPlayingPresentation();
    }

    private void OnBackdropStyleChanged()
    {
        if (isAppleChromeEnabled != themeService.IsAppleChromeEnabled)
        {
            isAppleChromeEnabled = !isAppleChromeEnabled;
            OnShellLayoutChanged();
            UpdateSettingsPresentation(showSheet: true);
        }
    }

    private void NotifyAppleToolbarChanged()
    {
        OnPropertyChanged(nameof(ShowAppleTopBar));
        OnPropertyChanged(nameof(UsesVerticalToolbar));
        OnPropertyChanged(nameof(ShowHorizontalToolbarControls));
        OnPropertyChanged(nameof(ShowSidebarToggle));
        OnPropertyChanged(nameof(ShowToolbarSidebarToggle));
        OnPropertyChanged(nameof(ShowToolbarTitle));
        OnPropertyChanged(nameof(ShowToolbarBand));
    }

    // The Apple layout follows both the Apple UI style preference and the narrow breakpoint.
    private void OnShellLayoutChanged()
    {
        OnPropertyChanged(nameof(IsAppleLayout));
        OnPropertyChanged(nameof(IsSidebarPinned));
        OnPropertyChanged(nameof(UseCustomWindowControls));
        OnPropertyChanged(nameof(ExtendsIntoTitleBar));
        OnPropertyChanged(nameof(WindowControlsInset));
        OnPropertyChanged(nameof(NarrowTopBarMargin));
        OnPropertyChanged(nameof(NavWindowControlsHeight));
        OnPropertyChanged(nameof(HasShellBackButton));
        OnPropertyChanged(nameof(NavPaneOpenWidth));
        OnPropertyChanged(nameof(NavRailWidth));
        OnPropertyChanged(nameof(NavRailCompactWidth));
        OnPropertyChanged(nameof(HasSidebarRail));
        OnPropertyChanged(nameof(OmitsToolbarBand));
        OnPropertyChanged(nameof(OmitsToolbarTitle));
        NotifyAppleToolbarChanged();
        OnPropertyChanged(nameof(ShowDockedPlaybackBar));
        OnPropertyChanged(nameof(ShowFloatingPlaybackBar));
        OnPropertyChanged(nameof(ShowFloatingNarrowChrome));
        OnPropertyChanged(nameof(UsesVerticalTabBar));
        OnPropertyChanged(nameof(ShowNarrowTopBar));
        OnPropertyChanged(nameof(ShowBottomChromeFade));
        OnPropertyChanged(nameof(ReservesNowPlayingSheetSpace));
        OnPropertyChanged(nameof(BottomNavItemPadding));
        OnPropertyChanged(nameof(BottomNavItemMargin));
        Queue.PinnedWidth = QueuePinnedWidth;
        UpdateNavigationMode();
        if (CurrentPage is not null)
        {
            CurrentPage.HasShellBackButton = HasShellBackButton;
            CurrentPage.HasShellPathMenu = isAppleChromeEnabled;
        }

        if (CurrentPage is SettingsPageViewModel settings)
        {
            settings.IsSidebarLayout = UsesSettingsSidebar;
        }

        OnPropertyChanged(nameof(SettingsSidebar));
        OnPropertyChanged(nameof(ShowNavEntries));
    }

    private void UpdateNavigationMode()
    {
        var previous = Navigation.DisplayMode;
        ApplyNavigationMode();
        if (Navigation.DisplayMode != previous)
        {
            OnPropertyChanged(nameof(HasSidebarRail));
            OnPropertyChanged(nameof(ShowToolbarSidebarToggle));
            OnPropertyChanged(nameof(NavWindowControlsHeight));
            OnPropertyChanged(nameof(OmitsToolbarBand));
            OnPropertyChanged(nameof(OmitsToolbarTitle));
            OnPropertyChanged(nameof(ShowToolbarBand));
            OnPropertyChanged(nameof(ShowToolbarTitle));
        }
    }

    // The Apple layout keeps its sidebar expanded; every other layout collapses it to the rail,
    // docking it inline only on very wide shells.
    private void ApplyNavigationMode()
    {
        // Touch heads slide the sidebar over the page, closed to begin with: from a rail of its entries
        // while the shell is wider than tall, and from the edge in portrait, as an iPadOS split view does.
        if (IsAppleLayout && PlatformServices.UsesTouchChrome)
        {
            var mode = viewportHeight > viewportWidth ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.CompactOverlay;
            if (Navigation.DisplayMode != mode)
            {
                Navigation.DisplayMode = mode;
                Navigation.IsExpanded = false;
            }

            return;
        }

        if (IsSidebarPinned)
        {
            Navigation.DisplayMode = SplitViewDisplayMode.Inline;
            Navigation.IsExpanded = true;
            return;
        }

        bool wasPinned = Navigation.DisplayMode == SplitViewDisplayMode.Inline;
        Navigation.DisplayMode = viewportWidth >= SplitViewCompactInlineThreshold
            ? SplitViewDisplayMode.CompactInline
            : SplitViewDisplayMode.CompactOverlay;
        if (wasPinned)
        {
            Navigation.IsExpanded = false;
        }
    }

    /// <summary>
    /// Reports the current shell width so the shell can adapt as the window resizes. Crossing
    /// <see cref="NarrowWidthThreshold"/> swaps the now-playing presentation between the wide
    /// layout's docked playback bar plus queue side panel and the narrow layout's bottom sheet,
    /// carrying the user's current surface across the switch.
    /// </summary>
    public void SetViewportSize(Size size)
    {
        viewportHeight = size.Height;
        SetViewportWidth(size.Width);
    }

    public void SetViewportWidth(double width)
    {
        if (width <= 0)
        {
            return;
        }

        viewportWidth = width;
        if (PlatformServices.UsesTouchChrome)
        {
            OnPropertyChanged(nameof(SidebarWidth));
            OnPropertyChanged(nameof(NavPaneOpenWidth));
            Queue.PinnedWidth = QueuePinnedWidth;
        }

        UpdateNavigationMode();
        Queue.IsOverlayMode = width < QueueOverlayWidthThreshold;

        var narrow = width < NarrowWidthThreshold;
        if (narrow == IsNarrow)
        {
            UpdateSettingsSheetLayout();
            return;
        }

        // Resizing is not navigation: the switch rearranges surfaces (the now-playing page becomes
        // the sheet and back) rather than moving the user, so the host history records the result in
        // place instead of gaining or consuming entries.
        SuspendHistorySync(() => ApplyViewportWidth(narrow));
        SyncHistory(HistorySync.Rearranged);
    }

    private void ApplyViewportWidth(bool narrow)
    {
        // Sample the sheet before the layout flag flips: assigning IsNarrow immediately clears the
        // sheet's availability (it is narrow-only), which in turn collapses it, so the wide branch
        // below could otherwise never tell that the user was sitting on the now-playing surface.
        var sheetWasOpen = NowPlayingSheet.IsExpanded;

        IsNarrow = narrow;
        OnShellLayoutChanged();

        // Settings changes places with its sheet. Under the now-playing surface, which becomes the
        // page shown next, its page steps aside instead.
        UpdateSettingsPresentation(showSheet: !sheetWasOpen);

        if (narrow)
        {
            // Entering narrow: the navigation rail is replaced by the bottom navigation, so collapse
            // the expandable drawer that exists only on the wide layout.
            Navigation.IsExpanded = false;

            // The Now Playing page becomes the bottom sheet: pop the page and open the sheet in its
            // place, then strip the route from history so a back gesture cannot resurrect the wide
            // three-column layout inside the narrow shell.
            if (currentRouteId == AppRouteId.NowPlaying && CanGoBack)
            {
                GoBack();

                // With nothing playing there is no sheet to open; the user simply lands back on the
                // page they came from.
                NowPlayingSheet.IsExpanded = PlaybackBar.HasItem;
            }

            RemoveRouteHistory(AppRouteId.NowPlaying);

            // A docked side panel would crowd the content, so close it and remember that it was
            // open; growing back past the breakpoint restores it. The queue itself stays reachable
            // meanwhile through the now-playing sheet's "Up next" page.
            queueWasOpenWhenWide = Queue.IsOpen;
            Queue.IsOpen = false;
        }
        else
        {
            // Leaving narrow: re-dock the side panel if the narrowing above is what closed it.
            if (queueWasOpenWhenWide)
            {
                queueWasOpenWhenWide = false;
                Queue.IsOpen = true;
            }

            // The sheet has no wide-layout counterpart, so an open one unfolds into the Now Playing
            // page it stands in for, keeping the user on the same surface across the layout switch.
            // Skipped when that page is already showing.
            if (sheetWasOpen && currentRouteId != AppRouteId.NowPlaying)
            {
                Navigate(AppRouteId.NowPlaying);
            }
        }
    }
}

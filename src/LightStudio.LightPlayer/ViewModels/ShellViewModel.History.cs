using System;
using Avalonia.Threading;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.ViewModels.Pages;

namespace LightStudio.LightPlayer.ViewModels;

public partial class ShellViewModel
{
    // Host-owned navigation history (the browser head's URL and back/forward buttons). Null on heads
    // that own their own lifetime, which keep using backStack/forwardStack directly.
    private readonly INavigationHistory? navigationHistory = PlatformServices.NavigationHistory;

    // Position in the host history and the furthest entry reached from it, so the shell's own
    // back/forward affordances follow the host rather than its internal stacks.
    private int historyIndex;
    private int historyMaxIndex;

    // Number of layered surfaces (in-page detail, expanded now-playing sheet, maximized video sheet)
    // the last history sync recorded. Comparing it with the current count turns an opened surface
    // into a pushed entry and a self-closed one into a host back step.
    private int lastOverlayDepth;
    private bool isApplyingHistory;
    private bool isHistorySuspended;

    // Set while a video sheet is being put back by a history entry that already addresses it, so its
    // arrival rewrites that entry instead of pushing one on top of it.
    private bool isRestoringVideoSheet;

    // A detail restored from a reloaded location lands once the page's items arrive, after the
    // restore itself has finished; the entry it belongs to already exists, so the first sync it
    // triggers updates that entry instead of adding one.
    private bool isRestoringInPageState;

    private AppRouteId GetInitialRouteId()
    {
        var routeId = appSettingsStore.RememberLastPage
            ? appSettingsStore.LastUsedRouteId
            : appSettingsStore.DefaultRouteId;
        return routesById.TryGetValue(routeId, out var route) && route.Kind == AppRouteKind.TopLevel
            ? routeId
            : AppRouteId.Home;
    }

    /// <summary>
    /// Opens the first page of the session. A location recorded by the host (the browser head's URL
    /// hash, restored across a page refresh) wins over the startup-page setting; anything else falls
    /// back to <see cref="GetInitialRouteId"/>.
    /// </summary>
    private void RestoreNavigation()
    {
        // The restore navigations rebuild a location the host already holds, so they must not add
        // entries of their own.
        isApplyingHistory = true;
        try
        {
            RestoreNavigationCore();
        }
        finally
        {
            isApplyingHistory = false;
        }

        if (navigationHistory is null)
        {
            return;
        }

        // Keep the index the host already carries (a refresh lands in the middle of a session's
        // history) so its earlier entries stay reachable, and record what was actually restored:
        // state that could not be reopened, such as the sheet, must not linger in the address.
        historyIndex = Math.Max(navigationHistory.CurrentIndex, 0);
        historyMaxIndex = historyIndex;
        lastOverlayDepth = OverlayDepth;
        navigationHistory.Replace(FormatCurrentLocation(), historyIndex);
        navigationHistory.LocationChanged += OnHistoryLocationChanged;
        NotifyBackAffordanceChanged();
    }

    private void RestoreNavigationCore()
    {
        if (!TryGetRestoredLocation(out var restored))
        {
            Navigate(GetInitialRouteId());
            return;
        }

        // Restored detail / search / now-playing locations are opened on top of the page they are
        // normally reached from, so Back leads somewhere instead of dead-ending.
        if (GetRestoreParentRouteId(restored) is { } parentRouteId)
        {
            Navigate(parentRouteId);
        }

        // A video is a sheet rather than a page now, so a location left by an older session is
        // reopened over the library it was started from instead of being navigated to.
        if (restored.RouteId == AppRouteId.VideoPlayer)
        {
            if (restored.Parameter is string videoPath)
            {
                _ = ReopenVideoAsync(
                    MediaReferenceUri.TryParse(videoPath, out var parsed)
                        ? parsed.Media
                        : MediaReference.Local(videoPath),
                    fromHistory: true);
            }

            return;
        }

        Navigate(restored.RouteId, restored.Parameter);
        ApplyInPageState(restored);
        isRestoringInPageState = restored.DetailKey is not null
            && (CurrentPage as IInPageDetailState)?.DetailKey is null;
    }

    private bool TryGetRestoredLocation(out NavigationLocation location)
    {
        location = new NavigationLocation(AppRouteId.Home);

        if (navigationHistory?.CurrentLocation is not { } text
            || !NavigationLocation.TryParse(text, out location)
            || !routesById.TryGetValue(location.RouteId, out var route))
        {
            return false;
        }

        // A detail route whose parameter did not survive would only produce a placeholder page.
        return route.Kind != AppRouteKind.Detail || location.Parameter is not null;
    }

    // The page a restored location should sit on top of, or null when it is a navigation-rail
    // destination and therefore already a valid root.
    private AppRouteId? GetRestoreParentRouteId(NavigationLocation location)
    {
        var routeId = location.RouteId;

        // A restored video folder is a rail destination, but not a root: it sits on the library root
        // so Back leads out of the folder chain rather than dead-ending inside it.
        if (routeId == AppRouteId.Videos)
        {
            return location.Parameter is string { Length: > 0 } ? AppRouteId.Videos : null;
        }

        if (routesById[routeId].NavigationSlot != AppNavigationSlot.None)
        {
            return null;
        }

        var parentRouteId = routeId switch
        {
            AppRouteId.AlbumDetail => AppRouteId.Albums,
            AppRouteId.ArtistDetail => AppRouteId.Artists,
            AppRouteId.PlaylistDetail => AppRouteId.Playlists,
            AppRouteId.VideoPlayer => AppRouteId.Videos,
            _ => GetInitialRouteId(),
        };

        return parentRouteId == routeId ? null : parentRouteId;
    }

    /// <summary>The shell location as it stands, including the surfaces layered over the page.</summary>
    private string FormatCurrentLocation() => new NavigationLocation(
        currentRouteId,
        currentParameter,
        (CurrentPage as IInPageDetailState)?.DetailKey,
        NowPlayingSheet.IsExpanded,
        IsVideoSheetAddressed ? CurrentVideoKey : null).Format();

    // The video on the sheet, addressed the way a video navigation parameter is, or null when there
    // is no session.
    private string? CurrentVideoKey =>
        VideoSheet.Content?.NavigationParameter is VideoPlaybackRequest { Video: { Value.Path: { Length: > 0 } path } video }
            ? MediaReferenceUri.Format(new MediaReference(video.SourceId, path))
            : null;

    // Whether the video sheet is part of the shell's location. Only the maximized card is: the
    // corner card plays beside the page rather than over it, and a picture handed to a window of its
    // own leaves the page in charge of the shell, so neither belongs in the address or answers a back.
    private bool IsVideoSheetAddressed => VideoSheet is { IsExpanded: true, IsPictureDetached: false };

    // Surfaces layered over the current page, each of which is one back step (and so one host
    // history entry): a master-detail page's open detail, the expanded now-playing sheet, and the
    // maximized video sheet.
    private int OverlayDepth => PageOverlayDepth + (IsVideoSheetAddressed ? 1 : 0);

    // The subset of those surfaces a page navigation collapses on its way to the new page; the video
    // sheet keeps playing across one, so it is not counted here.
    private int PageOverlayDepth =>
        (IsInPageDetailOpen ? 1 : 0) + (NowPlayingSheet.IsExpanded ? 1 : 0);

    private enum HistorySync
    {
        /// <summary>A page navigation: always a new entry.</summary>
        Navigated,

        /// <summary>A layered surface opened or closed, or the page changed in place.</summary>
        StateChanged,

        /// <summary>
        /// The page now addresses something else without the user navigating: the current entry is
        /// rewritten, so the address is shareable without the history growing an entry.
        /// </summary>
        Replaced,

        /// <summary>
        /// The shell rearranged itself without the user navigating (an adaptive layout switch): the
        /// current entry is rewritten, however many surfaces the rearrangement opened or closed.
        /// </summary>
        Rearranged,
    }

    // Runs a compound change (a page swap, a layout switch) as a single history unit: the states it
    // passes through on the way are not entries of their own.
    private void SuspendHistorySync(Action change)
    {
        var previous = isHistorySuspended;
        isHistorySuspended = true;
        try
        {
            change();
        }
        finally
        {
            isHistorySuspended = previous;
        }
    }

    /// <summary>
    /// Mirrors the shell's state into the host history. Opening a layered surface adds an entry so
    /// the host's back closes it; closing one from inside the app steps the host back instead of
    /// rewriting the entry, so its history never keeps a state the user can no longer return to.
    /// </summary>
    private void SyncHistory(HistorySync kind)
    {
        if (navigationHistory is null || isApplyingHistory || isHistorySuspended)
        {
            return;
        }

        var depth = OverlayDepth;
        var steps = lastOverlayDepth - depth;
        lastOverlayDepth = depth;

        if (isRestoringInPageState)
        {
            isRestoringInPageState = false;
            kind = kind == HistorySync.Navigated ? kind : HistorySync.Rearranged;
        }

        if (kind == HistorySync.Navigated || (kind == HistorySync.StateChanged && steps < 0))
        {
            historyIndex++;
            historyMaxIndex = historyIndex;
            navigationHistory.Push(FormatCurrentLocation(), historyIndex);
        }
        else if (kind == HistorySync.StateChanged && steps > 0 && historyIndex >= steps)
        {
            // The entries being left behind already describe the state the app is now in, so
            // applying them when the host reports the move is a no-op.
            navigationHistory.Go(-steps);
            return;
        }
        else
        {
            navigationHistory.Replace(FormatCurrentLocation(), historyIndex);
        }

        NotifyBackAffordanceChanged();
    }

    /// <summary>
    /// Applies the entry the host moved to. The location is the whole shell state, so applying it is
    /// idempotent: a move the app itself caused (closing a surface, which steps the host back)
    /// resolves to no visible change.
    /// </summary>
    private void OnHistoryLocationChanged(string? text, int index)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnHistoryLocationChanged(text, index));
            return;
        }

        var delta = index - historyIndex;
        if (delta == 0 || navigationHistory is null)
        {
            return;
        }

        // Surfaces that are not part of the location (a modal dialog) consume a back the way the
        // platform back gesture does, and the move is undone so the history entry they were opened
        // over stays current.
        if (delta < 0 && CloseOverlay())
        {
            navigationHistory.Go(-delta);
            return;
        }

        historyIndex = index;
        historyMaxIndex = Math.Max(historyMaxIndex, index);

        if (NavigationLocation.TryParse(text, out var target))
        {
            isApplyingHistory = true;
            try
            {
                ApplyLocation(target, isBack: delta < 0);
            }
            finally
            {
                isApplyingHistory = false;
                lastOverlayDepth = OverlayDepth;
            }
        }

        NotifyBackAffordanceChanged();
    }

    private void ApplyLocation(NavigationLocation target, bool isBack)
    {
        // Collapse first: the sheets are layered over the page, so they would otherwise cover
        // whatever the entry navigates to. The video sheet drops into its corner card and plays on;
        // only its close button ends the session.
        if (IsVideoSheetAddressed && target.VideoKey != CurrentVideoKey)
        {
            VideoSheet.IsExpanded = false;
        }

        if (NowPlayingSheet.IsExpanded && !target.IsSheetExpanded)
        {
            NowPlayingSheet.IsExpanded = false;
        }

        if (!target.SamePage(new NavigationLocation(currentRouteId, currentParameter)))
        {
            // Prefer the shell's own stacks so a returning browse page keeps its loaded items and
            // scroll position; rebuild from the route when the entry is not the adjacent one (a
            // multi-entry jump, or a session restored across a reload).
            if (isBack && backStack.Count > 0 && Addresses(backStack.Peek(), target))
            {
                GoBack();
            }
            else if (!isBack && forwardStack.Count > 0 && Addresses(forwardStack.Peek(), target))
            {
                GoForwardCore();
            }
            else
            {
                NavigateInternal(target.RouteId, target.Parameter, recordHistory: true);
            }
        }

        ApplyInPageState(target);
    }

    private void ApplyInPageState(NavigationLocation target)
    {
        (CurrentPage as IInPageDetailState)?.RestoreDetail(target.DetailKey);

        // The sheet only exists on the narrow layout while something is playing; a location that
        // outlived either is restored without it.
        if (target.IsSheetExpanded && NowPlayingSheet.IsAvailable)
        {
            NowPlayingSheet.IsExpanded = true;
        }

        if (target.VideoKey is { Length: > 0 } videoKey)
        {
            RestoreVideoSheet(videoKey);
        }
    }

    // Puts the video a location names back on the sheet, maximized: the session still on the sheet
    // when it is the same video, otherwise the file looked up again (a reload, or a step onto an
    // entry whose session was closed since). A video no longer in the library leaves the sheet shut.
    private void RestoreVideoSheet(string videoKey)
    {
        if (videoKey == CurrentVideoKey)
        {
            VideoSheet.ExpandCommand.Execute(null);
            return;
        }

        if (MediaReferenceUri.TryParse(videoKey, out var addressed))
        {
            _ = ReopenVideoAsync(addressed.Media, fromHistory: true);
        }
    }

    private bool Addresses((AppRouteId Id, object? Parameter, PageViewModelBase? Page) entry, NavigationLocation target) =>
        target.SamePage(new NavigationLocation(entry.Id, entry.Parameter));
}

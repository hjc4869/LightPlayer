using System;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.ViewModels.Pages;

namespace LightStudio.LightPlayer.ViewModels;

public partial class ShellViewModel
{
    // The widest a floating settings sheet becomes, on displays with room to spare.
    private const double SettingsSheetMaxWidth = 1000d;

    // The tallest a floating settings sheet becomes, unless three quarters of a taller window is more.
    private const double SettingsSheetMaxHeight = 760d;
    private const double SettingsSheetTallWindowShare = 0.75;

    /// <summary>Width of the section list beside the open section in a settings sheet.</summary>
    public const double SettingsSheetListWidth = 300d;

    /// <summary>
    /// Width from which Settings shows its section list and the open section side by side; the
    /// compact threshold of the page's master-detail view.
    /// </summary>
    public const double SettingsTwoPaneWidth = 680d;

    // The distance a floating sheet keeps from the window's edges.
    private const double SettingsSheetEdgeMargin = 24d;

    // The distance a floating sheet keeps from the bands beside the safe area, which hold system and shell bars.
    private const double SettingsSheetBandGap = 8d;

    // The shortest a floating sheet stands before it takes the whole window instead.
    private const double SettingsSheetMinimumFloatingHeight = 420d;

    /// <summary>
    /// Settings while it is presented in a sheet over the page, or null. See <see cref="UsesSettingsSheet"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsSheetOpen))]
    [NotifyPropertyChangedFor(nameof(CanNavigateBack))]
    private SettingsPageViewModel? settingsSheet;

    /// <summary>
    /// Whether the settings sheet floats over the page as a card, clear of the window's edges. It
    /// floats where a card within <see cref="SettingsSheetMargin"/> holds the section list beside
    /// the open section, and covers the whole window otherwise.
    /// </summary>
    [ObservableProperty]
    private bool isSettingsSheetFloating;

    /// <summary>The space a floating settings sheet keeps from the window's edges.</summary>
    [ObservableProperty]
    private Thickness settingsSheetMargin;

    /// <summary>The largest a floating settings sheet becomes within <see cref="SettingsSheetMargin"/>.</summary>
    [ObservableProperty]
    private Size settingsSheetMaxSize = new(SettingsSheetMaxWidth, SettingsSheetMaxHeight);

    /// <summary>
    /// Whether Settings opens in a sheet over the current page instead of as a page of its own: the
    /// Apple layout of touch heads, as iPadOS apps present their settings.
    /// </summary>
    public bool UsesSettingsSheet => IsAppleLayout && PlatformServices.UsesTouchChrome;

    public bool IsSettingsSheetOpen => SettingsSheet is not null;

    /// <summary>
    /// Whether the sheet is changing places with the Settings page for a layout switch, which happens
    /// at once rather than with the sheet's own motion.
    /// </summary>
    public bool IsSwappingSettingsPresentation { get; private set; }

    /// <summary>Closes the settings sheet, as its Done button does.</summary>
    public IRelayCommand CloseSettingsSheetCommand { get; }

    partial void OnDeviceSafeAreaPaddingChanged(Thickness value) => UpdateSettingsSheetLayout();

    // Opens the sheet over the current page, or shows the requested section in the open one.
    private void OpenSettingsSheet(AppRoute route, object? parameter)
    {
        if (SettingsSheet is { } open)
        {
            if (parameter is string sectionKey)
            {
                open.RestoreDetail(sectionKey);
            }

            return;
        }

        PresentSettingsSheet((SettingsPageViewModel)CreatePage(route, parameter));
    }

    private void PresentSettingsSheet(SettingsPageViewModel page)
    {
        Navigation.CollapseOverlay();
        page.IsSidebarLayout = false;
        page.OpensSectionBesideList = true;
        // The sheet's own bar offers the way back from an open section.
        page.HasShellBackButton = true;
        page.HasShellPathMenu = isAppleChromeEnabled;
        UpdateSettingsSheetLayout(page);
        SettingsSheet = page;
        GoBackCommand.NotifyCanExecuteChanged();
    }

    private void CloseSettingsSheet(bool dispose = true)
    {
        if (SettingsSheet is not { } page)
        {
            return;
        }

        SettingsSheet = null;
        GoBackCommand.NotifyCanExecuteChanged();
        if (dispose)
        {
            page.Dispose();
        }
    }

    /// <summary>
    /// Moves Settings between its page and its sheet when the layout that decides between them
    /// changes, as when a foldable display opens or closes or the Apple UI style is switched. The
    /// same page moves across, so the user stays in the section they had open. With
    /// <paramref name="showSheet"/> false a Settings page leaves without its sheet taking over.
    /// </summary>
    private void UpdateSettingsPresentation(bool showSheet)
    {
        OnPropertyChanged(nameof(UsesSettingsSheet));
        if (IsSwappingSettingsPresentation)
        {
            return;
        }

        IsSwappingSettingsPresentation = true;
        try
        {
            if (UsesSettingsSheet)
            {
                var page = currentRouteId == AppRouteId.Settings ? CurrentPage as SettingsPageViewModel : null;
                if (page is not null)
                {
                    LeaveSettingsPage(page, keep: showSheet);
                }

                // The sheet stands in for the route here, so back and forward must not reach a page of it.
                RemoveRouteHistory(AppRouteId.Settings);
                if (page is not null && showSheet)
                {
                    PresentSettingsSheet(page);
                }
            }
            else if (SettingsSheet is { } sheet)
            {
                CloseSettingsSheet(dispose: false);
                sheet.OpensSectionBesideList = false;
                sheet.IsSidebarLayout = UsesSettingsSidebar;
                NavigateInternal(AppRouteId.Settings, null, recordHistory: true, sheet);
            }
        }
        finally
        {
            IsSwappingSettingsPresentation = false;
        }

        UpdateSettingsSheetLayout();
    }

    // Shows the page Settings was opened from in its place, or Home when there is none. The Settings
    // page stays alive when the sheet is about to take it.
    private void LeaveSettingsPage(SettingsPageViewModel page, bool keep)
    {
        var entry = backStack.Count > 0
            ? backStack.Pop()
            : (Id: AppRouteId.Home, Parameter: (object?)null, Page: (PageViewModelBase?)null);
        var beneath = ResolvePage(routesById[entry.Id], entry.Parameter, entry.Page);
        ShowPage(entry.Id, entry.Parameter, beneath, isBack: true, retained: keep ? page : null, narrowRootTransition);
    }

    // Decides how the sheet stands in the window from the window's size and safe area, and how the
    // page in it, or about to be shown in it, lays out its sections.
    private void UpdateSettingsSheetLayout(SettingsPageViewModel? page = null)
    {
        page ??= SettingsSheet;
        var safe = DeviceSafeAreaPadding;
        double left = Math.Max(SettingsSheetEdgeMargin, safe.Left + SettingsSheetBandGap);
        double right = Math.Max(SettingsSheetEdgeMargin, safe.Right + SettingsSheetBandGap);

        // The sheet is centered between the top and bottom edges, clear of the taller band.
        double vertical = Math.Max(SettingsSheetEdgeMargin, Math.Max(safe.Top, safe.Bottom) + SettingsSheetBandGap);
        double width = viewportWidth - left - right;
        double height = viewportHeight - (2 * vertical);
        bool floating = UsesSettingsSheet &&
            width >= SettingsTwoPaneWidth && height >= SettingsSheetMinimumFloatingHeight;

        IsSettingsSheetFloating = floating;
        SettingsSheetMargin = floating ? new Thickness(left, vertical, right, vertical) : default;
        SettingsSheetMaxSize = new Size(
            SettingsSheetMaxWidth,
            Math.Max(SettingsSheetMaxHeight, Math.Round(viewportHeight * SettingsSheetTallWindowShare)));

        if (page is not null)
        {
            // Sections follow the room the sheet leaves them rather than the shell's width: beside
            // the list they take the narrow arrangement below the shell's own breakpoint, and on
            // their own they share the list's insets.
            double sheetWidth = floating
                ? Math.Min(width, SettingsSheetMaxWidth)
                : viewportWidth - safe.Left - safe.Right;
            page.IsNarrow = sheetWidth < SettingsTwoPaneWidth ||
                sheetWidth - SettingsSheetListWidth < NarrowWidthThreshold;
        }
    }
}

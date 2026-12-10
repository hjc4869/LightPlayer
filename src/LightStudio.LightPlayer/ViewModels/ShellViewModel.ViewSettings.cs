using System;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.ViewModels.Pages;

namespace LightStudio.LightPlayer.ViewModels;

public partial class ShellViewModel
{
    private ILibraryBrowsePageViewModel? activeBrowsePage;
    private LibraryItemKind? activeBrowseKind;
    private bool isSyncingViewSettings;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSortByTitle))]
    [NotifyPropertyChangedFor(nameof(IsSortByAlbumName))]
    [NotifyPropertyChangedFor(nameof(IsSortByArtistName))]
    [NotifyPropertyChangedFor(nameof(IsSortByGenre))]
    [NotifyPropertyChangedFor(nameof(IsSortByYear))]
    [NotifyPropertyChangedFor(nameof(IsSortByDateAdded))]
    [NotifyPropertyChangedFor(nameof(IsSortByDuration))]
    [NotifyPropertyChangedFor(nameof(IsSortByFileType))]
    [NotifyPropertyChangedFor(nameof(IsSortByFileSize))]
    private LibrarySortOption selectedSort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSortDescending))]
    private bool sortAscending = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLayoutGrid))]
    [NotifyPropertyChangedFor(nameof(IsLayoutList))]
    [NotifyPropertyChangedFor(nameof(IsLayoutFolders))]
    private LibraryLayoutMode selectedLayout;

    public bool IsSortDescending => !SortAscending;

    public bool IsSortByTitle => SelectedSort.Field == LibrarySortField.Title;

    public bool IsSortByAlbumName => SelectedSort.Field == LibrarySortField.AlbumName;

    public bool IsSortByArtistName => SelectedSort.Field == LibrarySortField.ArtistName;

    public bool IsSortByGenre => SelectedSort.Field == LibrarySortField.Genre;

    public bool IsSortByYear => SelectedSort.Field == LibrarySortField.Year;

    public bool IsSortByDateAdded => SelectedSort.Field == LibrarySortField.DateAdded;

    public bool IsSortByDuration => SelectedSort.Field == LibrarySortField.Duration;

    public bool IsSortByFileType => SelectedSort.Field == LibrarySortField.FileType;

    public bool IsSortByFileSize => SelectedSort.Field == LibrarySortField.FileSize;

    public bool CanSortItems => activeBrowsePage is not null;

    public bool CanSortByTitle => IsSortFieldVisible(LibrarySortField.Title);

    public bool CanSortByAlbumName => IsSortFieldVisible(LibrarySortField.AlbumName);

    public bool CanSortByArtistName => IsSortFieldVisible(LibrarySortField.ArtistName);

    public bool CanSortByGenre => IsSortFieldVisible(LibrarySortField.Genre);

    public bool CanSortByYear => IsSortFieldVisible(LibrarySortField.Year);

    public bool CanSortByDateAdded => IsSortFieldVisible(LibrarySortField.DateAdded);

    public bool CanSortByDuration => IsSortFieldVisible(LibrarySortField.Duration);

    public bool CanSortByFileType => IsSortFieldVisible(LibrarySortField.FileType);

    public bool CanSortByFileSize => IsSortFieldVisible(LibrarySortField.FileSize);

    private bool IsSortFieldVisible(LibrarySortField field) =>
        activeBrowseKind is null || LibraryViewSettings.SupportedSorts(activeBrowseKind.Value).Contains(field);

    /// <summary>Whether the active page offers the grid/list layout choice (albums and artists do).</summary>
    public bool CanChooseLayout => activeBrowseKind is LibraryItemKind.Album or LibraryItemKind.Artist;

    /// <summary>Whether the active page offers the flat/folder view choice.</summary>
    public bool CanChooseVideoLayout => activeBrowseKind is LibraryItemKind.Video or LibraryItemKind.Song;

    public bool IsLayoutGrid => SelectedLayout == LibraryLayoutMode.Grid;

    public bool IsLayoutList => SelectedLayout == LibraryLayoutMode.List;

    public bool IsLayoutFolders => SelectedLayout == LibraryLayoutMode.Folders;

    public bool CanChooseVideoPresentation => activeBrowsePage is MediaPageViewModel media && (IsNarrow || media.UsesNarrowLayout);

    public bool IsVideoNarrowGrid => activeBrowsePage is MediaPageViewModel { NarrowPresentation: LibraryItemPresentation.Grid };

    public bool IsVideoNarrowList => activeBrowsePage is MediaPageViewModel { NarrowPresentation: LibraryItemPresentation.List };

    private void SortByColumn(LibrarySortField field)
    {
        if (activeBrowseKind is null || !LibraryViewSettings.SupportedSorts(activeBrowseKind.Value).Contains(field))
        {
            return;
        }

        if (SelectedSort.Field == field)
        {
            SortAscending = !SortAscending;
        }
        else
        {
            SetSort(field);
        }
    }

    private void SetSort(LibrarySortField field)
    {
        var option = SortOptions.FirstOrDefault(o => o.Field == field);
        if (option is not null)
        {
            SelectedSort = option;
        }
    }

    private void ChangeMediaViewSettings(LibraryViewSettings settings)
    {
        if (activeBrowsePage is not MediaPageViewModel)
            return;

        isSyncingViewSettings = true;
        try
        {
            SelectedSort = SortOptions.First(option => option.Field == settings.Sort);
            SortAscending = settings.Ascending;
            GroupingEnabled = settings.GroupingEnabled;
            GroupBy = settings.GroupBy;
        }
        finally
        {
            isSyncingViewSettings = false;
        }

        PersistViewSettings();
    }

    private void SetActiveBrowsePage(ILibraryBrowsePageViewModel? browse)
    {
        if (activeBrowsePage is MediaPageViewModel previousMedia)
        {
            previousMedia.PropertyChanged -= OnActiveMediaPagePropertyChanged;
        }

        activeBrowsePage = browse;
        activeBrowseKind = browse?.Kind;

        if (browse is MediaPageViewModel activeMedia)
        {
            activeMedia.PropertyChanged += OnActiveMediaPagePropertyChanged;
        }

        if (browse is not null)
        {
            var settings = appSettingsStore.GetLibraryViewSettings(browse.Kind);
            isSyncingViewSettings = true;
            try
            {
                if (browse is SongsPageViewModel songs)
                {
                    if (currentParameter is null)
                    {
                        songs.SetLayout(appSettingsStore.GetLibraryLayout(LibraryItemKind.Song));
                    }
                    songs.ApplyViewSettings(settings);
                }
                if (browse is MediaPageViewModel video)
                {
                    if (currentParameter is null)
                    {
                        video.SetLayout(appSettingsStore.GetLibraryLayout(LibraryItemKind.Video));
                    }
                    video.NarrowPresentation = appSettingsStore.VideoNarrowPresentation;
                    video.ApplyViewSettings(settings);
                }
                SelectedSort = SortOptions.FirstOrDefault(o => o.Field == settings.Sort) ?? SortOptions[0];
                SortAscending = settings.Ascending;
                GroupingEnabled = settings.GroupingEnabled;
                GroupBy = settings.GroupBy;
                SelectedLayout = browse switch
                {
                    SongsPageViewModel music => music.Layout,
                    MediaPageViewModel media => media.Layout,
                    _ => appSettingsStore.GetLibraryLayout(browse.Kind),
                };
            }
            finally
            {
                isSyncingViewSettings = false;
            }
        }

        UpdateNowPlayingHighlight();
        UpdateSortVisibility();
    }

    private void UpdateSortVisibility()
    {
        UpdateGroupingVisibility();
        OnPropertyChanged(nameof(CanSortItems));
        OnPropertyChanged(nameof(CanSortByTitle));
        OnPropertyChanged(nameof(CanSortByAlbumName));
        OnPropertyChanged(nameof(CanSortByArtistName));
        OnPropertyChanged(nameof(CanSortByGenre));
        OnPropertyChanged(nameof(CanSortByYear));
        OnPropertyChanged(nameof(CanSortByDateAdded));
        OnPropertyChanged(nameof(CanSortByDuration));
        OnPropertyChanged(nameof(CanSortByFileType));
        OnPropertyChanged(nameof(CanSortByFileSize));
        OnPropertyChanged(nameof(CanChooseLayout));
        OnPropertyChanged(nameof(CanChooseVideoLayout));
        OnPropertyChanged(nameof(IsLayoutGrid));
        OnPropertyChanged(nameof(IsLayoutList));
        OnPropertyChanged(nameof(IsLayoutFolders));
        OnPropertyChanged(nameof(CanChooseVideoPresentation));
        OnPropertyChanged(nameof(IsVideoNarrowGrid));
        OnPropertyChanged(nameof(IsVideoNarrowList));
    }

    private void PersistViewSettings()
    {
        if (isSyncingViewSettings || activeBrowsePage is null || activeBrowseKind is null)
        {
            return;
        }

        var settings = new LibraryViewSettings(SelectedSort.Field, SortAscending)
        {
            GroupingEnabled = GroupingEnabled,
            GroupBy = GroupBy,
        }.Normalized(activeBrowseKind.Value);
        appSettingsStore.SetLibraryViewSettings(activeBrowseKind.Value, settings);
        activeBrowsePage.ApplyViewSettings(settings);
    }

    partial void OnSelectedSortChanged(LibrarySortOption value) => PersistViewSettings();

    partial void OnSortAscendingChanged(bool value) => PersistViewSettings();

    private void OnActiveMediaPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaPageViewModel.UsesNarrowLayout))
        {
            OnPropertyChanged(nameof(CanChooseVideoPresentation));
        }
    }

    private void SetVideoNarrowPresentation(LibraryItemPresentation presentation)
    {
        if (!CanChooseVideoPresentation || !Enum.IsDefined(presentation))
        {
            return;
        }

        appSettingsStore.VideoNarrowPresentation = presentation;
        ((MediaPageViewModel)activeBrowsePage!).NarrowPresentation = presentation;
        OnPropertyChanged(nameof(IsVideoNarrowGrid));
        OnPropertyChanged(nameof(IsVideoNarrowList));
    }

    private void SetLayout(LibraryLayoutMode layout) => SelectedLayout = layout;

    partial void OnSelectedLayoutChanged(LibraryLayoutMode value)
    {
        // Ignore the programmatic sync that runs when a browse page becomes active.
        if (isSyncingViewSettings)
        {
            return;
        }

        if (activeBrowseKind == LibraryItemKind.Song)
        {
            appSettingsStore.SetLibraryLayout(LibraryItemKind.Song, value);
            (activeBrowsePage as SongsPageViewModel)?.SetLayout(value);
            return;
        }

        // The video page swaps between its flat and folder views in place, keeping the loaded
        // library and its preview bitmaps rather than re-querying everything.
        if (activeBrowseKind == LibraryItemKind.Video)
        {
            appSettingsStore.SetLibraryLayout(LibraryItemKind.Video, value);
            (activeBrowsePage as MediaPageViewModel)?.SetLayout(value);
            return;
        }

        if (activeBrowseKind is not (LibraryItemKind.Album or LibraryItemKind.Artist))
        {
            return;
        }

        appSettingsStore.SetLibraryLayout(activeBrowseKind.Value, value);

        // The grid and list layouts are distinct views, so rebuild the current page to swap between
        // them. The library cache makes the re-query cheap and the entrance transition plays.
        RecreateCurrentBrowsePage();
    }

    private void RecreateCurrentBrowsePage()
    {
        if (activeBrowseKind is null)
        {
            return;
        }

        // A paged library section is owned by the pager, so drop its slot first; otherwise the
        // navigation below would resolve straight back to the page it is meant to replace.
        InvalidateLibraryPage(currentRouteId);

        NavigateInternal(currentRouteId, currentParameter, recordHistory: false);
    }

    // Keep the current page alive until navigation replaces it.
    private void InvalidateLibraryPage(AppRouteId routeId)
    {
        var removed = LibraryPager.Remove(routeId);
        if (removed is not null && !ReferenceEquals(removed, CurrentPage))
        {
            (removed as IDisposable)?.Dispose();
        }
    }

    private void RecentlyAdded()
    {
        appSettingsStore.SetLibraryLayout(LibraryItemKind.Song, LibraryLayoutMode.Grid);
        appSettingsStore.SetLibraryViewSettings(
            LibraryItemKind.Song,
            appSettingsStore.GetLibraryViewSettings(LibraryItemKind.Song) with
            {
                Sort = LibrarySortField.DateAdded,
                Ascending = false,
            });

        // The sort is applied when the page is built, so a page the pager is already holding has to
        // be rebuilt for the new order to take effect.
        InvalidateLibraryPage(AppRouteId.Songs);

        Navigate(AppRouteId.Songs);
    }
}

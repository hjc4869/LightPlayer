using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightStudio.LightPlayer.Services;

namespace LightStudio.LightPlayer.ViewModels;

/// <summary>
/// The shell's library status row: local library scans, remote library refreshes and photo indexing,
/// and the command that starts a local scan.
/// </summary>
internal sealed partial class LibraryScanStatusViewModel : ObservableObject
{
    private readonly ILibraryLocationService libraryLocationService;
    private readonly ILibraryScanService? libraryScanService;
    private readonly IPhotoIndexService? photoIndexService = PlatformServices.PhotoIndex;
    private readonly IRemoteLibraryManager? remoteLibraryManager;
    private readonly WarningBannerViewModel warnings;
    private readonly Action reloadLibraryPages;
    private DispatcherTimer? scanStatusClearTimer;
    private bool includeLocalScanStatus;
    private bool isLocalScanActive;
    private int localScanFolderCount;
    private int localScanIndexedCount;
    private int localScanWarningCount;
    private bool localScanFailed;
    private bool includeRemoteRefreshStatus;
    private RemoteLibraryRefreshStatus remoteRefreshStatus = new(0, false, false, 0, 0, false);
    private bool includePhotoIndexStatus;
    private PhotoIndexStatus photoIndexStatus = new();

    [ObservableProperty]
    private bool isScanActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScanStatusText))]
    private string scanStatusText = string.Empty;

    /// <param name="reloadLibraryPages">Reloads the library pages on screen once a scan changed the library.</param>
    public LibraryScanStatusViewModel(
        ILibraryLocationService libraryLocationService,
        ILibraryScanService? libraryScanService,
        IRemoteLibraryManager? remoteLibraryManager,
        WarningBannerViewModel warnings,
        Action reloadLibraryPages)
    {
        this.libraryLocationService = libraryLocationService;
        this.libraryScanService = libraryScanService;
        this.remoteLibraryManager = remoteLibraryManager;
        this.warnings = warnings;
        this.reloadLibraryPages = reloadLibraryPages;
        RefreshLibraryCommand = new AsyncRelayCommand(RefreshLibraryAsync, CanRefreshLibrary);
    }

    public IAsyncRelayCommand RefreshLibraryCommand { get; }

    public bool HasScanStatusText => !string.IsNullOrWhiteSpace(ScanStatusText);

    /// <summary>Whether a local library scan is running.</summary>
    public bool IsLocalScanActive => isLocalScanActive;

    /// <summary>Follows the scan, remote refresh and photo indexing services.</summary>
    public void Subscribe()
    {
        SubscribeToScanEvents();
        SubscribeToRemoteRefreshStatus();
    }

    /// <summary>Stops following local scans, remote refreshes and photo indexing.</summary>
    public void Unsubscribe()
    {
        if (libraryScanService is not null)
        {
            libraryScanService.ScanStarted -= OnScanStarted;
            libraryScanService.ScanProgressChanged -= OnScanProgressChanged;
            libraryScanService.ScanWarning -= OnScanWarning;
            libraryScanService.ScanCompleted -= OnScanCompleted;
        }

        if (remoteLibraryManager is not null)
        {
            remoteLibraryManager.RefreshStatusChanged -= OnRemoteRefreshStatusChanged;
        }

        if (photoIndexService is not null)
        {
            photoIndexService.Changed -= OnPhotoIndexStatusChanged;
        }
    }

    private async Task RefreshLibraryAsync()
    {
        if (libraryScanService is null)
        {
            return;
        }

        warnings.HasWarnings = false;
        warnings.WarningText = string.Empty;
        warnings.WarningDetailsText = string.Empty;
        BeginLocalScan(0);

        try
        {
            var result = await Task.Run(libraryScanService.ScanAsync);
            CompleteLocalScan(result.IndexedCount, result.Warnings.Count, failed: false);
            ApplyScanResult(result);
            if (result.HasChanges)
            {
                reloadLibraryPages();
            }
        }
        catch (Exception ex)
        {
            warnings.HasWarnings = true;
            warnings.WarningText = Strings.Resources.Shell_WarnScanFailed;
            warnings.WarningDetailsText = AppErrorReporter.LogAndGetMessage(
                "Library.Scan",
                "The library scan failed.",
                ex);
            CompleteLocalScan(localScanIndexedCount, localScanWarningCount, failed: true);
        }
    }

    /// <summary>Auto-clears the completion status banner after a few seconds.</summary>
    private void ScheduleScanStatusClear()
    {
        CancelScanStatusClear();
        scanStatusClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        scanStatusClearTimer.Tick += (_, _) =>
        {
            CancelScanStatusClear();
            if (!IsScanActive)
            {
                includeLocalScanStatus = false;
                includeRemoteRefreshStatus = false;
                includePhotoIndexStatus = false;
                ScanStatusText = string.Empty;
            }
        };
        scanStatusClearTimer.Start();
    }

    private void CancelScanStatusClear()
    {
        scanStatusClearTimer?.Stop();
        scanStatusClearTimer = null;
    }

    private bool CanRefreshLibrary()
    {
        if (isLocalScanActive)
        {
            return false;
        }

        return libraryScanService is not null && HasLocalLibraryFolders(libraryLocationService);
    }

    internal static bool HasLocalLibraryFolders(ILibraryLocationService locationService) =>
        locationService.GetLibraryFolderPaths().Count > 0 ||
        locationService.GetVideoFolderPaths().Count > 0;

    private void SubscribeToScanEvents()
    {
        if (photoIndexService is not null)
        {
            photoIndexService.Changed += OnPhotoIndexStatusChanged;
            ApplyPhotoIndexStatus(photoIndexService.Status);
        }

        if (libraryScanService is null)
        {
            return;
        }

        libraryScanService.ScanStarted += OnScanStarted;
        libraryScanService.ScanProgressChanged += OnScanProgressChanged;
        libraryScanService.ScanWarning += OnScanWarning;
        libraryScanService.ScanCompleted += OnScanCompleted;
    }

    private void OnPhotoIndexStatusChanged(object? sender, EventArgs e)
    {
        var status = photoIndexService!.Status;
        Dispatcher.UIThread.Post(() => ApplyPhotoIndexStatus(status));
    }

    private void ApplyPhotoIndexStatus(PhotoIndexStatus status)
    {
        if (!status.IsIndexing && !photoIndexStatus.IsIndexing)
        {
            return;
        }

        photoIndexStatus = status;
        includePhotoIndexStatus = true;
        UpdateScanStatus(scheduleClear: !status.IsIndexing);
    }

    private void SubscribeToRemoteRefreshStatus()
    {
        if (remoteLibraryManager is null)
        {
            return;
        }

        remoteLibraryManager.RefreshStatusChanged += OnRemoteRefreshStatusChanged;
        if (remoteLibraryManager.RefreshStatus.HasActivity)
        {
            ApplyRemoteRefreshStatus(remoteLibraryManager.RefreshStatus);
        }
    }

    private void OnScanStarted(object? sender, LibraryScanStartedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            BeginLocalScan(e.Folders.Count);
        });
    }

    private void OnScanProgressChanged(object? sender, LibraryScanProgressEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            localScanIndexedCount = Math.Max(0, e.IndexedCount);
            UpdateScanStatus();
        });
    }

    private void OnScanWarning(object? sender, LibraryScanWarningEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            localScanWarningCount++;
            warnings.HasWarnings = true;
            warnings.WarningText = Strings.Resources.Shell_OneScanWarning;
            var details = $"{e.Warning.Path}{Environment.NewLine}{e.Warning.Message}";
            warnings.WarningDetailsText = string.IsNullOrEmpty(warnings.WarningDetailsText)
                ? details
                : $"{warnings.WarningDetailsText}{Environment.NewLine}{Environment.NewLine}{details}";
        });
    }

    private void OnScanCompleted(object? sender, LibraryScanCompletedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            CompleteLocalScan(e.IndexedCount, e.WarningCount, failed: e.Failed);
            if (e.HasChanges)
            {
                reloadLibraryPages();
            }
        });
    }

    private void OnRemoteRefreshStatusChanged(object? sender, RemoteLibraryRefreshStatus status) =>
        Dispatcher.UIThread.Post(() => ApplyRemoteRefreshStatus(status));

    private void ApplyRemoteRefreshStatus(RemoteLibraryRefreshStatus status)
    {
        if (status.Revision <= remoteRefreshStatus.Revision)
        {
            return;
        }

        var isStarting = status.IsActive && !remoteRefreshStatus.IsActive;
        if (isStarting && !IsScanActive)
        {
            includeLocalScanStatus = false;
            includePhotoIndexStatus = false;
        }

        remoteRefreshStatus = status;
        includeRemoteRefreshStatus = status.HasActivity;
        UpdateScanStatus(scheduleClear: status.HasActivity && !status.IsActive);
    }

    private void BeginLocalScan(int folderCount)
    {
        var wasActive = isLocalScanActive;
        if (!wasActive)
        {
            if (!IsScanActive)
            {
                includeRemoteRefreshStatus = remoteRefreshStatus.IsActive;
                includePhotoIndexStatus = false;
            }

            includeLocalScanStatus = true;
            localScanIndexedCount = 0;
            localScanWarningCount = 0;
            localScanFailed = false;
        }

        isLocalScanActive = true;
        localScanFolderCount = Math.Max(0, folderCount);
        if (!wasActive)
        {
            RefreshLibraryCommand.NotifyCanExecuteChanged();
        }

        UpdateScanStatus();
    }

    private void CompleteLocalScan(int indexedCount, int warningCount, bool failed)
    {
        var wasActive = isLocalScanActive;
        includeLocalScanStatus = true;
        isLocalScanActive = false;
        localScanIndexedCount = Math.Max(0, indexedCount);
        localScanWarningCount = Math.Max(localScanWarningCount, Math.Max(0, warningCount));
        localScanFailed |= failed;
        if (wasActive)
        {
            RefreshLibraryCommand.NotifyCanExecuteChanged();
        }

        UpdateScanStatus(scheduleClear: true);
    }

    private void UpdateScanStatus(bool scheduleClear = false)
    {
        var includeRemote = includeRemoteRefreshStatus && remoteRefreshStatus.HasActivity;
        var remoteIsActive = includeRemote && remoteRefreshStatus.IsActive;
        var libraryIsActive = isLocalScanActive || remoteIsActive;
        IsScanActive = libraryIsActive || photoIndexStatus.IsIndexing;

        if (!libraryIsActive && includePhotoIndexStatus)
        {
            var progressText = string.Format(Strings.Resources.PhotoIndex_ProgressFormat,
                photoIndexStatus.IndexedCount, photoIndexStatus.ProcessedCount,
                photoIndexStatus.DiscoveredCount, photoIndexStatus.FailedCount);
            ScanStatusText = $"{Strings.Resources.PhotoIndex_Enable}: {progressText}";
            if (!string.IsNullOrEmpty(photoIndexStatus.Error))
            {
                ScanStatusText = $"{Strings.Resources.PhotoIndex_Enable}: {Strings.Resources.Shell_ScanFailed}";
            }

            if (IsScanActive)
            {
                CancelScanStatusClear();
            }
            else if (scheduleClear)
            {
                ScheduleScanStatusClear();
            }

            return;
        }

        if (!includeLocalScanStatus && !includeRemote)
        {
            CancelScanStatusClear();
            ScanStatusText = string.Empty;
            return;
        }

        var indexedCount = (int)Math.Min(
            int.MaxValue,
            (includeLocalScanStatus ? (long)localScanIndexedCount : 0L) +
            (includeRemote ? remoteRefreshStatus.IndexedCount : 0L));

        if (IsScanActive)
        {
            CancelScanStatusClear();
            if (indexedCount > 0)
            {
                ScanStatusText = indexedCount == 1
                    ? Strings.Resources.Shell_IndexedOneItem
                    : string.Format(Strings.Resources.Shell_IndexedItemsFormat, indexedCount);
            }
            else if (isLocalScanActive && !remoteIsActive && localScanFolderCount > 0)
            {
                ScanStatusText = localScanFolderCount == 1
                    ? Strings.Resources.Shell_ScanningOneFolder
                    : string.Format(Strings.Resources.Shell_ScanningFoldersFormat, localScanFolderCount);
            }
            else
            {
                ScanStatusText = Strings.Resources.Shell_ScanRefreshing;
            }

            return;
        }

        var hasWarnings =
            (includeLocalScanStatus && localScanWarningCount > 0) ||
            (includeRemote && remoteRefreshStatus.WarningCount > 0);
        ScanStatusText = localScanFailed || (includeRemote && remoteRefreshStatus.Failed)
            ? Strings.Resources.Shell_ScanFailed
            : hasWarnings
                ? FormatScanCompletedText(-1)
                : FormatScanCompletedText(indexedCount);

        if (scheduleClear)
        {
            ScheduleScanStatusClear();
        }
    }

    private void ApplyScanResult(LibraryScanResult result)
    {
        if (result.Warnings.Count == 0)
        {
            return;
        }

        warnings.HasWarnings = true;
        warnings.WarningText = result.Warnings.Count == 1
            ? Strings.Resources.Shell_OneScanWarning
            : string.Format(Strings.Resources.Shell_ScanWarningsFormat, result.Warnings.Count);
        warnings.WarningDetailsText = string.Join(
            Environment.NewLine + Environment.NewLine,
            result.Warnings.Select(warning => $"{warning.Path}{Environment.NewLine}{warning.Message}"));
    }

    private static string FormatScanCompletedText(int indexedCount)
    {
        if (indexedCount < 0)
        {
            return Strings.Resources.Shell_ScanCompletedWithWarnings;
        }

        return indexedCount == 1
            ? Strings.Resources.Shell_ScanCompleteOneItem
            : string.Format(Strings.Resources.Shell_ScanCompleteItemsFormat, indexedCount);
    }
}

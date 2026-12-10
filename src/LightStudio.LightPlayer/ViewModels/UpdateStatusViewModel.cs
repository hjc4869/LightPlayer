using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightStudio.LightPlayer.Services;

namespace LightStudio.LightPlayer.ViewModels;

/// <summary>
/// The update check behind the shell's update status rows: the check itself, its result, and the
/// release download link it offers.
/// </summary>
internal sealed partial class UpdateStatusViewModel : ObservableObject
{
    private readonly IUpdateCheckService? updateCheckService;
    private readonly Action<string> openExternalUrl;
    private DispatcherTimer? updateStatusClearTimer;
    private string updateDownloadUrl = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateStatus))]
    private bool isUpdateCheckActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateStatus))]
    private string updateStatusText = string.Empty;

    [ObservableProperty]
    private string updateIconKey = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateStatus))]
    private bool isUpdateAvailable;

    public UpdateStatusViewModel(IUpdateCheckService? updateCheckService, Action<string> openExternalUrl)
    {
        this.updateCheckService = updateCheckService;
        this.openExternalUrl = openExternalUrl;
        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync, CanCheckForUpdates);
        DownloadUpdateCommand = new RelayCommand(DownloadUpdate);
    }

    public IAsyncRelayCommand CheckForUpdatesCommand { get; }

    public IRelayCommand DownloadUpdateCommand { get; }

    public bool IsUpdateCheckSupported => IsBrowserUpdateCheckSupported || updateCheckService?.IsSupported == true;

    public bool IsBrowserUpdateCheckSupported => BrowserUpdates is not null;

    public IBrowserUpdateService? BrowserUpdates => PlatformServices.BrowserUpdates;

    /// <summary>
    /// Visibility of the non-interactive update status row (checking / up-to-date / failed). The
    /// "update available" state is presented by a separate clickable row, so it is excluded here.
    /// </summary>
    public bool ShowUpdateStatus => !IsUpdateAvailable && (IsUpdateCheckActive || !string.IsNullOrWhiteSpace(UpdateStatusText));

    private bool CanCheckForUpdates() => !IsUpdateCheckActive && IsUpdateCheckSupported;

    partial void OnIsUpdateCheckActiveChanged(bool value) => CheckForUpdatesCommand.NotifyCanExecuteChanged();

    /// <summary>
    /// Uses the browser host's update UI when available; other heads show checking, download,
    /// and result status in the split-view rows, independently of the library scan status.
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        if (BrowserUpdates is { } browserUpdates)
        {
            await browserUpdates.CheckForUpdatesAsync();
            return;
        }

        if (updateCheckService is null || !updateCheckService.IsSupported)
        {
            return;
        }

        CancelUpdateStatusClear();
        IsUpdateAvailable = false;
        updateDownloadUrl = string.Empty;
        UpdateIconKey = string.Empty;
        IsUpdateCheckActive = true;
        UpdateStatusText = Strings.Resources.Shell_UpdateChecking;

        UpdateCheckResult result;
        try
        {
            result = await updateCheckService.CheckForUpdatesAsync();
        }
        catch (Exception ex)
        {
            string message = AppErrorReporter.LogAndGetMessage(
                "Update",
                "The update check failed.",
                ex);
            result = new UpdateCheckResult(UpdateCheckStatus.Failed, ErrorMessage: message);
        }
        finally
        {
            IsUpdateCheckActive = false;
        }

        switch (result.Status)
        {
            case UpdateCheckStatus.UpdateAvailable when !string.IsNullOrEmpty(result.DownloadUrl):
                updateDownloadUrl = result.DownloadUrl!;
                UpdateStatusText = string.Format(Strings.Resources.Shell_UpdateDownloadFormat, result.LatestVersionText);
                IsUpdateAvailable = true;
                break;

            case UpdateCheckStatus.Failed:
                UpdateIconKey = "IconWarning";
                UpdateStatusText = string.Format(Strings.Resources.Shell_UpdateFailedFormat, result.ErrorMessage);
                ScheduleUpdateStatusClear();
                break;

            default:
                UpdateIconKey = "IconCheck";
                UpdateStatusText = Strings.Resources.Shell_UpdateUpToDate;
                ScheduleUpdateStatusClear();
                break;
        }
    }

    /// <summary>Opens the release download page in the browser, then hides the download row.</summary>
    private void DownloadUpdate()
    {
        var url = updateDownloadUrl;
        if (!string.IsNullOrEmpty(url))
        {
            openExternalUrl(url);
        }

        // After one click the affordance is dismissed, per the update flow.
        IsUpdateAvailable = false;
        updateDownloadUrl = string.Empty;
        UpdateStatusText = string.Empty;
        UpdateIconKey = string.Empty;
    }

    /// <summary>Clears the update result banner after ten seconds (up-to-date / failed states).</summary>
    private void ScheduleUpdateStatusClear()
    {
        CancelUpdateStatusClear();
        updateStatusClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        updateStatusClearTimer.Tick += (_, _) =>
        {
            CancelUpdateStatusClear();
            if (!IsUpdateCheckActive && !IsUpdateAvailable)
            {
                UpdateStatusText = string.Empty;
                UpdateIconKey = string.Empty;
            }
        };
        updateStatusClearTimer.Start();
    }

    private void CancelUpdateStatusClear()
    {
        updateStatusClearTimer?.Stop();
        updateStatusClearTimer = null;
    }
}

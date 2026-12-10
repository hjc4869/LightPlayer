using CommunityToolkit.Mvvm.ComponentModel;

namespace LightStudio.LightPlayer.ViewModels;

/// <summary>
/// The shell's warning banner: the latest playback, scan, load or action failure, kept until the
/// user reviews it.
/// </summary>
internal sealed partial class WarningBannerViewModel : ObservableObject
{
    [ObservableProperty]
    private bool hasWarnings;

    [ObservableProperty]
    private string warningText = string.Empty;

    [ObservableProperty]
    private string warningDetailsText = string.Empty;

    /// <summary>Clears the warning/error banner once the user has reviewed it.</summary>
    public void Clear()
    {
        HasWarnings = false;
        WarningText = string.Empty;
        WarningDetailsText = string.Empty;
    }
}

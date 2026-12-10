using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using LightMediaRenderer.Subtitles;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;

using Strings = LightStudio.LightPlayer.Strings;
using SubtitleBrightness = LightMediaRenderer.Contracts.SubtitleBrightnessMode;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>One entry of the plain text subtitle font picker; the entry with no family keeps the generated font.</summary>
public sealed class SubtitleFontOption(string? family)
{
    public string? Family { get; } = family;

    public string DisplayName { get; } = family ?? Strings.Resources.VideoPlayer_SubtitleFontDefault;
}

/// <summary>One way to place subtitle luminance onto an extended-linear output.</summary>
public sealed class SubtitleBrightnessOption(
    SubtitleBrightness mode,
    string resourceKey,
    string fallbackTitle) : ViewModelBase
{
    public SubtitleBrightness Mode { get; } = mode;

    public string DisplayName => Localized(resourceKey, fallbackTitle);
}

/// <summary>
/// How the video page draws subtitles: the font of plain text subtitles, which is kept in the
/// settings, and their brightness on an extended-range output, which is kept with each video.
/// </summary>
public sealed partial class VideoSubtitleStyleViewModel : ViewModelBase
{
    internal const SubtitleBrightness DefaultSubtitleBrightnessMode = SubtitleBrightness.FollowVideo;

    private readonly IAppSettingsStore settingsStore;
    private readonly Action brightnessChanged;
    private bool restoringSubtitleBrightness;
    private bool subtitleFontsRequested;

    /// <summary>Font size of plain text subtitles, in script pixels of a 288-line frame.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlainTextSubtitleFontSize))]
    private decimal subtitleFontSize;

    /// <summary>Installed families behind an entry that keeps the generated font; filled on first use.</summary>
    [ObservableProperty]
    private IReadOnlyList<SubtitleFontOption> subtitleFontOptions;

    [ObservableProperty]
    private SubtitleFontOption? selectedSubtitleFontOption;

    /// <summary>Font family of plain text subtitles, or null for the generated font.</summary>
    [ObservableProperty]
    private string? plainTextSubtitleFontFamily;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubtitleBrightnessMode))]
    private SubtitleBrightnessOption selectedSubtitleBrightnessOption = null!;

    /// <param name="settingsStore">Holds the plain text subtitle font.</param>
    /// <param name="brightnessChanged">Runs when the brightness is picked, rather than restored for a video.</param>
    internal VideoSubtitleStyleViewModel(IAppSettingsStore settingsStore, Action brightnessChanged)
    {
        this.settingsStore = settingsStore;
        this.brightnessChanged = brightnessChanged;
        subtitleFontSize = settingsStore.SubtitleFontSize;
        string savedFontFamily = settingsStore.SubtitleFontFamily;
        plainTextSubtitleFontFamily = savedFontFamily.Length > 0 ? savedFontFamily : null;
        subtitleFontOptions = plainTextSubtitleFontFamily is null
            ? [new SubtitleFontOption(null)]
            : [new SubtitleFontOption(null), new SubtitleFontOption(plainTextSubtitleFontFamily)];
        selectedSubtitleFontOption = subtitleFontOptions[^1];

        SubtitleBrightnessOptions =
        [
            new(SubtitleBrightness.Sdr, "VideoPlayer_SubtitleBrightnessSdr", "SDR brightness"),
            new(SubtitleBrightness.FollowVideo, "VideoPlayer_SubtitleBrightnessFollowVideo", "Follow video"),
        ];
        selectedSubtitleBrightnessOption = SubtitleBrightnessOptions.First(
            option => option.Mode == DefaultSubtitleBrightnessMode);
    }

    public IReadOnlyList<SubtitleBrightnessOption> SubtitleBrightnessOptions { get; }

    public string SubtitleBrightnessHeader =>
        Localized("VideoPlayer_SubtitleBrightness", "Subtitle brightness");

    public SubtitleBrightness SubtitleBrightnessMode =>
        SelectedSubtitleBrightnessOption?.Mode ?? DefaultSubtitleBrightnessMode;

    public double PlainTextSubtitleFontSize => (double)SubtitleFontSize;

    /// <summary>Lists the installed font families, the first time a subtitle the player sets the font of is shown.</summary>
    public void RequestFonts()
    {
        if (!subtitleFontsRequested)
        {
            subtitleFontsRequested = true;
            _ = LoadSubtitleFontsAsync();
        }
    }

    /// <summary>Shows the brightness a video was last watched with, without counting it as picked.</summary>
    public void ApplySubtitleBrightness(VideoPlaybackState? saved)
    {
        restoringSubtitleBrightness = true;
        try
        {
            SubtitleBrightness mode = saved?.SubtitleBrightnessMode ?? DefaultSubtitleBrightnessMode;
            SelectedSubtitleBrightnessOption = SubtitleBrightnessOptions.FirstOrDefault(option => option.Mode == mode)
                ?? SubtitleBrightnessOptions.First(option => option.Mode == DefaultSubtitleBrightnessMode);
        }
        finally
        {
            restoringSubtitleBrightness = false;
        }
    }

    partial void OnSubtitleFontSizeChanged(decimal value)
    {
        int size = SubtitleFontSizeSettings.Normalize((int)Math.Round(value));
        if (size != value)
        {
            SubtitleFontSize = size;
            return;
        }

        settingsStore.SubtitleFontSize = size;
    }

    partial void OnSelectedSubtitleFontOptionChanged(SubtitleFontOption? value)
    {
        // The picker clears its selection while its list is replaced.
        if (value is null)
            return;

        PlainTextSubtitleFontFamily = value.Family;
        settingsStore.SubtitleFontFamily = value.Family ?? string.Empty;
    }

    private async Task LoadSubtitleFontsAsync()
    {
        IReadOnlyList<string> families;
        try
        {
            families = await Task.Run(AssSubtitleRenderer.GetAvailableFontFamilies);
        }
        catch (Exception exception)
        {
            AppLog.Warning("Video.Subtitles", "Could not list subtitle fonts.", exception);
            return;
        }

        string? current = PlainTextSubtitleFontFamily;
        var options = new List<SubtitleFontOption>(families.Count + 2) { new(null) };
        // A saved family that is no longer installed stays selectable; the renderer falls back for it.
        if (current is not null && !families.Contains(current, StringComparer.OrdinalIgnoreCase))
            options.Add(new(current));
        options.AddRange(families.Select(family => new SubtitleFontOption(family)));

        SubtitleFontOptions = options;
        SelectedSubtitleFontOption = options.First(option =>
            string.Equals(option.Family, current, StringComparison.OrdinalIgnoreCase));
    }

    partial void OnSelectedSubtitleBrightnessOptionChanged(SubtitleBrightnessOption value)
    {
        if (!restoringSubtitleBrightness)
            brightnessChanged();
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightStudio.LightPlayer.Services;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>
/// The video page's re-encoding menu: whether the server re-encodes the video and the audio of the
/// video on screen and at what bitrates, held until the terms are applied.
/// </summary>
public sealed partial class VideoTranscodeMenuViewModel : ObservableObject
{
    /// <summary>Values of the re-encoding menu, which is a three-way choice rather than a switch.</summary>
    private const string TranscodeOn = "on";
    private const string TranscodeOff = "off";

    private readonly Action<RemoteTranscodeOverride> applied;
    private bool isTranscodeLoaded;

    [ObservableProperty]
    private VideoSettingsOption selectedVideoTranscode = null!;

    [ObservableProperty]
    private VideoSettingsOption selectedAudioTranscode = null!;

    [ObservableProperty]
    private decimal transcodeVideoBitrate;

    [ObservableProperty]
    private decimal? transcodeVideoHeight;

    [ObservableProperty]
    private decimal transcodeAudioBitrate;

    /// <summary>Whether the menu holds terms the server has not been asked on yet.</summary>
    [ObservableProperty]
    private bool hasPendingTranscodeChanges;

    /// <summary>Whether the source the video on screen came from offers to re-encode.</summary>
    [ObservableProperty]
    private bool isTranscodeOffered;

    /// <param name="applied">Runs with the new terms once they differ from the ones in use.</param>
    internal VideoTranscodeMenuViewModel(Action<RemoteTranscodeOverride> applied)
    {
        this.applied = applied;
        ApplyTranscodeCommand = new RelayCommand(ApplyTranscodeOverride, () => HasPendingTranscodeChanges);

        VideoTranscodeOptions =
        [
            new(string.Empty, string.Empty, nameof(Strings.Resources.VideoPlayer_TranscodeFollow)),
            new(TranscodeOn, string.Empty, nameof(Strings.Resources.VideoPlayer_TranscodeVideoOn)),
            new(TranscodeOff, string.Empty, nameof(Strings.Resources.VideoPlayer_TranscodeVideoOff)),
        ];
        AudioTranscodeOptions =
        [
            new(string.Empty, string.Empty, nameof(Strings.Resources.VideoPlayer_TranscodeFollow)),
            new(TranscodeOn, string.Empty, nameof(Strings.Resources.VideoPlayer_TranscodeAudioOn)),
            new(TranscodeOff, string.Empty, nameof(Strings.Resources.VideoPlayer_TranscodeAudioOff)),
        ];

        // The menu starts on "follow the settings": an override belongs to a video, and none is open.
        selectedVideoTranscode = FindTranscodeOption(VideoTranscodeOptions, null);
        selectedAudioTranscode = FindTranscodeOption(AudioTranscodeOptions, null);
        isTranscodeLoaded = true;
    }

    /// <summary>The terms the server is asked on for the video on screen.</summary>
    public RemoteTranscodeOverride TranscodeOverride { get; private set; } = RemoteTranscodeOverride.None;

    public IReadOnlyList<VideoSettingsOption> VideoTranscodeOptions { get; }

    public IReadOnlyList<VideoSettingsOption> AudioTranscodeOptions { get; }

    /// <summary>Sends the menu's terms to the server, which reopens the stream.</summary>
    public IRelayCommand ApplyTranscodeCommand { get; }

    /// <summary>Puts the menu on the terms a video was last watched with, or on the settings when there are none.</summary>
    public void ResetTranscodeMenu(RemoteTranscodeOverride? saved = null)
    {
        TranscodeOverride = saved ?? RemoteTranscodeOverride.None;
        isTranscodeLoaded = false;
        SelectedVideoTranscode = FindTranscodeOption(VideoTranscodeOptions, TranscodeOverride.Video);
        SelectedAudioTranscode = FindTranscodeOption(AudioTranscodeOptions, TranscodeOverride.Audio);
        TranscodeVideoBitrate = TranscodeOverride.VideoBitrate / 1_000_000m;
        TranscodeVideoHeight = TranscodeOverride.VideoHeight > 0 ? TranscodeOverride.VideoHeight : null;
        TranscodeAudioBitrate = TranscodeOverride.AudioBitrate / 1_000m;
        HasPendingTranscodeChanges = false;
        isTranscodeLoaded = true;
    }

    partial void OnSelectedVideoTranscodeChanged(VideoSettingsOption value) => MarkTranscodePending();

    partial void OnSelectedAudioTranscodeChanged(VideoSettingsOption value) => MarkTranscodePending();

    partial void OnTranscodeVideoBitrateChanged(decimal value) => MarkTranscodePending();

    partial void OnTranscodeVideoHeightChanged(decimal? value) => MarkTranscodePending();

    partial void OnTranscodeAudioBitrateChanged(decimal value) => MarkTranscodePending();

    partial void OnHasPendingTranscodeChangesChanged(bool value) => ApplyTranscodeCommand.NotifyCanExecuteChanged();

    /// <remarks>
    /// Each keystroke in a bitrate box raises a change, so the terms are held until asked for rather
    /// than reopening the stream on every digit.
    /// </remarks>
    private void MarkTranscodePending()
    {
        if (isTranscodeLoaded)
        {
            HasPendingTranscodeChanges = true;
        }
    }

    private void ApplyTranscodeOverride()
    {
        if (!isTranscodeLoaded)
        {
            return;
        }

        HasPendingTranscodeChanges = false;
        var next = new RemoteTranscodeOverride(
            TranscodeChoice(SelectedVideoTranscode),
            TranscodeChoice(SelectedAudioTranscode),
            (long)Math.Max(0, TranscodeVideoBitrate * 1_000_000),
            (long)Math.Max(0, TranscodeAudioBitrate * 1_000),
            (int)Math.Clamp(TranscodeVideoHeight ?? 0, 0, 8192));
        if (next != TranscodeOverride)
        {
            TranscodeOverride = next;
            applied(next);
        }
    }

    private static bool? TranscodeChoice(VideoSettingsOption? option) => option?.Value switch
    {
        TranscodeOn => true,
        TranscodeOff => false,
        _ => null,
    };

    private static VideoSettingsOption FindTranscodeOption(IReadOnlyList<VideoSettingsOption> options, bool? choice)
    {
        string value = choice switch
        {
            true => TranscodeOn,
            false => TranscodeOff,
            _ => string.Empty,
        };

        return options.First(option => string.Equals(option.Value, value, StringComparison.Ordinal));
    }
}

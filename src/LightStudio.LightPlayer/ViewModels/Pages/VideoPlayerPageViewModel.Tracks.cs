using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using LightMediaRenderer.Avalonia.Pipeline;
using LightStudio.FfmpegShim.Demuxing;
using LightStudio.FfmpegShim.Media;
using LightStudio.LightPlayer.Services;

using MediaReference = LightStudio.LightPlayer.Models.MediaReference;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>
/// Picks the audio and subtitle tracks, the chapter and the picture rendition, and puts back and
/// keeps the tracks chosen for each video.
/// </summary>
public sealed partial class VideoPlayerPageViewModel
{
    /// <summary>
    /// Label of the subtitle last chosen in this session. Held for the lifetime of the process (no
    /// setting is written) so a run of episodes keeps the same track without asking each time.
    /// </summary>
    private static string? preferredSubtitleName;

    /// <summary>How long a subtitle read runs before the page says it is under way.</summary>
    private static readonly TimeSpan SubtitleLoadingDelay = TimeSpan.FromSeconds(0.3);

    private SubtitleTrack? hiddenSubtitleTrack;

    /// <summary>The read of the subtitle selected last, which the subtitle menu can cancel.</summary>
    private SubtitleLoad? subtitleLoad;

    /// <summary>The subtitle last put on screen, which canceling a read goes back to.</summary>
    private SubtitleTrack? shownSubtitleTrack;

    /// <summary>Ends playback's wait for its subtitles: true starts playback, false gives way to another video.</summary>
    private TaskCompletionSource<bool>? subtitleWait;

    private bool suppressTrackSync;
    private bool restoringTracks;
    private bool isVideoRenditionLoaded;

    [ObservableProperty]
    private IReadOnlyList<AudioTrack> audioTracks = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVideoQualityChoices))]
    private IReadOnlyList<VideoQualityOption> videoQualityOptions = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCameraAngleChoices))]
    private IReadOnlyList<VideoAngleOption> cameraAngleOptions = [];

    [ObservableProperty]
    private VideoQualityOption? selectedVideoQualityOption;

    [ObservableProperty]
    private VideoAngleOption? selectedCameraAngleOption;

    [ObservableProperty]
    private IReadOnlyList<SubtitleTrack> subtitleTracks = [];

    /// <summary>The subtitle picker's entries: every track, behind an entry that turns them off.</summary>
    [ObservableProperty]
    private IReadOnlyList<SubtitleOption> subtitleOptions = [];

    [ObservableProperty]
    private IReadOnlyList<MediaChapter> chapters = [];

    [ObservableProperty]
    private AudioTrack? selectedAudioTrack;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetSubtitleFont))]
    private SubtitleTrack? selectedSubtitleTrack;

    [ObservableProperty]
    private SubtitleOption? selectedSubtitleOption;

    [ObservableProperty]
    private MediaChapter? selectedChapter;

    /// <summary>Whether the subtitle menu says the selected subtitle is still being read.</summary>
    [ObservableProperty]
    private bool isSubtitleLoading;

    /// <summary>Whether playback is held until the selected subtitle has been read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaybackBusy))]
    private bool isWaitingForSubtitles;

    private sealed record SubtitleLoad(
        SubtitleTrack? Track,
        bool IsUserChoice,
        CancellationTokenSource Cancellation,
        Task<bool> Completion);

    public bool HasSubtitles => SubtitleTracks.Count > 0;

    public bool HasChapters => Chapters.Count > 1;

    public bool HasMultipleAudioTracks => AudioTracks.Count > 1;

    public bool HasVideoQualityChoices => VideoQualityOptions.Count > 1;

    public bool HasCameraAngleChoices => CameraAngleOptions.Count > 1;

    /// <summary>
    /// Picks a subtitle for a video that has no choice of its own on record: the track labeled the
    /// same as the one last used in this session, or failing that the first the video offers.
    /// </summary>
    private void ApplyDefaultSubtitle(VideoPlaybackState? saved)
    {
        if (SubtitleTracks.Count == 0 || SelectedSubtitleTrack is not null || saved is { SubtitlesOff: true })
        {
            return;
        }

        // Not the user's choice, so it neither becomes the session preference nor is written back
        // as this video's own.
        restoringTracks = true;
        try
        {
            SelectedSubtitleTrack = SubtitleTracks.FirstOrDefault(track =>
                string.Equals(track.DisplayName, preferredSubtitleName, StringComparison.Ordinal))
                ?? SubtitleTracks[0];
        }
        finally
        {
            restoringTracks = false;
        }
    }

    /// <summary>Re-applies the tracks the user last chose for this video.</summary>
    private void ApplySavedTracks(VideoPlaybackState? saved)
    {
        if (saved is null)
        {
            return;
        }

        restoringTracks = true;
        try
        {
            if (saved.AudioStreamIndex is { } audioIndex &&
                AudioTracks.FirstOrDefault(track => !track.IsExternal && track.StreamIndex == audioIndex) is { } audio)
            {
                SelectedAudioTrack = audio;
            }

            if (saved.SubtitlesOff)
            {
                SelectedSubtitleTrack = null;
            }
            else if (FindSavedSubtitle(saved) is { } subtitle)
            {
                SelectedSubtitleTrack = subtitle;
            }
        }
        finally
        {
            restoringTracks = false;
        }
    }

    /// <summary>
    /// The track a saved choice names. A choice made before external subtitles were remembered
    /// carries no source, and so can only mean one of the video's own streams.
    /// </summary>
    private SubtitleTrack? FindSavedSubtitle(VideoPlaybackState saved)
    {
        if (saved.SubtitleStreamIndex is not { } index)
        {
            return null;
        }

        return saved.SubtitleSource is { Length: > 0 } source
            ? SubtitleTracks.FirstOrDefault(track =>
                string.Equals(track.Source, source, StringComparison.Ordinal) && track.StreamIndex == index)
            : SubtitleTracks.FirstOrDefault(track => !track.IsExternal && track.StreamIndex == index);
    }

    private void SaveAudioTrackPreference()
    {
        if (!persistPlaybackState || restoringTracks || currentVideo is null)
        {
            return;
        }

        var media = new MediaReference(currentSourceId, currentVideo.Path);
        var state = playbackStates.Get(media) ?? new VideoPlaybackState();
        state.AudioStreamIndex = SelectedAudioTrack is { IsExternal: false } audio ? audio.StreamIndex : null;
        playbackStates.Save(media, state);
    }

    /// <summary>
    /// Remembers the subtitle picked for this video, including which file an external subtitle came
    /// out of, so the same script is back on screen the next time the video is opened.
    /// </summary>
    private void SaveSubtitleTrackPreference()
    {
        if (!persistPlaybackState || restoringTracks || currentVideo is null)
        {
            return;
        }

        var media = new MediaReference(currentSourceId, currentVideo.Path);
        var state = playbackStates.Get(media) ?? new VideoPlaybackState();

        // An empty list means the saved script could not be re-attached this time (the file moved,
        // the server was out of reach). Leaving the record alone is what lets it come back later.
        if (SubtitleTracks.Count > 0)
        {
            state.SubtitleStreamIndex = SelectedSubtitleTrack?.StreamIndex;
            state.SubtitleSource = SelectedSubtitleTrack?.Source;
            state.SubtitleSourceKind = SelectedSubtitleTrack?.Source is { } source
                ? externalTracks.GetSubtitleSourceKind(source)
                : SubtitleSourceKind.Indexed;
            state.SubtitlesOff = SelectedSubtitleTrack is null;
        }

        playbackStates.Save(media, state);
    }

    partial void OnSelectedVideoQualityOptionChanged(VideoQualityOption? value)
    {
        if (isVideoRenditionLoaded && value is not null)
            SelectVideoRendition(value.Renditions, SelectedCameraAngleOption?.Name);
    }

    partial void OnSelectedCameraAngleOptionChanged(VideoAngleOption? value)
    {
        if (isVideoRenditionLoaded && value is not null)
        {
            VideoRendition? target = SelectedVideoQualityOption?.Renditions.FirstOrDefault(
                rendition => string.Equals(rendition.Name, value.Name, StringComparison.Ordinal));
            target ??= Player.VideoRenditions.FirstOrDefault(
                rendition => string.Equals(rendition.Name, value.Name, StringComparison.Ordinal));
            if (target is not null)
                Player.SelectVideoRendition(target);
        }
    }

    partial void OnSelectedSubtitleOptionChanged(SubtitleOption? value)
    {
        if (!suppressTrackSync)
        {
            SelectedSubtitleTrack = value?.Track;
        }
    }

    partial void OnSelectedAudioTrackChanged(AudioTrack? value)
    {
        if (suppressTrackSync)
        {
            return;
        }

        if (value is not null)
        {
            Player.SelectAudioTrack(value);
        }

        SaveAudioTrackPreference();
    }

    partial void OnSelectedSubtitleTrackChanged(SubtitleTrack? value)
    {
        SyncSubtitleOption();

        if (CanSetSubtitleFont)
        {
            SubtitleStyle.RequestFonts();
        }

        if (suppressTrackSync)
        {
            return;
        }

        LoadSubtitleTrack(value, isUserChoice: !restoringTracks);

        if (!restoringTracks && value is not null)
        {
            preferredSubtitleName = value.DisplayName;
        }

        SaveSubtitleTrackPreference();
    }

    /// <summary>Selects the track in the player, giving up on the read of the one selected before.</summary>
    private SubtitleLoad LoadSubtitleTrack(SubtitleTrack? track, bool isUserChoice)
    {
        DropSubtitleLoad();
        var cancellation = new CancellationTokenSource();
        var load = new SubtitleLoad(track, isUserChoice, cancellation,
            Player.SelectSubtitleTrackAsync(track, cancellation.Token));
        subtitleLoad = load;
        _ = WatchSubtitleLoadAsync(load);
        return load;
    }

    private void DropSubtitleLoad()
    {
        if (subtitleLoad is { } previous)
        {
            if (!previous.Completion.IsCompleted)
            {
                previous.Cancellation.Cancel();
            }

            previous.Cancellation.Dispose();
        }

        subtitleLoad = null;
        IsSubtitleLoading = false;
    }

    /// <summary>Shows in the subtitle menu that a read is under way once it has run long enough to notice.</summary>
    private async Task WatchSubtitleLoadAsync(SubtitleLoad load)
    {
        if (await Task.WhenAny(load.Completion, Task.Delay(SubtitleLoadingDelay)).ConfigureAwait(true) != load.Completion &&
            ReferenceEquals(subtitleLoad, load))
        {
            IsSubtitleLoading = true;
        }

        var shown = false;
        try
        {
            shown = await load.Completion.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ErrorMessage = AppErrorReporter.LogAndGetMessage("Video.Subtitles", "Could not select subtitles.", exception);
        }

        if (!ReferenceEquals(subtitleLoad, load))
        {
            return;
        }

        IsSubtitleLoading = false;
        if (shown)
        {
            shownSubtitleTrack = load.Track;
        }
    }

    /// <summary>Gives up on the subtitle being read and goes back to the one shown before it.</summary>
    private void CancelSubtitleLoad()
    {
        if (subtitleLoad is not { Completion.IsCompleted: false } load)
        {
            return;
        }

        var previous = shownSubtitleTrack is { } shown && SubtitleTracks.Contains(shown) ? shown : null;
        load.Cancellation.Cancel();
        IsSubtitleLoading = false;

        // Going back is remembered only when the canceled subtitle was the user's own choice.
        var wasRestoring = restoringTracks;
        restoringTracks = !load.IsUserChoice;
        try
        {
            SelectedSubtitleTrack = previous;
        }
        finally
        {
            restoringTracks = wasRestoring;
        }
    }

    /// <summary>
    /// Holds playback until the selected subtitle has been read, so the video starts with it on
    /// screen. A read that fails or is canceled lets playback start without it, and skipping leaves
    /// the read going on behind playback. Returns false when another video was opened meanwhile.
    /// </summary>
    private async Task<bool> WaitForSubtitlesAsync()
    {
        if (SelectedSubtitleTrack is not { } track)
        {
            return true;
        }

        // The player may already be reading the track it picked when it opened the video.
        var load = subtitleLoad is { } current && ReferenceEquals(current.Track, track) &&
            !current.Cancellation.IsCancellationRequested
                ? current
                : LoadSubtitleTrack(track, isUserChoice: false);
        var ended = new TaskCompletionSource<bool>();
        subtitleWait = ended;
        try
        {
            // Failures are reported where the read is watched.
            Task waiting = Task.WhenAny(load.Completion, ended.Task);
            if (await Task.WhenAny(waiting, Task.Delay(SubtitleLoadingDelay)).ConfigureAwait(true) != waiting)
            {
                IsWaitingForSubtitles = true;
            }

            await waiting.ConfigureAwait(true);
            return !ended.Task.IsCompleted || ended.Task.Result;
        }
        finally
        {
            subtitleWait = null;
            IsWaitingForSubtitles = false;
        }
    }

    private void SyncSubtitleOption()
    {
        var wasSuppressed = suppressTrackSync;
        suppressTrackSync = true;
        try
        {
            SelectedSubtitleOption = SubtitleOptions
                .FirstOrDefault(option => ReferenceEquals(option.Track, SelectedSubtitleTrack));
        }
        finally
        {
            suppressTrackSync = wasSuppressed;
        }
    }

    partial void OnSelectedChapterChanged(MediaChapter? value)
    {
        if (!suppressTrackSync && value is not null)
        {
            Player.Seek(value.Start);
        }
    }

    private void CycleAudioTrack()
    {
        if (AudioTracks.Count < 2)
        {
            return;
        }

        var index = SelectedAudioTrack is { } current ? IndexOf(AudioTracks, current) : -1;
        SelectedAudioTrack = AudioTracks[(index + 1) % AudioTracks.Count];
    }

    /// <remarks>The picker's first entry turns subtitles off, so cycling passes through that too.</remarks>
    private void CycleSubtitleTrack()
    {
        if (SubtitleOptions.Count == 0)
        {
            return;
        }

        var index = SelectedSubtitleOption is { } current ? IndexOf(SubtitleOptions, current) : -1;
        SelectedSubtitleOption = SubtitleOptions[(index + 1) % SubtitleOptions.Count];
    }

    private void StepChapter(int delta)
    {
        if (Chapters.Count == 0)
        {
            return;
        }

        var chapter = Player.CurrentChapter ?? SelectedChapter;
        if (delta < 0 && chapter is not null && Player.Position - chapter.Start >= TimeSpan.FromSeconds(3))
        {
            Player.Seek(chapter.Start);
            return;
        }

        var index = chapter?.Index ?? 0;
        SelectedChapter = Chapters[Math.Clamp(index + delta, 0, Chapters.Count - 1)];
    }

    /// <summary>Turns subtitles off and back on without losing which track was showing.</summary>
    private void ToggleSubtitles()
    {
        if (SelectedSubtitleTrack is not null)
        {
            hiddenSubtitleTrack = SelectedSubtitleTrack;
            SelectedSubtitleTrack = null;
            return;
        }

        // The remembered track may belong to a video that is no longer open.
        SelectedSubtitleTrack = hiddenSubtitleTrack is { } hidden && SubtitleTracks.Contains(hidden)
            ? hidden
            : SubtitleTracks.FirstOrDefault();
    }

    private void RefreshTracks()
    {
        suppressTrackSync = true;
        try
        {
            AudioTracks = Player.AudioTracks;
            SubtitleTracks = Player.SubtitleTracks;
            SubtitleOptions = [new SubtitleOption(null), .. Player.SubtitleTracks.Select(track => new SubtitleOption(track))];
            Chapters = Player.Chapters;
            SelectedAudioTrack = Player.ActiveAudioTrack;
            SelectedSubtitleTrack = Player.ActiveSubtitleTrack;
            SyncSubtitleOption();
        }
        finally
        {
            suppressTrackSync = false;
        }

        OnPropertyChanged(nameof(HasSubtitles));
        OnPropertyChanged(nameof(HasChapters));
        OnPropertyChanged(nameof(HasMultipleAudioTracks));
        PreviousChapterCommand.NotifyCanExecuteChanged();
        NextChapterCommand.NotifyCanExecuteChanged();
        CycleAudioTrackCommand.NotifyCanExecuteChanged();
        CycleSubtitleTrackCommand.NotifyCanExecuteChanged();
    }

    private void RefreshVideoRenditions()
    {
        VideoRendition? active = Player.ActiveVideoRendition;
        var qualities = Player.VideoRenditions
            .GroupBy(rendition => (rendition.Width, rendition.Height, rendition.Bandwidth))
            .Select(group => new VideoQualityOption(group.ToList()))
            .OrderByDescending(option => option.Renditions[0].Height)
            .ThenByDescending(option => option.Renditions[0].Bandwidth)
            .ToList();
        var angles = Player.VideoRenditions
            .Where(rendition => !string.IsNullOrWhiteSpace(rendition.Name))
            .Select(rendition => rendition.Name)
            .Distinct(StringComparer.Ordinal)
            .Select(name => new VideoAngleOption(name))
            .ToList();

        isVideoRenditionLoaded = false;
        VideoQualityOptions = qualities;
        CameraAngleOptions = angles;
        SelectedVideoQualityOption = active is null
            ? qualities.FirstOrDefault()
            : qualities.FirstOrDefault(option =>
                option.Renditions.Any(rendition => rendition.StreamIndex == active.StreamIndex));
        SelectedCameraAngleOption = active is null || string.IsNullOrWhiteSpace(active.Name)
            ? angles.FirstOrDefault()
            : angles.FirstOrDefault(option => string.Equals(option.Name, active.Name, StringComparison.Ordinal));
        isVideoRenditionLoaded = true;
    }

    private void SelectVideoRendition(IReadOnlyList<VideoRendition> candidates, string? angleName)
    {
        VideoRendition? target = !string.IsNullOrWhiteSpace(angleName)
            ? candidates.FirstOrDefault(rendition =>
                string.Equals(rendition.Name, angleName, StringComparison.Ordinal))
            : null;
        target ??= candidates.FirstOrDefault(rendition => rendition.IsDefault);
        target ??= candidates.FirstOrDefault();
        if (target is not null)
            Player.SelectVideoRendition(target);
    }

    private void OnAudioTracksChanged(object? sender, EventArgs e) => Post(RefreshTracks);

    private void OnAudioTrackChanged(object? sender, AudioTrack? track) => Post(() =>
    {
        suppressTrackSync = true;
        try
        {
            SelectedAudioTrack = Player.ActiveAudioTrack;
        }
        finally
        {
            suppressTrackSync = false;
        }
    });

    private void OnVideoRenditionsChanged(object? sender, EventArgs e) => Post(RefreshVideoRenditions);

    private void OnVideoRenditionChanged(object? sender, VideoRendition? rendition) => Post(() =>
    {
        RefreshVideoRenditions();
        UpdatePictureAspectRatio();
        UpdatePreferredOrientation();
        OfferPictureInPicture();
    });

    private void OnSubtitleTracksChanged(object? sender, EventArgs e) => Post(RefreshTracks);

    private void OnSubtitleTrackChanged(object? sender, SubtitleTrack? track) => Post(() =>
    {
        suppressTrackSync = true;
        try
        {
            SelectedSubtitleTrack = Player.ActiveSubtitleTrack;
        }
        finally
        {
            suppressTrackSync = false;
        }
    });

    private void OnChaptersChanged(object? sender, EventArgs e) => Post(RefreshTracks);
}

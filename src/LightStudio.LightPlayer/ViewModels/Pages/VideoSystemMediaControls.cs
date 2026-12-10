using System;
using LightStudio.LightPlayer.Services.Playback;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>
/// The OS transport controls while the video page holds them: the lock screen, the notification
/// and the media keys drive the video, and the video's title, state and progress go back to them.
/// </summary>
/// <param name="playPause">Runs on the OS play/pause request.</param>
/// <param name="step">Runs on the OS next (1) or previous (-1) request.</param>
/// <param name="seek">Runs on the OS seek request, with the position from the start of the seekable range.</param>
/// <param name="title">The title the controls show.</param>
/// <param name="isPlaying">Whether the controls show the video as running.</param>
/// <param name="position">The position the controls show, from the start of the seekable range.</param>
/// <param name="duration">The length the controls show.</param>
internal sealed class VideoSystemMediaControls(
    Action playPause,
    Action<int> step,
    Action<TimeSpan> seek,
    Func<string> title,
    Func<bool> isPlaying,
    Func<TimeSpan> position,
    Func<TimeSpan> duration)
{
    private SystemMediaSession? mediaSession;

    /// <summary>Whether the controls are held at all.</summary>
    public bool IsHeld => mediaSession is not null;

    /// <summary>Takes over <paramref name="session"/>; any session held before has to be released first.</summary>
    public void Take(SystemMediaSession session)
    {
        mediaSession = session;
        session.PlayPauseRequested += OnSystemPlayPauseRequested;
        session.NextRequested += OnSystemNextRequested;
        session.PreviousRequested += OnSystemPreviousRequested;
        session.SeekRequested += OnSystemSeekRequested;

        // Videos carry no cover, so the album art of the suspended track has to be cleared as well.
        session.SetArtwork(null);
        PushMetadata();
        PushState();
        PushProgress();
    }

    /// <summary>Gives the controls back; false when none were held.</summary>
    public bool Release()
    {
        if (mediaSession is not { } session)
        {
            return false;
        }

        mediaSession = null;
        session.PlayPauseRequested -= OnSystemPlayPauseRequested;
        session.NextRequested -= OnSystemNextRequested;
        session.PreviousRequested -= OnSystemPreviousRequested;
        session.SeekRequested -= OnSystemSeekRequested;
        session.Dispose();
        return true;
    }

    public void PushMetadata() =>
        mediaSession?.SetNowPlaying(title(), string.Empty, string.Empty);

    public void PushState() => mediaSession?.SetPlaybackState(isPlaying());

    public void PushProgress() => mediaSession?.SetPlaybackProgress(position(), duration());

    private void OnSystemPlayPauseRequested() => playPause();

    private void OnSystemNextRequested() => step(1);

    private void OnSystemPreviousRequested() => step(-1);

    private void OnSystemSeekRequested(TimeSpan target) => seek(target);
}

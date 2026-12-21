using System;
using System.Collections.Generic;
using System.Diagnostics;
using AVFoundation;
using Avalonia.Threading;
using Foundation;
using LightStudio.LightPlayer.Services.Playback;
using MediaPlayer;
using UIKit;

namespace LightStudio.LightPlayer.iOS.Services;

internal sealed class IosSystemMediaControls : ISystemMediaControls, IDisposable
{
    private readonly MPNowPlayingInfo info = new();
    private readonly List<(MPRemoteCommand Command, NSObject Target)> targets = [];
    private readonly NSObject interruption;
    private readonly NSObject routeChange;
    private bool playing;
    private bool resumeAfterInterruption;
    private bool hasItem;
    private bool disposed;
    // The elapsed time last handed to the system, which it extrapolates from while playing.
    private double publishedElapsed;
    private long publishedAt;
    private bool publishedPlaying;

    public IosSystemMediaControls()
    {
        var commands = MPRemoteCommandCenter.Shared;
        Add(commands.TogglePlayPauseCommand, _ => PlayPauseRequested?.Invoke());
        Add(commands.PlayCommand, _ => { if (!playing) PlayPauseRequested?.Invoke(); });
        Add(commands.PauseCommand, _ => { if (playing) PlayPauseRequested?.Invoke(); });
        Add(commands.NextTrackCommand, _ => NextRequested?.Invoke());
        Add(commands.PreviousTrackCommand, _ => PreviousRequested?.Invoke());
        Add(commands.ChangePlaybackPositionCommand, command =>
        {
            if (command is MPChangePlaybackPositionCommandEvent position)
                SeekRequested?.Invoke(TimeSpan.FromSeconds(position.PositionTime));
        });
        interruption = AVAudioSession.Notifications.ObserveInterruption((_, args) =>
        {
            if (args.InterruptionType == AVAudioSessionInterruptionType.Began)
            {
                Dispatch(() =>
                {
                    if (!playing) return;
                    resumeAfterInterruption = true;
                    PlayPauseRequested?.Invoke();
                });
            }
            else
            {
                var shouldResume = (args.Option & AVAudioSessionInterruptionOptions.ShouldResume) != 0;
                Dispatch(() =>
                {
                    if (resumeAfterInterruption && shouldResume && !playing) PlayPauseRequested?.Invoke();
                    resumeAfterInterruption = false;
                });
            }
        });
        routeChange = AVAudioSession.Notifications.ObserveRouteChange((_, args) =>
        {
            if (args.Reason == AVAudioSessionRouteChangeReason.OldDeviceUnavailable)
                Dispatch(() =>
                {
                    resumeAfterInterruption = false;
                    if (playing) PlayPauseRequested?.Invoke();
                });
        });
    }

    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action<TimeSpan>? SeekRequested;

    public void SetNowPlaying(string title, string artist, string album) => Dispatch(() =>
    {
        info.Title = title;
        info.Artist = artist;
        info.AlbumTitle = album;
        // A new item invalidates the previous artwork until its own is resolved.
        info.Artwork = null;
        Update();
    });

    public void SetPlaybackState(bool isPlaying, bool hasItem) => Dispatch(() =>
    {
        playing = isPlaying;
        if (isPlaying) resumeAfterInterruption = false;
        this.hasItem = hasItem;
        info.PlaybackRate = isPlaying ? 1 : 0;
        foreach (var (command, _) in targets) command.Enabled = hasItem;
        Update();
    });

    public void SetArtwork(byte[]? artworkContent) => Dispatch(() =>
    {
        // The system can still run a replaced artwork's request block, so its image is left to the GC.
        info.Artwork = null;
        if (artworkContent is { Length: > 0 })
        {
            using var data = NSData.FromArray(artworkContent);
            if (UIImage.LoadFromData(data) is { } image)
                info.Artwork = new MPMediaItemArtwork(image.Size, _ => image);
        }
        Update();
    });

    public void SetPlaybackProgress(TimeSpan position, TimeSpan duration) => Dispatch(() =>
    {
        var durationChanged = info.PlaybackDuration != duration.TotalSeconds;
        info.ElapsedPlaybackTime = position.TotalSeconds;
        info.PlaybackDuration = duration.TotalSeconds;
        MPRemoteCommandCenter.Shared.ChangePlaybackPositionCommand.Enabled = hasItem && duration > TimeSpan.Zero;
        // The system advances the elapsed time itself, so only a new duration or a jump is published.
        var expected = publishedElapsed + (publishedPlaying ? Stopwatch.GetElapsedTime(publishedAt).TotalSeconds : 0);
        if (durationChanged || Math.Abs(position.TotalSeconds - expected) > 1)
            Update();
    });

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        interruption.Dispose();
        routeChange.Dispose();
        foreach (var (command, target) in targets)
        {
            command.RemoveTarget(target);
            target.Dispose();
        }
        targets.Clear();
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying = null!;
    }

    private void Add(MPRemoteCommand command, Action<MPRemoteCommandEvent> action)
    {
        var target = command.AddTarget(args =>
        {
            Dispatch(() => action(args));
            return MPRemoteCommandHandlerStatus.Success;
        });
        targets.Add((command, target));
    }

    private void Dispatch(Action action) => Dispatcher.UIThread.Post(() =>
    {
        if (!disposed) action();
    });

    private void Update()
    {
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying = hasItem ? info : null!;
        publishedElapsed = info.ElapsedPlaybackTime ?? 0;
        publishedAt = Stopwatch.GetTimestamp();
        publishedPlaying = hasItem && playing;
    }
}
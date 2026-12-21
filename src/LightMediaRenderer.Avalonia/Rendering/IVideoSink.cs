using System;
using System.Threading;
using System.Threading.Tasks;
using LightMediaRenderer.Avalonia.Diagnostics;
using LightMediaRenderer.Contracts;
using LightStudio.FfmpegShim.Core;
using LightStudio.FfmpegShim.Media;

namespace LightMediaRenderer.Avalonia.Rendering;

/// <summary>
/// Receives frames that are due for display. Implemented by the Avalonia control, but nothing in
/// the pipeline depends on Avalonia: an off-screen encoder or a test double implements the same
/// two methods.
/// </summary>
public interface IVideoSink
{
    /// <summary>
    /// Called from the video scheduler thread when <paramref name="frame"/> reaches its
    /// presentation time. The sink must call <see cref="VideoFrame.AddRef"/> if it keeps the frame
    /// past the call and <see cref="VideoFrame.Release"/> when done; the scheduler releases its own
    /// reference immediately after this returns.
    /// </summary>
    void Present(VideoFrame frame);

    /// <summary>Drops any retained frame, e.g. when playback stops.</summary>
    void ClearVideo();
}

/// <summary>
/// A sink that takes frames ahead of their presentation time and picks, on the thread that draws, the one due for
/// each display refresh. <see cref="IVideoSink.Present"/> still shows a frame at once and discards the queue.
/// </summary>
public interface IVideoFrameQueue : IVideoSink
{
    /// <summary>Whether frames should be queued now; when false the scheduler presents them at their time.</summary>
    bool IsQueueEnabled { get; }

    /// <summary>Frames queued and not yet shown.</summary>
    int QueuedFrameCount { get; }

    /// <summary>
    /// Queues <paramref name="frame"/> to be shown once <paramref name="timeline"/> reaches it. Frames arrive in
    /// presentation order. The sink must <see cref="VideoFrame.AddRef"/> what it keeps, as with
    /// <see cref="IVideoSink.Present"/>.
    /// </summary>
    void Enqueue(VideoFrame frame, VideoPresentationTimeline timeline);

    /// <summary>Completes once fewer than <paramref name="capacity"/> frames are queued.</summary>
    Task WaitForSpaceAsync(int capacity, CancellationToken cancellationToken);
}

/// <summary>What a frame queue needs to time the frames handed to it.</summary>
public sealed class VideoPresentationTimeline(MasterClock clock, Func<int> currentSerial, StatisticsCollector statistics)
{
    public MasterClock Clock { get; } = clock;

    /// <summary>Serial of the current packet run; queued frames of another serial are discarded.</summary>
    public Func<int> CurrentSerial { get; } = currentSerial;

    /// <summary>Receives the frames the queue shows or skips, and the A/V offset at display.</summary>
    public StatisticsCollector Statistics { get; } = statistics;
}

/// <summary>A sink that tells when it has taken the frame presented to it last for drawing.</summary>
public interface IVideoDrawFeedback
{
    /// <summary>Whether the most recently presented frame has not been taken for drawing yet.</summary>
    bool IsDrawPending { get; }

    /// <summary>Completes when the sink next takes a frame for drawing, or at once when none is waiting.</summary>
    Task WaitForDrawAsync(CancellationToken cancellationToken);
}

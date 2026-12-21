using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using LightMediaRenderer.Contracts;
using LightMediaRenderer.Shaders;
using LightMediaRenderer.Subtitles;
using LightStudio.FfmpegShim.Core;
using LightMediaRenderer.Avalonia.Rendering;
using LightMediaRenderer.Avalonia.Threading;
using SkiaSharp;

namespace LightMediaRenderer.Avalonia.Controls;

// Render-thread presentation: frames are queued ahead of their time and a VideoPresenter picks the one due for each
// display refresh on the compositor's thread, drawing it there along with its subtitles.
public partial class VideoView
{
    // Elsewhere frames are presented at their time and drawn through the UI thread.
    private static readonly bool RenderThreadPresentation = OperatingSystem.IsWindows();

    // A presenter woken this long ago and not called back since is not being rendered, as when its window stopped
    // drawing, so frames go back to being presented at their time.
    private const double PresenterStallSeconds = 0.25;

    private const double ChapterSyncSeconds = 0.25;

    private readonly Queue<VideoFrame> queuedFrames = new();
    private readonly AsyncSignal dequeued = new();
    private VideoPresentationTimeline? queueTimeline;
    private FrameShape? shownShape;
    private CompositionCustomVisual? presenterVisual;
    private VideoPresenterLayout? postedLayout;
    private Size presenterSize;
    private volatile bool presenterAttached;
    private volatile bool hasChapters;
    private bool presenterClockRunning;
    private int presenterIdle = 1;
    private double presenterActiveAt;
    private double lastChapterSync;
    private int redrawRequested;
    private int shownUpdatePending;
    private int shownShapeChanged;

    bool IVideoFrameQueue.IsQueueEnabled =>
        presenterAttached &&
        (Volatile.Read(ref presenterIdle) == 1 ||
         MediaTime.Now - Volatile.Read(ref presenterActiveAt) < PresenterStallSeconds ||
         QueuedFrameCount == 0);

    int IVideoFrameQueue.QueuedFrameCount => QueuedFrameCount;

    private int QueuedFrameCount
    {
        get
        {
            lock (frameSync)
                return queuedFrames.Count;
        }
    }

    void IVideoFrameQueue.Enqueue(VideoFrame frame, VideoPresentationTimeline timeline)
    {
        if (!VideoFrameCapabilities.IsExternalTextureCurrent(frame))
            return;

        lock (frameSync)
        {
            queueTimeline = timeline;
            queuedFrames.Enqueue(frame.AddRef());
        }

        WakePresenter();
    }

    Task IVideoFrameQueue.WaitForSpaceAsync(int capacity, CancellationToken cancellationToken)
    {
        int version = dequeued.Version;
        if (QueuedFrameCount < capacity)
            return Task.CompletedTask;

        // The presenter rests while the clock is stopped, and whoever waits for it to take a frame needs it back.
        WakePresenter();
        return dequeued.WaitAsync(version, cancellationToken);
    }

    private bool AttachPresenter()
    {
        if (!RenderThreadPresentation || ElementComposition.GetElementVisual(this) is not { } element)
            return false;

        CompositionCustomVisual presenter = element.Compositor.CreateCustomVisual(new VideoPresenter(this));
        ElementComposition.SetElementChildVisual(this, presenter);
        presenterVisual = presenter;
        postedLayout = null;
        presenterSize = default;
        Volatile.Write(ref presenterActiveAt, MediaTime.Now);
        Interlocked.Exchange(ref presenterIdle, 0);
        presenterAttached = true;
        presenter.SendHandlerMessage(VideoPresenter.Wake);
        return true;
    }

    private void DetachPresenter()
    {
        if (presenterVisual is not { } presenter)
            return;

        presenterAttached = false;
        if (ReferenceEquals(ElementComposition.GetElementChildVisual(this), presenter))
            ElementComposition.SetElementChildVisual(this, null);
        presenterVisual = null;
        postedLayout = null;

        VideoFrame[]? discarded;
        lock (frameSync)
            discarded = TakeQueuedFramesLocked();
        ReleaseDiscarded(discarded);
    }

    private VideoFrame[]? TakeQueuedFramesLocked()
    {
        if (queuedFrames.Count == 0)
            return null;

        VideoFrame[] taken = queuedFrames.ToArray();
        queuedFrames.Clear();
        return taken;
    }

    private void ReleaseDiscarded(VideoFrame[]? discarded)
    {
        if (discarded is null)
            return;

        foreach (VideoFrame frame in discarded)
            frame.Release();
        dequeued.Pulse();
    }

    private void RequestPresenterRedraw()
    {
        Volatile.Write(ref redrawRequested, 1);
        WakePresenter();
    }

    private void WakePresenter()
    {
        if (Interlocked.Exchange(ref presenterIdle, 0) == 0)
            return;

        Volatile.Write(ref presenterActiveAt, MediaTime.Now);
        Dispatcher.UIThread.Post(
            () => presenterVisual?.SendHandlerMessage(VideoPresenter.Wake),
            DispatcherPriority.Render);
    }

    /// <summary>Render thread: whether something asked for a redraw since the last tick.</summary>
    internal bool TakeRedrawRequest() => Interlocked.Exchange(ref redrawRequested, 0) != 0;

    /// <summary>Render thread: lets the presenter stop ticking unless work arrived meanwhile.</summary>
    internal bool TryIdlePresenter()
    {
        Interlocked.Exchange(ref presenterIdle, 1);
        bool pending;
        lock (frameSync)
            pending = Volatile.Read(ref redrawRequested) != 0 || (presenterClockRunning && queuedFrames.Count > 0);
        if (!pending)
            return true;

        Interlocked.Exchange(ref presenterIdle, 0);
        return false;
    }

    /// <summary>
    /// Render thread: shows the newest queued frame due on the refresh after this tick and releases the ones it
    /// passed over into <paramref name="released"/>.
    /// </summary>
    /// <param name="active">Whether frames remain queued against a running clock.</param>
    /// <returns>Whether the frame on screen changed.</returns>
    internal bool AdvanceQueue(VideoPresentationPacer pacer, double now, List<VideoFrame> released, out bool active)
    {
        active = false;
        Volatile.Write(ref presenterActiveAt, now);
        VideoPresentationTimeline? timeline;
        lock (frameSync)
        {
            timeline = queueTimeline;
            if (timeline is null || queuedFrames.Count == 0)
            {
                presenterClockRunning = false;
                return false;
            }
        }

        int serial = timeline.CurrentSerial();
        double master = timeline.Clock.Get();
        bool running = MediaTime.IsValid(master) && !timeline.Clock.Video.IsPaused;
        double speed = Math.Max(0.01, timeline.Clock.Speed);
        double target = running ? pacer.MediaAtDisplay(master, now, speed) : double.NaN;

        VideoFrame? shown = null;
        double shownPts = 0;
        double shownPhase = 0;
        int skipped = 0;
        bool dequeuedAny = false;
        bool shapeChanged = false;
        VideoFrame? previous = null;
        VideoDeinterlaceHistory? previousHistory = null;
        lock (frameSync)
        {
            while (queuedFrames.TryPeek(out VideoFrame? stale) && stale.Serial != serial)
            {
                released.Add(queuedFrames.Dequeue());
                dequeuedAny = true;
            }

            while (running && queuedFrames.TryPeek(out VideoFrame? head))
            {
                double phase = pacer.Phase(head.Pts, target, speed);
                if (phase > pacer.Edge)
                    break;

                queuedFrames.Dequeue();
                dequeuedAny = true;
                if (shown is not null)
                {
                    released.Add(shown);
                    skipped++;
                }

                shown = head;
                shownPts = head.Pts;
                shownPhase = phase;
            }

            if (shown is not null)
                shapeChanged = ShowFrameLocked(shown, out previous, out previousHistory);

            presenterClockRunning = running;
            active = running && queuedFrames.Count > 0;
        }

        previous?.Release();
        previousHistory?.Release();
        if (dequeuedAny)
            dequeued.Pulse();

        if (shown is null)
            return false;

        timeline.Statistics.CountPresentedVideoFrame();
        for (int i = 0; i < skipped; i++)
            timeline.Statistics.CountDroppedVideoFrame();
        timeline.Statistics.AudioVideoDrift = shownPts - target;
        if (skipped == 0)
            pacer.Chosen(shownPhase);

        OnFrameShown(shapeChanged, now);
        return true;
    }

    // Keeps what the UI thread derives from the picture current without a dispatcher round trip per frame.
    private void OnFrameShown(bool shapeChanged, double now)
    {
        bool chapter = hasChapters && now - lastChapterSync >= ChapterSyncSeconds;
        if (!shapeChanged && !chapter)
            return;

        if (chapter)
            lastChapterSync = now;
        if (shapeChanged)
            Volatile.Write(ref shownShapeChanged, 1);
        if (Interlocked.Exchange(ref shownUpdatePending, 1) == 1)
            return;

        Dispatcher.UIThread.Post(
            () =>
            {
                Interlocked.Exchange(ref shownUpdatePending, 0);
                SyncSelectedChapter();
                if (Interlocked.Exchange(ref shownShapeChanged, 0) != 0)
                    InvalidateVisual();
            },
            DispatcherPriority.Render);
    }

    // The picture itself is the presenter's; this keeps the UI-side state that follows it and hands the presenter
    // what it needs to draw.
    private void RenderWithPresenter(DrawingContext context, Rect bounds, CompositionCustomVisual presenter)
    {
        VideoFrame? frame;
        VideoRenderCaptureRequest? capture;
        lock (frameSync)
        {
            frame = currentFrame?.AddRef();
            capture = captureRequest is { Task.IsCompleted: false } pending ? pending : null;
        }

        bool visible = bounds.Width > 0 && bounds.Height > 0;
        double renderScaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        try
        {
            IsHdrContent = frame is { Width: > 0, Height: > 0 } && HdrContentHint.IsHdr(frame);
            bool hasHdrContent = EnableHdrPassthrough && IsHdrContent && visible;
            hdrContentHint.Update(hasHdrContent, hasHdrContent ? HdrContentHint.Describe(frame!, ToneMapping) : null);

            if (frame is { Width: > 0, Height: > 0 } && visible)
                OfferDeviceScaling(frame, bounds, ComputeDestination(frame, bounds), renderScaling);
            else if (frame is null && visible)
            {
                // An empty view is the only chance to tell the decoders what this backend can draw
                // before they open, which is when they have to decide how to decode.
                context.Custom(new VideoSurfaceProbeOperation(bounds, ScalingQuality, EnableHdrPassthrough, ReportOutput));
            }
        }
        finally
        {
            frame?.Release();
        }

        // Composition objects can only be created here, so the read fence's poll target is made before a draw needs it.
        Compositor compositor = presenter.Compositor;
        VideoSurfaceReadFence.GetPollTarget(compositor);

        AssDocument? subtitles = visible && Subtitles is { } script ? StyleSubtitles(script) : null;
        BitmapSubtitleDocument? bitmapSubtitles = visible && subtitles is null ? BitmapSubtitles : null;
        var layout = new VideoPresenterLayout(
            bounds,
            Stretch,
            renderScaling,
            DebandingQuality,
            ScalingQuality,
            DownscalingQuality,
            ShaderPackageOverride,
            EnableHdrPassthrough,
            DisplayPanelBitDepth,
            ToneMapping,
            subtitles is null ? null : subtitleRenderer ??= new AssSubtitleRenderer(),
            subtitles,
            bitmapSubtitles is null ? null : bitmapSubtitleRenderer ??= new BitmapSubtitleRenderer(),
            bitmapSubtitles,
            SubtitleBrightnessMode,
            capture,
            compositor);

        if (presenterSize != bounds.Size)
        {
            presenterSize = bounds.Size;
            presenter.Size = new Vector(bounds.Width, bounds.Height);
        }

        if (capture is not null || layout != postedLayout)
        {
            postedLayout = layout;
            presenter.SendHandlerMessage(layout);
        }
    }

    /// <summary>Render thread: draws the frame on screen and its subtitles.</summary>
    internal void DrawPresentation(ImmediateDrawingContext context, VideoPresenterLayout layout)
    {
        Rect bounds = layout.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        VideoFrame? frame;
        VideoDeinterlaceHistory? history;
        long sequence;
        TimeSpan time;
        lock (frameSync)
        {
            frame = currentFrame?.AddRef();
            history = frame is not null && frame.FieldOrder.IsInterlaced()
                ? (deinterlaceHistory ??= new VideoDeinterlaceHistory(RenderThreadScheduler.DisposeOnRenderThread)).AddRef()
                : null;
            sequence = frameSequence;
            time = currentFrameTime;
        }

        // Filling crops the picture at the control's edges, which also keeps the pipeline's work to what shows.
        using ImmediateDrawingContext.PushedState clip =
            layout.Stretch == Stretch.UniformToFill ? context.PushClip(bounds) : default;

        // Without a picture the subtitles still have to land somewhere, so they use the whole control.
        Rect destination = bounds;
        SKSize storage = default;
        SKSize scriptStorage = default;
        if (frame is { Width: > 0, Height: > 0 })
        {
            destination = ComputeDestination(frame, bounds, layout.Stretch);
            Rect drawn = frame.CoversOutput ? bounds : destination;
            VideoScalingQuality quality = IsAtOutputSize(frame, drawn, layout.RenderScaling)
                ? VideoScalingQuality.Bilinear
                : VideoScalers.SelectQuality(
                    layout.ScalingQuality,
                    layout.DownscalingQuality,
                    frame.Width,
                    frame.Height,
                    destination.Width * layout.RenderScaling,
                    destination.Height * layout.RenderScaling);

            Size natural = NaturalSize(frame);
            storage = new SKSize((float)natural.Width, (float)natural.Height);
            Size coded = NaturalSize(frame, applyPixelAspect: false);
            scriptStorage = new SKSize((float)coded.Width, (float)coded.Height);

            // The operation takes over the frame and history references.
            using var operation = new VideoDrawOperation(
                frame,
                bounds,
                drawn,
                layout.Debanding,
                quality,
                layout.ScalingQuality,
                layout.DownscalingQuality,
                layout.ShaderPackageOverride,
                layout.EnableHdrPassthrough,
                layout.DisplayPanelBitDepth,
                layout.Capture,
                outputChanged: ReportOutput,
                deinterlaceHistory: history,
                frameSequence: sequence,
                compositor: layout.Compositor,
                toneMapping: layout.ToneMapping,
                toneMappingOutputChanged: HdrContentHint.IsHdr(frame) ? ReportAutomaticToneMapping : null,
                captureArea: destination);
            operation.Render(context);
        }
        else
        {
            frame?.Release();
            history?.Release();
        }

        if (layout is { Subtitles: { } subtitles, SubtitleRenderer: { } renderer })
        {
            // Authored scripts are placed on the picture itself, while plain text stays on the visible part of it.
            new SubtitleDrawOperation(
                renderer,
                subtitles,
                time,
                bounds,
                subtitles.IsPlainText ? destination.Intersect(bounds) : destination,
                scriptStorage,
                layout.SubtitleBrightnessMode,
                outputLuminance).Render(context);
        }
        else if (layout is { BitmapSubtitles: { } bitmapSubtitles, BitmapSubtitleRenderer: { } bitmapRenderer })
        {
            new BitmapSubtitleDrawOperation(
                bitmapRenderer,
                bitmapSubtitles,
                time,
                bounds,
                destination,
                storage,
                layout.SubtitleBrightnessMode,
                outputLuminance).Render(context);
        }
    }

    /// <summary>What the UI thread derives from the frame on screen: its layout, scaling offer, and HDR hint.</summary>
    private readonly record struct FrameShape(
        int Width,
        int Height,
        int SourceWidth,
        int SourceHeight,
        double PixelAspectRatio,
        int Rotation,
        bool MirrorHorizontally,
        bool HasSurface,
        bool IsHardwareScaled,
        bool CoversOutput,
        HdrContentHint.Metadata? Hdr)
    {
        public static FrameShape Of(VideoFrame frame) => new(
            frame.Width,
            frame.Height,
            frame.SourceWidth,
            frame.SourceHeight,
            frame.PixelAspectRatio,
            frame.Rotation,
            frame.MirrorHorizontally,
            frame.HasSurface,
            frame.IsHardwareScaled,
            frame.CoversOutput,
            HdrContentHint.IsHdr(frame) ? HdrContentHint.Describe(frame) : null);
    }
}

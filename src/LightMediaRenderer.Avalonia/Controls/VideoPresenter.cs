using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using LightMediaRenderer.Contracts;
using LightMediaRenderer.Subtitles;
using LightStudio.FfmpegShim.Core;
using LightMediaRenderer.Avalonia.Rendering;

namespace LightMediaRenderer.Avalonia.Controls;

/// <summary>What <see cref="VideoView"/> hands its presenter on the UI thread for drawing.</summary>
internal sealed record VideoPresenterLayout(
    Rect Bounds,
    Stretch Stretch,
    double RenderScaling,
    VideoDebandingQuality Debanding,
    VideoScalingQuality ScalingQuality,
    VideoScalingQuality DownscalingQuality,
    string? ShaderPackageOverride,
    bool EnableHdrPassthrough,
    int DisplayPanelBitDepth,
    VideoSdrToneMappingOptions? ToneMapping,
    AssSubtitleRenderer? SubtitleRenderer,
    AssDocument? Subtitles,
    BitmapSubtitleRenderer? BitmapSubtitleRenderer,
    BitmapSubtitleDocument? BitmapSubtitles,
    SubtitleBrightnessMode SubtitleBrightnessMode,
    VideoRenderCaptureRequest? Capture,
    Compositor? Compositor);

/// <summary>
/// Shows <see cref="VideoView"/>'s queued frames from the compositor's render thread: on every tick it picks the frame
/// due for the next refresh and redraws only when that changes, so the picture never waits on the UI thread.
/// </summary>
internal sealed class VideoPresenter(VideoView view) : CompositionCustomVisualHandler
{
    public static readonly object Wake = new();

    private readonly VideoPresentationPacer pacer = new();
    private readonly List<VideoFrame> released = [];
    private VideoPresenterLayout? layout;

    public override void OnMessage(object message)
    {
        if (message is VideoPresenterLayout next)
        {
            layout = next;
            Invalidate();
        }

        RegisterForNextAnimationFrameUpdate();
    }

    public override void OnAnimationFrameUpdate()
    {
        RenderThreadScheduler.Capture();
        double now = MediaTime.Now;
        pacer.Tick(now);
        bool changed = view.AdvanceQueue(pacer, now, released, out bool active);
        foreach (VideoFrame frame in released)
            frame.Release();
        released.Clear();

        if (changed | view.TakeRedrawRequest())
            Invalidate();

        if (active || !view.TryIdlePresenter())
            RegisterForNextAnimationFrameUpdate();
        else
            pacer.Idle();
    }

    public override void OnRender(ImmediateDrawingContext drawingContext)
    {
        if (layout is { } current)
            view.DrawPresentation(drawingContext, current);
    }
}

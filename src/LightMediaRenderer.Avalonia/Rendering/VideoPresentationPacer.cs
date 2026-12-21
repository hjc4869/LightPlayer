using System;

namespace LightMediaRenderer.Avalonia.Rendering;

/// <summary>
/// Times queued video frames against display refreshes, on the thread that draws them.
/// </summary>
/// <remarks>
/// A frame drawn on one compositor tick reaches the screen on the next refresh, so frames are chosen for the media
/// time at that refresh. A frame is due once its phase -- its distance from that time, in refresh intervals -- is at
/// or below the rounding edge. The edge moves within 0.4 to 0.6 to stay clear of where frames have been landing, so
/// clock jitter cannot make a frame alternate between two refreshes.
/// </remarks>
internal sealed class VideoPresentationPacer
{
    private const double DefaultInterval = 1.0 / 60;
    private const double Margin = 0.1;
    private const double MinimumEdge = 0.4;
    private const double MaximumEdge = 0.6;
    private const double OffsetResetSeconds = 0.005;
    private const int IntervalResetSamples = 8;

    private double lastTick = double.NaN;
    private int rejectedIntervals;
    private double offset = double.NaN;
    private double offsetSpeed;

    /// <summary>Estimated refresh interval in seconds.</summary>
    public double Interval { get; private set; } = DefaultInterval;

    /// <summary>Highest phase at which a frame counts as due.</summary>
    public double Edge { get; private set; } = 0.5;

    /// <summary>Records a compositor tick at <paramref name="now"/>.</summary>
    public void Tick(double now)
    {
        if (!double.IsNaN(lastTick))
        {
            double delta = now - lastTick;
            if (delta >= Interval * 0.5 && delta <= Interval * 1.5)
            {
                Interval += (delta - Interval) / 16;
                rejectedIntervals = 0;
            }
            else if (delta > 0 && delta < 0.25 && ++rejectedIntervals >= IntervalResetSamples)
            {
                // A steady run of intervals the estimate rejects means the refresh rate itself changed.
                Interval = delta;
                rejectedIntervals = 0;
            }
        }

        lastTick = now;
    }

    /// <summary>Forgets the last tick, so the gap until the next one is not taken for a refresh interval.</summary>
    public void Idle()
    {
        lastTick = double.NaN;
        rejectedIntervals = 0;
    }

    /// <summary>Media time at the refresh after the current tick.</summary>
    /// <param name="master">Master clock reading taken at <paramref name="now"/>.</param>
    public double MediaAtDisplay(double master, double now, double speed)
    {
        // The clock's offset from the wall clock is smoothed: audio position updates move it by fractions of a
        // millisecond, which near a rounding edge would otherwise decide the refresh a frame lands on.
        double raw = master - now * speed;
        if (double.IsNaN(offset) || speed != offsetSpeed || Math.Abs(raw - offset) > OffsetResetSeconds)
        {
            offset = raw;
            offsetSpeed = speed;
        }
        else
        {
            offset += (raw - offset) / 16;
        }

        return offset + (now + Interval) * speed;
    }

    /// <summary>Distance of <paramref name="pts"/> from <paramref name="mediaAtDisplay"/> in refresh intervals.</summary>
    public double Phase(double pts, double mediaAtDisplay, double speed) =>
        (pts - mediaAtDisplay) / (Interval * speed);

    /// <summary>Moves the edge away from the phase a frame was just chosen at, when it was chosen on time.</summary>
    public void Chosen(double phase)
    {
        if (phase <= Edge - 1)
            return;

        if (Edge - phase < Margin)
            Edge = Math.Min(MaximumEdge, phase + Margin);
        else if (phase - (Edge - 1) < Margin)
            Edge = Math.Max(MinimumEdge, phase + 1 - Margin);
    }
}

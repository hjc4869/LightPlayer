#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace LightStudio.FfmpegShim.Core;

/// <summary>
/// Monotonic high-resolution time source shared by every pipeline component. Playback timing is
/// expressed in seconds as <see cref="double"/> because that is the unit FFmpeg presentation
/// timestamps rescale into most naturally; only the public player surface converts to
/// <see cref="TimeSpan"/>.
/// </summary>
public static class MediaTime
{
    private const uint OneMillisecond = 1;
    private const uint TimerNoError = 0;

    /// <summary>Sentinel for "this item carries no usable presentation timestamp".</summary>
    public const double NoTimestamp = double.NaN;

    private static readonly double TicksToSeconds = 1.0 / Stopwatch.Frequency;

    /// <summary>Seconds since an arbitrary fixed origin, immune to wall-clock adjustments.</summary>
    public static double Now => Stopwatch.GetTimestamp() * TicksToSeconds;

    public static bool IsValid(double timestamp) => !double.IsNaN(timestamp);

    public static TimeSpan ToTimeSpan(double seconds) =>
        IsValid(seconds) ? TimeSpan.FromSeconds(Math.Max(0, seconds)) : TimeSpan.Zero;

    /// <summary>
    /// Requests Windows' one-millisecond multimedia timer period until the returned lease is
    /// disposed. This improves the precision of scheduler and dispatcher waits.
    /// </summary>
    /// <remarks>
    /// Calls are balanced individually as required by <c>timeBeginPeriod</c>. Windows versions
    /// before 10 2004 applied the request globally; current Windows normally scopes its effect to
    /// the requesting process. Other platforms and unsupported Windows systems return a no-op
    /// lease.
    /// </remarks>
    public static IDisposable RequestHighResolutionTimerPeriod()
    {
        if (!OperatingSystem.IsWindows())
            return NoopTimerPeriodRequest.Instance;

        try
        {
            return TimeBeginPeriod(OneMillisecond) == TimerNoError
                ? new WindowsTimerPeriodRequest(OneMillisecond)
                : NoopTimerPeriodRequest.Instance;
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return NoopTimerPeriodRequest.Instance;
        }
    }

    private sealed class WindowsTimerPeriodRequest(uint period) : IDisposable
    {
        private int active = 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref active, 0) != 0)
                TimeEndPeriod(period);
        }
    }

    private sealed class NoopTimerPeriodRequest : IDisposable
    {
        public static NoopTimerPeriodRequest Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);
}

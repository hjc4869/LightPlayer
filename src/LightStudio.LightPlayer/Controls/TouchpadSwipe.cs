using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LightStudio.LightPlayer.Controls;

internal sealed class TouchpadSwipe
{
    private const double DipsPerWheelDelta = 50;
    private const double DirectionThreshold = 12;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMilliseconds(140);

    private readonly Control owner;
    private readonly Func<bool> canStart;
    private readonly Action<double> moved;
    private readonly Action<bool, TimeSpan> ended;
    private readonly Action? started;
    private readonly Action<Vector>? movedDown;
    private readonly DispatcherTimer idleTimer = new() { Interval = IdleTimeout };
    private readonly Stopwatch clock = new();
    private Vector travel;
    private Visual? scrollSource;
    private TimeSpan lastMovement;
    private State state;

    /// <param name="movedDown">
    /// When set, a gesture that starts downwards is followed too, reported as its travel in both
    /// directions; otherwise only sideways gestures are.
    /// </param>
    public TouchpadSwipe(Control owner, Func<bool> canStart, Action<double> moved,
        Action<bool, TimeSpan> ended, Action? started = null, Action<Vector>? movedDown = null)
    {
        this.owner = owner;
        this.canStart = canStart;
        this.moved = moved;
        this.ended = ended;
        this.started = started;
        this.movedDown = movedDown;
        idleTimer.Tick += OnIdle;
        owner.AddHandler(InputElement.PointerTouchPadWheelGestureStartedEvent, OnScrollStarted,
            RoutingStrategies.Bubble, handledEventsToo: true);
        owner.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        owner.AddHandler(InputElement.PointerTouchPadWheelGestureEndedEvent, OnScrollEnded,
            RoutingStrategies.Bubble, handledEventsToo: true);
        owner.AddHandler(InputElement.PointerTouchPadGestureMagnifyStartedEvent, (_, _) => Cancel(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        owner.AddHandler(InputElement.PointerTouchPadGestureMagnifyEvent, (_, _) => Cancel(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        owner.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
        {
            // A click between gestures must not hold off the next swipe.
            if (state != State.None)
                Cancel();
        }, RoutingStrategies.Tunnel);
        owner.DetachedFromVisualTree += (_, _) =>
        {
            scrollSource = null;
            idleTimer.Stop();
            Reset();
        };
    }

    public bool IsTracking => state is State.Pending or State.Horizontal or State.Downward;

    public bool IsActive => state is State.Horizontal or State.Downward;

    /// <summary>
    /// Whether a touchpad scroll over the owner is in progress, whether or not it is followed.
    /// </summary>
    public bool IsScrolling => scrollSource is not null;

    private bool HasInteraction => IsActive || (state == State.Pending && started is not null);

    /// <summary>
    /// Stops following the current gesture; the rest of its scroll is ignored.
    /// </summary>
    public void Reset()
    {
        clock.Reset();
        travel = default;
        lastMovement = default;
        state = State.None;
    }

    public void Cancel()
    {
        bool engaged = HasInteraction;
        TimeSpan elapsed = Elapsed;
        state = State.Ignored;
        if (engaged)
            ended(false, elapsed);
    }

    private TimeSpan Elapsed => Duration(clock.Elapsed);

    private static TimeSpan Duration(TimeSpan time) =>
        TimeSpan.FromMilliseconds(Math.Max(16, time.TotalMilliseconds));

    private void OnScrollStarted(object? sender, PointerTouchPadWheelGestureStartedEventArgs e)
    {
        if (e.IsInertial)
        {
            // Inertia starts once the fingers lift, which also ends a scroll whose end was not raised.
            if (scrollSource is not null)
                Finish(true, Elapsed);
            return;
        }

        bool engaged = HasInteraction;
        TimeSpan elapsed = Elapsed;
        Reset();
        if (engaged)
            ended(false, elapsed);
        scrollSource = e.Source as Visual;
        idleTimer.Stop();
        idleTimer.Start();
        clock.Restart();
        state = canStart() ? State.Pending : State.Ignored;
        if (state == State.Pending)
            started?.Invoke();
    }

    private void OnScrollEnded(object? sender, PointerTouchPadWheelGestureEndedEventArgs e)
    {
        if (e.IsInertial || scrollSource is null)
            return;

        if (IsActive)
            e.Handled = true;
        Finish(!e.IsCanceled, Elapsed);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.IsInertial)
        {
            if (state == State.Completed)
                e.Handled = true;
            return;
        }

        if (scrollSource is null || e.Delta == default ||
            !double.IsFinite(e.Delta.X) || !double.IsFinite(e.Delta.Y))
            return;

        lastMovement = clock.Elapsed;
        idleTimer.Stop();
        idleTimer.Start();
        if (!IsTracking)
            return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || !canStart())
        {
            Cancel();
            return;
        }

        travel += e.Delta * DipsPerWheelDelta;
        if (state == State.Pending)
        {
            bool vertical = Math.Abs(travel.Y) > Math.Abs(travel.X);
            if (vertical && (travel.Y < 0 || movedDown is null))
            {
                if (Math.Abs(travel.Y) >= DirectionThreshold)
                {
                    state = State.Ignored;
                    if (started is not null)
                        ended(true, Elapsed);
                }
                return;
            }

            e.Handled = true;
            if (Math.Abs(vertical ? travel.Y : travel.X) < DirectionThreshold)
                return;

            state = vertical ? State.Downward : State.Horizontal;
        }

        e.Handled = true;
        if (state == State.Downward)
            movedDown!(travel);
        else
            moved(travel.X);
    }

    private void Finish(bool commit, TimeSpan elapsed)
    {
        scrollSource = null;
        idleTimer.Stop();
        if (state == State.Completed)
            return;

        bool active = IsActive;
        bool engaged = HasInteraction;
        Reset();
        if (active)
        {
            state = State.Completed;
            if (TopLevel.GetTopLevel(owner) is { } topLevel)
                SwallowInertia(topLevel);
        }
        if (engaged)
            ended(commit && owner.IsEffectivelyVisible && canStart(), elapsed);
    }

    /// <summary>
    /// Keeps the momentum of a finished gesture from reaching anything else in the window, such as the
    /// page left showing when the gesture closed the one it was on, until another scroll begins.
    /// </summary>
    private static void SwallowInertia(TopLevel topLevel)
    {
        EventHandler<PointerWheelEventArgs>? swallow = null;
        swallow = (_, e) =>
        {
            if (e.IsInertial)
                e.Handled = true;
            else
                topLevel.RemoveHandler(InputElement.PointerWheelChangedEvent, swallow!);
        };
        topLevel.AddHandler(InputElement.PointerWheelChangedEvent, swallow, RoutingStrategies.Tunnel);
    }

    private void OnIdle(object? sender, EventArgs e)
    {
        // Avalonia raises no end for a scroll whose element left the visual tree, so the scroll
        // then ends once its movement pauses.
        if (scrollSource?.IsAttachedToVisualTree() == true)
            return;

        Finish(true, Duration(lastMovement));
    }

    private enum State
    {
        None,
        Pending,
        Horizontal,
        Downward,
        Ignored,
        Completed
    }
}
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LightStudio.LightPlayer.Controls;
using LightStudio.LightPlayer.ViewModels;
using LightStudio.Logging;

namespace LightStudio.LightPlayer.Views;

public partial class ShellView
{
    private BackSwipe? backSwipe;
    private BackSwipe? sheetBackSwipe;

    /// <summary>
    /// Goes back when a touch drags the page to the right, on heads without a back gesture of their
    /// own. The page follows the finger through the back preview, and a release settles it either way
    /// from the finger's speed. Each surface that pages slide in, the shell's page surface and the
    /// settings sheet, has one.
    /// </summary>
    private sealed class BackSwipe
    {
        // Sideways travel before a touch becomes a swipe, the distance UIKit's pan gestures begin at.
        private const double StartDistance = 10;

        // How much further sideways than vertically the touch has to have traveled by then.
        private const double SidewaysBias = 1.5;

        // Release speed, in DIPs per second, above which its direction alone decides the outcome.
        private const double FlingSpeed = 300;

        // The fastest release the settling spring starts from.
        private const double MaximumSpeed = 5000;

        // The stretch of recent touch samples the release speed is measured over.
        private const ulong SpeedWindowMs = 100;

        // Angular frequency of the critically damped spring a released page settles on.
        private const double SpringFrequency = 20;

        private readonly ShellView owner;
        private readonly Control surface;
        private readonly List<(ulong Time, double X)> samples = [];
        private IPointer? pointer;
        private IInputElement? pressCapture;
        private Point press;
        private double origin;
        private double travel;
        private double position;
        private bool moved;
        private bool tracking;
        private bool settling;
        private bool commits;
        private int generation;

        internal BackSwipe(ShellView owner, Control surface)
        {
            this.owner = owner;
            this.surface = surface;
            surface.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            surface.AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
            surface.AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            surface.AddHandler(PointerCaptureLostEvent, OnCaptureLost, handledEventsToo: true);
        }

        /// <summary>
        /// Takes a press anywhere in the shell while a swipe is under way. Another finger leaves the
        /// swipe alone. A press on a settling page lands the page at once and is kept from what was
        /// under it, so that it can only begin the next swipe.
        /// </summary>
        internal bool OnShellPressed(PointerPressedEventArgs e)
        {
            if (tracking)
            {
                if (!ReferenceEquals(e.Pointer, pointer))
                {
                    e.Pointer.Capture(surface);
                    e.Handled = true;
                }
                return true;
            }

            if (!settling)
                return false;
            Land();
            if (e.Source is Visual source && surface.IsVisualAncestorOf(source))
            {
                e.Pointer.Capture(surface);
                e.Handled = true;
                Arm(e, null);
            }
            return true;
        }

        /// <summary>Forgets the swipe, for a shell whose preview is being dropped.</summary>
        internal void Reset()
        {
            generation++;
            pointer = null;
            tracking = false;
            settling = false;
        }

        private void OnPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!tracking && !settling && !e.Handled)
                Arm(e, e.Source as Visual);
        }

        private void Arm(PointerPressedEventArgs e, Visual? source)
        {
            pointer = null;
            if (e.Pointer.Type != PointerType.Touch || !e.Pointer.IsPrimary || !CanStartOn(source))
                return;
            pointer = e.Pointer;
            press = e.GetPosition(owner);
            moved = false;
        }

        // Content that follows sideways drags itself keeps them: the library sections' pager, sliders,
        // switches, text boxes, scrollers that can still scroll back toward their start, and marked content.
        private bool CanStartOn(Visual? source)
        {
            if (owner.Shell is not { } shell)
                return false;
            if (ReferenceEquals(surface, owner.PageSurface) &&
                (!shell.IsChromeVisible || shell.ShowLibraryPager && shell.LibraryPager.CanSwipe))
                return false;
            for (Visual? visual = source; visual is not null && !ReferenceEquals(visual, surface);
                 visual = visual.GetVisualParent())
            {
                if (visual is RangeBase or Thumb or TextBox or ToggleSwitch or ScrollViewer { Offset.X: > 0 } ||
                    visual is Control control && ShellChrome.GetOwnsSidewaysDrag(control))
                    return false;
            }
            return true;
        }

        private void OnMoved(object? sender, PointerEventArgs e)
        {
            if (!ReferenceEquals(e.Pointer, pointer))
                return;
            Point point = e.GetPosition(owner);
            if (!tracking)
            {
                // Content that captures the pointer after the press has claimed the drag for itself.
                IInputElement? captured = e.Pointer.Captured;
                if (!moved)
                {
                    moved = true;
                    pressCapture = captured;
                }
                else if (captured is not null && !ReferenceEquals(captured, pressCapture))
                {
                    pointer = null;
                    return;
                }

                double dx = point.X - press.X;
                double dy = Math.Abs(point.Y - press.Y);
                if (dx <= -StartDistance || dy >= StartDistance && dy > dx)
                {
                    pointer = null;
                    return;
                }
                if (dx < StartDistance || dx < dy * SidewaysBias)
                    return;
                double distance = owner.TryBeginPredictiveBack(slideOnly: true) ? owner.PredictiveBackTravel : 0;
                if (distance <= 0)
                {
                    owner.CancelPredictiveBack();
                    pointer = null;
                    return;
                }

                // The page follows the finger from where the swipe began, without a jump.
                tracking = true;
                travel = distance;
                origin = point.X;
                samples.Clear();
                e.Pointer.Capture(surface);
            }
            else if (owner.backGesture is null)
            {
                Release(e.Pointer);
                return;
            }

            position = Math.Clamp(point.X - origin, 0, travel);
            samples.Add((e.Timestamp, point.X));
            if (samples.Count > 32)
                samples.RemoveAt(0);
            owner.UpdatePredictiveBack(position / travel);
            e.Handled = true;
        }

        private void OnReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (!ReferenceEquals(e.Pointer, pointer))
                return;
            pointer = null;
            if (!tracking)
                return;
            tracking = false;
            e.Handled = true;
            double speed = MeasureSpeed(e.Timestamp);
            Settle(speed > FlingSpeed || speed >= -FlingSpeed && position >= travel / 2, speed);
        }

        // A touch the system or another control took away returns the page to where it was.
        private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (!ReferenceEquals(e.Pointer, pointer))
                return;
            pointer = null;
            if (!tracking)
                return;
            tracking = false;
            Settle(false, 0);
        }

        private void Release(IPointer released)
        {
            pointer = null;
            tracking = false;
            if (ReferenceEquals(released.Captured, surface))
                released.Capture(null);
        }

        // DIPs per second over the last samples, positive to the right. A finger that rested before lifting has none.
        private double MeasureSpeed(ulong now)
        {
            if (samples.Count < 2 || now - samples[^1].Time > SpeedWindowMs)
                return 0;
            (ulong Time, double X) last = samples[^1];
            (ulong Time, double X) first = last;
            for (int index = samples.Count - 2; index >= 0 && last.Time - samples[index].Time <= SpeedWindowMs; index--)
                first = samples[index];
            return last.Time > first.Time
                ? Math.Clamp((last.X - first.X) * 1000 / (last.Time - first.Time), -MaximumSpeed, MaximumSpeed)
                : 0;
        }

        // Carries the page the rest of the way on a critically damped spring that starts at the finger's speed.
        private void Settle(bool commit, double speed)
        {
            if (owner.backGesture is null)
                return;
            commits = commit;
            settling = true;
            double target = commit ? travel : 0;
            double start = position - target;
            double rate = speed + SpringFrequency * start;
            int token = ++generation;
            var clock = Stopwatch.StartNew();
            Step(default);

            void Step(TimeSpan frame)
            {
                if (token != generation)
                    return;
                double time = clock.Elapsed.TotalSeconds;
                double offset = (start + rate * time) * Math.Exp(-SpringFrequency * time);
                if (owner.backGesture is null || Math.Abs(offset) < 0.5 || offset * start <= 0 || time > 1 ||
                    TopLevel.GetTopLevel(owner) is not { } topLevel)
                {
                    Land();
                    return;
                }
                position = target + offset;
                owner.UpdatePredictiveBack(position / travel);
                topLevel.RequestAnimationFrame(Step);
            }
        }

        private async void Land()
        {
            generation++;
            settling = false;
            try
            {
                owner.UpdatePredictiveBack(commits ? 1 : 0);
                await owner.CompletePredictiveBackAsync(commits);
            }
            catch (Exception exception)
            {
                owner.CancelPredictiveBack();
                AppLog.Error("Navigation", "Completing a back swipe failed.", exception);
            }
        }
    }
}

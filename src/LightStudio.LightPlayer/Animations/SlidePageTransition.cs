using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LightStudio.LightPlayer.Animations;

/// <summary>
/// Horizontal push/pop transition used by the narrow (mobile) layout for hierarchical navigation
/// (drilling into and back out of album/artist detail and now-playing pages). Navigating forward
/// slides the incoming page in from the right over the outgoing page, which travels a fraction of the
/// way to the left under a dim; a back navigation reverses both, matching a left/right swipe.
///
/// A transition with a page on one side only slides that page the full width.
/// </summary>
public sealed class SlidePageTransition : IPageTransition
{
    // How far the covered page travels, as a fraction of the page on top of it.
    private const double CoveredTravel = 0.3;

    // Opacity of the dim over a fully covered page.
    private const double CoveredDim = 0.1;

    /// <summary>Duration of the horizontal slide.</summary>
    public TimeSpan Duration { get; set; } = TimeSpan.FromMilliseconds(280);

    /// <summary>Easing applied to the slide.</summary>
    public Easing Easing { get; set; } = new CubicEaseOut();

    /// <summary>
    /// What a page slides over when the transition has no page of its own beneath it, such as the
    /// list a detail opens on top of. It is covered the way a page would be.
    /// </summary>
    internal Visual? Underlay { get; set; }

    public Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;
        return Begin(from, to, forward).RunAsync(cancellationToken);
    }

    internal PageTransitionSession Begin(Visual? from, Visual? to, bool forward)
    {
        double distance = Math.Max(0, ResolveDistance(from, to));
        var outgoingTransform = new TranslateTransform();
        var incomingTransform = new TranslateTransform();
        var outgoing = from is null ? null : new PageTransitionSession.VisualState(from, outgoingTransform);
        var incoming = to is null ? null : new PageTransitionSession.VisualState(to, incomingTransform);
        Cover? cover = distance > 0 ? Cover.Create(forward ? to : from, forward ? from : to, Underlay) : null;
        var session = new PageTransitionSession(distance > 0 ? Duration : TimeSpan.Zero, Easing, progress =>
        {
            if (cover is not null)
            {
                // The incoming page of a push and the outgoing page of a pop are the one on top.
                double uncovered = forward ? 1 - progress : progress;
                double covered = cover.Update(uncovered, distance);
                (forward ? incomingTransform : outgoingTransform).X = distance * uncovered;
                (forward ? outgoingTransform : incomingTransform).X = covered;
                return;
            }
            outgoingTransform.X = (forward ? -distance : distance) * progress;
            incomingTransform.X = (forward ? distance : -distance) * (1 - progress);
        }, commit =>
        {
            cover?.Dispose();
            if (commit)
            {
                outgoing?.Complete(false);
                incoming?.Complete(true);
            }
            else
            {
                outgoing?.Dispose();
                incoming?.Dispose();
            }
        })
        {
            Travel = distance,
        };
        session.Observe(from ?? to);
        session.Update(0);
        return session;
    }

    // The host presenter spans the full content area, so its width is the travel distance. Prefer it
    // over the pages' own bounds: a page that was only just inserted into the tree (the first detail
    // opened in a master-detail pane, for instance) has not been measured yet and still reports zero.
    private static double ResolveDistance(Visual? from, Visual? to)
    {
        var parent = (from ?? to)?.GetVisualParent();
        if (parent is not null && parent.Bounds.Width > 0d)
        {
            return parent.Bounds.Width;
        }

        if (from is not null && from.Bounds.Width > 0d)
        {
            return from.Bounds.Width;
        }

        return to?.Bounds.Width ?? 0d;
    }

    // The page beneath, cut off where the page on top begins so that neither needs a fill of its own,
    // and the dim over the part of it that shows.
    private sealed class Cover : IDisposable
    {
        private readonly RectangleGeometry clip = new();
        private readonly ScaleTransform dimScale = new();
        private readonly TranslateTransform? underlayTransform;
        private readonly List<IDisposable> values = [];
        private readonly Panel host;
        private readonly Border dim;
        private readonly double offset;

        private Cover(Panel host, Visual beneath, bool isUnderlay, double offset)
        {
            this.host = host;
            this.offset = offset;
            values.Add(beneath.SetValue(Visual.ClipProperty, clip, BindingPriority.Animation)!);
            if (isUnderlay)
            {
                underlayTransform = new TranslateTransform();
                values.Add(beneath.SetValue(Visual.RenderTransformProperty, underlayTransform, BindingPriority.Animation)!);
            }

            dim = new Border
            {
                Background = Brushes.Black,
                IsHitTestVisible = false,
                ZIndex = 1,
                RenderTransform = dimScale,
                RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                // Reaches as far past the pages as their own scrollers draw under the shell's bars.
                Margin = new Thickness(0, -host.Bounds.Height, 0, -host.Bounds.Height),
            };
            if (host is Grid grid)
            {
                Grid.SetRowSpan(dim, Math.Max(1, grid.RowDefinitions.Count));
                Grid.SetColumnSpan(dim, Math.Max(1, grid.ColumnDefinitions.Count));
            }
            host.Children.Add(dim);
        }

        internal static Cover? Create(Visual? above, Visual? below, Visual? underlay)
        {
            bool isUnderlay = below is null or ContentPresenter { Content: null };
            Visual? beneath = isUnderlay ? underlay : below;
            if (above is null or ContentPresenter { Content: null } || beneath is null ||
                above.GetVisualAncestors().OfType<Panel>().FirstOrDefault() is not { } host)
                return null;
            return new Cover(host, beneath, isUnderlay, beneath.TranslatePoint(default, host)?.X ?? 0);
        }

        // Places the covered page for how far the page on top has moved off it, and returns its offset.
        internal double Update(double uncovered, double distance)
        {
            double covered = -distance * CoveredTravel * (1 - uncovered);
            if (underlayTransform is not null)
                underlayTransform.X = covered;
            clip.Rect = new Rect(-offset - covered, -100000, distance * uncovered, 200000);
            dimScale.ScaleX = uncovered;
            dim.Opacity = CoveredDim * (1 - uncovered);
            return covered;
        }

        public void Dispose()
        {
            host.Children.Remove(dim);
            foreach (IDisposable value in values)
                value.Dispose();
        }
    }
}

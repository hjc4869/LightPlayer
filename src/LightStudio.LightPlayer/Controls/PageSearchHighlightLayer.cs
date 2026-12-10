using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LightStudio.LightPlayer.Controls;

public sealed class PageSearchHighlightLayer : Control
{
    private static readonly IBrush MatchBrush = new SolidColorBrush(Color.FromRgb(235, 180, 35));

    private readonly List<(Control Control, object Item)> matches = [];
    private readonly Stack<Visual> textWalk = new();
    private Pen? matchPen;
    private Pen? currentPen;

    internal PageSearchHost? Host { get; set; }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Host?.Search is not { IsOpen: true } search || search.Query.Trim() is not { Length: > 0 } query ||
            TopLevel.GetTopLevel(this) is not { } root || root.TransformToVisual(this) is not { } fromRoot)
        {
            return;
        }

        var currentBrush = this.TryFindResource("AppAccentBrush", out var resource) && resource is IBrush brush
            ? brush
            : MatchBrush;
        matchPen ??= new Pen(MatchBrush, 1);
        if (!ReferenceEquals(currentPen?.Brush, currentBrush))
        {
            currentPen = new Pen(currentBrush, 2);
        }

        Host.CollectMatchControls(matches);
        foreach (var (control, item) in matches)
        {
            if (control.TransformToVisual(root) is not { } toRoot)
            {
                continue;
            }

            var clip = VisibleBounds(control, root, fromRoot);
            if (clip.Width <= 0 || clip.Height <= 0)
            {
                continue;
            }

            using var clipped = context.PushClip(clip);
            var current = ReferenceEquals(item, search.CurrentMatch?.Item);
            var bounds = new Rect(control.Bounds.Size).TransformToAABB(toRoot * fromRoot).Deflate(1);
            context.DrawRectangle(null, current ? currentPen : matchPen, bounds, 4, 4);

            // The control and its descendants in visual tree order; a hidden visual hides its subtree.
            textWalk.Push(control);
            while (textWalk.TryPop(out var visual))
            {
                if (!visual.IsEffectivelyVisible)
                {
                    continue;
                }

                if (visual.GetVisualChildren() is IReadOnlyList<Visual> children)
                {
                    for (var index = children.Count - 1; index >= 0; index--)
                    {
                        textWalk.Push(children[index]);
                    }
                }

                if (visual is not TextBlock { Text: { } value } text || text.TransformToVisual(root) is not { } textToRoot)
                {
                    continue;
                }

                var textTransform = textToRoot * fromRoot;
                var start = 0;
                while (start <= value.Length - query.Length)
                {
                    var index = value.IndexOf(query, start, StringComparison.CurrentCultureIgnoreCase);
                    if (index < 0)
                    {
                        break;
                    }

                    using (context.PushOpacity(current ? 0.4 : 0.25))
                    {
                        foreach (var rectangle in text.TextLayout.HitTestTextRange(index, query.Length))
                        {
                            context.DrawRectangle(MatchBrush, null, rectangle.TransformToAABB(textTransform));
                        }
                    }

                    start = index + query.Length;
                }
            }
        }

        matches.Clear();
    }

    private Rect VisibleBounds(Control control, Visual root, Matrix fromRoot)
    {
        var clip = new Rect(Bounds.Size);
        for (Visual? ancestor = control; ancestor is not null; ancestor = ancestor.GetVisualParent())
        {
            if (ancestor.ClipToBounds && ancestor.TransformToVisual(root) is { } toRoot)
            {
                clip = clip.Intersect(new Rect(ancestor.Bounds.Size).TransformToAABB(toRoot * fromRoot));
            }
        }

        return clip;
    }
}

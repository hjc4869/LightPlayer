using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace LightStudio.LightPlayer.Controls;

/// <summary>
/// Virtualizing stack panel for item templates whose focusable elements sit inside non-focusable item
/// containers. Keyboard behavior matches a plain stack panel: arrow, Home and End keys leave focus alone,
/// Tab visits rows in item order including unrealized ones, and the row holding focus stays realized
/// while it is scrolled out of view.
/// </summary>
public sealed class NestedFocusVirtualizingStackPanel : VirtualizingStackPanel, ICustomKeyboardNavigation
{
    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        base.OnItemsControlChanged(oldValue);
        oldValue?.RemoveHandler(GotFocusEvent, OnOwnerGotFocus);
        ItemsControl?.AddHandler(GotFocusEvent, OnOwnerGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap) => null;

    (bool handled, IInputElement? next) ICustomKeyboardNavigation.GetNext(IInputElement element, NavigationDirection direction)
    {
        if (direction is not (NavigationDirection.Next or NavigationDirection.Previous))
        {
            return (false, null);
        }

        var step = direction == NavigationDirection.Next ? 1 : -1;
        int index;
        if (element is Visual visual && ContainerOf(visual) is { } container)
        {
            var stops = TabStops(container);
            var sibling = stops.IndexOf(element) is var position and >= 0 ? position + step : -1;
            if (sibling >= 0 && sibling < stops.Count)
            {
                return (true, stops[sibling]);
            }

            index = IndexFromContainer(container) + step;
        }
        else
        {
            index = step > 0 ? 0 : Items.Count - 1;
        }

        // Realizing a row scrolls by estimated row sizes; focusing the result then scrolls it into view from
        // the original offset, as it would in a fully realized list.
        var scrollViewer = this.FindAncestorOfType<ScrollViewer>();
        var offset = scrollViewer?.Offset;
        try
        {
            for (; index >= 0 && index < Items.Count; index += step)
            {
                // A row kept only for focus is recycled as soon as focus lands in it, so it is realized
                // properly first. The container ScrollIntoView returns can be recycled by its own layout passes.
                if (ContainerFromIndex(index) is not { } realized || GetRealizedContainers()?.Contains(realized) != true)
                {
                    ScrollIntoView(index);
                    UpdateLayout();
                }

                if (ContainerFromIndex(index) is { } target && TabStops(target) is { Count: > 0 } targetStops)
                {
                    return (true, step > 0 ? targetStops[0] : targetStops[^1]);
                }
            }

            return (true, null);
        }
        finally
        {
            if (scrollViewer is not null && offset is { } original)
            {
                scrollViewer.Offset = original;
            }
        }
    }

    // The base panel keeps the container recorded as the owner's active element realized.
    private void OnOwnerGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is ItemsControl owner && e.Source is Visual source && ContainerOf(source) is { } container)
        {
            KeyboardNavigation.SetTabOnceActiveElement(owner, container);
        }
    }

    private Control? ContainerOf(Visual visual)
    {
        for (Visual? current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current.GetVisualParent() == this)
            {
                return current as Control;
            }
        }

        return null;
    }

    private static List<IInputElement> TabStops(Control container) =>
        container.GetSelfAndVisualDescendants()
            .OfType<InputElement>()
            .Where(e => e.Focusable && e.IsEffectivelyEnabled && e.IsEffectivelyVisible && KeyboardNavigation.GetIsTabStop(e))
            .Cast<IInputElement>()
            .ToList();
}

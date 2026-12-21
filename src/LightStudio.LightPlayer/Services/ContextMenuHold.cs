using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Reactive;
using Avalonia.VisualTree;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Keeps a press that opened a context menu from also activating what it pressed. A touch or pen hold
/// asks for the menu while the contact is still down, and buttons and list items act on the release.
/// </summary>
public static class ContextMenuHold
{
    /// <summary>
    /// Consumes the release that ends a press within the element during which a context menu request was
    /// handled, before the element or anything inside it acts on that release.
    /// </summary>
    public static readonly AttachedProperty<bool> ConsumesReleaseProperty =
        AvaloniaProperty.RegisterAttached<InputElement, bool>("ConsumesRelease", typeof(ContextMenuHold));

    private static readonly ConditionalWeakTable<InputElement, Press> presses = new();

    static ContextMenuHold()
    {
        ConsumesReleaseProperty.Changed.AddClassHandler<InputElement>(OnConsumesReleaseChanged);

        // Read once the whole route has run: the menu may be opened by a handler on the element itself
        // that runs after one this class would add there.
        InputElement.ContextRequestedEvent.RouteFinished.Subscribe(
            new AnonymousObserver<RoutedEventArgs>(OnContextRequestFinished));
    }

    public static bool GetConsumesRelease(InputElement element) => element.GetValue(ConsumesReleaseProperty);

    public static void SetConsumesRelease(InputElement element, bool value) => element.SetValue(ConsumesReleaseProperty, value);

    private static void OnConsumesReleaseChanged(InputElement element, AvaloniaPropertyChangedEventArgs e)
    {
        element.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        element.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
        presses.Remove(element);

        if (e.NewValue is true)
        {
            presses.Add(element, new Press());
            element.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            element.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is InputElement element && presses.TryGetValue(element, out var press) &&
            e.GetCurrentPoint(element).Properties.IsLeftButtonPressed)
        {
            press.PointerId = e.Pointer.Id;
            press.OpenedMenu = false;
        }
    }

    private static void OnContextRequestFinished(RoutedEventArgs e)
    {
        if (!e.Handled || e.Source is not Visual source)
        {
            return;
        }

        foreach (var element in source.GetSelfAndVisualAncestors())
        {
            if (element is InputElement input && presses.TryGetValue(input, out var press) && press.PointerId is not null)
            {
                press.OpenedMenu = true;
            }
        }
    }

    private static void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not InputElement element || !presses.TryGetValue(element, out var press) ||
            press.PointerId != e.Pointer.Id)
        {
            return;
        }

        if (press.OpenedMenu)
        {
            e.Handled = true;
        }

        press.PointerId = null;
        press.OpenedMenu = false;
    }

    private sealed class Press
    {
        public int? PointerId;
        public bool OpenedMenu;
    }
}

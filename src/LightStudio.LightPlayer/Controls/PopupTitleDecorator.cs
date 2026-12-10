using System;
using Avalonia;
using Avalonia.Controls;

namespace LightStudio.LightPlayer.Controls;

/// <summary>
/// Positions a pop-up button title as AppKit does: at <see cref="Inset"/> while it fits, otherwise
/// at <see cref="CompactInset"/> with the remaining width for trimming.
/// </summary>
public sealed class PopupTitleDecorator : Decorator
{
    public static readonly StyledProperty<double> InsetProperty =
        AvaloniaProperty.Register<PopupTitleDecorator, double>(nameof(Inset), 12);

    public static readonly StyledProperty<double> CompactInsetProperty =
        AvaloniaProperty.Register<PopupTitleDecorator, double>(nameof(CompactInset), 5);

    static PopupTitleDecorator()
    {
        AffectsMeasure<PopupTitleDecorator>(InsetProperty, CompactInsetProperty);
    }

    public double Inset
    {
        get => GetValue(InsetProperty);
        set => SetValue(InsetProperty, value);
    }

    public double CompactInset
    {
        get => GetValue(CompactInsetProperty);
        set => SetValue(CompactInsetProperty, value);
    }

    private double naturalWidth;

    private bool Fits(double width, double childWidth) => Inset + childWidth <= width;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child)
        {
            return default;
        }

        child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        var natural = child.DesiredSize;
        naturalWidth = natural.Width;
        if (double.IsInfinity(availableSize.Width) || Fits(availableSize.Width, natural.Width))
        {
            return new Size(Inset + natural.Width, natural.Height);
        }

        child.Measure(new Size(Math.Max(0, availableSize.Width - CompactInset), availableSize.Height));
        return new Size(availableSize.Width, child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child)
        {
            return finalSize;
        }

        // Measuring here would change the child's desired size and invalidate this measure again.
        if (Fits(finalSize.Width, naturalWidth))
        {
            child.Arrange(new Rect(Inset, 0, naturalWidth, finalSize.Height));
        }
        else
        {
            child.Arrange(new Rect(CompactInset, 0, Math.Max(0, finalSize.Width - CompactInset), finalSize.Height));
        }

        return finalSize;
    }
}

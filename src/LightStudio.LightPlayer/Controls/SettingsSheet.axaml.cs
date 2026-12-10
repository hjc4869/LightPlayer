using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.ViewModels;
using LightStudio.LightPlayer.ViewModels.Pages;
using LightStudio.LightPlayer.Views.Pages;

namespace LightStudio.LightPlayer.Controls;

/// <summary>
/// Settings presented over the shell as a sheet, as iPadOS apps present theirs: a card floating
/// within its margins where the window has room for one, and a cover of the whole window where it
/// does not. It rises from the bottom edge over a scrim, and a touch drags it back down by its bar.
/// The host covers the window with it and tells it how to stand there.
/// </summary>
public partial class SettingsSheet : UserControl
{
    /// <summary>Whether the sheet floats as a card rather than covering the window.</summary>
    public static readonly StyledProperty<bool> IsFloatingProperty =
        AvaloniaProperty.Register<SettingsSheet, bool>(nameof(IsFloating));

    /// <summary>The space a floating sheet keeps from the window's edges.</summary>
    public static readonly StyledProperty<Thickness> FloatingMarginProperty =
        AvaloniaProperty.Register<SettingsSheet, Thickness>(nameof(FloatingMargin));

    /// <summary>The largest a floating sheet becomes within its margin.</summary>
    public static readonly StyledProperty<Size> FloatingMaxSizeProperty =
        AvaloniaProperty.Register<SettingsSheet, Size>(nameof(FloatingMaxSize), Size.Infinity);

    /// <summary>The window's safe area insets, which a sheet covering the window keeps its content within.</summary>
    public static readonly StyledProperty<Thickness> SafeAreaInsetsProperty =
        AvaloniaProperty.Register<SettingsSheet, Thickness>(nameof(SafeAreaInsets));

    /// <summary>The regions the device reserves in the window, in the sheet's coordinates.</summary>
    public static readonly StyledProperty<DeviceRegions> RegionsProperty =
        AvaloniaProperty.Register<SettingsSheet, DeviceRegions>(nameof(Regions), DeviceRegions.Empty);

    /// <summary>Closes the sheet: run by Done, a tap outside the card, Escape, and a drag off the bottom edge.</summary>
    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<SettingsSheet, ICommand?>(nameof(CloseCommand));

    private const double PresentDurationMs = 420;
    private const double DismissDurationMs = 300;

    // The bar's buttons are 48 DIPs tall, as UIKit bar buttons are, and stand 16 DIPs inside a card's edges.
    private const double BarRowHeight = 48;
    private const double BarInset = 16;

    // Space between the bar's row and the content below it.
    private const double BarBottomGap = 12;

    // How far the sections scroll under the bar, which fades them out over that stretch.
    private const double BarFadeHeight = 16;

    // Space above the bar's row below the status bar, where the row has no band of its own.
    private const double BarTopGap = 6;

    // Space the title keeps from the buttons beside it.
    private const double TitleGap = 12;

    // How far past the bottom edge a hidden card stands, so its shadow leaves the window too.
    private const double HiddenOvershoot = 64;

    private readonly SheetGesture gesture;
    private readonly TranslateTransform cardOffset = new();
    private IPointer? dragPointer;
    private bool presented;
    private bool closesOnArrival;
    private bool placing;

    public SettingsSheet()
    {
        InitializeComponent();

        // Without a page the card's bindings have nothing to read; the shell's own context is not theirs.
        Card.DataContext = null;
        CardHost.RenderTransform = cardOffset;
        BarFill.Margin = new Thickness(0, 0, 0, BarFadeHeight);
        BarFade.Height = BarFadeHeight;
        gesture = new SheetGesture(this, ApplyProgress);

        Scrim.Tapped += OnScrimTapped;
        Bar.AddHandler(PointerPressedEvent, OnBarPressed);
        Bar.AddHandler(PointerMovedEvent, OnBarMoved);
        Bar.AddHandler(PointerReleasedEvent, OnBarReleased);
        Bar.AddHandler(PointerCaptureLostEvent, OnBarCaptureLost);
        PageHost.PropertyChanged += OnPageHostPropertyChanged;
        DoneButton.PropertyChanged += OnBarButtonPropertyChanged;
        BackGlass.PropertyChanged += OnBarButtonPropertyChanged;
    }

    public bool IsFloating
    {
        get => GetValue(IsFloatingProperty);
        set => SetValue(IsFloatingProperty, value);
    }

    public Thickness FloatingMargin
    {
        get => GetValue(FloatingMarginProperty);
        set => SetValue(FloatingMarginProperty, value);
    }

    public Size FloatingMaxSize
    {
        get => GetValue(FloatingMaxSizeProperty);
        set => SetValue(FloatingMaxSizeProperty, value);
    }

    public Thickness SafeAreaInsets
    {
        get => GetValue(SafeAreaInsetsProperty);
        set => SetValue(SafeAreaInsetsProperty, value);
    }

    public DeviceRegions Regions
    {
        get => GetValue(RegionsProperty);
        set => SetValue(RegionsProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }

    /// <summary>
    /// Shows <paramref name="page"/> in the sheet, rising from the bottom edge when
    /// <paramref name="animate"/> is set and in place otherwise.
    /// </summary>
    public void Present(SettingsPageViewModel page, bool animate)
    {
        bool hidden = !IsVisible;
        presented = true;
        closesOnArrival = false;
        if (!ReferenceEquals(Card.DataContext, page))
        {
            Card.DataContext = page;
            PageHost.Child = new SettingsPageView
            {
                SectionListWidth = new GridLength(ShellViewModel.SettingsSheetListWidth),
            };
        }

        IsVisible = true;
        UpdateCard();

        // The card starts from below the window, which takes its arranged place to know.
        UpdateLayout();
        if (!animate)
        {
            Place(1);
        }
        else
        {
            if (hidden)
            {
                Place(0);
            }

            gesture.SettleTo(1, PresentDurationMs);
        }

        Focus();
    }

    /// <summary>
    /// Takes the sheet away, sinking below the bottom edge when <paramref name="animate"/> is set.
    /// Its page stays in view until it has left.
    /// </summary>
    public void Dismiss(bool animate)
    {
        presented = false;
        closesOnArrival = false;
        ReleaseDrag();
        if (!animate || !IsVisible || gesture.Progress <= 0)
        {
            Finish();
            return;
        }

        gesture.SettleTo(0, DismissDurationMs);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty || change.Property == IsFloatingProperty ||
            change.Property == FloatingMarginProperty || change.Property == FloatingMaxSizeProperty ||
            change.Property == SafeAreaInsetsProperty || change.Property == RegionsProperty)
        {
            UpdateCard();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && presented)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnDoneClick(object? sender, RoutedEventArgs e) => Close();

    private void OnScrimTapped(object? sender, TappedEventArgs e) => Close();

    private void Close()
    {
        if (presented && CloseCommand is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    // How far the card travels between its place and below the bottom edge.
    private double Travel
    {
        get
        {
            double height = Bounds.Height > 0 ? Bounds.Height : 4096;
            return Math.Max(1, height - CardHost.Bounds.Top) + HiddenOvershoot;
        }
    }

    private void ApplyProgress(double progress)
    {
        cardOffset.Y = (1 - progress) * Travel;
        Scrim.Opacity = progress;
        if (progress > 0 || placing || gesture.IsPressed)
        {
            return;
        }

        // A drag that carried the card off the bottom edge closes the sheet as Done does.
        if (closesOnArrival)
        {
            closesOnArrival = false;
            Close();
        }

        if (!presented)
        {
            Finish();
        }
        else
        {
            // Nothing closed the sheet, so the card returns once the glide that brought it here has ended.
            Dispatcher.UIThread.Post(() =>
            {
                if (presented && IsVisible && !gesture.IsPressed && gesture.Progress <= 0)
                {
                    gesture.SettleTo(1, PresentDurationMs);
                }
            });
        }
    }

    // Stands the card at a position outright, without the sheet reacting to its arrival.
    private void Place(double progress)
    {
        placing = true;
        try
        {
            gesture.JumpTo(progress);
        }
        finally
        {
            placing = false;
        }
    }

    private void Finish()
    {
        Place(0);
        IsVisible = false;
        PageHost.Child = null;
        Card.DataContext = null;
    }

    private void UpdateCard()
    {
        bool floating = IsFloating;
        Classes.Set("floating", floating);
        CardHost.Margin = floating ? FloatingMargin : default;
        CardHost.MaxWidth = floating ? FloatingMaxSize.Width : double.PositiveInfinity;
        CardHost.MaxHeight = floating ? FloatingMaxSize.Height : double.PositiveInfinity;
        UpdateBar();
        gesture.Refresh();
    }

    private void OnPageHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            UpdateBar();
        }
    }

    // The bar stands inside a card's edges. Over the whole window it takes the band the system offers a bar
    // beside a corner status bar, or the row below the status bar, clear of the window controls.
    private void UpdateBar()
    {
        bool floating = IsFloating;
        var safe = floating ? default : SafeAreaInsets;
        bool twoPane = PageHost.Bounds.Width >= ShellViewModel.SettingsTwoPaneWidth;

        double top = BarInset;
        double left = BarInset;
        double right = BarInset;
        double height = top + BarRowHeight + BarBottomGap;
        if (!floating)
        {
            var regions = Regions;
            if (regions.HorizontalBar is { Height: > 0 } band)
            {
                top = Math.Max(0, band.Y + ((band.Height - BarRowHeight) / 2));
                left = Math.Max(BarInset, band.X);
                right = Math.Max(BarInset, Bounds.Width - band.Right);
                height = Math.Max(safe.Top, top + BarRowHeight + BarBottomGap);
            }
            else
            {
                top = safe.Top + BarTopGap;
                left = safe.Left + Math.Max(BarInset, regions.WindowControls.Left + 8);
                right = safe.Right + BarInset;
                height = top + BarRowHeight + BarBottomGap;
            }
        }

        // The list's title stands over the list, at the inset of its rows.
        Bar.Height = height;
        Bar.ColumnDefinitions[0].Width = new GridLength(twoPane ? safe.Left + ShellViewModel.SettingsSheetListWidth : 0);
        ListTitleRow.IsVisible = twoPane;
        ListTitleRow.Margin = new Thickness(left + BarInset, top, 8, 0);
        BarDivider.IsVisible = twoPane;
        BarRow.Margin = new Thickness(twoPane ? BarInset : left, top, right, 0);
        PageTitle.IsVisible = !twoPane;
        SectionTitle.IsVisible = twoPane;

        // Over the whole window the sections end above the home indicator's band and scroll under it.
        PageHost.Margin = new Thickness(safe.Left, 0, safe.Right, safe.Bottom);
        ShellChrome.SetScrollUnderInsets(PageHost, new Thickness(0, BarFadeHeight, 0, safe.Bottom));
        UpdateTitleMargin();
    }

    private void OnBarButtonPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty || e.Property == IsVisibleProperty)
        {
            UpdateTitleMargin();
        }
    }

    // The title stays centered in its row, clear of the wider of the buttons beside it.
    private void UpdateTitleMargin()
    {
        double side = Math.Max(BackGlass.IsVisible ? BackGlass.Bounds.Width : 0, DoneButton.Bounds.Width) + TitleGap;
        var margin = new Thickness(side, 0, side, 0);
        PageTitle.Margin = margin;
        SectionTitle.Margin = margin;
    }

    private void OnBarPressed(object? sender, PointerPressedEventArgs e)
    {
        // A press re-arms the drag, since a gesture that took the pointer away keeps its release from the bar.
        if (e.Pointer.Type != PointerType.Touch || !presented || gesture.IsDragging ||
            SheetGesture.IsInteractive(e.Source as Visual, Bar))
        {
            return;
        }

        dragPointer = e.Pointer;
        gesture.Press(e.GetPosition(this).Y);
    }

    private void OnBarMoved(object? sender, PointerEventArgs e)
    {
        // Measured against the sheet, which stays put while the card follows the finger.
        if (ReferenceEquals(e.Pointer, dragPointer) && gesture.Move(e.GetPosition(this).Y, Travel))
        {
            e.Pointer.Capture(Bar);
            e.Handled = true;
        }
    }

    private void OnBarReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, dragPointer))
        {
            return;
        }

        dragPointer = null;
        if (!gesture.Release(out double target))
        {
            return;
        }

        e.Pointer.Capture(null);
        e.Handled = true;
        closesOnArrival = target <= 0;
        gesture.SettleTo(target, target <= 0 ? DismissDurationMs : PresentDurationMs);
    }

    // A touch the system or another control took away returns the card to its place.
    private void OnBarCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, dragPointer))
        {
            return;
        }

        dragPointer = null;
        bool wasDragging = gesture.IsDragging;
        gesture.Abandon();
        if (wasDragging && presented)
        {
            gesture.SettleTo(1, PresentDurationMs);
        }
    }

    private void ReleaseDrag()
    {
        gesture.Abandon();
        if (dragPointer is not { } pointer)
        {
            return;
        }

        dragPointer = null;
        if (ReferenceEquals(pointer.Captured, Bar))
        {
            pointer.Capture(null);
        }
    }
}

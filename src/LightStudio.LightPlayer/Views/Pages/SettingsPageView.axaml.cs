using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LightStudio.LightPlayer.Animations;
using LightStudio.LightPlayer.Controls;
using LightStudio.LightPlayer.ViewModels.Pages;

namespace LightStudio.LightPlayer.Views.Pages;

public partial class SettingsPageView : UserControl
{
    /// <summary>Width of the section list beside the open section.</summary>
    public static readonly StyledProperty<GridLength> SectionListWidthProperty =
        AvaloniaProperty.Register<SettingsPageView, GridLength>(nameof(SectionListWidth), new GridLength(250));

    private readonly EntrancePageTransition sectionTransition = new();

    public static IValueConverter HasSwitchContent { get; } =
        new FuncValueConverter<object?, bool>(content => content is not null && content is not string { Length: 0 });

    static SettingsPageView()
    {
        // Workaround Android ComboBox offset issue
        // Dropdown-item BringIntoView requests escape into the page scroller.
        // Android’s overlay popups share the window’s visual root, allowing
        // this incorrect scrolling; native desktop popups don’t.
        RequestBringIntoViewEvent.AddClassHandler<ComboBox>((comboBox, e) =>
        {
            if (e.TargetObject is { } target
                && target != comboBox
                && !comboBox.IsVisualAncestorOf(target)
                && comboBox.FindAncestorOfType<SettingsPageView>() is not null)
            {
                e.Handled = true;
            }
        }, RoutingStrategies.Bubble);
    }

    public SettingsPageView()
    {
        InitializeComponent();
        SectionsSplit.PropertyChanged += OnSectionsSplitPropertyChanged;
    }

    public GridLength SectionListWidth
    {
        get => GetValue(SectionListWidthProperty);
        set => SetValue(SectionListWidthProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        OpenSectionBesideList();
    }

    private void OnSectionsSplitPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty || e.Property == MasterDetailView.IsCompactProperty)
        {
            OpenSectionBesideList();
        }
    }

    // A host that always shows a section beside the list has the first one opened once the
    // side-by-side layout is known.
    private void OpenSectionBesideList()
    {
        if (SectionsSplit.Bounds.Width > 0 && !SectionsSplit.IsCompact && DataContext is SettingsPageViewModel page)
        {
            page.OpenSectionBesideList();
        }
    }

    // The first section arrives with the page itself, so only later switches animate.
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        SidebarDetailHost.PageTransition = sectionTransition;
    }

}

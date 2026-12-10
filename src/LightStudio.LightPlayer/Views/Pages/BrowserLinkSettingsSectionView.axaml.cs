using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LightStudio.LightPlayer.Services;

namespace LightStudio.LightPlayer.Views.Pages;

public partial class BrowserLinkSettingsSectionView : UserControl
{
    public BrowserLinkSettingsSectionView()
    {
        InitializeComponent();
    }

    private async void OnStoreLinkClick(object? sender, RoutedEventArgs eventArgs)
    {
        if (sender is Button { Tag: string url } && TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            await AppErrorReporter.GuardAsync(() => launcher.LaunchUriAsync(new Uri(url)));
    }
}

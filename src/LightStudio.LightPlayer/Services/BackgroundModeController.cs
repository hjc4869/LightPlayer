using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using LightStudio.LightPlayer.ViewModels;
using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Closes the library window to a tray icon while <see cref="IAppSettingsStore.KeepRunningInBackground"/>
/// is on, so the app and its music keep running. A video ends with the window that shows it; one
/// already playing in its own picture-in-picture window carries on there.
/// </summary>
internal sealed class BackgroundModeController : IDisposable, Strings.ILocalizedTextHost
{
    private readonly Window window;
    private readonly IAppSettingsStore settings;
    private readonly ShellViewModel shell;
    private readonly IPictureInPictureHost? pictureInPicture;
    private TrayIcon? trayIcon;
    private NativeMenuItem? openItem;
    private NativeMenuItem? quitItem;

    public BackgroundModeController(Window window, IAppSettingsStore settings, ShellViewModel shell)
    {
        this.window = window;
        this.settings = settings;
        this.shell = shell;
        pictureInPicture = PlatformServices.PictureInPicture;

        window.Closing += OnWindowClosing;
        settings.KeepRunningInBackgroundChanged += OnSettingChanged;
        if (pictureInPicture is not null)
            pictureInPicture.ActiveChanged += OnPictureInPictureActiveChanged;
        Strings.LocalizedStrings.Register(this);
        UpdateTrayIcon();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel || e.CloseReason != WindowCloseReason.WindowClosing || !settings.KeepRunningInBackground)
            return;

        e.Cancel = true;
        foreach (var owned in window.OwnedWindows.ToArray())
            owned.Close();

        if (shell.VideoSheet.Content is { IsPictureDetached: false } player)
        {
            player.IsFullScreen = false;
            shell.VideoSheet.CompleteClose();
        }

        if (window.WindowState == WindowState.FullScreen)
            window.WindowState = WindowState.Normal;
        window.Hide();
    }

    // The picture goes back to the library window when its own window closes, so that one has to be there to show it.
    private void OnPictureInPictureActiveChanged(bool active)
    {
        if (!active && !window.IsVisible && shell.VideoSheet.IsActive)
            ShowWindow();
    }

    private void ShowWindow()
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
    }

    private static void Quit() =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.TryShutdown();

    private void OnSettingChanged(object? sender, EventArgs e) => UpdateTrayIcon();

    private void UpdateTrayIcon()
    {
        if (Application.Current is not { } app || settings.KeepRunningInBackground == (trayIcon is not null))
            return;

        if (trayIcon is { } existing)
        {
            TrayIcon.SetIcons(app, null);
            existing.Dispose();
            trayIcon = null;
            openItem = null;
            quitItem = null;
            return;
        }

        openItem = new NativeMenuItem();
        openItem.Click += (_, _) => ShowWindow();
        quitItem = new NativeMenuItem();
        quitItem.Click += (_, _) => Quit();

        // The menu bar draws template images in its own color, from their alpha alone.
        var created = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri(OperatingSystem.IsMacOS()
                ? "avares://LightStudio.LightPlayer/Assets/tray-icon-template.png"
                : "avares://LightStudio.LightPlayer/Assets/light-logo.ico"))),
            Menu = new NativeMenu { openItem, new NativeMenuItemSeparator(), quitItem },
        };
        MacOSProperties.SetIsTemplateIcon(created, OperatingSystem.IsMacOS());
        created.Clicked += (_, _) => ShowWindow();
        trayIcon = created;
        OnLocalizedTextChanged();
        TrayIcon.SetIcons(app, new TrayIcons { created });
    }

    public void OnLocalizedTextChanged()
    {
        if (trayIcon is null)
            return;

        trayIcon.ToolTipText = Strings.Resources.About_ProductName;
        openItem!.Header = Strings.Resources.TrayIcon_Open;
        quitItem!.Header = Strings.Resources.TrayIcon_Quit;
    }

    public void Dispose()
    {
        window.Closing -= OnWindowClosing;
        settings.KeepRunningInBackgroundChanged -= OnSettingChanged;
        if (pictureInPicture is not null)
            pictureInPicture.ActiveChanged -= OnPictureInPictureActiveChanged;
        if (trayIcon is { } icon)
        {
            if (Application.Current is { } app)
                TrayIcon.SetIcons(app, null);
            icon.Dispose();
            trayIcon = null;
        }
    }
}

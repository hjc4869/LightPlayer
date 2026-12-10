using CommunityToolkit.Mvvm.ComponentModel;
using LightStudio.LightPlayer.Services;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>
/// Shows the picture full screen or outside the app's own window, and matches the screen
/// orientation to the shape of the picture.
/// </summary>
public sealed partial class VideoPlayerPageViewModel
{
    [ObservableProperty]
    private bool isFullScreen;

    /// <summary>Whether the picture is being shown outside the app's own window.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPictureDetached))]
    private bool isPictureInPicture;

    /// <summary>Width over height of the picture, or 0 before anything is known about it.</summary>
    [ObservableProperty]
    private double pictureAspectRatio;

    /// <summary>Whether this platform can show the picture outside the app at all.</summary>
    public bool CanUsePictureInPicture => PlatformServices.PictureInPicture is { IsAvailable: true };

    /// <summary>
    /// Whether the picture left this page for a window of its own, which is when the page has
    /// nothing to draw. A host that shrinks the app instead is still showing this very page.
    /// </summary>
    public bool IsPictureDetached =>
        IsPictureInPicture && PlatformServices.PictureInPicture?.Kind == PictureInPictureKind.DetachedView;

    /// <summary>
    /// Lets a host that shrinks the app follow the user out of it while the video runs, so leaving
    /// keeps the picture instead of putting it away. Only while this page is the one on screen,
    /// which is what holding the OS transport controls amounts to: a page left on the back stack
    /// would otherwise offer a picture the app is no longer showing.
    /// </summary>
    private void OfferPictureInPicture() =>
        PlatformServices.PictureInPicture?.Offer(
            IsPlaying && !disposed && systemMedia.IsHeld
                ? new PictureInPictureRequest(this, PictureAspectRatio)
                : null);

    partial void OnIsFullScreenChanged(bool value)
    {
        setFullScreen(value);
        UpdatePreferredOrientation();
    }

    partial void OnIsPictureInPictureChanged(bool value)
    {
        if (PlatformServices.PictureInPicture is not { IsAvailable: true } host)
        {
            return;
        }

        // A host that shrinks the app shows this very page as the picture, so everything drawn over
        // it has to go; the picture comes back to a page with its controls where it left them.
        if (host.Kind == PictureInPictureKind.HostManaged)
        {
            AreControlsVisible = !value;
            if (value)
            {
                IsPlaylistOpen = false;
                SubtitleBrowser.IsSubtitleBrowserOpen = false;
                AreShortcutsVisible = false;
            }
        }

        if (!value)
        {
            host.Exit();
            return;
        }

        // Full screen and a detached picture are the same picture in two places; the page gives way.
        if (host.Kind == PictureInPictureKind.DetachedView)
        {
            IsFullScreen = false;
        }

        host.Enter(new PictureInPictureRequest(this, PictureAspectRatio));
    }

    /// <summary>Reports the mode being left by the window itself rather than by the page.</summary>
    private void OnPictureInPictureHostChanged(bool active) => IsPictureInPicture = active;

    private void UpdatePictureAspectRatio() =>
        PictureAspectRatio = Player.Info?.DefaultVideoStream is { Height: > 0 } video
            ? video.DisplaySize.Width / video.DisplaySize.Height
            : 0;

    /// <summary>
    /// Asks the platform to match the screen orientation to the picture: landscape for a wider
    /// than tall video, portrait otherwise. Only while full screen, and released when leaving it.
    /// </summary>
    private void UpdatePreferredOrientation()
    {
        if (!IsFullScreen || Player.Info?.DefaultVideoStream is not { } video || video.Height <= 0)
        {
            setPreferredOrientation(0);
            return;
        }

        setPreferredOrientation(video.DisplaySize.Width / video.DisplaySize.Height);
    }
}

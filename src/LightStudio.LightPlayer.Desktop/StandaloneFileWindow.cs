using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using LightStudio.LightPlayer.Controls;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.LightPlayer.Services.Playback;
using LightMediaRenderer.Avalonia.Pipeline;
using LightMediaRenderer.Avalonia.Shaders;
using LightStudio.LightPlayer.ViewModels.Pages;
using LightStudio.LightPlayer.Views;
using LightStudio.LightPlayer.Views.Pages;
using LightStudio.LocalServices;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database.Entities;
using LightStudio.MediaLibraryCore.IO;

namespace LightStudio.LightPlayer.Desktop;

internal sealed partial class StandaloneFileWindow : Window
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private const int SiblingProbeConcurrency = 4;
    private readonly IAppSettingsStore settings;
    private readonly IShellStateStore windowState;
    private readonly IThemeService themeService;
    private readonly DesktopMultimediaPlatformIO platform;
    private readonly IClientMediaResolver resolver;
    private readonly DesktopDialogService dialogs = new();
    private readonly CancellationTokenSource cancellation = new();
    private IDisposable? viewer;
    private PlaybackController? playback;
    private VideoKeyboardShortcutHandler? shortcuts;
    private WindowState previousWindowState;
    private bool closing;
    private bool playbackReleased;
    private bool volumeChanged;

    public StandaloneFileWindow(string path, IAppSettingsStore settings, IShellStateStore windowState)
    {
        InitializeComponent();
        this.settings = settings;
        this.windowState = windowState;
        WindowPlacementManager.Attach(this, windowState);
        platform = new DesktopMultimediaPlatformIO(AppPaths.DataDirectory);
        platform.InitializePlatform();
        resolver = new CapturedPlatformMediaResolver(platform);
        PlatformServices.ConfigureWindowChrome?.Invoke(this);

        // Nothing shows through this window on Windows, whose composition swapchain is otherwise
        // transparent by default and costlier for the compositor.
        if (OperatingSystem.IsWindows())
            TransparencyLevelHint = [WindowTransparencyLevel.None];
        themeService = new AvaloniaThemeService(settings);
        themeService.BackdropStyleChanged += ApplyTitleBar;
        PlatformServices.FileShareService ??= new DesktopFileShareService();
        PlatformServices.VideoShaderPackages = new VideoShaderPackageCatalog(
            Path.Combine(AppPaths.DataDirectory, "video-shader-packages"));
        if (OperatingSystem.IsMacOS())
        {
            Styles.Add(new Style(selector => selector.OfType<Border>().Name("TitleBar"))
            {
                Setters = { new Setter(WindowDecorationProperties.ElementRoleProperty, WindowDecorationsElementRole.TitleBar) },
            });
        }
        ApplyTitleBar();
        Opened += (_, _) =>
        {
            ApplyTitleBar();
            _ = OpenAsync(path);
        };
        Closing += async (_, args) =>
        {
            if (playbackReleased)
                return;
            args.Cancel = true;
            if (closing)
                return;
            closing = true;
            SaveVolume();
            cancellation.Cancel();
            Content = null;
            try
            {
                if (viewer is IAsyncDisposable asyncViewer)
                    await asyncViewer.DisposeAsync();
                else
                    viewer?.Dispose();
            }
            catch (Exception exception)
            {
                AppLog.Error("Desktop.Activation", "Could not release standalone playback.", exception);
            }
            finally
            {
                viewer = null;
                playbackReleased = true;
                Close();
            }
        };
        Closed += (_, _) =>
        {
            themeService.BackdropStyleChanged -= ApplyTitleBar;
            cancellation.Cancel();
            shortcuts?.Dispose();
            Content = null;
            viewer?.Dispose();
            playback?.Dispose();
            PlatformServices.KeepScreenOnRequested?.Invoke(false);
            PlatformServices.VideoShaderPackages?.Dispose();
            PlatformServices.VideoShaderPackages = null;
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            var fullScreen = WindowState == WindowState.FullScreen;
            if (fullScreen)
                previousWindowState = change.GetOldValue<WindowState>();
            if (viewer is PhotoViewerPageViewModel photo)
                photo.IsFullScreen = fullScreen;
            else if (viewer is VideoPlayerPageViewModel video)
                video.IsFullScreen = fullScreen;
            ApplyTitleBar();
        }
    }

    private bool UseCustomWindowControls =>
        PlatformServices.SupportsClientSideWindowControls && themeService?.IsAppleChromeEnabled == true;

    private void ApplyTitleBar()
    {
        if (!IsInitialized)
            return;

        if (PlatformServices.SupportsClientSideWindowControls)
            WindowDecorations = UseCustomWindowControls ? WindowDecorations.BorderOnly : WindowDecorations.Full;

        ExtendClientAreaToDecorationsHint = OperatingSystem.IsMacOS() || UseCustomWindowControls;
        var windowed = WindowState != WindowState.FullScreen;
        Classes.Set("appleCsd", UseCustomWindowControls);
        Classes.Set("roundedCsd", UseCustomWindowControls && WindowState == WindowState.Normal);
        ClientWindowControls.IsVisible = UseCustomWindowControls && windowed;
        MaximizeWindowButton.Classes.Set("maximized", WindowState == WindowState.Maximized);
        ShellChrome.SetWindowControlsInset(this, windowed && ExtendClientAreaToDecorationsHint
            ? new Thickness(UseCustomWindowControls ? 104 : 80, 0, 0, 0)
            : default);
        if (PlatformServices.ApplyToolbarTitleBar is { } apply && TryGetPlatformHandle() is { } handle)
            apply(handle.Handle, ExtendClientAreaToDecorationsHint && windowed);
    }

    private void OnCloseWindowClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args) => Close();

    private void OnMinimizeWindowClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeWindowClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    internal static bool IsVisualFile(string path)
    {
        if (!File.Exists(path))
            return false;
        if (MediaContainerFormats.IsImage(path))
            return true;

        var extension = Path.GetExtension(path);
        if (MediaContainerFormats.DiscImage.Contains(extension))
            return true;
        if (!MediaContainerFormats.Video.Contains(extension))
            return false;
        try
        {
            using var stream = File.OpenRead(path);
            return VideoPreviewFactory.Probe(stream, withPreview: false, leaveOpen: true)
                is { IsStillImage: false };
        }
        catch (Exception exception)
        {
            AppLog.Warning("Desktop.Activation", $"Could not classify {path}.", exception);
            return true;
        }
    }

    internal static bool TryOpen(string path)
    {
        if (!IsVisualFile(path))
            return false;
        try
        {
            StartProcess(["--standalone", Path.GetFullPath(path)]);
        }
        catch (Exception exception)
        {
            AppLog.Error("Desktop.Activation", $"Could not open a new window for {path}.", exception);
            if (Application.Current is not null)
                Dispatcher.UIThread.Post(() => _ = new DesktopDialogService().ShowWarningDetailsAsync(
                    Path.GetFileName(path), exception.ToString()));
        }
        return true;
    }

    internal static void StartProcess(IReadOnlyList<string> arguments)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The application executable path is unavailable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "lmc.dll"));
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("The application process could not be started.");
    }

    private async Task OpenAsync(string path)
    {
        try
        {
            var siblings = await Task.Run(() => FindSiblings(path), cancellation.Token);
            // A decoder decides at open whether to share the renderer's device, so the backend has to be known first.
            await SurfaceProbe.Evaluation.WaitAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (MediaContainerFormats.IsImage(path))
            {
                var photos = siblings.Where(MediaContainerFormats.IsImage).Select(MediaReference.Local).ToArray();
                var selected = Array.FindIndex(photos, photo => PathComparer.Equals(photo.Path, path));
                var model = new PhotoViewerPageViewModel(settings, resolver,
                    new PhotoViewerRequest(photos, selected), new PhotoViewerCallbacks
                    {
                        Close = Close,
                        SetFullScreen = SetFullScreen,
                        LoadPreview = LoadPreviewAsync,
                        PreviewMaxDimension = 480,
                        ShowProperties = (media, title) => _ = dialogs.ShowPropertiesAsync(media, title, resolver),
                        RevealInFileManager = file => _ = RevealAsync(file),
                    })
                {
                    IsFullScreen = WindowState == WindowState.FullScreen,
                };
                viewer = model;
                DataContext = model;
                MediaHost.Content = new PhotoViewerPageView { DataContext = model };
            }
            else
            {
                var savedVolume = windowState.PlaybackVolume is { } standaloneVolume
                    ? Task.FromResult<double?>(standaloneVolume)
                    : Task.Run(ReadSavedVolume, cancellation.Token);
                var candidates = siblings.Where(candidate =>
                    MediaContainerFormats.Video.Contains(Path.GetExtension(candidate)) ||
                    MediaContainerFormats.DiscImage.Contains(Path.GetExtension(candidate))).ToArray();
                var audio = IndexSidecars(siblings, MediaContainerFormats.ExternalAudio);
                var subtitles = IndexSidecars(siblings, MediaContainerFormats.ExternalSubtitle);
                var videos = new Sourced<DbVideoFile>?[candidates.Length];
                var selectedIndex = Array.FindIndex(candidates, candidate => PathComparer.Equals(candidate, path));
                if (selectedIndex >= 0)
                    videos[selectedIndex] = await TryProbeVideoAsync(candidates[selectedIndex], audio, subtitles,
                        cancellation.Token);

                cancellation.Token.ThrowIfCancellationRequested();
                var selected = (selectedIndex >= 0 ? videos[selectedIndex] : null)
                    ?? new Sourced<DbVideoFile>(LibrarySourceId.Local, new DbVideoFile
                    {
                        Path = path, FileName = Path.GetFileName(path),
                        FolderPath = Path.GetDirectoryName(path) ?? string.Empty,
                    });
                playback = new PlaybackController(mediaResolver: resolver);
                if (await savedVolume is { } volume)
                    playback.SetVolume(volume);
                playback.PropertyChanged += (_, args) =>
                    volumeChanged |= args.PropertyName == nameof(PlaybackController.Volume);
                playback.PersistRequested += SaveVolume;
                var model = new VideoPlayerPageViewModel(settings, playback, new SessionVideoStates(),
                    dialogs, null, resolver, SetFullScreen, _ => { },
                    keepOn => PlatformServices.KeepScreenOnRequested?.Invoke(keepOn),
                    null, Close, persistSubtitleImports: false)
                {
                    IsFullScreen = WindowState == WindowState.FullScreen,
                    OpenContainingFolder = video => _ = RevealAsync(video.Value.Path),
                    ShowProperties = video => _ = AppErrorReporter.GuardAsync(() => dialogs.ShowPropertiesAsync(
                        new MediaReference(video.SourceId, video.Value.Path),
                        video.Value.DisplayName ?? video.Value.FileName, resolver)),
                };
                viewer = model;
                DataContext = model;
                MediaHost.Content = new VideoPlayerPageView { DataContext = model };
                shortcuts = new VideoKeyboardShortcutHandler(this, useGlobalHandlers: true, standalonePlayer: model);
                await model.OpenAsync(selected, [selected], resume: false);

                // The rest of the folder joins the list once probed, so it never delays the selection.
                await Task.Run(() => Parallel.ForEachAsync(
                    Enumerable.Range(0, candidates.Length).Where(index => index != selectedIndex),
                    new ParallelOptions { MaxDegreeOfParallelism = SiblingProbeConcurrency, CancellationToken = cancellation.Token },
                    async (index, token) => videos[index] = await TryProbeVideoAsync(candidates[index], audio, subtitles, token)),
                    cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                var playlist = videos.OfType<Sourced<DbVideoFile>>().ToList();
                if (!playlist.Contains(selected))
                    playlist.Insert(0, selected);
                model.ReplaceSiblings(playlist);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            AppLog.Error("Desktop.Activation", $"Could not open {path}.", exception);
            if (!cancellation.IsCancellationRequested)
                await dialogs.ShowWarningDetailsAsync(Path.GetFileName(path), exception.ToString());
        }
    }

    // Viewers share their state file on a best-effort basis: the last successful write wins, and a
    // write another process blocks is logged and skipped. Only a volume changed here is saved.
    private void SaveVolume()
    {
        if (volumeChanged && playback is not null)
            windowState.PlaybackVolume = playback.Volume;
    }

    // The main app owns its shell state: a viewer only reads the volume saved there, and keeps the
    // default when there is none or it cannot be read rather than fail to open the video.
    private static double? ReadSavedVolume()
    {
        try
        {
            var state = JsonShellStateStore.LoadSnapshot();
            return state.PlaybackVolume ?? state.PlaybackQueue?.Volume;
        }
        catch (Exception exception)
        {
            AppLog.Warning("Desktop.Activation", "Could not read the saved playback volume.", exception);
            return null;
        }
    }

    private async Task RevealAsync(string path)
    {
        try
        {
            await (PlatformServices.FileRevealService ?? new DesktopFileRevealService()).RevealAsync(path);
        }
        catch (Exception exception)
        {
            AppLog.Error("Desktop.Activation", $"Could not reveal {path}.", exception);
            await dialogs.ShowWarningDetailsAsync(Path.GetFileName(path), exception.ToString());
        }
    }

    private static IReadOnlyList<string> FindSiblings(string path)
    {
        try
        {
            return Directory.EnumerateFiles(Path.GetDirectoryName(path)!)
                .Append(path).Distinct(PathComparer)
                .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("Desktop.Activation", $"Could not list files beside {path}.", exception);
            return [path];
        }
    }

    private async Task<IImage?> LoadPreviewAsync(MediaReference media, CancellationToken token)
    {
        var thumbnail = await ImageDecoding.DecodePhotoThumbnailAsync(
            new PhotoDecodeRequest(platform, media.Path), 480, token).ConfigureAwait(false);
        return thumbnail is null ? null : PhotoBitmap.Create(thumbnail);
    }

    private async Task<Sourced<DbVideoFile>?> TryProbeVideoAsync(string file, ILookup<string, string> audio,
        ILookup<string, string> subtitles, CancellationToken token)
    {
        try
        {
            var probe = await platform.ProbeVideoAsync(file, withPreview: false, token);
            if (probe is null || probe.IsStillImage)
                return null;
            return new(LibrarySourceId.Local, new DbVideoFile
            {
                Path = file,
                FileName = Path.GetFileName(file),
                FolderPath = Path.GetDirectoryName(file) ?? string.Empty,
                Title = probe.Title,
                Duration = probe.Duration,
                Width = probe.Width,
                Height = probe.Height,
                FrameRate = probe.FrameRate,
                VideoCodec = probe.VideoCodec,
                VideoStreamIndex = probe.VideoStreamIndex,
                MediaKind = probe.MediaKind,
                DiscTitle = probe.DiscTitle,
                ExternalAudioPaths = FindSidecars(file, audio),
                ExternalSubtitlePaths = FindSidecars(file, subtitles),
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            AppLog.Warning("Desktop.Activation", $"Could not probe {file}.", exception);
            return null;
        }
    }

    // A sidecar is filed under every dot-separated prefix of its name, so "a.en.srt" serves both "a.mkv" and "a.en.mkv".
    private static ILookup<string, string> IndexSidecars(IReadOnlyList<string> siblings, IReadOnlySet<string> formats) =>
        siblings.Where(sibling => formats.Contains(Path.GetExtension(sibling)))
            .SelectMany(sibling => BaseNames(Path.GetFileName(sibling)), (sibling, name) => (Sibling: sibling, Name: name))
            .ToLookup(entry => entry.Name, entry => entry.Sibling, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> BaseNames(string fileName)
    {
        for (var index = fileName.IndexOf('.'); index >= 0; index = fileName.IndexOf('.', index + 1))
            yield return fileName[..index];
    }

    private static string FindSidecars(string video, ILookup<string, string> sidecars) =>
        DbVideoFile.JoinPaths(sidecars[Path.GetFileNameWithoutExtension(video)]
            .Where(sidecar => !PathComparer.Equals(sidecar, video)));

    private void SetFullScreen(bool fullScreen)
    {
        if (fullScreen && WindowState != WindowState.FullScreen)
            WindowState = WindowState.FullScreen;
        else if (!fullScreen && WindowState == WindowState.FullScreen)
            WindowState = previousWindowState;
    }

    private sealed class SessionVideoStates : IVideoPlaybackStateStore
    {
        private readonly Dictionary<MediaReference, VideoPlaybackState> states = new();
        public VideoPlaybackState? Get(MediaReference video) => states.GetValueOrDefault(video);
        public void Save(MediaReference video, VideoPlaybackState state) => states[video] = state;
        public void SaveAll(IReadOnlyList<(MediaReference Video, VideoPlaybackState State)> updates)
        {
            foreach (var update in updates)
                Save(update.Video, update.State);
        }
        public IReadOnlyList<VideoPlaybackProgress> GetInProgress(int limit) => [];
    }
}
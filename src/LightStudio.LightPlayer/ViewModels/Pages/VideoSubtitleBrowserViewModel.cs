using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightMediaRenderer.Avalonia.Pipeline;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database.Entities;

using Strings = LightStudio.LightPlayer.Strings;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>One row of the server subtitle browser: a folder to open, or a script to load.</summary>
public sealed class SubtitleBrowserItemViewModel(
    SubtitleFileEntry entry,
    IRelayCommand<SubtitleFileEntry> command)
{
    public SubtitleFileEntry Entry { get; } = entry;

    public string Name { get; } = entry.Name;

    public bool IsFolder { get; } = entry.IsFolder;

    public IRelayCommand<SubtitleFileEntry> Command { get; } = command;
}

/// <summary>One step of the server subtitle browser's path; the first has no folder of its own.</summary>
public sealed class SubtitleBrowserCrumbViewModel(
    string name,
    string? path,
    IRelayCommand<string?> command)
{
    public string Name { get; } = name;

    public string? Path { get; } = path;

    public IRelayCommand<string?> Command { get; } = command;
}

/// <summary>
/// The server's subtitle browser over the video page's picture: the folders of the video library
/// and the subtitle files in them, one listing at a time.
/// </summary>
public sealed partial class VideoSubtitleBrowserViewModel : ObservableObject
{
    private readonly VideoExternalTrackLoader externalTracks;
    private readonly Func<DbVideoFile?> currentVideo;
    private readonly Action opening;
    private readonly Action<SubtitleTrack> select;
    private readonly Action<string> reportError;
    private int subtitleFolderVersion;

    /// <summary>Whether the server's subtitle browser is covering the picture.</summary>
    [ObservableProperty]
    private bool isSubtitleBrowserOpen;

    [ObservableProperty]
    private bool isSubtitleBrowserLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSubtitleBrowserEmpty))]
    private IReadOnlyList<SubtitleBrowserItemViewModel> subtitleBrowserItems = [];

    [ObservableProperty]
    private IReadOnlyList<SubtitleBrowserCrumbViewModel> subtitleBrowserPath = [];

    /// <param name="externalTracks">Reads the server's subtitle files and attaches the one chosen.</param>
    /// <param name="currentVideo">The video on screen, whose folder the browser opens on.</param>
    /// <param name="opening">Clears the other panels away before the browser covers the picture.</param>
    /// <param name="select">Shows a subtitle track that was just attached.</param>
    /// <param name="reportError">Shows a message about a listing or file that could not be read.</param>
    internal VideoSubtitleBrowserViewModel(
        VideoExternalTrackLoader externalTracks,
        Func<DbVideoFile?> currentVideo,
        Action opening,
        Action<SubtitleTrack> select,
        Action<string> reportError)
    {
        this.externalTracks = externalTracks;
        this.currentVideo = currentVideo;
        this.opening = opening;
        this.select = select;
        this.reportError = reportError;
        OpenSubtitleBrowserCommand = new AsyncRelayCommand(OpenSubtitleBrowserAsync);
        CloseSubtitleBrowserCommand = new RelayCommand(() => IsSubtitleBrowserOpen = false);
        BrowseSubtitleFolderCommand = new AsyncRelayCommand<string?>(LoadSubtitleFolderAsync);
        ChooseSubtitleEntryCommand = new AsyncRelayCommand<SubtitleFileEntry>(ChooseSubtitleEntryAsync);
    }

    /// <summary>Opens the server's subtitle browser at the folder the video is in.</summary>
    public IAsyncRelayCommand OpenSubtitleBrowserCommand { get; }

    public IRelayCommand CloseSubtitleBrowserCommand { get; }

    public IAsyncRelayCommand<string?> BrowseSubtitleFolderCommand { get; }

    public IAsyncRelayCommand<SubtitleFileEntry> ChooseSubtitleEntryCommand { get; }

    public bool IsSubtitleBrowserEmpty => SubtitleBrowserItems.Count == 0;

    /// <summary>Opens the server's subtitle browser on the folder the video is playing out of.</summary>
    private async Task OpenSubtitleBrowserAsync()
    {
        opening();
        IsSubtitleBrowserOpen = true;
        await LoadSubtitleFolderAsync(currentVideo()?.FolderPath).ConfigureAwait(true);
    }

    /// <summary>
    /// Lists one folder of the server's video library, or its roots when no folder is named. A
    /// folder the server will not open (one the video was indexed from but is no longer served)
    /// falls back to the roots rather than leaving the browser empty.
    /// </summary>
    private async Task LoadSubtitleFolderAsync(string? folderPath)
    {
        // Opening other media replaces the browser while this listing is awaited.
        if (externalTracks.SubtitleFiles is not { } subtitleFiles)
        {
            return;
        }

        // A folder opened while another is still listing replaces it, whichever answers first.
        var version = ++subtitleFolderVersion;
        IsSubtitleBrowserLoading = true;
        try
        {
            SubtitleFileListing listing;
            try
            {
                listing = await subtitleFiles.ListAsync(folderPath).ConfigureAwait(true);
            }
            catch (Exception exception) when (folderPath is not null)
            {
                AppLog.Warning(
                    "Video.Subtitles",
                    $"Could not list subtitle folder {folderPath}; falling back to the library root.",
                    exception);
                listing = await subtitleFiles.ListAsync(null).ConfigureAwait(true);
            }

            if (version != subtitleFolderVersion)
            {
                return;
            }

            SubtitleBrowserItems = listing.Entries
                .Select(entry => new SubtitleBrowserItemViewModel(entry, ChooseSubtitleEntryCommand))
                .ToList();
            SubtitleBrowserPath =
            [
                new SubtitleBrowserCrumbViewModel(
                    Strings.Resources.Video_LibraryRoot,
                    null,
                    BrowseSubtitleFolderCommand),
                .. listing.Ancestors.Select(step =>
                    new SubtitleBrowserCrumbViewModel(step.Name, step.Path, BrowseSubtitleFolderCommand)),
            ];
        }
        catch (Exception exception)
        {
            string message = AppErrorReporter.LogAndGetMessage(
                "Video.Subtitles",
                $"Could not list subtitle folder {folderPath ?? "<root>"}.",
                exception);
            if (version == subtitleFolderVersion)
            {
                reportError(message);
                IsSubtitleBrowserOpen = false;
            }
        }
        finally
        {
            if (version == subtitleFolderVersion)
            {
                IsSubtitleBrowserLoading = false;
            }
        }
    }

    /// <summary>Opens a browsed folder, or fetches a browsed subtitle file and shows it.</summary>
    private async Task ChooseSubtitleEntryAsync(SubtitleFileEntry? entry)
    {
        if (externalTracks.SubtitleFiles is null || entry is null)
        {
            return;
        }

        if (entry.IsFolder)
        {
            await LoadSubtitleFolderAsync(entry.Path).ConfigureAwait(true);
            return;
        }

        var video = currentVideo();
        try
        {
            var content = await externalTracks.SubtitleFiles.ReadAsync(entry.Path).ConfigureAwait(true);
            if (!ReferenceEquals(currentVideo(), video))
            {
                return;
            }

            select(await externalTracks.AttachSubtitleFileAsync(
                entry.Path,
                content,
                SubtitleSourceKind.Remote).ConfigureAwait(true));
            IsSubtitleBrowserOpen = false;
        }
        catch (Exception exception)
        {
            reportError(AppErrorReporter.LogAndGetMessage(
                "Video.Subtitles",
                $"Could not load subtitles {entry.Path}.",
                exception));
        }
    }
}

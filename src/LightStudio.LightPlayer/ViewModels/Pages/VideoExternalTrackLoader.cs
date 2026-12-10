using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LightMediaRenderer.Avalonia.Pipeline;
using LightMediaRenderer.Subtitles;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Database.Entities;

using MediaReference = LightStudio.LightPlayer.Models.MediaReference;

namespace LightStudio.LightPlayer.ViewModels.Pages;

/// <summary>
/// Attaches the tracks of the video on screen that are not in its own file: the indexed sidecars,
/// subtitles imported from this device and subtitles read off the server.
/// </summary>
/// <param name="player">The engine the tracks are attached to.</param>
/// <param name="subtitleFiles">Browses subtitles where the media lives; non-null only when that is a server.</param>
/// <param name="persistSubtitleImports">Whether subtitles imported from this device are kept for the next time the video opens.</param>
/// <param name="refreshTracks">Brings the page's track pickers in step with the engine after an attach.</param>
internal sealed class VideoExternalTrackLoader(
    MediaPlayer player,
    ISubtitleFileBrowser? subtitleFiles,
    bool persistSubtitleImports,
    Action refreshTracks)
{
    /// <summary>
    /// How each hand-picked subtitle of the video on screen is fetched again, keyed by the file it
    /// came from. Sidecars found by the indexer are absent, which is what makes them
    /// <see cref="SubtitleSourceKind.Indexed"/>.
    /// </summary>
    private readonly Dictionary<string, SubtitleSourceKind> subtitleSourceKinds = new(StringComparer.Ordinal);

    /// <summary>Browses subtitles where the media lives; non-null only when that is a server.</summary>
    public ISubtitleFileBrowser? SubtitleFiles { get; set; } = subtitleFiles;

    /// <summary>Forgets how the subtitles of the previous video were fetched.</summary>
    public void ClearSubtitleSourceKinds() => subtitleSourceKinds.Clear();

    public SubtitleSourceKind GetSubtitleSourceKind(string source) =>
        subtitleSourceKinds.GetValueOrDefault(source, SubtitleSourceKind.Indexed);

    /// <summary>
    /// Puts back the subtitles that are not in the video's own file: every file imported for it,
    /// and the server file it was last watched with. Each is best-effort, because one that can no
    /// longer be read should cost the choice and nothing more.
    /// </summary>
    public async Task RestoreSubtitlesAsync(MediaReference media, VideoPlaybackState? saved)
    {
        foreach (var path in persistSubtitleImports
            ? SubtitleCache.Imports(media)
            : Array.Empty<string>())
        {
            try
            {
                await AttachCachedSubtitleAsync(path).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                AppLog.Warning("Video.Subtitles", $"Could not restore cached subtitles {path}.", exception);
            }
        }

        if (SubtitleFiles is null ||
            saved is not { SubtitleSourceKind: SubtitleSourceKind.Remote, SubtitleSource: { Length: > 0 } source })
        {
            return;
        }

        try
        {
            await AttachSubtitleFileAsync(
                source,
                await SubtitleFiles.ReadAsync(source).ConfigureAwait(true),
                SubtitleSourceKind.Remote).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            AppLog.Warning("Video.Subtitles", $"Could not restore remote subtitles {source}.", exception);
        }
    }

    /// <summary>
    /// Hands the indexed sidecar files to the engine. Each is best-effort: one that cannot be
    /// opened at play time (moved or unreadable) is skipped rather than failing the whole video.
    /// </summary>
    public async Task AttachSidecarsAsync(DbVideoFile video)
    {
        foreach (var path in video.ExternalAudioList)
        {
            try
            {
                await player.AddExternalAudioAsync(path).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                AppLog.Warning("Video.Audio", $"Could not attach sidecar audio {path}.", exception);
            }
        }

        foreach (var path in video.ExternalSubtitleList)
        {
            try
            {
                await player.AddExternalSubtitleAsync(path).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                AppLog.Warning("Video.Subtitles", $"Could not attach sidecar subtitles {path}.", exception);
            }
        }
    }

    /// <summary>
    /// Attaches a subtitle file picked off this device, keeping a copy for the video when imports
    /// are kept.
    /// </summary>
    public Task<SubtitleTrack> AttachPickedSubtitleAsync(MediaReference media, PickedFile picked)
    {
        if (!persistSubtitleImports)
        {
            return AttachSubtitleFileAsync(picked.Name, picked.Content, SubtitleSourceKind.Indexed);
        }

        var cached = SubtitleCache.Store(
            media,
            picked.Name,
            picked.Content);
        return AttachCachedSubtitleAsync(cached, picked.Content);
    }

    /// <summary>
    /// Hands a script the page already holds to the engine and makes it selectable. The bytes go in
    /// rather than the path because the session's own source cannot reach either kind of file: one
    /// lives on this device while the video is on a server, the other is only served over the API.
    /// </summary>
    private async Task<SubtitleTrack> AttachSubtitleScriptAsync(string source, byte[] content, SubtitleSourceKind kind)
    {
        using var stream = new MemoryStream(content, writable: false);
        var track = await player.AddSubtitleScriptAsync(source, stream).ConfigureAwait(true);
        subtitleSourceKinds[source] = kind;

        // The engine announces the new track on a posted callback, and the picker has to hold it
        // before the selection below can land on it.
        refreshTracks();
        return track;
    }

    private async Task<SubtitleTrack> AttachCachedSubtitleAsync(string source, byte[]? content = null)
    {
        content ??= await File.ReadAllBytesAsync(source).ConfigureAwait(true);
        return await AttachSubtitleFileAsync(source, content, SubtitleSourceKind.Cached).ConfigureAwait(true);
    }

    public async Task<SubtitleTrack> AttachSubtitleFileAsync(
        string source,
        byte[] content,
        SubtitleSourceKind kind)
    {
        if (SubtitleLoader.IsScriptFile(source))
            return await AttachSubtitleScriptAsync(source, content, kind).ConfigureAwait(true);

        IReadOnlyList<SubtitleTrack> tracks = await player.AddSubtitleFileAsync(source, content).ConfigureAwait(true);
        subtitleSourceKinds[source] = kind;
        refreshTracks();
        return tracks[0];
    }
}

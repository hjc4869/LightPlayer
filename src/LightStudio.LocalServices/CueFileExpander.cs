using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Models;
using LightStudio.LocalServices;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.CueIndex;
using LightStudio.MediaLibraryCore.IO;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Expands externally opened files (file picker, command-line activation, drag-and-drop) into
/// the concrete queue items to play. A <c>.cue</c> sheet, or an audio file that embeds one, is
/// split into one item per track carrying the track's start offset, length, and tags so the
/// playback engine decodes only that segment. A <c>.wpl</c>, <c>.m3u</c> or <c>.m3u8</c> playlist
/// is replaced by its entries in order. Plain audio files pass through as a single item.
/// </summary>
public sealed class CueFileExpander : IFileQueueExpander
{
    private const string CueExtension = ".cue";
    private const string WplExtension = ".wpl";
    private const string CueSheetProperty = "cuesheet";

    /// <summary>
    /// Expands <paramref name="paths"/> into queue items. Cue sheets are resolved first so a
    /// companion audio file opened in the same batch is consumed by its sheet instead of being
    /// queued twice. Failures for a single media file fall back to a placeholder so the rest of the
    /// selection still queues; cue sheets that cannot be resolved to a playable audio file are
    /// reported through <see cref="CueExpansionResult.Failures"/> rather than dropped silently.
    /// </summary>
    public async Task<CueExpansionResult> ExpandAsync(IReadOnlyList<string> paths)
    {
        var items = new List<MusicPlaybackItemModel>();
        var failures = new List<CueResolutionFailure>();

        // Split the selection so each cue sheet can claim its companion audio file (below) before
        // the remaining media files are queued on their own.
        var cuePaths = new List<string>();
        var mediaPaths = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            (IsCueSheet(path) ? cuePaths : mediaPaths).Add(path);
        }

        foreach (var cuePath in cuePaths)
        {
            try
            {
                var (cueItems, cueFailures) = await ExpandCueFileAsync(cuePath, mediaPaths).ConfigureAwait(false);
                failures.AddRange(cueFailures);
                items.AddRange(cueItems);
            }
            catch (Exception exception)
            {
                // Corrupt sheet or an I/O error reading it: surface it instead of failing silently.
                AppLog.Warning("Audio.Cue", $"Could not expand CUE sheet {cuePath}.", exception);
                failures.Add(new CueResolutionFailure(cuePath, string.Empty));
            }
        }

        foreach (var mediaPath in mediaPaths)
        {
            try
            {
                items.AddRange(IsPlaylist(mediaPath)
                    ? await ExpandPlaylistFileAsync(mediaPath).ConfigureAwait(false)
                    : await ExpandMediaFileAsync(mediaPath).ConfigureAwait(false));
            }
            catch (Exception exception)
            {
                // Corrupt file or decoder failure: keep the selection usable by queuing the file
                // under its name rather than dropping it silently.
                AppLog.Warning("Audio.Cue", $"Could not expand {mediaPath} into queue items.", exception);
                items.Add(Placeholder(mediaPath));
            }
        }

        return new CueExpansionResult(items, failures);
    }

    private static bool IsCueSheet(string path) =>
        string.Equals(Path.GetExtension(path), CueExtension, StringComparison.OrdinalIgnoreCase);

    private static bool IsPlaylist(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is WplExtension or ".m3u" or ".m3u8";

    /// <summary>
    /// Reads a playlist with the same parsers as playlist import, resolving relative entries
    /// against the playlist's folder when it is a filesystem path.
    /// </summary>
    private static async Task<IReadOnlyList<MusicPlaybackItemModel>> ExpandPlaylistFileAsync(string playlistPath)
    {
        string content;
        await using (var stream = await IMultiMediaPlatformIO.Instance.OpenMediaFileAsync(playlistPath).ConfigureAwait(false))
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            content = await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        var baseDirectory = Path.IsPathFullyQualified(playlistPath) ? Path.GetDirectoryName(playlistPath) : null;
        var entries = string.Equals(Path.GetExtension(playlistPath), WplExtension, StringComparison.OrdinalIgnoreCase)
            ? WplPlaylistFormat.Parse(content, baseDirectory)
            : M3uPlaylistFormat.Parse(content, baseDirectory);
        return entries.Select(entry => entry.ToPlaybackItem()).ToList();
    }

    private static MusicPlaybackItemModel Placeholder(string path) =>
        new(Path.GetFileNameWithoutExtension(path), string.Empty, string.Empty, TimeSpan.Zero, path);

    private static async Task<IReadOnlyList<MusicPlaybackItemModel>> ExpandMediaFileAsync(string audioPath)
    {
        var info = await IMultiMediaPlatformIO.Instance.GetMediaInfoAsync(audioPath).ConfigureAwait(false);
        if (info is null)
        {
            return new[] { Placeholder(audioPath) };
        }

        // A single audio file can embed a full-album cue sheet in its metadata.
        if (info.AllProperties is not null &&
            info.AllProperties.TryGetValue(CueSheetProperty, out var embedded) &&
            !string.IsNullOrWhiteSpace(embedded))
        {
            var embeddedCue = CueFile.CreateFromString(embedded);
            if (embeddedCue.Indices.Count > 0)
            {
                return BuildCueItems(embeddedCue, _ => (audioPath, info.Duration));
            }
        }

        var title = string.IsNullOrWhiteSpace(info.Title)
            ? Path.GetFileNameWithoutExtension(audioPath)
            : info.Title.Trim();
        return new[]
        {
            new MusicPlaybackItemModel(title, info.Artist?.Trim() ?? string.Empty, info.Album?.Trim() ?? string.Empty, info.Duration, audioPath),
        };
    }

    /// <summary>
    /// Resolves a standalone <c>.cue</c> sheet to its tracks. Each audio file the sheet references
    /// is looked up in <paramref name="batchMediaPaths"/> first and removed from it when found so it
    /// is not also queued on its own, before falling back to the file system. Every referenced file
    /// that cannot be found or opened is returned as a <see cref="CueResolutionFailure"/>, and its
    /// tracks are left out.
    /// </summary>
    private static async Task<(IReadOnlyList<MusicPlaybackItemModel> Items, IReadOnlyList<CueResolutionFailure> Failures)> ExpandCueFileAsync(
        string cueFilePath,
        List<string> batchMediaPaths)
    {
        CueFile cue;
        await using (var stream = await IMultiMediaPlatformIO.Instance.OpenMediaFileAsync(cueFilePath).ConfigureAwait(false))
        {
            cue = await CueFile.CreateFromStreamAsync(stream).ConfigureAwait(false);
        }

        var fileNames = cue.Indices
            .Select(track => track.FileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (fileNames.Count == 0)
        {
            return (Array.Empty<MusicPlaybackItemModel>(), new[] { new CueResolutionFailure(cueFilePath, cue.FileName ?? string.Empty) });
        }

        var files = new Dictionary<string, (string Path, TimeSpan Duration)>(StringComparer.Ordinal);
        var failures = new List<CueResolutionFailure>();
        foreach (var fileName in fileNames)
        {
            // Prefer a companion audio file the user opened alongside the sheet. On sandboxed
            // platforms (UWP/Flatpak) the referenced file is frequently unreachable through the file
            // system (only files opened explicitly are granted access), so opening the sheet and its
            // audio files together is the supported way around that limitation.
            var audioPath = TakeMatchingBatchFile(batchMediaPaths, fileName)
                ?? await IMultiMediaPlatformIO.Instance
                    .ResolveFileRelativeToAsync(cueFilePath, fileName)
                    .ConfigureAwait(false);
            if (audioPath is null)
            {
                // The audio file the sheet points at is missing or outside the sandbox.
                failures.Add(new CueResolutionFailure(cueFilePath, fileName));
                continue;
            }

            var info = await IMultiMediaPlatformIO.Instance.GetMediaInfoAsync(audioPath).ConfigureAwait(false);
            files[fileName] = (audioPath, info?.Duration ?? TimeSpan.Zero);
        }

        var items = BuildCueItems(cue, track =>
            track.FileName is not null && files.TryGetValue(track.FileName, out var file) ? file : null);
        return (items, failures);
    }

    /// <summary>
    /// Removes and returns the batch file whose name matches a referenced audio file, if the user
    /// opened it in the same selection. Matching by file name (case-insensitive) lets a sandboxed app
    /// use a companion file it could not otherwise reach through the file system.
    /// </summary>
    private static string? TakeMatchingBatchFile(List<string> batchMediaPaths, string referencedName)
    {
        // Sheets keep the separators of the system they were written on.
        var separator = Math.Max(referencedName.LastIndexOf('/'), referencedName.LastIndexOf('\\'));
        var name = referencedName[(separator + 1)..];
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        for (var i = 0; i < batchMediaPaths.Count; i++)
        {
            if (string.Equals(Path.GetFileName(batchMediaPaths[i]), name, StringComparison.OrdinalIgnoreCase))
            {
                var match = batchMediaPaths[i];
                batchMediaPaths.RemoveAt(i);
                return match;
            }
        }

        return null;
    }

    /// <summary>Builds the queue items of the tracks whose audio file <paramref name="audioFor"/> resolves.</summary>
    private static IReadOnlyList<MusicPlaybackItemModel> BuildCueItems(
        CueFile cue,
        Func<ManagedAudioIndexCue, (string Path, TimeSpan Duration)?> audioFor)
    {
        var items = new List<MusicPlaybackItemModel>(cue.Indices.Count);
        foreach (var track in cue.Indices.OrderBy(t => ParseTrackNumber(t.TrackInfo?.TrackNumber)))
        {
            if (audioFor(track) is not { } audio)
            {
                continue;
            }

            var (audioPath, totalDuration) = audio;

            // Skip tracks whose start lands past the end of the backing file (misaligned sheet).
            if (totalDuration > TimeSpan.Zero && track.StartTime >= totalDuration)
            {
                continue;
            }

            var duration = track.Duration;
            if (totalDuration > track.StartTime &&
                (duration <= TimeSpan.Zero || track.StartTime + duration > totalDuration))
            {
                // The final track's length is left open in most sheets, and a misaligned one can overrun: end it at the file end.
                duration = totalDuration - track.StartTime;
            }

            var info = track.TrackInfo;
            var title = string.IsNullOrWhiteSpace(info?.Title)
                ? Path.GetFileNameWithoutExtension(audioPath)
                : info!.Title.Trim();
            var artist = info?.Artist?.Trim() ?? string.Empty;
            var album = info?.Album?.Trim() ?? string.Empty;

            items.Add(new MusicPlaybackItemModel(
                title,
                artist,
                album,
                duration,
                audioPath,
                (int)track.StartTime.TotalMilliseconds));
        }

        return items;
    }

    private static int ParseTrackNumber(string? value) =>
        int.TryParse(value, out var number) ? number : int.MaxValue;
}


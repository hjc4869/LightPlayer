using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.IO;
using LightStudio.MediaLibraryCore.Lyrics;
using LightStudio.MediaLibraryCore.Lyrics.RuntimeApi;
using LightStudio.MediaLibraryCore.Tools;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Loads LRC sidecars and cached lyrics, and manages online searches, downloads, and imports.
/// Methods that touch files run them off the calling thread.
/// </summary>
public sealed class LyricsService : ILyricsService, IStorageCache, IMediaResolverAwareLyricsService
{
    private const int MaxFileNameLength = 255;
    private readonly string cacheDirectory = AppPaths.CacheSubdirectory("Lyrics");
    private readonly ILyricSourceService? sources;
    private readonly DirectoryStorageCache cacheStorage;

    public LyricsService(ILyricSourceService? sources = null)
    {
        this.sources = sources;
        cacheStorage = new DirectoryStorageCache(cacheDirectory);
    }

    /// <summary>True when at least one online lyric source is registered.</summary>
    public bool HasSources => sources?.HasSources == true;

    public IClientMediaResolver? MediaResolver { get; set; }

    /// <inheritdoc />
    public Task<StorageCacheUsage> MeasureAsync() => cacheStorage.MeasureAsync();

    /// <summary>Drops every cached lyric. Sidecar files next to the audio are untouched.</summary>
    public Task ClearAsync() => cacheStorage.ClearAsync();

    /// <summary>Finds and parses lyrics for a track, or returns null when none exist.</summary>
    public Task<ParsedLrc?> LoadAsync(string title, string artist, MediaReference? media) =>
        Task.Run(() => LoadCoreAsync(title, artist, media));

    private async Task<ParsedLrc?> LoadCoreAsync(string title, string artist, MediaReference? media)
    {
        var cache = CachePath(title, artist, media);
        var sidecar = await ResolveSidecarAsync(media).ConfigureAwait(false);
        if (sidecar is not null)
        {
            try
            {
                await using var stream = await sidecar.Value.Platform
                    .OpenMediaFileAsync(sidecar.Value.Path)
                    .ConfigureAwait(false);
                using var bytes = new MemoryStream();
                await stream.CopyToAsync(bytes).ConfigureAwait(false);
                var content = TextFileDecoding.Decode(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
                if (!string.IsNullOrWhiteSpace(content))
                {
                    var parsed = LrcParser.Parse(content);
                    parsed.CacheFileName = CachePath(title, artist, media, sidecar: true);
                    if (parsed.Sentences.Count > 0)
                    {
                        parsed.Offset = await Task.Run(() => ReadSavedOffset(parsed.CacheFileName, parsed.Offset))
                            .ConfigureAwait(false);
                        return parsed;
                    }
                }
            }
            catch (Exception exception)
            {
                // Try the app-owned cache next.
                AppLog.Warning("Lyrics", $"Could not read lyrics sidecar '{sidecar.Value.Path}'.", exception);
            }
        }

        return await Task.Run<ParsedLrc?>(() =>
        {
            if (!File.Exists(cache) || new FileInfo(cache).Length == 0)
            {
                return null;
            }

            try
            {
                var parsed = LrcParser.Parse(File.ReadAllText(cache));
                parsed.CacheFileName = cache;
                return parsed.Sentences.Count > 0 ? parsed : null;
            }
            catch (Exception exception)
            {
                AppLog.Warning("Lyrics", $"Could not read cached lyrics '{cache}'.", exception);
                return null;
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads local lyrics, then downloads the top online result when its title and artist match.
    /// A miss writes an empty cache marker so the track is not searched again.
    /// </summary>
    public Task<LyricsSearchResult> AutoSearchAsync(
        string title,
        string artist,
        MediaReference? media,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => AutoSearchCoreAsync(title, artist, media, cancellationToken));

    private async Task<LyricsSearchResult> AutoSearchCoreAsync(
        string title,
        string artist,
        MediaReference? media,
        CancellationToken cancellationToken)
    {
        // Local lyrics take precedence over online results.
        cancellationToken.ThrowIfCancellationRequested();
        var local = await LoadCoreAsync(title, artist, media);
        if (local is not null)
        {
            return new LyricsSearchResult(local, Array.Empty<ExternalLrcInfo>());
        }

        // An empty cache file marks a completed search with no exact match.
        var cache = CachePath(title, artist, media);
        if (File.Exists(cache))
        {
            return new LyricsSearchResult(null, Array.Empty<ExternalLrcInfo>());
        }

        // Leave the track uncached so a source added later can search it.
        if (sources is null || !sources.HasSources)
        {
            return new LyricsSearchResult(null, Array.Empty<ExternalLrcInfo>());
        }

        IReadOnlyList<ExternalLrcInfo> candidates;
        try
        {
            candidates = await sources.LookupAsync(title, artist, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            AppLog.Warning("Lyrics", "Automatic lyric search failed.", exception);
            return new LyricsSearchResult(null, Array.Empty<ExternalLrcInfo>());
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (candidates.Count == 0 ||
            !string.Equals(title, candidates[0].Title, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(artist, candidates[0].Artist, StringComparison.OrdinalIgnoreCase))
        {
            WriteNegativeCache(cache);
            return new LyricsSearchResult(null, candidates);
        }

        ParsedLrc? downloaded;
        try
        {
            downloaded = await DownloadCoreAsync(candidates[0], title, artist, media, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Not cached as a miss, so the download is tried again next time.
            AppLog.Warning("Lyrics", "Automatic lyric download failed.", exception);
            return new LyricsSearchResult(null, candidates);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (downloaded is null)
        {
            WriteNegativeCache(cache);
        }

        return new LyricsSearchResult(downloaded, candidates);
    }

    /// <summary>Searches every source for candidates without touching the cache.</summary>
    public Task<IReadOnlyList<ExternalLrcInfo>> SearchAsync(
        string title,
        string artist,
        CancellationToken cancellationToken = default)
    {
        return sources?.LookupAsync(title, artist, cancellationToken)
            ?? Task.FromResult<IReadOnlyList<ExternalLrcInfo>>(Array.Empty<ExternalLrcInfo>());
    }

    /// <summary>Downloads a chosen candidate, caches it for the track, and parses it.</summary>
    public Task<ParsedLrc?> DownloadAsync(
        ExternalLrcInfo candidate,
        string title,
        string artist,
        MediaReference? media,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => DownloadCoreAsync(candidate, title, artist, media, cancellationToken));

    private async Task<ParsedLrc?> DownloadCoreAsync(
        ExternalLrcInfo candidate,
        string title,
        string artist,
        MediaReference? media,
        CancellationToken cancellationToken)
    {
        if (sources is null)
        {
            return null;
        }

        var download = await sources.DownloadAsync(candidate, cancellationToken);
        if (download is null || string.IsNullOrWhiteSpace(download.Content))
        {
            return null;
        }

        try
        {
            var cache = CachePath(title, artist, media);
            WriteCache(cache, download.Content);
            var parsed = download.Type == LyricType.Synced
                ? LrcParser.Parse(download.Content)
                : LrcParser.ParsePlain(download.Content);
            parsed.CacheFileName = cache;
            return parsed.Sentences.Count > 0 ? parsed : null;
        }
        catch (Exception exception)
        {
            AppLog.Warning("Lyrics", "Could not cache or parse downloaded lyrics.", exception);
            return null;
        }
    }

    /// <summary>Stores frontend-read LRC content in the cache and returns the parsed result.</summary>
    public async Task<ParsedLrc?> ImportAsync(string title, string artist, MediaReference? media, string content)
    {
        return await Task.Run<ParsedLrc?>(() =>
        {
            try
            {
                var cache = CachePath(title, artist, media);
                WriteCache(cache, content);
                var parsed = LrcParser.Parse(content);
                parsed.CacheFileName = cache;
                return parsed.Sentences.Count > 0 ? parsed : null;
            }
            catch (Exception exception)
            {
                AppLog.Warning("Lyrics", "Could not import lyrics.", exception);
                return null;
            }
        });
    }

    /// <summary>Persists timing-offset edits back to the cached LRC file.</summary>
    public Task SaveAsync(ParsedLrc lyrics)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrEmpty(lyrics.CacheFileName))
            {
                return;
            }

            try
            {
                File.WriteAllText(lyrics.CacheFileName, lyrics.SaveAsLrc());
            }
            catch (Exception exception)
            {
                AppLog.Warning("Lyrics", $"Could not save lyrics '{lyrics.CacheFileName}'.", exception);
            }
        });
    }

    /// <summary>Removes cached lyrics for a track (empties the cache file).</summary>
    public Task ClearAsync(string title, string artist, MediaReference? media)
    {
        return Task.Run(() =>
        {
            try
            {
                File.WriteAllText(CachePath(title, artist, media), string.Empty);
            }
            catch (Exception exception)
            {
                AppLog.Warning("Lyrics", "Could not clear cached lyrics.", exception);
            }
        });
    }

    private static void WriteNegativeCache(string path)
    {
        try
        {
            File.WriteAllText(path, string.Empty);
        }
        catch (Exception exception)
        {
            // A missing marker just means the track is searched again next time.
            AppLog.Warning("Lyrics", $"Could not write lyric search marker '{path}'.", exception);
        }
    }

    private static void WriteCache(string path, string content)
    {
        try
        {
            File.WriteAllText(path, content);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The lyrics are still shown; the track is searched again next time.
            AppLog.Warning("Lyrics", $"Could not cache lyrics '{path}'.", exception);
        }
    }

    private static long ReadSavedOffset(string path, long offset)
    {
        try
        {
            return File.Exists(path) ? LrcParser.Parse(File.ReadAllText(path)).Offset : offset;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("Lyrics", $"Could not read saved lyric offset '{path}'.", exception);
            return offset;
        }
    }

    private async Task<(IMultiMediaPlatformIO Platform, string Path)?> ResolveSidecarAsync(MediaReference? media)
    {
        if (media is not { Path.Length: > 0 } reference)
        {
            return null;
        }

        try
        {
            var platform = MediaResolver is null
                ? IMultiMediaPlatformIO.Instance
                : await MediaResolver.ResolvePlatformAsync(reference).ConfigureAwait(false);
            var properties = await platform
                .GetMediaFilePropertiesAsync(reference.Path)
                .ConfigureAwait(false);
            if (properties is null)
            {
                return null;
            }

            var sidecarName = Path.GetFileNameWithoutExtension(properties.Name) + ".lrc";
            var sidecar = await platform
                .ResolveFileRelativeToAsync(reference.Path, sidecarName)
                .ConfigureAwait(false);
            return string.IsNullOrEmpty(sidecar) ? null : (platform, sidecar);
        }
        catch (Exception exception)
        {
            AppLog.Warning("Lyrics", $"Could not look for a lyrics sidecar of '{reference.Path}'.", exception);
            return null;
        }
    }

    private string CachePath(string title, string artist, MediaReference? media, bool sidecar = false)
    {
        var directory = media is { SourceId: var sourceId } && sourceId != LibrarySourceId.Local
            ? Path.Combine(cacheDirectory, Sanitize(sourceId.Value))
            : cacheDirectory;
        if (sidecar)
        {
            // Offset edits to sidecar lyrics are saved here, leaving the sidecar file unchanged.
            directory = Path.Combine(directory, "Sidecars");
        }

        Directory.CreateDirectory(directory);
        return Path.Combine(directory, CacheFileName(Sanitize($"{artist} - {title}")));
    }

    private static string CacheFileName(string name)
    {
        const string extension = ".lrc";
        if (FileNameLength(name + extension) <= MaxFileNameLength)
        {
            return name + extension;
        }

        // Long names keep a readable prefix and a hash of the full name.
        var suffix = "~" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..16] + extension;
        var budget = MaxFileNameLength - FileNameLength(suffix);
        var length = 0;
        while (length < name.Length)
        {
            var count = char.IsSurrogatePair(name, length) ? 2 : 1;
            var size = FileNameLength(name.Substring(length, count));
            if (size > budget)
            {
                break;
            }

            budget -= size;
            length += count;
        }

        return name[..length].TrimEnd() + suffix;
    }

    // File names are limited to 255 UTF-16 units on Windows and 255 UTF-8 bytes elsewhere.
    private static int FileNameLength(string name) =>
        OperatingSystem.IsWindows() ? name.Length : Encoding.UTF8.GetByteCount(name);

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim();
    }
}

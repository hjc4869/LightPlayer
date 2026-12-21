using LightStudio.MediaLibraryCore.CueIndex;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.Database.Constant;
using LightStudio.MediaLibraryCore.Database.Entities;
using LightStudio.MediaLibraryCore.IO;
using LightStudio.MediaLibraryCore.Tools;
using LightStudio.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace LightStudio.MediaLibraryCore.Library;

using MediaMetadata = Tuple<MediaInfo, string, DateTimeOffset>;

public class MusicIndexer
{
    private readonly MediaLibraryDatabase m_database;
    private readonly IMultiMediaPlatformIO platform;
    private readonly IEqualityComparer<string> pathComparer;
    private readonly Func<string, Task<Stream>> openMediaFileForScan;
    private readonly bool caseSensitivePaths;
    private int m_scannedCount = 0;

    public MusicIndexer(MediaLibraryDatabase database)
        : this(database, IMultiMediaPlatformIO.Instance, DefaultPathComparer())
    {
    }

    public MusicIndexer(MediaLibraryDatabase database, IMultiMediaPlatformIO platform)
        : this(database, platform, DefaultPathComparer())
    {
    }

    public MusicIndexer(
        MediaLibraryDatabase database,
        IMultiMediaPlatformIO platform,
        IEqualityComparer<string> pathComparer,
        Func<string, Task<Stream>> openMediaFileForScan = null)
    {
        m_database = database;
        this.platform = platform ?? throw new ArgumentNullException(nameof(platform));
        this.pathComparer = pathComparer ?? throw new ArgumentNullException(nameof(pathComparer));
        this.openMediaFileForScan = openMediaFileForScan ?? (path => platform.OpenMediaFileAsync(path));
        caseSensitivePaths = !pathComparer.Equals("a", "A");
    }

    bool AutoIgnoreDrmProtectedFiles
    {
        get { return platform.GetConfigurationValue<bool>("AutoIgnoreDrmProtectedFiles"); }
    }

    public static HashSet<string>
        SupportedFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".tta",
            ".tak",
            ".ape",
            ".mp3",
            ".wma",
            ".flac",
            ".wav",
            ".ogg",
            ".m4a"
        };

    public event EventHandler<int> IndexItemAdded;

    public bool HasChanges { get; private set; }

    private async Task<int> UpdateDbAsync(
        ChannelReader<(string, MediaInfo, DateTimeOffset, ManagedAudioIndexCue)> infoReader,
        ChannelReader<DbMediaFile> removeReader,
        ConcurrentDictionary<string, DbMediaFile> trackIdentifierDict,
        ConcurrentBag<Tuple<string, Exception>> exceptions,
        CancellationToken cancellationToken)
    {
        var written = new HashSet<string>(pathComparer);
        try
        {
            while (await infoReader.WaitToReadAsync().ConfigureAwait(false))
            {
                var batch = new List<(string Path, MediaInfo Info, DateTimeOffset Date, ManagedAudioIndexCue Cue)>(30);
                while (batch.Count < 30 && infoReader.TryRead(out var item))
                    batch.Add(item);
                var added = 0;
                await m_database.BeginTransactionAsync().ConfigureAwait(false);
                foreach (var (path, info, date, cue) in batch)
                {
                    try
                    {
                        var dbFile = info.ToDbMediaFile(date);
                        if (string.IsNullOrWhiteSpace(info.Title))
                            dbFile.Title = MediaIdentityNames.FileName(path);
                        dbFile.Path = path;
                        if (cue != null)
                            dbFile.StartTime = (int)cue.StartTime.TotalMilliseconds;
                        if (string.IsNullOrWhiteSpace(info.Album)) info.Album = null;
                        if (string.IsNullOrWhiteSpace(info.Artist)) info.Artist = null;
                        if (string.IsNullOrWhiteSpace(info.AlbumArtist)) dbFile.AlbumArtist = null;
                        var identifier = TrackIdentifier(dbFile);
                        if (!written.Add(identifier))
                            continue;
                        // A changed track replaces its indexed row within the same transaction.
                        if (trackIdentifierDict.TryRemove(identifier, out var replaced))
                            await m_database.DeleteMediaFileAsync(replaced.Id).ConfigureAwait(false);
                        await m_database.InsertMediaFileAsync(dbFile).ConfigureAwait(false);
                        added++;
                    }
                    catch (Exception ex)
                    {
                        exceptions.Add(new Tuple<string, Exception>(path, ex));
                    }
                }
                await m_database.CommitTransactionAsync().ConfigureAwait(false);
                if (added > 0)
                {
                    HasChanges = true;
                    m_scannedCount += added;
                    IndexItemAdded?.Invoke(this, m_scannedCount);
                }
            }

            while (await removeReader.WaitToReadAsync().ConfigureAwait(false))
            {
                var batch = new List<DbMediaFile>(30);
                while (batch.Count < 30 && removeReader.TryRead(out var item))
                    batch.Add(item);
                if (cancellationToken.IsCancellationRequested)
                    continue;
                await m_database.BeginTransactionAsync().ConfigureAwait(false);
                foreach (var remove in batch)
                {
                    await m_database.DeleteMediaFileAsync(remove.Id).ConfigureAwait(false);
                }
                await m_database.CommitTransactionAsync().ConfigureAwait(false);
                HasChanges |= batch.Count > 0;
            }
        }
        catch (Exception ex)
        {
            exceptions.Add(new Tuple<string, Exception>(DatabaseConstants.DbFileName, ex));
            try
            {
                await m_database.RollbackTransactionAsync().ConfigureAwait(false);
            }
            catch (Exception rollbackException)
            {
                exceptions.Add(new Tuple<string, Exception>(DatabaseConstants.DbFileName, rollbackException));
            }
            await foreach (var unused in infoReader.ReadAllAsync().ConfigureAwait(false)) { }
            await foreach (var unused in removeReader.ReadAllAsync().ConfigureAwait(false)) { }
        }
        var scanned = m_scannedCount;
        m_scannedCount = 0;
        return scanned;
    }

    class FileTrackInfo
    {
        public string FilePath { get; }
        public DateTimeOffset LastModifiedTime { get; }
        public List<string> TrackIdentifiers { get; } = new List<string>();
        public FileTrackInfo(string filePath, DateTimeOffset lastModifiedTime)
        {
            FilePath = filePath;
            LastModifiedTime = lastModifiedTime;
        }
    }

    private async Task ParallelMediaScanWorker(
        ChannelReader<IFile> input,
        ConcurrentDictionary<string, DbMediaFile> trackIdentifierDict,
        IReadOnlyDictionary<string, FileTrackInfo> fileInfoDict,
        ChannelWriter<(string, MediaInfo, DateTimeOffset, ManagedAudioIndexCue)> infoChannel,
        ConcurrentBag<Tuple<string, Exception>> exceptions,
        ConcurrentDictionary<string, byte> failedPaths,
        ConcurrentDictionary<string, byte> rereadPaths,
        bool ignoreDrm,
        CancellationToken cancellationToken)
    {
        var budget = new ScanWorkBudget(platform, cancellationToken);
        while (await input.WaitToReadAsync())
        {
            if (!input.TryRead(out var file)) continue;
            if (cancellationToken.IsCancellationRequested) continue;
            try
            {
                await budget.YieldAsync();
                async Task AddMediaFile(IFile file, ChannelWriter<(string, MediaInfo, DateTimeOffset, ManagedAudioIndexCue)> infoChannel, bool ignoreDrm)
                {
                    try
                    {
                        var date = file.LastModifiedUtc;
                        var info = await platform.GetMediaInfoAsync(file.Path, cancellationToken);
                        if (ignoreDrm &&
                            info.AllProperties.TryGetValue("encryption", out var enc) &&
                            !string.IsNullOrWhiteSpace(enc))
                        {
                            throw new DrmProtectedException();
                        }

                        CueFile idx;
                        if (!info.AllProperties.TryGetValue("cuesheet", out var cue) ||
                            string.IsNullOrWhiteSpace(cue) ||
                            (idx = CueFile.CreateFromString(cue)).Indices.Count == 0)
                        {
                            await infoChannel.WriteAsync((file.Path, info, date, null), cancellationToken);
                        }
                        else
                        {
                            var totalDuration = info.Duration;
                            foreach (var track in idx.Indices)
                            {
                                await budget.YieldAsync();
                                if (!FitCueTrack(track, totalDuration))
                                {
                                    continue;
                                }

                                await infoChannel.WriteAsync((file.Path, track.TrackInfo, file.LastModifiedUtc, track), cancellationToken);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new Exception(Strings.Resources.AudioFileMetadataFailureExceptionMessage, ex);
                    }
                }

                if (fileInfoDict.TryGetValue(file.Path, out var fileTrackInfo))
                {
                    var lastModified = file.LastModifiedUtc;
                    if (lastModified != fileTrackInfo.LastModifiedTime)
                    {
                        await AddMediaFile(file, infoChannel, ignoreDrm);
                        rereadPaths.TryAdd(file.Path, 0);
                    }
                    else
                    {
                        foreach (var item in fileTrackInfo.TrackIdentifiers)
                        {
                            await budget.YieldAsync();
                            trackIdentifierDict.Remove(item, out DbMediaFile _);
                        }
                    }
                }
                else
                {
                    await AddMediaFile(file, infoChannel, ignoreDrm);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (FileAccessErrors.IsAccessDenied(ex))
            {
                failedPaths.TryAdd(file.Path, 0);
                AppLog.Warning("Library.Scan", $"Skipping inaccessible music file {file.Path}.", ex);
            }
            catch (Exception ex)
            {
                failedPaths.TryAdd(file.Path, 0);
                exceptions.Add(new Tuple<string, Exception>(file.Path, ex));
            }
        }
    }

    public Task<Tuple<int, List<Tuple<string, Exception>>>> ScanAsync(IEnumerable<string> folders) =>
        ScanAsync(folders, CancellationToken.None);

    public async Task<Tuple<int, List<Tuple<string, Exception>>>> ScanAsync(
        IEnumerable<string> folders, CancellationToken cancellationToken, bool removeMissingFiles = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budget = new ScanWorkBudget(platform, cancellationToken);
        HasChanges = false;
        bool ignoreDrm = AutoIgnoreDrmProtectedFiles;

        var fileChannel = Channel.CreateBounded<IFile>(new BoundedChannelOptions(1000)
        {
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true
        });
        var infoChannel = Channel.CreateBounded<(string, MediaInfo, DateTimeOffset, ManagedAudioIndexCue)>(new BoundedChannelOptions(64)
        {
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        var removeChannel = Channel.CreateBounded<DbMediaFile>(new BoundedChannelOptions(1000)
        {
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        var exceptions = new ConcurrentBag<Tuple<string, Exception>>();
        var failedPaths = new ConcurrentDictionary<string, byte>(pathComparer);
        // Rows of these paths that the scan did not write again are outdated even when the scan is incomplete.
        var rereadPaths = new ConcurrentDictionary<string, byte>(pathComparer);

        var metadata = new List<MediaMetadata>();
        IndexItemAdded?.Invoke(this, m_scannedCount);

        var excluded = PathExclusion.GetExcludedPath(platform);
        var cueAudioPaths = new HashSet<string>(pathComparer);

        var trackIdentifierDict = new ConcurrentDictionary<string, DbMediaFile>(pathComparer);
        var duplicateRows = new List<DbMediaFile>();
        var fileInfoDict = new Dictionary<string, FileTrackInfo>(pathComparer);
        foreach (var file in await m_database.GetAllMediaFilesAsync().ConfigureAwait(false))
        {
            await budget.YieldAsync();
            var id = TrackIdentifier(file);
            if (!trackIdentifierDict.TryAdd(id, file))
            {
                duplicateRows.Add(file);
            }
            if (!fileInfoDict.TryGetValue(file.Path, out var fileItem))
            {
                fileInfoDict.Add(file.Path, fileItem = new FileTrackInfo(file.Path, file.FileLastModifiedDate));
            }
            fileItem.TrackIdentifiers.Add(id);
        }
        var dbTask = UpdateDbAsync(infoChannel, removeChannel, trackIdentifierDict, exceptions, cancellationToken);

        var roots = folders.ToArray();
        var s = new Stack<(string Path, string Parent)>(roots.Select(root => (root, (string)null)));
        var walk = new FolderWalkSet(pathComparer);
        var workerCount = Math.Clamp(platform.OptimalIoThreadCount, 1, 8);
        List<Task> fileScanTasks = new();
        for (var i = 0; i < workerCount; i++)
        {
            fileScanTasks.Add(ParallelMediaScanWorker(
                fileChannel,
                trackIdentifierDict,
                fileInfoDict,
                infoChannel,
                exceptions,
                failedPaths,
                rereadPaths,
                ignoreDrm,
                cancellationToken));
        }

        string current = null;
        var enumerationComplete = true;
        var inaccessibleFolders = new List<string>();
        while (s.Count != 0)
        {
            (current, var parent) = s.Pop();
            try
            {
                await budget.YieldAsync();
                if (excluded.Any(path => current.IsSubPathOf(path)) ||
                    !await walk.TryEnterAsync(current, parent, cancellationToken))
                {
                    continue;
                }

                var subDirectories = await platform.ListFoldersFullNameInPathAsync(current, cancellationToken);
                foreach (var dir in subDirectories)
                {
                    await budget.YieldAsync();
                    s.Push((dir, current));
                }

                var fileList = (await platform.ListFilesFullNameInPathAsync(current, cancellationToken)).ToList();
                var cueFiles = fileList.Where(f => string.Equals(Path.GetExtension(f.Name), ".cue", StringComparison.OrdinalIgnoreCase) &&
                    !excluded.Any(path => f.Path.IsSubPathOf(path))).ToList();
                foreach (var cue in cueFiles)
                {
                    try
                    {
                        await budget.YieldAsync();
                        CueFile idx;
                        using (var cueFile = await openMediaFileForScan(cue.Path))
                        {
                            idx = await CueFile.CreateFromStreamAsync(cueFile, cancellationToken);
                        }

                        var trackGroups = idx.Indices
                            .Where(track => !string.IsNullOrWhiteSpace(track.FileName))
                            .GroupBy(track => track.FileName)
                            .ToList();
                        if (trackGroups.Count == 0)
                        {
                            throw new Exception($"{Strings.Resources.CueInvalid}: {cue.Name}");
                        }

                        var missingFiles = new List<string>();
                        foreach (var cueTracks in trackGroups)
                        {
                            var audioTrack = fileList.FirstOrDefault(
                                f => string.Equals(cueTracks.Key, f.Name, StringComparison.OrdinalIgnoreCase));
                            var audioPath = audioTrack?.Path;
                            if (audioTrack == null)
                            {
                                audioPath = await platform.ResolveFileRelativeToAsync(cue.Path, cueTracks.Key, cancellationToken);
                                if (audioPath is null || !roots.Any(root => audioPath.IsSubPathOf(root)))
                                {
                                    missingFiles.Add(cueTracks.Key);
                                    continue;
                                }

                                audioTrack = fileList.FirstOrDefault(f => pathComparer.Equals(f.Path, audioPath));
                                if (audioTrack == null)
                                {
                                    cueAudioPaths.Add(audioPath);
                                }
                            }

                            if (fileInfoDict.TryGetValue(audioPath, out var indexed) &&
                                IsCueAudioIndexed(indexed, cueTracks, cue, trackIdentifierDict))
                            {
                                foreach (var identifier in indexed.TrackIdentifiers)
                                {
                                    trackIdentifierDict.Remove(identifier, out _);
                                }

                                if (audioTrack != null)
                                {
                                    fileList.Remove(audioTrack);
                                }
                                continue;
                            }

                            var audioTrackInfo = await platform.GetMediaInfoAsync(audioPath, cancellationToken);
                            if (audioTrackInfo == null)
                            {
                                throw new Exception($"{Strings.Resources.AudioFileMetadataFailure}: {cueTracks.Key}");
                            }

                            var totalDuration = audioTrackInfo.Duration;
                            var changed = false;
                            foreach (var track in cueTracks)
                            {
                                await budget.YieldAsync();
                                if (!FitCueTrack(track, totalDuration))
                                {
                                    continue;
                                }

                                var fileIdentifier = TrackIdentifier(
                                    audioPath,
                                    (int)track.StartTime.TotalMilliseconds,
                                    track.Duration);
                                if (trackIdentifierDict.TryGetValue(fileIdentifier, out DbMediaFile f))
                                {
                                    if (cue.LastModifiedUtc != f.FileLastModifiedDate)
                                    {
                                        changed = true;
                                        await infoChannel.Writer.WriteAsync((audioPath, track.TrackInfo, cue.LastModifiedUtc, track), cancellationToken);
                                    }
                                    else
                                    {
                                        trackIdentifierDict.Remove(fileIdentifier, out _);
                                    }
                                }
                                else
                                {
                                    changed = true;
                                    await infoChannel.Writer.WriteAsync((audioPath, track.TrackInfo, cue.LastModifiedUtc, track), cancellationToken);
                                }
                            }

                            if (changed)
                            {
                                rereadPaths.TryAdd(audioPath, 0);
                            }

                            if (audioTrack != null)
                            {
                                fileList.Remove(audioTrack);
                            }
                        }

                        if (missingFiles.Count > 0)
                        {
                            throw new Exception($"{Strings.Resources.AudioFileAccessFailure}: {string.Join(", ", missingFiles)}");
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (FileAccessErrors.IsAccessDenied(ex))
                    {
                        enumerationComplete = false;
                        AppLog.Warning("Library.Scan", $"Skipping inaccessible CUE media {cue.Path}.", ex);
                    }
                    catch (Exception ex)
                    {
                        enumerationComplete = false;
                        exceptions.Add(new Tuple<string, Exception>(cue.Path, ex));
                    }
                }

                foreach (var file in fileList)
                {
                    await budget.YieldAsync();
                    if (excluded.Any(path => file.Path.IsSubPathOf(path)) || !SupportedFormats.Contains(Path.GetExtension(file.Name)) ||
                        cueAudioPaths.Contains(file.Path))
                        continue;
                    await fileChannel.Writer.WriteAsync(file, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                enumerationComplete = false;
                break;
            }
            catch (Exception ex) when (FileAccessErrors.IsAccessDenied(ex))
            {
                inaccessibleFolders.Add(current);
                AppLog.Warning("Library.Scan", $"Skipping inaccessible music folder {current}.", ex);
            }
            catch (Exception ex)
            {
                enumerationComplete = false;
                exceptions.Add(new Tuple<string, Exception>(current, ex));
            }
        }

        fileChannel.Writer.Complete();
        await Task.WhenAll(fileScanTasks);
        infoChannel.Writer.Complete();

        var removeMissing = enumerationComplete && removeMissingFiles;
        foreach (var file in cancellationToken.IsCancellationRequested
            ? []
            : trackIdentifierDict.Where(item => !failedPaths.ContainsKey(item.Value.Path) &&
                (rereadPaths.ContainsKey(item.Value.Path) ||
                    removeMissing && !inaccessibleFolders.Any(folder => item.Value.Path.IsSubPathOf(folder)))))
        {
            await removeChannel.Writer.WriteAsync(file.Value);
        }

        foreach (var duplicate in duplicateRows)
        {
            await removeChannel.Writer.WriteAsync(duplicate);
        }

        removeChannel.Writer.Complete();
        var scannedCount = -1;
        try
        {
            scannedCount = await dbTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            exceptions.Add(new Tuple<string, Exception>(DatabaseConstants.DbFileName, ex));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new Tuple<int, List<Tuple<string, Exception>>>(scannedCount, exceptions.ToList());
    }

    /// <summary>
    /// Whether every track of a sheet's audio file is indexed from the sheet's current version, so the audio file
    /// need not be probed again.
    /// </summary>
    private static bool IsCueAudioIndexed(
        FileTrackInfo indexed,
        IEnumerable<ManagedAudioIndexCue> tracks,
        IFile cue,
        IReadOnlyDictionary<string, DbMediaFile> trackIdentifierDict)
    {
        var starts = new HashSet<int>();
        foreach (var identifier in indexed.TrackIdentifiers)
        {
            if (!trackIdentifierDict.TryGetValue(identifier, out var row) || row.StartTime is not { } start ||
                row.FileLastModifiedDate != cue.LastModifiedUtc || !starts.Add(start))
            {
                return false;
            }
        }

        return tracks.All(track => starts.Remove((int)track.StartTime.TotalMilliseconds)) && starts.Count == 0;
    }

    /// <summary>Fits a CUE track into its audio file, returning false when the track starts past the end.</summary>
    private static bool FitCueTrack(ManagedAudioIndexCue track, TimeSpan totalDuration)
    {
        if (totalDuration <= TimeSpan.Zero)
        {
            return track.StartTime == TimeSpan.Zero || track.Duration > TimeSpan.Zero;
        }

        if (track.StartTime >= totalDuration)
        {
            return false;
        }

        if (track.Duration == TimeSpan.Zero || track.StartTime + track.Duration > totalDuration)
        {
            track.TrackInfo.Duration = track.Duration = totalDuration - track.StartTime;
        }

        return true;
    }

    private static StringComparer DefaultPathComparer() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private string TrackIdentifier(DbMediaFile file) => caseSensitivePaths
        ? TrackIdentifier(file.Path, file.StartTime, file.Duration)
        : file.ToString();

    private string TrackIdentifier(string path, int? startTime, TimeSpan duration)
    {
        var identityPath = caseSensitivePaths ? path : path.ToLowerInvariant();
        return startTime.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{identityPath}|{startTime.Value}|{duration.TotalMilliseconds}")
            : identityPath;
    }
}

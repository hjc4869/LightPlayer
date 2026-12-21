using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore;
using LightStudio.MediaLibraryCore.Database;
using Microsoft.Extensions.DependencyInjection;

namespace LightStudio.LocalServices;

public sealed class DevicePlaybackHistoryService : IPlaybackHistoryService
{
    private const int SchemaVersion = 1;
    private readonly object gate = new();
    private readonly IAppSettingsStore settings;
    private readonly Func<bool>? isIndexing;
    private readonly QueuedFileWriter writer;
    private readonly List<DevicePlaybackHistoryEntry> entries;

    public DevicePlaybackHistoryService(
        IAppSettingsStore settings,
        Func<bool>? isIndexing = null,
        string? filePath = null)
    {
        this.settings = settings;
        this.isIndexing = isIndexing;
        filePath ??= Path.Combine(AppPaths.DataDirectory, "playback-history.json");
        writer = QueuedFileWriter.For(filePath);
        entries = Load(filePath);
    }

    public event EventHandler<MusicPlaybackItemModel>? NewEntryAdded;

    public Task<IReadOnlyList<MusicPlaybackItemModel>> GetHistoryAsync(int count)
    {
        if (!settings.EnablePlaybackHistory)
        {
            return Task.FromResult<IReadOnlyList<MusicPlaybackItemModel>>([]);
        }

        lock (gate)
        {
            var take = count > 0 ? Math.Min(count, entries.Count) : entries.Count;
            return Task.FromResult<IReadOnlyList<MusicPlaybackItemModel>>(
                entries.Take(take).Select(ToModel).ToArray());
        }
    }

    public async Task AddHistoryAsync(MusicPlaybackItemModel item)
    {
        if (!settings.EnablePlaybackHistory || string.IsNullOrWhiteSpace(item.FilePath) ||
            (item.SourceId == LibrarySourceId.Local && isIndexing?.Invoke() == true))
        {
            return;
        }

        if (item.SourceId == LibrarySourceId.Local)
        {
            await using var scope = await ApplicationServiceBase.App.GetScopeAsync().ConfigureAwait(false);
            var database = scope.ServiceProvider.GetRequiredService<MediaLibraryDatabase>();
            var isLibraryFile = await database.MediaFileExistsAsync(item.FilePath).ConfigureAwait(false);
            if (!isLibraryFile || !settings.EnablePlaybackHistory || isIndexing?.Invoke() == true)
            {
                return;
            }
        }

        var entry = FromModel(item, DateTimeOffset.UtcNow);
        lock (gate)
        {
            entries.Insert(0, entry);
            if (entries.Count > IPlaybackHistoryService.HistoryEntryLimit)
            {
                entries.RemoveRange(
                    IPlaybackHistoryService.HistoryEntryLimit,
                    entries.Count - IPlaybackHistoryService.HistoryEntryLimit);
            }

            SaveLocked();
        }

        NewEntryAdded?.Invoke(this, ToModel(entry));
    }

    public Task ClearHistoryAsync()
    {
        lock (gate)
        {
            entries.Clear();
            SaveLocked();
        }

        return Task.CompletedTask;
    }

    private static List<DevicePlaybackHistoryEntry> Load(string path)
    {
        try
        {
            // A version still queued for writing is newer than the file.
            var json = QueuedFileWriter.For(path).Unwritten ?? (File.Exists(path) ? File.ReadAllText(path) : null);
            if (json is null)
            {
                return [];
            }

            var persisted = JsonSerializer.Deserialize(
                json,
                DevicePlaybackHistoryJsonContext.Default.PersistedDevicePlaybackHistory);
            return persisted?.SchemaVersion == SchemaVersion
                ? persisted.Entries
                    .Where(entry => !string.IsNullOrWhiteSpace(entry.Path))
                    .OrderByDescending(entry => entry.PlayedUtc)
                    .Take(IPlaybackHistoryService.HistoryEntryLimit)
                    .ToList()
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Warning("PlaybackHistory", $"Could not load playback history at {path}.", exception);
            return [];
        }
    }

    private void SaveLocked()
    {
        var persisted = new PersistedDevicePlaybackHistory
        {
            SchemaVersion = SchemaVersion,
            Entries = entries,
        };
        _ = writer.WriteAsync(JsonSerializer.Serialize(
            persisted,
            DevicePlaybackHistoryJsonContext.Default.PersistedDevicePlaybackHistory));
    }

    private static DevicePlaybackHistoryEntry FromModel(
        MusicPlaybackItemModel item,
        DateTimeOffset playedUtc) => new()
    {
        SourceId = item.SourceId.Value,
        Path = item.FilePath,
        StartTimeMs = item.StartTimeMs,
        Title = item.Title,
        Artist = item.Artist,
        Album = item.Album,
        DurationTicks = item.Duration.Ticks,
        PlayedUtc = playedUtc,
    };

    private static MusicPlaybackItemModel ToModel(DevicePlaybackHistoryEntry entry) => new(
        entry.Title ?? string.Empty,
        entry.Artist ?? string.Empty,
        entry.Album ?? string.Empty,
        TimeSpan.FromTicks(entry.DurationTicks),
        entry.Path ?? string.Empty,
        entry.StartTimeMs,
        LibrarySourceId.FromPersisted(entry.SourceId));
}

public sealed class PersistedDevicePlaybackHistory
{
    public int SchemaVersion { get; set; }

    public List<DevicePlaybackHistoryEntry> Entries { get; set; } = [];
}

public sealed class DevicePlaybackHistoryEntry
{
    public string SourceId { get; set; } = LibrarySourceId.Local.Value;

    public string Path { get; set; } = string.Empty;

    public int? StartTimeMs { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Artist { get; set; } = string.Empty;

    public string Album { get; set; } = string.Empty;

    public long DurationTicks { get; set; }

    public DateTimeOffset PlayedUtc { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(PersistedDevicePlaybackHistory))]
internal sealed partial class DevicePlaybackHistoryJsonContext : JsonSerializerContext;
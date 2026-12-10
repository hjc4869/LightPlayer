using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightStudio.LightPlayer.Models;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;

namespace LightStudio.LocalServices;

/// <summary>
/// File-backed shell state stored as JSON under the per-user application data
/// directory. Writes are best-effort and leave the calling thread: IO failures
/// are logged and the state stays in memory.
/// </summary>
public sealed class JsonShellStateStore : IShellStateStore
{
    private readonly QueuedFileWriter writer;
    private readonly bool persistChanges = true;
    private PersistedShellState state;
    private bool loaded;

    public JsonShellStateStore()
        : this(Path.Combine(PlatformServices.AppDataPath, "LightStudio.LightPlayer", "shell-state.json"))
    {
    }

    public JsonShellStateStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        writer = QueuedFileWriter.For(filePath);
        state = Load(filePath);
        loaded = true;
    }

    private JsonShellStateStore(bool persistChanges) : this()
    {
        this.persistChanges = persistChanges;
    }

    /// <summary>Loads the main app's shell state for reading; changes made to it are never saved.</summary>
    public static JsonShellStateStore LoadSnapshot() => new(persistChanges: false);

    public bool IsQueuePaneOpen
    {
        get => state.IsQueuePaneOpen;
        set
        {
            if (state.IsQueuePaneOpen == value)
            {
                return;
            }

            state.IsQueuePaneOpen = value;
            Save();
        }
    }

    public double MinimizedVideoWidth
    {
        get => state.MinimizedVideoWidth;
        set
        {
            if (state.MinimizedVideoWidth == value)
            {
                return;
            }

            state.MinimizedVideoWidth = value;
            Save();
        }
    }

    public PlaybackQueuePersistedState? PlaybackQueue
    {
        get
        {
            var saved = state.PlaybackQueue;
            if (saved is null)
            {
                return null;
            }

            var items = saved.Items.Select(item => new PlaybackQueueItemState(
                        item.FilePath,
                        item.Title,
                        item.Artist,
                        item.Album,
                        item.DurationTicks,
                        item.StartTimeMs,
                        string.IsNullOrWhiteSpace(item.SourceId) ? LibrarySourceId.Local.Value : item.SourceId))
                    .ToArray();
            if (items.Length == 0)
            {
                return null;
            }

            return new PlaybackQueuePersistedState(
                items,
                saved.CurrentIndex,
                saved.PositionMs,
                saved.DurationMs,
                saved.Mode,
                saved.Volume);
        }
        set
        {
            state.PlaybackQueue = value is null
                ? null
                : new PersistedPlaybackQueue
                {
                    Items = value.Items
                        .Select(item => new PersistedQueueItem
                        {
                            FilePath = item.FilePath,
                            Title = item.Title,
                            Artist = item.Artist,
                            Album = item.Album,
                            DurationTicks = item.DurationTicks,
                            StartTimeMs = item.StartTimeMs,
                            SourceId = string.IsNullOrWhiteSpace(item.SourceId)
                                ? LibrarySourceId.Local.Value
                                : item.SourceId,
                        })
                        .ToList(),
                    CurrentIndex = value.CurrentIndex,
                    PositionMs = value.PositionMs,
                    DurationMs = value.DurationMs,
                    Mode = value.Mode,
                    Volume = value.Volume,
                };
            Save();
        }
    }

    public double? PlaybackVolume
    {
        get => state.PlaybackVolume;
        set
        {
            if (state.PlaybackVolume == value)
            {
                return;
            }

            state.PlaybackVolume = value;
            Save();
        }
    }

    public WindowPlacement? WindowPlacement
    {
        get
        {
            var saved = state.WindowPlacement;
            return saved is null
                ? null
                : new WindowPlacement(saved.Maximized, saved.Width, saved.Height);
        }
        set
        {
            state.WindowPlacement = value is null
                ? null
                : new PersistedWindowPlacement
                {
                    Maximized = value.Maximized,
                    Width = value.Width,
                    Height = value.Height,
                };
            Save();
        }
    }

    public PictureInPicturePlacement? PictureInPicturePlacement
    {
        get
        {
            var saved = state.PictureInPicturePlacement;
            return saved is null
                ? null
                : new PictureInPicturePlacement(saved.X, saved.Y, saved.Width, saved.Height);
        }
        set
        {
            state.PictureInPicturePlacement = value is null
                ? null
                : new PersistedPictureInPicturePlacement
                {
                    X = value.X,
                    Y = value.Y,
                    Width = value.Width,
                    Height = value.Height,
                };
            Save();
        }
    }

    public IReadOnlyList<string> RecentSearches
    {
        get => state.RecentSearches;
        set
        {
            state.RecentSearches = [.. value];
            Save();
        }
    }

    private static PersistedShellState Load(string path)
    {
        try
        {
            // A version still queued for writing is newer than the file.
            var json = QueuedFileWriter.For(path).Unwritten ?? (File.Exists(path) ? File.ReadAllText(path) : null);
            if (json is not null)
            {
                var loaded = JsonSerializer.Deserialize(json, ShellStateJsonContext.Default.PersistedShellState);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Warning("ShellState", $"Could not load shell state at {path}; using defaults.", ex);
        }

        return new PersistedShellState();
    }

    private void Save()
    {
        if (!loaded || !persistChanges)
        {
            return;
        }

        _ = writer.WriteAsync(JsonSerializer.Serialize(state, ShellStateJsonContext.Default.PersistedShellState));
    }
}

public sealed class PersistedShellState
{
    public bool IsQueuePaneOpen { get; set; } = false;

    public double MinimizedVideoWidth { get; set; }

    public PersistedPlaybackQueue? PlaybackQueue { get; set; }

    public double? PlaybackVolume { get; set; }

    public PersistedWindowPlacement? WindowPlacement { get; set; }

    public PersistedPictureInPicturePlacement? PictureInPicturePlacement { get; set; }

    public List<string> RecentSearches { get; set; } = [];
}

public sealed class PersistedPictureInPicturePlacement
{
    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }
}

public sealed class PersistedWindowPlacement
{
    public bool Maximized { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }
}

public sealed class PersistedPlaybackQueue
{
    public List<PersistedQueueItem> Items { get; set; } = [];

    public int CurrentIndex { get; set; } = -1;

    public double PositionMs { get; set; }

    public double DurationMs { get; set; }

    public int Mode { get; set; }

    public double Volume { get; set; } = 0.8;
}

public sealed class PersistedQueueItem
{
    public string SourceId { get; set; } = LibrarySourceId.Local.Value;

    public string FilePath { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Artist { get; set; } = string.Empty;

    public string Album { get; set; } = string.Empty;

    public long DurationTicks { get; set; }

    /// <summary>Cue start offset in milliseconds; null for a plain (non-CUE) media file.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StartTimeMs { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(PersistedShellState))]
internal sealed partial class ShellStateJsonContext : JsonSerializerContext
{
}

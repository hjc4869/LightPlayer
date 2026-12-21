using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightStudio.MediaLibraryCore.Lyrics.RuntimeApi;

namespace LightStudio.MediaLibraryCore.Lyrics;

/// <summary>
/// Converts script results. A null result is a script function that returned <c>undefined</c> and
/// reads as no items; null items in a lookup result are skipped.
/// </summary>
public static class JsDownloadSourceJson
{
    public static IReadOnlyList<LyricSourceInfoItem> DeserializeSourceInfo(string json) =>
        json is null ? [] : JsonSerializer.Deserialize(json, LyricsJsonContext.Default.LyricSourceInfoItemArray) ?? [];

    public static string SerializeCandidate(ExternalLrcInfo candidate) =>
        JsonSerializer.Serialize(candidate, ExternalLrcInfoJsonContext.Default.ExternalLrcInfo);

    public static ExternalLrcInfo[] DeserializeLookup(string json, string sourceName)
    {
        if (json is null)
        {
            return ExternalLrcInfo.EmptyArray;
        }

        var results = Array.FindAll(
            JsonSerializer.Deserialize(json, ExternalLrcInfoJsonContext.Default.ExternalLrcInfoArray) ?? ExternalLrcInfo.EmptyArray,
            result => result is not null);
        foreach (var result in results)
        {
            result.Source = sourceName;
        }

        return results;
    }

    public static LyricDownload DeserializeDownload(string json)
    {
        if (json is null)
        {
            return null;
        }

        var download = JsonSerializer.Deserialize(json, LyricsJsonContext.Default.ScriptDownload);
        if (download is null || string.IsNullOrWhiteSpace(download.Content))
        {
            return null;
        }

        var type = string.Equals(download.Type, "synced", StringComparison.OrdinalIgnoreCase)
            ? LyricType.Synced
            : LyricType.Plain;
        return new LyricDownload(download.Content, type);
    }
}

internal sealed class ScriptDownload
{
    public string Content { get; set; }

    public string Type { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ScriptDownload))]
[JsonSerializable(typeof(LyricSourceInfoItem[]))]
internal partial class LyricsJsonContext : JsonSerializerContext;
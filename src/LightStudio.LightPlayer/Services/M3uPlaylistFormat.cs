using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using LightStudio.LightPlayer.Models;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Reads and writes the extended M3U playlist format (<c>.m3u</c> / <c>.m3u8</c>).
/// </summary>
public static class M3uPlaylistFormat
{
    private const string ExtInfPrefix = "#EXTINF:";

    /// <summary>Parses playlist content into entries. Unknown lines are skipped.</summary>
    public static IReadOnlyList<PlaylistItemModel> Parse(string content, string? baseDirectory = null)
    {
        var items = new List<PlaylistItemModel>();

        string? pendingArtist = null;
        string? pendingTitle = null;
        var pendingDuration = TimeSpan.Zero;

        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith(ExtInfPrefix, StringComparison.OrdinalIgnoreCase))
            {
                ParseExtInf(line, out pendingArtist, out pendingTitle, out pendingDuration);
                continue;
            }

            if (line.StartsWith('#'))
            {
                // #EXTM3U and any other directive/comment.
                continue;
            }

            var mediaItem = MediaReferenceUri.TryParse(line, out var parsed)
                ? parsed
                : new MediaItemKey(MediaReference.Local(PlaylistEntryPath.ResolveRelativeTo(baseDirectory, line)), null);
            var resolvedPath = mediaItem.Media.Path;
            var title = string.IsNullOrWhiteSpace(pendingTitle)
                ? Path.GetFileNameWithoutExtension(resolvedPath)
                : pendingTitle!;

            items.Add(new PlaylistItemModel(
                title,
                pendingArtist ?? string.Empty,
                string.Empty,
                resolvedPath,
                pendingDuration,
                mediaItem.StartTimeMs,
                mediaItem.Media.SourceId));

            pendingArtist = null;
            pendingTitle = null;
            pendingDuration = TimeSpan.Zero;
        }

        return items;
    }

    /// <summary>Creates extended M3U8 content.</summary>
    public static string Write(IReadOnlyList<PlaylistItemModel> items)
    {
        var builder = new StringBuilder();
        builder.AppendLine("#EXTM3U");

        foreach (var item in items)
        {
            var seconds = item.Duration > TimeSpan.Zero
                ? (int)Math.Round(item.Duration.TotalSeconds)
                : -1;
            var label = string.IsNullOrWhiteSpace(item.Artist)
                ? item.Title
                : $"{item.Artist} - {item.Title}";

            builder.Append(ExtInfPrefix)
                   .Append(seconds.ToString(CultureInfo.InvariantCulture))
                   .Append(',')
                   .AppendLine(label.ReplaceLineEndings(" "));
            builder.AppendLine(item.SourceId == LibrarySourceId.Local && item.StartTimeMs is null
                ? item.FilePath
                : MediaReferenceUri.Format(item.Media, item.StartTimeMs));
        }

        return builder.ToString();
    }

    private static void ParseExtInf(string line, out string? artist, out string? title, out TimeSpan duration)
    {
        artist = null;
        title = null;
        duration = TimeSpan.Zero;

        var payload = line[ExtInfPrefix.Length..];
        var commaIndex = IndexOfUnquotedComma(payload);
        if (commaIndex < 0)
        {
            return;
        }

        // The duration may be followed by key="value" attributes.
        var durationText = payload[..commaIndex].Trim();
        var attributesIndex = durationText.IndexOfAny([' ', '\t']);
        if (attributesIndex >= 0)
        {
            durationText = durationText[..attributesIndex];
        }

        if (double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds)
        {
            duration = TimeSpan.FromSeconds(seconds);
        }

        var display = payload[(commaIndex + 1)..].Trim();
        var separatorIndex = display.IndexOf(" - ", StringComparison.Ordinal);
        if (separatorIndex > 0)
        {
            artist = display[..separatorIndex].Trim();
            title = display[(separatorIndex + 3)..].Trim();
        }
        else
        {
            title = display;
        }
    }

    private static int IndexOfUnquotedComma(string text)
    {
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                quoted = !quoted;
            }
            else if (text[i] == ',' && !quoted)
            {
                return i;
            }
        }

        return text.IndexOf(',');
    }
}

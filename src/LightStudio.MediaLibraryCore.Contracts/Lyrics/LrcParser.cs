using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace LightStudio.MediaLibraryCore.Lyrics;

public static class LrcParser
{
    public static ParsedLrc Parse(string lrcText)
    {
        return Parse(new StringReader(lrcText));
    }

    public static ParsedLrc ParsePlain(string lyrics)
    {
        ParsedLrc parsed = new ParsedLrc();
        using var reader = new StringReader(lyrics);
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                parsed.Sentences.Add(new LrcSentence(0, line.Trim()));
            }
        }

        return parsed;
    }

    public static ParsedLrc Parse(Stream lrcStream, bool leaveOpen = true)
    {
        using (var reader = new StreamReader(lrcStream,
            Encoding.UTF8, true, 1024, leaveOpen))
        {
            return Parse(reader);
        }
    }

    public static ParsedLrc Parse(TextReader reader)
    {
        ParsedLrc lrc = new ParsedLrc();
        List<string> plainLines = new List<string>();

        string line = reader.ReadLine()?.TrimStart('\uFEFF');
        var times = new List<long>(4);

        for (; line != null; line = reader.ReadLine())
        {
            line = line.Trim();
            if (line.Length > 0)
            {
                plainLines.Add(line);
            }

            // Leading time tags apply to the rest of the line; a leading metadata tag makes it a metadata line.
            times.Clear();
            int pos = 0;
            while (pos < line.Length && line[pos] == '[')
            {
                int close = line.IndexOf(']', pos + 1);
                if (close < 0)
                {
                    break;
                }

                string tag = line.Substring(pos + 1, close - pos - 1);
                if (!TryParseTime(tag, out var time))
                {
                    if (times.Count == 0)
                    {
                        TryParseMetadata(tag, lrc);
                    }

                    break;
                }

                times.Add(time);
                pos = close + 1;
                while (pos < line.Length && char.IsWhiteSpace(line[pos]))
                {
                    pos++;
                }
            }

            var content = RemoveWordTimes(line.Substring(pos));
            foreach (var time in times)
            {
                lrc.Sentences.Add(new LrcSentence(time, content));
            }
        }

        lrc.IsSynced = lrc.Sentences.Count > 0;
        if (lrc.IsSynced)
        {
            // A stable sort keeps lines that share a timestamp, such as translations, in file order.
            var ordered = lrc.Sentences.OrderBy(sentence => sentence.Time).ToArray();
            lrc.Sentences.Clear();
            lrc.Sentences.AddRange(ordered);
        }
        else
        {
            foreach (var plainLine in plainLines)
            {
                lrc.Sentences.Add(new LrcSentence(0, plainLine));
            }
        }

        return lrc;
    }

    static void TryParseMetadata(string part, ParsedLrc lrc)
    {
        var s = part.IndexOf(':');
        if (s == -1) return;
        var value = part.Substring(s + 1).Trim();
        switch (part.Substring(0, s).Trim().ToLowerInvariant())
        {
            case "al":
                lrc.Album = value;
                break;
            case "ar":
                lrc.Artist = value;
                break;
            case "au":
                lrc.Author = value;
                break;
            case "by":
                lrc.LrcAuthor = value;
                break;
            case "offset":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset))
                {
                    lrc.Offset = offset;
                }
                break;
            case "ti":
                lrc.Title = value;
                break;
        }
    }

    // Accepts [mm:ss], [mm:ss.xx], [mm:ss:xx] and [hh:mm:ss.xx] with up to three fraction digits.
    static bool TryParseTime(string time, out long parsedTime)
    {
        parsedTime = 0;
        string[] fields = time.Trim().Split(':');
        string fraction = null;
        int dot = fields[^1].IndexOf('.');
        if (dot >= 0)
        {
            fraction = fields[^1].Substring(dot + 1);
            fields[^1] = fields[^1].Substring(0, dot);
        }
        else if (fields.Length == 3)
        {
            fraction = fields[2];
            fields = [fields[0], fields[1]];
        }

        if (fields.Length is < 2 or > 3 || fraction is { Length: 0 or > 3 })
        {
            return false;
        }

        long seconds = 0;
        for (int i = 0; i < fields.Length; i++)
        {
            if (!int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                (i > 0 && value >= 60))
            {
                return false;
            }

            seconds = seconds * 60 + value;
        }

        int milliseconds = 0;
        if (fraction is not null &&
            !int.TryParse(fraction.PadRight(3, '0'), NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds))
        {
            return false;
        }

        parsedTime = seconds * 1000 + milliseconds;
        return true;
    }

    // Removes Enhanced LRC word timings such as <mm:ss.xx> from the lyric text.
    static string RemoveWordTimes(string content)
    {
        int start = content.IndexOf('<');
        int copied = 0;
        var builder = start < 0 ? null : new StringBuilder(content.Length);
        while (start >= 0)
        {
            int end = content.IndexOf('>', start + 1);
            if (end < 0)
            {
                break;
            }

            if (TryParseTime(content.Substring(start + 1, end - start - 1), out _))
            {
                builder.Append(content, copied, start - copied);
                copied = end + 1;
                start = content.IndexOf('<', copied);
            }
            else
            {
                start = content.IndexOf('<', start + 1);
            }
        }

        if (copied == 0)
        {
            return content;
        }

        builder.Append(content, copied, content.Length - copied);
        return builder.ToString().Trim();
    }
}

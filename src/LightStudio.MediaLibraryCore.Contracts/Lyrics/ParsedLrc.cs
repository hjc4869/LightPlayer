using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace LightStudio.MediaLibraryCore.Lyrics;

public class ParsedLrc
{
    public bool IsSynced { get; internal set; }

    public string Album { get; internal set; }

    public string Artist { get; internal set; }

    public string Author { get; internal set; }

    public string Title { get; internal set; }

    public string LrcAuthor { get; internal set; }

    public long Offset { get; set; }

    public string CacheFileName { get; set; }

    public List<LrcSentence> Sentences { get; } = new List<LrcSentence>(32);

    public int GetPositionFromTime(long ms)
    {
        if (!IsSynced)
            return -1;

        if (Sentences.Count == 0 || ms < Sentences[0].Time)
            return 0;

        int position = Sentences.Count - 1;
        for (int i = 0; i < Sentences.Count; i++)
        {
            if (ms < Sentences[i].Time)
            {
                position = i - 1;
                break;
            }
        }

        // Lines that share a time, such as a line and its translation, are current from the first.
        while (position > 0 && Sentences[position - 1].Time == Sentences[position].Time)
            position--;

        return position;
    }

    public string SaveAsLrc()
    {
        if (!IsSynced)
            return string.Join(System.Environment.NewLine, Sentences.ConvertAll(sentence => sentence.Content));

        StringBuilder builder = new();
        if (!string.IsNullOrWhiteSpace(Album)) builder.AppendLine($"[al:{Album}]");
        if (!string.IsNullOrWhiteSpace(Artist)) builder.AppendLine($"[ar:{Artist}]");
        if (!string.IsNullOrWhiteSpace(Author)) builder.AppendLine($"[au:{Author}]");
        if (!string.IsNullOrWhiteSpace(Title)) builder.AppendLine($"[ti:{Title}]");
        if (!string.IsNullOrWhiteSpace(LrcAuthor)) builder.AppendLine($"[by:{LrcAuthor}]");
        if (Offset != 0) builder.AppendLine(CultureInfo.InvariantCulture, $"[offset:{Offset:+#;-#;0}]");
        foreach (var sentence in Sentences)
        {
            var hundredthSec = (sentence.Time / 10) % 100;
            var sec = (sentence.Time / 1000) % 60;
            var min = sentence.Time / 60000;
            builder.AppendLine(CultureInfo.InvariantCulture, $"[{min:00}:{sec:00}.{hundredthSec:00}]{sentence.Content}");
        }

        return builder.ToString();
    }
}
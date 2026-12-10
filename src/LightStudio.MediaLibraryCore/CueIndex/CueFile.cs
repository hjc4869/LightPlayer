using LightStudio.MediaLibraryCore.IO;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace LightStudio.MediaLibraryCore.CueIndex
{
    public class ManagedAudioIndexCue
    {
        public TimeSpan StartTime { get; set; }
        public TimeSpan Duration { get; set; }
        public MediaInfo TrackInfo { get; set; }

        /// <summary>Gets or sets the FILE that holds the track's INDEX 01.</summary>
        public string FileName { get; set; }
    }
    public class CueFile
    {
        const int MaxCueFileSize = 1048576;
        private static readonly char[] CommentSeparators = [' ', '\t'];
        private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
        private static readonly byte[] Utf32LeBom = [0xFF, 0xFE, 0x00, 0x00];
        private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
        private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];
        public string FileName { get; set; }
        public IList<ManagedAudioIndexCue> Indices { get; set; }
        public CueFile(string fileName, List<ManagedAudioIndexCue> indices)
        {
            FileName = fileName;
            Indices = indices;
        }

        private static void AddIfNotNullOrWhiteSpace(IDictionary<string, string> dict, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key) ||
                string.IsNullOrWhiteSpace(value))
                return;
            dict.TryAdd(key.ToLowerInvariant(), value);
        }

        public static Task<CueFile> CreateFromStreamAsync(Stream stream) =>
            CreateFromStreamAsync(stream, CancellationToken.None);

        public static async Task<CueFile> CreateFromStreamAsync(Stream stream, CancellationToken cancellationToken)
        {
            using (stream)
            {
                var content = new MemoryStream();
                var buffer = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    if (content.Length + read > MaxCueFileSize)
                    {
                        return new CueFile("", new List<ManagedAudioIndexCue>());
                    }

                    content.Write(buffer, 0, read);
                }

                return CreateFromString(DecodeText(content.GetBuffer().AsSpan(0, (int)content.Length)));
            }
        }

        private static string DecodeText(ReadOnlySpan<byte> bytes)
        {
            if (bytes.StartsWith(Utf8Bom))
                return Encoding.UTF8.GetString(bytes.Slice(Utf8Bom.Length));
            if (bytes.StartsWith(Utf32LeBom))
                return Encoding.UTF32.GetString(bytes.Slice(Utf32LeBom.Length));
            if (bytes.StartsWith(Utf16LeBom))
                return Encoding.Unicode.GetString(bytes.Slice(Utf16LeBom.Length));
            if (bytes.StartsWith(Utf16BeBom))
                return Encoding.BigEndianUnicode.GetString(bytes.Slice(Utf16BeBom.Length));
            if (Utf8.IsValid(bytes))
                return Encoding.UTF8.GetString(bytes);

            // Sheets that are not UTF-8 are usually in the legacy code page of the ripping system's locale.
            var legacy = CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
            return (legacy ?? Encoding.Latin1).GetString(bytes);
        }

        private static Index StartIndex(Track track)
        {
            foreach (var index in track.Indices)
            {
                if (index.Number == 1)
                    return index;
            }

            foreach (var index in track.Indices)
            {
                if (index.Number > 1)
                    return index;
            }

            return track.Indices[track.Indices.Length - 1];
        }
        public static CueFile CreateFromString(string content)
        {
            if (content.Length > MaxCueFileSize)
                throw new InvalidDataException("CUE metadata exceeds the text budget.");
            string fileName = null;

            List<ManagedAudioIndexCue> cues = new List<ManagedAudioIndexCue>();
            var cue = new CueSheet(content, null);
            var cueComments = new Dictionary<string, string>();
            foreach (var comment in cue.Comments)
            {
                var s_index = comment.IndexOfAny(CommentSeparators);
                if (s_index == -1)
                    continue;
                AddIfNotNullOrWhiteSpace(cueComments, comment.Substring(0, s_index),
                    comment.Substring(s_index + 1, comment.Length - s_index - 1).Trim().Trim('\"'));
            }
            var tracks = cue.Tracks;
            for (int i = 0; i < tracks.Length; i++)
            {
                var track = tracks[i];
                if (track.TrackDataType != DataType.AUDIO || track.Indices.Length == 0)
                    continue;

                var begin = StartIndex(track);
                if (!string.IsNullOrWhiteSpace(begin.File))
                {
                    fileName = begin.File;
                }

                ManagedAudioIndexCue item = null;
                var trackComments = new Dictionary<string, string>();
                var duration = TimeSpan.Zero;
                var beginTimespan = begin.Time;
                if (i < tracks.Length - 1 && tracks[i + 1].Indices.Length > 0)
                {
                    // The track runs to the next track's first index only when both lie in the same FILE.
                    var end = tracks[i + 1].Indices[0];
                    if (string.Equals(end.File, begin.File, StringComparison.Ordinal) && end.Time > beginTimespan)
                        duration = end.Time - beginTimespan;
                }

                foreach (var comment in track.Comments)
                {
                    var s_index = comment.IndexOfAny(CommentSeparators);
                    if (s_index == -1)
                        continue;
                    AddIfNotNullOrWhiteSpace(trackComments, comment.Substring(0, s_index),
                        comment.Substring(s_index + 1, comment.Length - s_index - 1).Trim().Trim('\"'));
                }
                var mediaInfo = new MediaInfo();
                IDictionary<string, string> allProps = new Dictionary<string, string>();

                mediaInfo.Album = cue.Title;
                AddIfNotNullOrWhiteSpace(allProps, "album", cue.Title);

                mediaInfo.AlbumArtist = cue.Performer;
                AddIfNotNullOrWhiteSpace(allProps, "album_artist", mediaInfo.AlbumArtist);

                mediaInfo.Artist = string.IsNullOrWhiteSpace(track.Performer) ? cue.Performer : track.Performer;
                AddIfNotNullOrWhiteSpace(allProps, "artist", mediaInfo.Artist);

                if (trackComments.ContainsKey("comment"))
                    mediaInfo.Comments = trackComments["comment"];
                else if (cueComments.ContainsKey("comment"))
                    mediaInfo.Comments = cueComments["comment"];

                mediaInfo.Composer = string.IsNullOrWhiteSpace(track.Songwriter) ? cue.Songwriter : track.Songwriter;
                AddIfNotNullOrWhiteSpace(allProps, "composer", mediaInfo.Composer);

                if (trackComments.ContainsKey("date"))
                    mediaInfo.Date = trackComments["date"];
                else if (cueComments.ContainsKey("date"))
                    mediaInfo.Date = cueComments["date"];

                if (cueComments.TryGetValue("disc", out var discStr) ||
                    cueComments.TryGetValue("discnumber", out discStr))
                {
                    var split = discStr.Split('/');
                    if (split.Length == 2)
                    {
                        mediaInfo.DiscNumber = split[0].Trim();
                        mediaInfo.TotalDiscs = split[1].Trim();
                    }
                    else
                    {
                        mediaInfo.DiscNumber = discStr;
                    }
                }
                else
                {
                    mediaInfo.DiscNumber = "1";
                    mediaInfo.TotalDiscs = "1";
                }

                if (cueComments.TryGetValue("totaldiscs", out var totalDiscsStr))
                {
                    mediaInfo.TotalDiscs = totalDiscsStr;
                }

                mediaInfo.Duration = duration;

                if (trackComments.ContainsKey("genre"))
                    mediaInfo.Genre = trackComments["genre"];
                else if (cueComments.ContainsKey("genre"))
                    mediaInfo.Genre = cueComments["genre"];

                mediaInfo.Performer = string.IsNullOrWhiteSpace(track.Performer) ? cue.Performer : track.Performer;
                AddIfNotNullOrWhiteSpace(allProps, "performer", mediaInfo.Performer);

                mediaInfo.Title = track.Title;
                AddIfNotNullOrWhiteSpace(allProps, "title", mediaInfo.Title);

                mediaInfo.TrackNumber = track.TrackNumber.ToString(CultureInfo.InvariantCulture);
                mediaInfo.TotalTracks = tracks.Length.ToString(CultureInfo.InvariantCulture);
                AddIfNotNullOrWhiteSpace(allProps, "track", $"{mediaInfo.TrackNumber}/{mediaInfo.TotalTracks}");

                foreach (var kvp in trackComments)
                {
                    if (allProps.ContainsKey(kvp.Key))
                        continue;
                    allProps.Add(kvp);
                }
                foreach (var kvp in cueComments)
                {
                    if (allProps.ContainsKey(kvp.Key))
                        continue;
                    allProps.Add(kvp);
                }

                mediaInfo.AllProperties = allProps as IReadOnlyDictionary<string, string>;


                item = new ManagedAudioIndexCue() { Duration = duration, StartTime = beginTimespan, TrackInfo = mediaInfo, FileName = begin.File ?? "" };
                cues.Add(item);
            }
            return new CueFile(fileName ?? "", cues);
        }
    }
}

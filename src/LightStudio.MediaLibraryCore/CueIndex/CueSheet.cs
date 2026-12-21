using System;
using System.Globalization;

namespace LightStudio.MediaLibraryCore.CueIndex
{
    /// <summary>Parses CUE sheets.</summary>
    class CueSheet
    {
        #region Private Variables
        private static readonly char[] Separators = [' ', '\t'];
        string[] cueLines;

        private string m_Catalog = "";
        private string m_CDTextFile = "";
        private string[] m_Comments = new string[0];
        private string m_Performer = "";
        private string m_Songwriter = "";
        private string m_Title = "";
        private Track[] m_Tracks = new Track[0];

        #endregion

        #region Properties

        /// <summary>
        /// Gets or sets the 13-digit UPC/EAN catalog number.
        /// </summary>
        public string Catalog
        {
            get { return m_Catalog; }
            set { m_Catalog = value; }
        }

        /// <summary>Gets or sets the file containing encoded CD-TEXT data.</summary>
        public string CDTextFile
        {
            get { return m_CDTextFile; }
            set { m_CDTextFile = value; }
        }

        /// <summary>Gets or sets global REM comment values.</summary>
        public string[] Comments
        {
            get { return m_Comments; }
            set { m_Comments = value; }
        }

        /// <summary>Gets or sets the disc performer.</summary>
        public string Performer
        {
            get { return m_Performer; }
            set { m_Performer = value; }
        }

        /// <summary>Gets or sets the disc songwriter.</summary>
        public string Songwriter
        {
            get { return m_Songwriter; }
            set { m_Songwriter = value; }
        }

        /// <summary>Gets or sets the disc title.</summary>
        public string Title
        {
            get { return m_Title; }
            set { m_Title = value; }
        }

        /// <summary>Gets or sets the tracks in the sheet.</summary>
        public Track[] Tracks
        {
            get { return m_Tracks; }
            set { m_Tracks = value; }
        }

        #endregion

        #region Constructors

        public CueSheet(string cueString, char[] lineDelims)
        {
            if (lineDelims == null)
            {
                lineDelims = new char[] { '\r', '\n' };
            }

            cueLines = cueString.Split(lineDelims);
            RemoveEmptyLines(ref cueLines);
            ParseCue(cueLines);
        }

        #endregion

        #region Methods

        private void RemoveEmptyLines(ref string[] file)
        {
            int itemsRemoved = 0;

            for (int i = 0; i < file.Length; i++)
            {
                if (file[i].Trim() != "")
                {
                    file[i - itemsRemoved] = file[i];
                }
                else if (file[i].Trim() == "")
                {
                    itemsRemoved++;
                }
            }

            if (itemsRemoved > 0)
            {
                file = ResizeArray(file, file.Length - itemsRemoved);
            }
        }

        private void ParseCue(string[] file)
        {
            // -1 selects global directives; nonnegative values select a track.
            int trackOn = -1;
            string currentFile = null;

            for (int i = 0; i < file.Length; i++)
            {
                string line = file[i].Trim();
                int split = line.IndexOfAny(Separators);
                if (split < 0)
                {
                    continue;
                }

                string command = line.Substring(0, split).ToUpperInvariant();
                string value = line.Substring(split + 1).Trim();
                if (trackOn == -1 && command is "FLAGS" or "INDEX" or "ISRC" or "POSTGAP" or "PREGAP")
                {
                    continue;
                }

                switch (command)
                {
                    case "CATALOG":
                    case "CDTEXTFILE":
                    case "ISRC":
                    case "PERFORMER":
                    case "SONGWRITER":
                    case "TITLE":
                        ParseString(command, value, trackOn);
                        break;
                    case "FILE":
                        currentFile = ParseFile(value);
                        break;
                    case "FLAGS":
                        foreach (string flag in value.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
                        {
                            m_Tracks[trackOn].AddFlag(flag);
                        }
                        break;
                    case "INDEX":
                    case "POSTGAP":
                    case "PREGAP":
                        ParseIndex(command, value, trackOn, currentFile);
                        break;
                    case "REM":
                        ParseComment(value, trackOn);
                        break;
                    case "TRACK":
                        trackOn++;
                        ParseTrack(value);
                        break;
                    default:
                        break;
                }
            }
        }

        private void ParseComment(string line, int trackOn)
        {
            if (trackOn == -1)
            {
                m_Comments = ResizeArray(m_Comments, m_Comments.Length + 1);
                m_Comments[m_Comments.Length - 1] = line;
            }
            else
            {
                m_Tracks[trackOn].AddComment(line);
            }
        }

        private static string ParseFile(string value)
        {
            int close = value.LastIndexOf('"');
            if (value[0] == '"' && close > 0)
            {
                return value.Substring(1, close - 1);
            }

            value = value.TrimStart('"');
            int split = value.LastIndexOfAny(Separators);
            return split < 0 ? value : value.Substring(0, split).Trim();
        }

        private void ParseIndex(string command, string value, int trackOn, string file)
        {
            int number = 0;
            if (command == "INDEX")
            {
                int split = value.IndexOfAny(Separators);
                if (split < 0 || !TryParseNumber(value.Substring(0, split), out number))
                {
                    return;
                }

                value = value.Substring(split + 1).Trim();
            }

            string[] parts = value.Split(':');
            if (parts.Length != 3 ||
                !TryParseNumber(parts[0], out int minutes) ||
                !TryParseNumber(parts[1], out int seconds) ||
                !TryParseNumber(parts[2], out int frames))
            {
                return;
            }

            if (command == "INDEX")
            {
                m_Tracks[trackOn].AddIndex(number, minutes, seconds, frames, file);
            }
            else if (command == "PREGAP")
            {
                m_Tracks[trackOn].PreGap = new Index(0, minutes, seconds, frames);
            }
            else
            {
                m_Tracks[trackOn].PostGap = new Index(0, minutes, seconds, frames);
            }
        }

        private void ParseString(string category, string line, int trackOn)
        {
            if (line[0] == '"')
            {
                int close = line.LastIndexOf('"');
                line = close > 0 ? line.Substring(1, close - 1) : line.Substring(1);
            }

            switch (category)
            {
                case "CATALOG":
                    if (trackOn == -1)
                    {
                        this.m_Catalog = line;
                    }
                    break;
                case "CDTEXTFILE":
                    if (trackOn == -1)
                    {
                        this.m_CDTextFile = line;
                    }
                    break;
                case "ISRC":
                    m_Tracks[trackOn].ISRC = line;
                    break;
                case "PERFORMER":
                    if (trackOn == -1)
                    {
                        this.m_Performer = line;
                    }
                    else
                    {
                        m_Tracks[trackOn].Performer = line;
                    }
                    break;
                case "SONGWRITER":
                    if (trackOn == -1)
                    {
                        this.m_Songwriter = line;
                    }
                    else
                    {
                        m_Tracks[trackOn].Songwriter = line;
                    }
                    break;
                case "TITLE":
                    if (trackOn == -1)
                    {
                        this.m_Title = line;
                    }
                    else
                    {
                        m_Tracks[trackOn].Title = line;
                    }
                    break;
                default:
                    break;
            }
        }

        private void ParseTrack(string value)
        {
            int split = value.IndexOfAny(Separators);
            if (!TryParseNumber(split < 0 ? value : value.Substring(0, split), out int trackNumber))
            {
                trackNumber = m_Tracks.Length + 1;
            }

            AddTrack(trackNumber, split < 0 ? "" : value.Substring(split + 1));
        }

        private static bool TryParseNumber(string value, out int number) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

        /// <summary>Returns a copy of an array with the requested size.</summary>
        public static T[] ResizeArray<T>(T[] oldArray, int newSize)
        {
            T[] newArray = new T[newSize];
            int preserveLength = System.Math.Min(oldArray.Length, newSize);
            if (preserveLength > 0)
                System.Array.Copy(oldArray, newArray, preserveLength);
            return newArray;
        }

        private void AddTrack(int tracknumber, string datatype)
        {
            m_Tracks = ResizeArray(m_Tracks, m_Tracks.Length + 1);
            m_Tracks[m_Tracks.Length - 1] = new Track(tracknumber, datatype);
        }

        #endregion
    }
}

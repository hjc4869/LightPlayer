using LightStudio.MediaLibraryCore.IO;
using System;

namespace LightStudio.MediaLibraryCore.Tools
{
    static public class PathExclusion
    {
        /// <summary>Returns the paths that the scanned platform's configuration excludes from library scans.</summary>
        static public string[] GetExcludedPath(IMultiMediaPlatformIO platform)
        {
            return platform.GetConfigurationValue<string[]>("PathExclusion") ?? Array.Empty<string>();
        }
    }
}

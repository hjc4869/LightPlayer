using System;
using System.IO;
using System.Text;
using LightStudio.Logging;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Replaces a file through a flushed sibling temporary file, so a crash or power loss leaves either
/// the previous or the new content rather than a truncated document.
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <param name="ownerOnly">
    /// Creates the file readable and writable by the current user only, for documents that hold credentials.
    /// </param>
    public static void WriteAllText(string path, string contents, bool ownerOnly = false)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (ownerOnly && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Utf8.GetBytes(contents));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warning("Storage", $"Could not remove temporary file {temporary}.", exception);
            }
        }
    }
}

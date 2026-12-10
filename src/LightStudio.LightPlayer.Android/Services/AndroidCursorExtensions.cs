#nullable enable
using System;
using Android.Database;

namespace LightStudio.LightPlayer.Android.Services;

internal static class AndroidCursorExtensions
{
    /// <summary>
    /// Closes the cursor when disposed. Disposing the cursor's peer only drops its JNI reference, which leaves
    /// the provider's cursor and its binder open until the Java GC runs.
    /// </summary>
    public static CursorCloser CloseOnDispose(this ICursor? cursor) => new(cursor);

    internal readonly struct CursorCloser(ICursor? cursor) : IDisposable
    {
        public void Dispose() => cursor?.Close();
    }
}

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using LightStudio.Logging;

namespace LightStudio.LightPlayer.Services;

/// <summary>
/// Saves successive versions of one file through <see cref="AtomicFile"/> on the thread pool, in the
/// order they were queued. A version replaced before its turn is skipped, and versions still queued
/// when the process exits are written before it does.
/// </summary>
public sealed class QueuedFileWriter
{
    private static readonly ConcurrentDictionary<string, QueuedFileWriter> Writers = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly object gate = new();
    private readonly string path;
    private readonly bool ownerOnly;
    private string? pending;
    private TaskCompletionSource? pendingWritten;
    private string? writing;
    private bool draining;
    private Task drain = Task.CompletedTask;

    static QueuedFileWriter() => AppDomain.CurrentDomain.ProcessExit += static (_, _) => FlushAll();

    private QueuedFileWriter(string path, bool ownerOnly)
    {
        this.path = path;
        this.ownerOnly = ownerOnly;
    }

    /// <summary>Returns the writer shared by everything that saves <paramref name="path"/>.</summary>
    /// <param name="ownerOnly">Passed to <see cref="AtomicFile.WriteAllText"/> by the writer's first caller.</param>
    public static QueuedFileWriter For(string path, bool ownerOnly = false) =>
        Writers.GetOrAdd(
            Path.GetFullPath(path),
            static (fullPath, ownerOnly) => new QueuedFileWriter(fullPath, ownerOnly),
            ownerOnly);

    /// <summary>Waits until every queued version of every file has been written.</summary>
    public static void FlushAll()
    {
        foreach (var writer in Writers.Values)
        {
            while (true)
            {
                Task task;
                lock (writer.gate)
                {
                    if (!writer.draining)
                    {
                        break;
                    }

                    task = writer.drain;
                }

                task.Wait();
            }
        }
    }

    /// <summary>The newest queued version, until it is written; null when the file holds the latest one.</summary>
    public string? Unwritten
    {
        get
        {
            lock (gate)
            {
                return pending ?? writing;
            }
        }
    }

    /// <summary>
    /// Queues a version of the file. The task completes once that or a later version is written and
    /// faults when the write fails; failures are logged whether or not the task is observed.
    /// </summary>
    public Task WriteAsync(string contents)
    {
        lock (gate)
        {
            pending = contents;
            pendingWritten ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!draining)
            {
                draining = true;
                drain = Task.Run(Drain);
            }

            return pendingWritten.Task;
        }
    }

    private void Drain()
    {
        while (true)
        {
            string contents;
            TaskCompletionSource written;
            lock (gate)
            {
                if (pending is null)
                {
                    writing = null;
                    draining = false;
                    return;
                }

                contents = writing = pending;
                written = pendingWritten!;
                pending = null;
                pendingWritten = null;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                AtomicFile.WriteAllText(path, contents, ownerOnly);
                written.SetResult();
            }
            catch (Exception exception)
            {
                AppLog.Warning("Storage", $"Could not save {path}.", exception);
                written.SetException(exception);
                // Marks the failure observed; callers awaiting the task still receive it.
                _ = written.Task.Exception;
            }
        }
    }
}

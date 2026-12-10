using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Remote;
using LightStudio.LightPlayer.Services;

namespace LightStudio.RemoteApi;

/// <summary>Recent library scan events, kept for clients that long-poll for what happened after their cursor.</summary>
internal sealed class ScanEventBuffer : IDisposable
{
    private const int Capacity = 256;
    private static readonly TimeSpan LongPollTimeout = TimeSpan.FromSeconds(25);

    private readonly object gate = new();
    private readonly ILibraryScanService service;
    private readonly List<RemoteScanEvent> events = [];
    private TaskCompletionSource changed = NewSignal();

    // Seeded from the clock so IDs keep increasing across server restarts and a client cursor
    // from the previous process never hides new events. Stays exact as a JavaScript number.
    private long nextId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    public ScanEventBuffer(ILibraryScanService service)
    {
        this.service = service;
        service.ScanStarted += OnStarted;
        service.ScanProgressChanged += OnProgress;
        service.ScanWarning += OnWarning;
        service.ScanCompleted += OnCompleted;
    }

    /// <summary>No events, positioned after the newest one, for a client that starts listening now.</summary>
    public RemoteScanEvents Current()
    {
        lock (gate)
        {
            return new RemoteScanEvents([], nextId);
        }
    }

    public async Task<RemoteScanEvents> WaitAsync(long after, CancellationToken cancellationToken)
    {
        Task signal;
        lock (gate)
        {
            var available = AvailableAfter(after);
            if (available.Events.Length > 0)
            {
                return available;
            }

            signal = changed.Task;
        }

        try
        {
            await signal.WaitAsync(LongPollTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        lock (gate)
        {
            return AvailableAfter(after);
        }
    }

    private RemoteScanEvents AvailableAfter(long after) =>
        new(events.Where(value => value.Id > after).ToArray(), nextId);

    private void OnStarted(object? sender, LibraryScanStartedEventArgs args) =>
        Add(new RemoteScanEvent(0, "started", args.Folders.ToArray()));

    private void OnProgress(object? sender, LibraryScanProgressEventArgs args) =>
        Add(new RemoteScanEvent(0, "progress", IndexedCount: args.IndexedCount));

    private void OnWarning(object? sender, LibraryScanWarningEventArgs args) =>
        Add(new RemoteScanEvent(0, "warning", Warning: args.Warning));

    private void OnCompleted(object? sender, LibraryScanCompletedEventArgs args) =>
        Add(new RemoteScanEvent(
            0,
            "completed",
            IndexedCount: args.IndexedCount,
            WarningCount: args.WarningCount)
        {
            HasChanges = args.HasChanges,
            VideoIndexedCount = args.VideoIndexedCount,
            ImageIndexedCount = args.ImageIndexedCount,
            Failed = args.Failed ? true : null,
        });

    private void Add(RemoteScanEvent value)
    {
        TaskCompletionSource previous;
        lock (gate)
        {
            events.Add(value with { Id = ++nextId });
            if (events.Count > Capacity)
            {
                events.RemoveRange(0, events.Count - Capacity);
            }

            previous = changed;
            changed = NewSignal();
        }

        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        service.ScanStarted -= OnStarted;
        service.ScanProgressChanged -= OnProgress;
        service.ScanWarning -= OnWarning;
        service.ScanCompleted -= OnCompleted;
        lock (gate)
        {
            changed.TrySetCanceled();
        }
    }
}

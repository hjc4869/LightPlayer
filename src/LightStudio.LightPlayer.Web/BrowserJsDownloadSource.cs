using System.Collections.Concurrent;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Lyrics;
using LightStudio.MediaLibraryCore.Lyrics.RuntimeApi;

namespace LightStudio.LightPlayer.Web;

[SupportedOSPlatform("browser")]
internal sealed class BrowserJsDownloadSource : IJsDownloadSource
{
    // Scripts run in workers the page cannot wait for, so source information is read ahead, by script content.
    private static readonly ConcurrentDictionary<string, string?> sourceInfo = new(StringComparer.Ordinal);

    private readonly string content;
    private readonly int sourceId;

    public BrowserJsDownloadSource(string content, string name)
    {
        this.content = content;
        sourceId = Invoke(() => BrowserLyricInterop.Create(content));
        Name = name;
    }

    public string Name { get; set; }

    /// <summary>Reads the information of the bundled scripts, which is all <see cref="GetSourceInfo"/> can answer.</summary>
    public static async Task LoadBundledSourceInfoAsync(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            using var stream = typeof(App).Assembly.GetManifestResourceStream($"LightStudio.LightPlayer.Resource.{name}.js");
            if (stream is null)
            {
                continue;
            }

            using var reader = new StreamReader(stream);
            var content = await reader.ReadToEndAsync().ConfigureAwait(false);
            try
            {
                sourceInfo[content] = await BrowserMainThread.InvokeAsync(
                    () => BrowserLyricInterop.ReadSourceInfoAsync(content)).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                sourceInfo[content] = null;
                AppLog.Warning("Lyrics.Browser", $"Could not read the information of lyric source '{name}'.", exception);
            }
        }
    }

    public IReadOnlyList<LyricSourceInfoItem> GetSourceInfo() =>
        sourceInfo.TryGetValue(content, out var json)
            ? JsDownloadSourceJson.DeserializeSourceInfo(json)
            : throw new InvalidOperationException($"The information of lyric source '{Name}' has not been read.");

    public async Task<ExternalLrcInfo[]> LookupLrcAsync(
        string title,
        string artist,
        CancellationToken cancellationToken = default)
    {
        var json = await RunAsync(
            requestId => BrowserLyricInterop.LookupAsync(requestId, title, artist), cancellationToken);
        return JsDownloadSourceJson.DeserializeLookup(json, Name);
    }

    public async Task<LyricDownload> DownloadLrcAsync(
        ExternalLrcInfo result,
        CancellationToken cancellationToken = default)
    {
        var candidateJson = JsDownloadSourceJson.SerializeCandidate(result);
        var json = await RunAsync(
            requestId => BrowserLyricInterop.DownloadAsync(requestId, candidateJson), cancellationToken);
        return JsDownloadSourceJson.DeserializeDownload(json);
    }

    private Task<string> RunAsync(Func<int, Task<string>> operation, CancellationToken cancellationToken) =>
        BrowserMainThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestId = BrowserLyricInterop.BeginRequest(sourceId);
            await using var registration = cancellationToken.UnsafeRegister(
                static state => _ = CancelAsync((int)state!), requestId);
            try
            {
                var json = await operation(requestId);
                cancellationToken.ThrowIfCancellationRequested();
                return json;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            finally
            {
                BrowserLyricInterop.EndRequest(requestId);
            }
        });

    private static async Task CancelAsync(int requestId)
    {
        try
        {
            await BrowserMainThread.InvokeAsync(() =>
            {
                BrowserLyricInterop.Cancel(requestId);
                return Task.CompletedTask;
            });
        }
        catch (Exception exception)
        {
            AppLog.Warning("Lyrics.Browser", "Could not cancel the lyric script request.", exception);
        }
    }

    private static T Invoke<T>(Func<T> operation) =>
        BrowserMainThread.InvokeAsync(() => Task.FromResult(operation())).GetAwaiter().GetResult();

    public void Dispose() => Invoke(() =>
    {
        BrowserLyricInterop.Dispose(sourceId);
        return true;
    });
}

[SupportedOSPlatform("browser")]
internal static partial class BrowserLyricInterop
{
    [JSImport("create", "LyricSources")]
    internal static partial int Create(string content);

    [JSImport("readSourceInfo", "LyricSources")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string?> ReadSourceInfoAsync(string content);

    [JSImport("beginRequest", "LyricSources")]
    internal static partial int BeginRequest(int sourceId);

    [JSImport("lookup", "LyricSources")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> LookupAsync(int requestId, string title, string artist);

    [JSImport("download", "LyricSources")]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    internal static partial Task<string> DownloadAsync(int requestId, string candidateJson);

    [JSImport("cancel", "LyricSources")]
    internal static partial void Cancel(int requestId);

    [JSImport("endRequest", "LyricSources")]
    internal static partial void EndRequest(int requestId);

    [JSImport("dispose", "LyricSources")]
    internal static partial void Dispose(int sourceId);
}
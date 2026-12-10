using Jint;
using Jint.Constraints;
using Jint.Native;
using LightStudio.MediaLibraryCore.Lyrics.RuntimeApi;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LightStudio.MediaLibraryCore.Lyrics;

public class JsDownloadSource : IJsDownloadSource
{
    private const string ContractAdapter = """
        function __getSourceInfoJson() {
            return JSON.stringify(typeof getSourceInfo === "function" ? getSourceInfo() : []);
        }

        async function __lookupLrcJsonAsync(title, artist, signal) {
            return JSON.stringify(await lookupLrcAsync(title, artist, signal));
        }

        async function __downloadLrcJsonAsync(lrcInfoJson, signal) {
            return JSON.stringify(await downloadLrcAsync(JSON.parse(lrcInfoJson), signal));
        }
        """;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private readonly Engine host;
    private readonly SemaphoreSlim engineLock = new(1, 1);
    // Bounds each call, including synchronous script work, and stops it when the call is canceled.
    private readonly OperationDeadlineConstraint deadline = new();

    public string Name { get; set; }

    public JsDownloadSource(string jsContent, string name)
    {
        host = new(options =>
        {
            options.UseWebApis().UseFetch(fetch => fetch.Timeout = Timeout);
            options.Constraints.PromiseTimeout = Timeout;
            options.AddConstraint(deadline);
        });

        deadline.Begin(Timeout, CancellationToken.None);
        try
        {
            host.Execute(jsContent).Execute(ContractAdapter);
        }
        finally
        {
            deadline.End();
        }

        Name = name;
    }

    public IReadOnlyList<LyricSourceInfoItem> GetSourceInfo()
    {
        var value = host.Invoke("__getSourceInfoJson");
        return JsDownloadSourceJson.DeserializeSourceInfo(JsonText(value));
    }

    public async Task<ExternalLrcInfo[]> LookupLrcAsync(
        string title,
        string artist,
        CancellationToken cancellationToken = default)
    {
        await engineLock.WaitAsync(cancellationToken);
        try
        {
            deadline.Begin(Timeout, cancellationToken);
            var signal = host.WebApi.CreateAbortSignal(cancellationToken);
            var promise = host.Invoke("__lookupLrcJsonAsync", title, artist, signal);
            var value = await promise.UnwrapIfPromiseAsync(cancellationToken);
            return JsDownloadSourceJson.DeserializeLookup(JsonText(value), Name);
        }
        finally
        {
            deadline.End();
            engineLock.Release();
        }
    }

    public async Task<LyricDownload> DownloadLrcAsync(
        ExternalLrcInfo result,
        CancellationToken cancellationToken = default)
    {
        await engineLock.WaitAsync(cancellationToken);
        try
        {
            deadline.Begin(Timeout, cancellationToken);
            var resultJson = JsDownloadSourceJson.SerializeCandidate(result);
            var signal = host.WebApi.CreateAbortSignal(cancellationToken);
            var promise = host.Invoke("__downloadLrcJsonAsync", resultJson, signal);
            var value = await promise.UnwrapIfPromiseAsync(cancellationToken);
            return JsDownloadSourceJson.DeserializeDownload(JsonText(value));
        }
        finally
        {
            deadline.End();
            engineLock.Release();
        }
    }

    // JSON.stringify returns undefined for an undefined result.
    private static string JsonText(JsValue value) => value.IsString() ? value.AsString() : null;

    public void Dispose()
    {
        engineLock.Dispose();
        host.Dispose();
    }
}
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer;
using LightStudio.LightPlayer.Services;
using LightStudio.Logging;
using LightStudio.MediaLibraryCore.Lyrics;
using LightStudio.MediaLibraryCore.Lyrics.RuntimeApi;

namespace LightStudio.LocalServices;

/// <summary>
/// Disk-backed lyric source registry. Each script lives as a <c>.js</c> file in
/// the application data <c>Scripts</c> folder; the file name (without extension)
/// is the source name. Bundled sources are embedded resources provisioned on
/// first run. Registered scripts are compiled into <see cref="IJsDownloadSource"/>
/// engines on demand to look up and download lyrics online.
/// </summary>
public sealed class JsonLyricSourceService : ILyricSourceService
{
    private static readonly string[] AllBundledSources = ["lrclib", "netease"];

    private readonly string scriptDirectory;
    private readonly Func<string, string, IJsDownloadSource> sourceFactory;
    private readonly string[] bundledSources;
    private readonly Lazy<IReadOnlyList<BundledLyricSource>> bundledSourceCatalog;
    private readonly object engineLock = new();
    private readonly SemaphoreSlim fileGate = new(1, 1);
    private EngineSet? engines;
    private bool enginesDirty = true;

    public JsonLyricSourceService(Func<string, string, IJsDownloadSource> sourceFactory)
        : this(sourceFactory, Path.Combine(AppPaths.DataDirectory, "Scripts"))
    {
    }

    /// <param name="bundledSources">
    /// Which of the embedded scripts this head provisions; a head whose network stack cannot reach
    /// a provider names only the ones it can.
    /// </param>
    public JsonLyricSourceService(
        Func<string, string, IJsDownloadSource> sourceFactory,
        string scriptDirectory,
        IReadOnlyList<string>? bundledSources = null)
    {
        this.sourceFactory = sourceFactory;
        this.scriptDirectory = scriptDirectory;
        this.bundledSources = bundledSources is null ? AllBundledSources : [.. bundledSources];
        bundledSourceCatalog = new Lazy<IReadOnlyList<BundledLyricSource>>(LoadBundledSourceCatalog);
        try
        {
            Directory.CreateDirectory(scriptDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Listing degrades to empty if the folder cannot be created.
            AppLog.Warning("Lyrics", $"Could not create the lyric source folder '{scriptDirectory}'.", ex);
        }
    }

    /// <summary>
    /// Raised after a script is added or removed. A host whose filesystem does not outlive the page
    /// (the browser's) persists the folder from here.
    /// </summary>
    public event EventHandler? Changed;

    public IReadOnlyList<BundledLyricSource> BundledSources => bundledSourceCatalog.Value;

    public IReadOnlyList<string> SourceNames
    {
        get
        {
            try
            {
                return Directory.EnumerateFiles(scriptDirectory, "*.js")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (DirectoryNotFoundException)
            {
                return [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warning("Lyrics", $"Could not list the lyric sources in '{scriptDirectory}'.", ex);
                return [];
            }
        }
    }

    public bool HasSources => SourceNames.Count > 0;

    public bool Contains(string name) => File.Exists(PathFor(name));

    public Task AddScriptAsync(string name, string content)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.CompletedTask;
        }

        return UpdateScriptsAsync(() =>
        {
            try
            {
                AtomicFile.WriteAllText(PathFor(name), content);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: persistence failures leave the registry unchanged.
                AppLog.Warning("Lyrics", $"Could not save lyric source '{name}'.", ex);
                return false;
            }
        });
    }

    public Task RemoveScriptAsync(string name)
    {
        return UpdateScriptsAsync(() =>
        {
            try
            {
                var path = PathFor(name);
                if (!File.Exists(path))
                {
                    return false;
                }

                File.Delete(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warning("Lyrics", $"Could not remove lyric source '{name}'.", ex);
                return false;
            }
        });
    }

    public async Task ProvisionBundledSourcesAsync()
    {
        foreach (var name in bundledSources)
        {
            await ProvisionBundledSourceAsync(name);
        }
    }

    public async Task ProvisionBundledSourceAsync(string name)
    {
        var bundledName = bundledSources.FirstOrDefault(
            candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));
        if (bundledName is null || await Task.Run(() => Contains(bundledName)).ConfigureAwait(false))
        {
            return;
        }

        var content = ReadBundled(typeof(App).Assembly, bundledName);
        if (content is not null)
        {
            await AddScriptAsync(bundledName, content).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<ExternalLrcInfo>> LookupAsync(
        string title,
        string artist,
        CancellationToken cancellationToken = default)
    {
        var safeTitle = title ?? string.Empty;
        var safeArtist = artist ?? string.Empty;
        using var engineSet = await Task.Run(AcquireEngines).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Sources are queried at once; every lookup finishes before the engines are released.
        (ExternalLrcInfo[] Results, Exception? Failure)[] outcomes;
        try
        {
            outcomes = await Task.WhenAll(engineSet.Sources.Values.Select(LookupOneAsync)).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var results = outcomes.SelectMany(outcome => outcome.Results).ToList();
        var failures = outcomes.Where(outcome => outcome.Failure is not null).Select(outcome => outcome.Failure!).ToList();

        // A failing source only fails the lookup when no other source found anything.
        if (results.Count == 0 && failures.Count + engineSet.Failures.Count > 0)
        {
            Exception[] all = [.. engineSet.Failures, .. failures];
            throw all.Length == 1 ? all[0] : new AggregateException(all);
        }

        foreach (var failure in failures)
        {
            AppLog.Warning("Lyrics", failure.Message, failure.InnerException);
        }

        results.Sort(new SimilarityComparer(safeTitle, safeArtist));
        return results;

        async Task<(ExternalLrcInfo[] Results, Exception? Failure)> LookupOneAsync(IJsDownloadSource engine)
        {
            try
            {
                return (await engine.LookupLrcAsync(safeTitle, safeArtist, cancellationToken), null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return ([], SourceFailure(engine.Name, ex));
            }
        }
    }

    public async Task<LyricDownload?> DownloadAsync(
        ExternalLrcInfo candidate,
        CancellationToken cancellationToken = default)
    {
        if (candidate?.Source is not { } sourceName)
        {
            return null;
        }

        using var engineSet = await Task.Run(AcquireEngines).ConfigureAwait(false);
        if (!engineSet.Sources.TryGetValue(sourceName, out var engine))
        {
            return null;
        }

        try
        {
            return await engine.DownloadLrcAsync(candidate, cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex)
        {
            throw SourceFailure(sourceName, ex);
        }
    }

    /// <summary>Applies script file changes one at a time in call order, off the calling thread.</summary>
    private async Task UpdateScriptsAsync(Func<bool> update)
    {
        bool changed;
        await fileGate.WaitAsync().ConfigureAwait(false);
        try
        {
            changed = await Task.Run(update).ConfigureAwait(false);
        }
        finally
        {
            fileGate.Release();
        }

        if (changed)
        {
            InvalidateEngines();
        }
    }

    private void InvalidateEngines()
    {
        lock (engineLock)
        {
            enginesDirty = true;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Returns the current engines with a reference the caller releases. Engines replaced after a
    /// script change are disposed once their in-flight requests release them.
    /// </summary>
    private EngineSet AcquireEngines()
    {
        lock (engineLock)
        {
            if (!enginesDirty && engines is not null)
            {
                engines.AddReference();
                return engines;
            }

            if (engines is not null)
            {
                engines.Release();
                engines = null;
            }

            var rebuilt = new Dictionary<string, IJsDownloadSource>(StringComparer.OrdinalIgnoreCase);
            var failures = new List<Exception>();
            foreach (var name in SourceNames)
            {
                try
                {
                    var content = File.ReadAllText(PathFor(name));
                    rebuilt[name] = sourceFactory(content, name);
                }
                catch (Exception ex)
                {
                    // The other sources stay usable; this one is retried after the scripts change.
                    var failure = SourceFailure(name, ex);
                    AppLog.Warning("Lyrics", failure.Message, ex);
                    failures.Add(failure);
                }
            }

            engines = new EngineSet(rebuilt, failures);
            enginesDirty = false;
            engines.AddReference();
            return engines;
        }
    }

    private static InvalidOperationException SourceFailure(string sourceName, Exception exception) =>
        new($"Lyric source '{sourceName}' failed: {exception.GetBaseException().Message}", exception);

    private IReadOnlyList<BundledLyricSource> LoadBundledSourceCatalog()
    {
        var assembly = typeof(App).Assembly;
        var catalog = new List<BundledLyricSource>();
        foreach (var name in bundledSources)
        {
            var content = ReadBundled(assembly, name);
            if (content is null)
            {
                continue;
            }

            using var source = sourceFactory(content, name);
            catalog.Add(new BundledLyricSource(name, source.GetSourceInfo()));
        }

        return catalog;
    }

    private static string? ReadBundled(Assembly assembly, string name)
    {
        try
        {
            using var stream = assembly.GetManifestResourceStream($"LightStudio.LightPlayer.Resource.{name}.js");
            if (stream is null)
            {
                return null;
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warning("Lyrics", $"Could not read bundled lyric source '{name}'.", ex);
            return null;
        }
    }

    private string PathFor(string name) =>
        Path.Combine(scriptDirectory, Sanitize(name) + ".js");

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }

    private sealed class EngineSet(Dictionary<string, IJsDownloadSource> sources, IReadOnlyList<Exception> failures)
        : IDisposable
    {
        // The service holds one reference while the set is current.
        private int references = 1;

        public Dictionary<string, IJsDownloadSource> Sources { get; } = sources;

        /// <summary>Why the scripts that are missing from <see cref="Sources"/> could not be loaded.</summary>
        public IReadOnlyList<Exception> Failures { get; } = failures;

        public void AddReference() => Interlocked.Increment(ref references);

        public void Dispose() => Release();

        public void Release()
        {
            if (Interlocked.Decrement(ref references) != 0)
            {
                return;
            }

            foreach (var engine in Sources.Values)
            {
                try
                {
                    engine.Dispose();
                }
                catch (Exception exception)
                {
                    AppLog.Warning("Lyrics", $"Could not dispose lyric source '{engine.Name}'.", exception);
                }
            }
        }
    }
}

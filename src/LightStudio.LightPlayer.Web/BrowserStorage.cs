using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LightStudio.LightPlayer.Web;

[SupportedOSPlatform("browser")]
internal static class BrowserStorage
{
    private const string Prefix = "lightplayer.";
    private static readonly object SyncRoot = new();
    private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);
    private static string origin = string.Empty;

    public static async Task InitializeAsync()
    {
        var payload = await BrowserStorageInterop.InitializeAsync(Prefix);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var loadedValues = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var property in root.GetProperty("entries").EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                loadedValues[property.Name] = property.Value.GetString()!;
            }
        }

        lock (SyncRoot)
        {
            Values.Clear();
            foreach (var entry in loadedValues)
            {
                Values.Add(entry.Key, entry.Value);
            }

            origin = root.GetProperty("origin").GetString() ?? string.Empty;
        }
    }

    public static string? Get(string key)
    {
        lock (SyncRoot)
        {
            return Values.GetValueOrDefault(Prefix + key);
        }
    }

    public static void Set(string key, string value)
    {
        var storageKey = Prefix + key;
        lock (SyncRoot)
        {
            Values[storageKey] = value;
        }

        _ = BrowserMainThread.InvokeAsync(() => BrowserStorageInterop.SetItemAsync(storageKey, value));
    }

    public static async Task SetAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var storageKey = Prefix + key;
        var persisted = await BrowserMainThread
            .InvokeAsync(() => BrowserStorageInterop.SetItemAsync(storageKey, value))
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!persisted)
        {
            throw new IOException("Browser storage did not persist the value.");
        }

        lock (SyncRoot)
        {
            Values[storageKey] = value;
        }
    }

    public static void Remove(string key)
    {
        var storageKey = Prefix + key;
        lock (SyncRoot)
        {
            Values.Remove(storageKey);
        }

        _ = BrowserMainThread.InvokeAsync(() => BrowserStorageInterop.RemoveItemAsync(storageKey));
    }

    public static async Task RemoveAsync(string key)
    {
        var storageKey = Prefix + key;
        var removed = await BrowserMainThread
            .InvokeAsync(() => BrowserStorageInterop.RemoveItemAsync(storageKey))
            .ConfigureAwait(false);
        if (!removed)
            throw new IOException("Browser storage did not remove the value.");

        lock (SyncRoot)
        {
            Values.Remove(storageKey);
        }
    }

    public static string GetOrigin()
    {
        lock (SyncRoot)
        {
            return origin;
        }
    }

    public static bool GetBoolean(string key, bool defaultValue = false) =>
        bool.TryParse(Get(key), out var value) ? value : defaultValue;
}

[SupportedOSPlatform("browser")]
internal static partial class BrowserStorageInterop
{
    [JSImport("initialize", "BrowserStorage")]
    internal static partial Task<string> InitializeAsync(string prefix);

    [JSImport("setItem", "BrowserStorage")]
    internal static partial Task<bool> SetItemAsync(string key, string value);

    [JSImport("removeItem", "BrowserStorage")]
    internal static partial Task<bool> RemoveItemAsync(string key);

}

/// <summary>Exposes <see cref="BrowserStorage"/> as the store the remote services persist into.</summary>
[SupportedOSPlatform("browser")]
internal sealed class BrowserKeyValueStore : LightStudio.RemoteServices.IAsyncKeyValueStore
{
    public string? Get(string key) => BrowserStorage.Get(key);

    public void Set(string key, string value) => BrowserStorage.Set(key, value);

    public Task SetAsync(string key, string value, CancellationToken cancellationToken = default) =>
        BrowserStorage.SetAsync(key, value, cancellationToken);

    public void Remove(string key) => BrowserStorage.Remove(key);
}
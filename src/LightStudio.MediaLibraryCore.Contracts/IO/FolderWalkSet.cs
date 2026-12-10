#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LightStudio.MediaLibraryCore.IO;

/// <summary>
/// Records the folders a recursive scan enters. Local folders are identified with symbolic links and
/// junctions resolved, so a link to a folder already entered or to an ancestor is not followed.
/// </summary>
public sealed class FolderWalkSet
{
    private const int MaxLinkHops = 40;
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    private readonly Dictionary<string, string> identities;
    private readonly HashSet<string> entered;
    private readonly StringComparison comparison;

    public FolderWalkSet(IEqualityComparer<string> comparer)
    {
        identities = new Dictionary<string, string>(comparer);
        entered = new HashSet<string>(comparer);
        comparison = comparer.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    /// <summary>
    /// Enters <paramref name="path"/>, listed in <paramref name="parent"/> or null for a scan root.
    /// Returns false when the folder was already entered or contains <paramref name="parent"/>.
    /// </summary>
    public async Task<bool> TryEnterAsync(string path, string? parent, CancellationToken cancellationToken = default)
    {
        string identity = path;
        string? parentIdentity = parent is not null && identities.TryGetValue(parent, out var known) ? known : null;
        if (!OperatingSystem.IsBrowser() && Path.IsPathFullyQualified(path))
        {
            identity = await Task.Run(() => Identify(path, parentIdentity), cancellationToken).ConfigureAwait(false);
        }

        if ((parentIdentity is not null && IsSameOrAncestor(identity, parentIdentity)) || !entered.Add(identity))
        {
            return false;
        }

        identities[path] = identity;
        return true;
    }

    private bool IsSameOrAncestor(string folder, string descendant) =>
        descendant.StartsWith(folder, comparison) &&
        (descendant.Length == folder.Length ||
            Array.IndexOf(Separators, descendant[folder.Length]) >= 0 ||
            Array.IndexOf(Separators, folder[^1]) >= 0);

    private static string Identify(string path, string? parentIdentity)
    {
        var folder = new DirectoryInfo(path);
        string? target = folder.LinkTarget;
        if (target is null)
        {
            return parentIdentity is null
                ? Path.TrimEndingDirectorySeparator(folder.FullName)
                : Path.Join(parentIdentity, folder.Name);
        }

        int hops = 0;
        return Resolve(Path.Combine(parentIdentity ?? folder.Parent?.FullName ?? string.Empty, target), ref hops);
    }

    private static string Resolve(string path, ref int hops)
    {
        string full = Path.GetFullPath(path);
        string resolved = Path.GetPathRoot(full) ?? string.Empty;
        foreach (string name in full.Substring(resolved.Length).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Join(resolved, name);
            string? target = new DirectoryInfo(next).LinkTarget;
            if (target is null)
            {
                resolved = next;
                continue;
            }

            if (++hops > MaxLinkHops)
            {
                throw new IOException($"Too many levels of links in {path}.");
            }

            resolved = Resolve(Path.Combine(resolved, target), ref hops);
        }

        return Path.TrimEndingDirectorySeparator(resolved);
    }
}

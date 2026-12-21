using System;
using System.Collections.Generic;
using System.Linq;
using LightStudio.LightPlayer.Services;
using LightStudio.MediaLibraryCore.Database;
using LightStudio.MediaLibraryCore.Database.Entities;

namespace LightStudio.LightPlayer.Models;

public sealed class LibraryItemReference : MediaLibraryItemIdentifier
{
    public LibrarySourceId SourceId { get; init; } = LibrarySourceId.Local;

    public UnifiedArtistReference? UnifiedArtist { get; init; }

    public static LibraryItemReference Album(LibrarySourceId sourceId, MediaLibraryAlbum album) => new()
    {
        Type = ItemType.Album,
        SourceId = sourceId,
        ArtistName = album.ArtistForQuery,
        AlbumName = album.Title,
        AlbumGroupingKey = album.AlbumGroupingKey,
    };

    /// <summary>
    /// Whether the album's artist has a page of its own. Without an album artist, an album whose
    /// tracks have several artists is credited to a name no track carries.
    /// </summary>
    public static bool HasArtistPage(MediaLibraryAlbum album, IEnumerable<DbMediaFile> tracks) =>
        !string.IsNullOrWhiteSpace(album.Artist) &&
        (!string.IsNullOrWhiteSpace(album.ArtistForQuery) ||
         tracks.Any(track => string.Equals(track.Artist, album.Artist, StringComparison.OrdinalIgnoreCase)));

    public static LibraryItemReference Artist(UnifiedArtistReference artist) => new()
    {
        Type = ItemType.Artist,
        SourceId = artist.SourceIds.FirstOrDefault(LibrarySourceId.Local),
        ArtistName = artist.DisplayName,
        UnifiedArtist = artist,
    };

    public static LibraryItemReference Local(MediaLibraryItemIdentifier identifier) => new()
    {
        Type = identifier.Type,
        MediaFileEntityId = identifier.MediaFileEntityId,
        ArtistName = identifier.ArtistName,
        AlbumName = identifier.AlbumName,
        AlbumGroupingKey = identifier.AlbumGroupingKey,
    };

    public static LibraryItemReference Normalize(MediaLibraryItemIdentifier identifier) =>
        identifier as LibraryItemReference ?? Local(identifier);
}
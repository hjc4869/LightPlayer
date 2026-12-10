using System;
using System.Globalization;
using System.Net;
using System.Threading.Tasks;
using LightStudio.MediaLibraryCore.Database;

namespace LightStudio.RemoteApi;

/// <summary>Query parameters of the remote API routes, and the page requests built from them.</summary>
internal static class RemoteApiQuery
{
    public static string RequiredQuery(HttpListenerContext context, string name) =>
        context.Request.QueryString[name] is { Length: > 0 } value
            ? value
            : throw new RemoteApiException(HttpStatusCode.BadRequest, "missing_query", $"Query parameter '{name}' is required.");

    public static MediaFilePageRequest ParseMediaFilePageRequest(HttpListenerContext context)
    {
        var sortText = context.Request.QueryString["sort"];
        if (!TryParseName(sortText, out MediaFileSortField sort))
        {
            if (!string.IsNullOrEmpty(sortText))
            {
                throw new RemoteApiException(
                    HttpStatusCode.BadRequest,
                    "invalid_sort",
                    $"Unsupported track sort field '{sortText}'.");
            }

            sort = MediaFileSortField.Title;
        }

        var direction = context.Request.QueryString["direction"];
        var ascending = direction?.ToLowerInvariant() switch
        {
            null or "" or "asc" => true,
            "desc" => false,
            _ => throw new RemoteApiException(
                HttpStatusCode.BadRequest,
                "invalid_direction",
                "Track sort direction must be 'asc' or 'desc'."),
        };

        var limitText = context.Request.QueryString["limit"];
        var pageSize = MediaFilePageRequest.DefaultPageSize;
        if (!string.IsNullOrEmpty(limitText) &&
            !int.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize))
        {
            throw new RemoteApiException(
                HttpStatusCode.BadRequest,
                "invalid_limit",
                "Track page limit must be an integer.");
        }

        var request = new MediaFilePageRequest(
            sort,
            ascending,
            pageSize,
            context.Request.QueryString["cursor"],
            context.Request.QueryString["folder"]);
        try
        {
            request.Validate();
        }
        catch (ArgumentException exception)
        {
            throw new RemoteApiException(
                HttpStatusCode.BadRequest,
                "invalid_page",
                exception.Message);
        }

        return request;
    }

    public static PageRequest ParsePageRequest(HttpListenerContext context)
    {
        var request = new PageRequest(
            ParsePageSize(context),
            context.Request.QueryString["cursor"]);
        ValidatePageRequest(request.Validate);
        return request;
    }

    public static VideoPickOrder ParseVideoPickOrder(HttpListenerContext context)
    {
        var orderText = context.Request.QueryString["order"];
        if (string.IsNullOrEmpty(orderText))
        {
            return VideoPickOrder.RecentlyAdded;
        }

        return TryParseName(orderText, out VideoPickOrder order)
            ? order
            : throw new RemoteApiException(
                HttpStatusCode.BadRequest,
                "invalid_order",
                $"Unsupported video pick order '{orderText}'.");
    }

    /// <summary>Accepts an enum member by name only, not a number or a combination of members.</summary>
    private static bool TryParseName<TEnum>(string? text, out TEnum value)
        where TEnum : struct, Enum =>
        Enum.TryParse(text, ignoreCase: true, out value) &&
        string.Equals(Enum.GetName(value), text, StringComparison.OrdinalIgnoreCase);

    public static AlbumPageRequest ParseAlbumPageRequest(HttpListenerContext context)
    {
        var sortText = context.Request.QueryString["sort"];
        if (!TryParseName(sortText, out AlbumSortField sort))
        {
            if (!string.IsNullOrEmpty(sortText))
            {
                throw new RemoteApiException(
                    HttpStatusCode.BadRequest,
                    "invalid_sort",
                    $"Unsupported album sort field '{sortText}'.");
            }
            sort = AlbumSortField.Title;
        }

        var request = new AlbumPageRequest(
            sort,
            ParseDirection(context, "album"),
            ParsePageSize(context),
            context.Request.QueryString["cursor"]);
        ValidatePageRequest(request.Validate);
        return request;
    }

    public static ArtistPageRequest ParseArtistPageRequest(HttpListenerContext context)
    {
        var request = new ArtistPageRequest(
            ParseDirection(context, "artist"),
            ParsePageSize(context),
            context.Request.QueryString["cursor"]);
        ValidatePageRequest(request.Validate);
        return request;
    }

    public static int ParsePageSize(HttpListenerContext context)
    {
        var text = context.Request.QueryString["limit"];
        if (string.IsNullOrEmpty(text))
        {
            return MediaFilePageRequest.DefaultPageSize;
        }
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }
        throw new RemoteApiException(
            HttpStatusCode.BadRequest,
            "invalid_limit",
            "Page limit must be an integer.");
    }

    private static bool ParseDirection(HttpListenerContext context, string itemType) =>
        context.Request.QueryString["direction"]?.ToLowerInvariant() switch
        {
            null or "" or "asc" => true,
            "desc" => false,
            _ => throw new RemoteApiException(
                HttpStatusCode.BadRequest,
                "invalid_direction",
                $"{itemType} sort direction must be 'asc' or 'desc'."),
        };

    private static void ValidatePageRequest(Action validate)
    {
        try
        {
            validate();
        }
        catch (ArgumentException exception)
        {
            throw new RemoteApiException(HttpStatusCode.BadRequest, "invalid_page", exception.Message);
        }
    }

    public static async Task<T> ExecutePageQueryAsync<T>(Func<Task<T>> query)
    {
        try
        {
            return await query().ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            throw new RemoteApiException(HttpStatusCode.BadRequest, "invalid_page", exception.Message);
        }
    }
}

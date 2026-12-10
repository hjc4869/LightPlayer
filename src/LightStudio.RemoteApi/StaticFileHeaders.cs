using System;
using System.Globalization;

namespace LightStudio.RemoteApi;

/// <summary>Request header rules shared by the hosts that serve the browser client's files.</summary>
public static class StaticFileHeaders
{
    /// <summary>
    /// Whether an <c>Accept-Encoding</c> value accepts <paramref name="coding"/>: named or covered by
    /// <c>*</c>, with a quality above zero.
    /// </summary>
    public static bool AcceptsEncoding(string? acceptEncoding, string coding)
    {
        double? named = null;
        double? wildcard = null;
        foreach (var entry in (acceptEncoding ?? string.Empty).Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parameters = entry.Split(';', StringSplitOptions.TrimEntries);
            var quality = 1.0;
            foreach (var parameter in parameters.AsSpan(1))
            {
                if (parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase))
                {
                    quality = double.TryParse(
                        parameter.AsSpan(2),
                        NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture,
                        out var parsed)
                        ? parsed
                        : 0;
                }
            }

            if (string.Equals(parameters[0], coding, StringComparison.OrdinalIgnoreCase))
            {
                named = quality;
            }
            else if (parameters[0] == "*")
            {
                wildcard = quality;
            }
        }

        return (named ?? wildcard ?? 0) > 0;
    }

    /// <summary>
    /// Whether an <c>If-None-Match</c> value is <c>*</c> or lists <paramref name="entityTag"/> under
    /// the weak comparison the header calls for.
    /// </summary>
    public static bool MatchesIfNoneMatch(string? ifNoneMatch, string entityTag)
    {
        var opaque = OpaqueTag(entityTag);
        foreach (var candidate in (ifNoneMatch ?? string.Empty).Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (candidate == "*" || OpaqueTag(candidate).Equals(opaque, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> OpaqueTag(string entityTag) =>
        entityTag.StartsWith("W/", StringComparison.Ordinal) ? entityTag.AsSpan(2) : entityTag;
}

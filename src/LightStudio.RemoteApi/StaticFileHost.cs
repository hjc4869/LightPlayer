using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace LightStudio.RemoteApi;

/// <summary>Serves the published browser client from a folder for the hosts that bundle it.</summary>
public static class StaticFileHost
{
    /// <summary>
    /// Answers a GET or HEAD for a file under <paramref name="root"/>. A request it cannot answer is
    /// thrown as the exception <paramref name="reject"/> creates from a status, code, and detail.
    /// </summary>
    public static async Task WriteAsync(
        HttpListenerContext context,
        string? root,
        string requestPath,
        string unavailableDetail,
        Func<HttpStatusCode, string, string, Exception> reject,
        CancellationToken cancellationToken)
    {
        if (requestPath == "/versions")
        {
            context.Response.Headers["Cache-Control"] = "no-store";
        }

        if (context.Request.HttpMethod is not ("GET" or "HEAD"))
        {
            throw reject(HttpStatusCode.MethodNotAllowed, "method_not_allowed", "Static files support GET and HEAD only.");
        }

        if (root is null || !Directory.Exists(root))
        {
            throw reject(HttpStatusCode.NotFound, "web_client_unavailable", unavailableDetail);
        }

        var decodedPath = Uri.UnescapeDataString(requestPath);
        var relativePath = decodedPath is "/" or "/diag" ? "index.html" : decodedPath.TrimStart('/');
        var fullPath = Path.GetFullPath(Path.Combine(
            root,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, PathComparison()) || !File.Exists(fullPath))
        {
            throw reject(HttpStatusCode.NotFound, "not_found", "Static file not found.");
        }

        var contentPath = fullPath;
        string? contentEncoding = null;
        var acceptedEncodings = context.Request.Headers["Accept-Encoding"];
        var hasBrotli = File.Exists(fullPath + ".br");
        var hasGzip = File.Exists(fullPath + ".gz");
        if (hasBrotli && StaticFileHeaders.AcceptsEncoding(acceptedEncodings, "br"))
        {
            contentPath = fullPath + ".br";
            contentEncoding = "br";
        }
        else if (hasGzip && StaticFileHeaders.AcceptsEncoding(acceptedEncodings, "gzip"))
        {
            contentPath = fullPath + ".gz";
            contentEncoding = "gzip";
        }

        var file = new FileInfo(contentPath);
        var etag = $"\"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}\"";
        context.Response.ContentType = ContentType(fullPath);
        context.Response.ContentLength64 = file.Length;
        context.Response.Headers["ETag"] = etag;
        context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
        context.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        context.Response.Headers["Service-Worker-Allowed"] = "/";
        context.Response.Headers["Cache-Control"] = CacheControl(fullPath);
        if (contentEncoding is not null)
        {
            context.Response.Headers["Content-Encoding"] = contentEncoding;
        }

        if (hasBrotli || hasGzip)
        {
            HttpListenerHosting.AppendVary(context.Response, "Accept-Encoding");
        }

        if (relativePath != "versions" && StaticFileHeaders.MatchesIfNoneMatch(context.Request.Headers["If-None-Match"], etag))
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotModified;
            context.Response.ContentLength64 = 0;
            return;
        }

        if (context.Request.HttpMethod == "HEAD")
        {
            return;
        }

        await using var stream = File.OpenRead(contentPath);
        await stream.CopyToAsync(context.Response.OutputStream, cancellationToken).ConfigureAwait(false);
    }

    private static StringComparison PathComparison() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static string CacheControl(string path) =>
        Path.GetFileName(path) == "versions" ? "no-store" :
        path.Contains($"{Path.DirectorySeparatorChar}_framework{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && HasContentFingerprint(path)
            ? "public, max-age=31536000, immutable"
            : "no-cache";

    private static bool HasContentFingerprint(string path)
    {
        var fileName = Path.GetFileName(path).AsSpan();
        var extensionSeparator = fileName.LastIndexOf('.');
        if (extensionSeparator < 0)
        {
            return false;
        }

        var name = fileName[..extensionSeparator];
        var fingerprintSeparator = name.LastIndexOf('.');
        var fingerprint = name[(fingerprintSeparator + 1)..];
        if (fingerprintSeparator < 0 || fingerprint.Length != 10)
        {
            return false;
        }

        foreach (var character in fingerprint)
        {
            if (character is not (>= 'a' and <= 'z') and not (>= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        "" when Path.GetFileName(path) == "versions" => "application/json; charset=utf-8",
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" or ".map" => "application/json; charset=utf-8",
        ".webmanifest" => "application/manifest+json; charset=utf-8",
        ".wasm" => "application/wasm",
        ".dat" or ".pdb" => "application/octet-stream",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };
}

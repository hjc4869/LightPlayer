using System;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Remote;
using LightStudio.LightPlayer.Services;
using static LightStudio.RemoteApi.HttpListenerHosting;
using static LightStudio.RemoteApi.RemoteApiJson;

namespace LightStudio.RemoteApi;

/// <summary>
/// Who may use the remote API: which origins a browser may read it from, which requests carry a
/// valid session token, and the routes that sign a client in, refresh its token or pair it.
/// </summary>
internal sealed class RemoteApiAccess
{
    /// <summary>Response headers a cross-origin client is allowed to read; media needs the range ones.</summary>
    private const string ExposedResponseHeaders = "Content-Length, Content-Range, Accept-Ranges, ETag";
    private const string AllowedRequestMethods = "GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS";
    private const string AllowedRequestHeaders = "Authorization, Content-Type, Range, If-None-Match";
    private const string PreflightCacheSeconds = "600";
    private const string PrivateNetworkRequestHeader = "Access-Control-Request-Private-Network";

    private readonly RemoteApiCredentials? credentials;
    private readonly RemoteApiTokens? tokens;
    private readonly CorsOriginPolicy allowedOrigins;
    private readonly RemoteApiPairingTokens pairingTokens = new();

    public RemoteApiAccess(RemoteApiHostOptions options)
    {
        credentials = options.Credentials is { IsUsable: true } value ? value : null;
        tokens = credentials is null
            ? null
            : new RemoteApiTokens(options.TokenSecret ?? RandomNumberGenerator.GetBytes(32), credentials);
        allowedOrigins = CorsOriginPolicy.Create(options.AllowedOrigins);
    }

    public bool RequiresAuthentication => credentials is not null;

    public string DescribeAllowedOrigins() => allowedOrigins.Describe();

    public bool AllowsOrigin(string? origin) => allowedOrigins.Allows(origin);

    public (string Token, long ExpiresAtUnixSeconds) IssuePairingToken() => pairingTokens.Issue();

    /// <summary>
    /// Names this response as readable to a listed origin. An unlisted one is answered as usual and
    /// the browser, seeing no permission, keeps the answer from the page that asked for it.
    /// </summary>
    public void ApplyCorsHeaders(HttpListenerContext context)
    {
        var origin = context.Request.Headers["Origin"];
        if (string.IsNullOrEmpty(origin))
        {
            return;
        }

        AppendVary(context.Response, "Origin");
        if (!allowedOrigins.Allows(origin))
        {
            return;
        }

        context.Response.Headers["Access-Control-Allow-Origin"] = origin;
        context.Response.Headers["Access-Control-Expose-Headers"] = ExposedResponseHeaders;
    }

    /// <summary>
    /// Answers the preflight a browser sends before any request carrying a token or a byte range.
    /// An unlisted origin is answered too, but without permission, which is what tells the browser
    /// not to send the real request at all.
    /// </summary>
    public bool TryAnswerPreflight(HttpListenerContext context)
    {
        if (context.Request.HttpMethod != "OPTIONS" ||
            string.IsNullOrEmpty(context.Request.Headers["Access-Control-Request-Method"]))
        {
            return false;
        }

        if (allowedOrigins.Allows(context.Request.Headers["Origin"]))
        {
            context.Response.Headers["Access-Control-Allow-Methods"] = AllowedRequestMethods;
            context.Response.Headers["Access-Control-Allow-Headers"] =
                context.Request.Headers["Access-Control-Request-Headers"] is { Length: > 0 } requested
                    ? requested
                    : AllowedRequestHeaders;
            context.Response.Headers["Access-Control-Max-Age"] = PreflightCacheSeconds;
            if (string.Equals(
                context.Request.Headers[PrivateNetworkRequestHeader],
                "true",
                StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
            }
        }

        // The answer echoes the requested headers and depends on the other preflight headers too.
        AppendVary(context.Response, "Access-Control-Request-Method");
        AppendVary(context.Response, "Access-Control-Request-Headers");
        AppendVary(context.Response, PrivateNetworkRequestHeader);
        context.Response.StatusCode = (int)HttpStatusCode.NoContent;
        return true;
    }

    /// <summary>
    /// Rejects unauthenticated calls once credentials are configured. The capability probe and the
    /// login route stay open so a client can discover that it needs to sign in and then do so.
    /// </summary>
    public void Authorize(HttpListenerContext context, string path)
    {
        if (credentials is null ||
            path == "/api/v1/" + RemoteApiDefaults.ServerInfoPath ||
            path == "/api/v1/" + RemoteApiDefaults.LoginPath ||
            path == "/api/v1/" + RemoteApiDefaults.PairingPath)
        {
            return;
        }

        if (IsAuthorized(context.Request.Headers["Authorization"]))
        {
            return;
        }

        context.Response.Headers["WWW-Authenticate"] = "Bearer realm=\"LightPlayer\"";
        throw new RemoteApiException(
            HttpStatusCode.Unauthorized,
            "unauthorized",
            "A valid session token is required.");
    }

    private bool IsAuthorized(string? authorization)
    {
        if (tokens is null || string.IsNullOrWhiteSpace(authorization))
        {
            return false;
        }

        var separator = authorization.IndexOf(' ');
        return separator > 0 &&
            string.Equals(authorization[..separator], "Bearer", StringComparison.OrdinalIgnoreCase) &&
            tokens.Validate(authorization[(separator + 1)..].Trim());
    }

    public async Task<bool> TryHandleAuthRouteAsync(
        HttpListenerContext context,
        string path,
        CancellationToken cancellationToken)
    {
        if (path == "/api/v1/" + RemoteApiDefaults.PairingPath)
        {
            if (context.Request.HttpMethod != "POST")
            {
                throw new RemoteApiException(
                    HttpStatusCode.MethodNotAllowed,
                    "method_not_allowed",
                    "Exchange a pairing code with POST.");
            }

            var pairingRequest = await ReadJsonAsync<RemotePairingRequest>(context, cancellationToken).ConfigureAwait(false);
            if (!pairingTokens.TryExchange(
                pairingRequest.Token,
                () => tokens?.Issue() ?? new RemoteLoginResult(string.Empty, 0),
                out var result))
            {
                throw new RemoteApiException(
                    HttpStatusCode.Unauthorized,
                    "invalid_pairing_token",
                    "The pairing link is invalid or expired.");
            }

            context.Response.Headers["Cache-Control"] = "no-store";
            await WriteJsonAsync(context, result).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/v1/" + RemoteApiDefaults.RefreshPath)
        {
            if (context.Request.HttpMethod != "POST")
            {
                throw new RemoteApiException(
                    HttpStatusCode.MethodNotAllowed,
                    "method_not_allowed",
                    "Refresh a session token with POST.");
            }

            if (tokens is null)
            {
                throw new RemoteApiException(
                    HttpStatusCode.NotFound,
                    "authentication_disabled",
                    "This server does not require authentication.");
            }

            context.Response.Headers["Cache-Control"] = "no-store";
            await WriteJsonAsync(context, tokens.Issue()).ConfigureAwait(false);
            return true;
        }

        if (path != "/api/v1/" + RemoteApiDefaults.LoginPath)
        {
            return false;
        }

        if (context.Request.HttpMethod != "POST")
        {
            throw new RemoteApiException(HttpStatusCode.MethodNotAllowed, "method_not_allowed", "Sign in with POST.");
        }

        var loginRequest = await ReadJsonAsync<RemoteLoginRequest>(context, cancellationToken).ConfigureAwait(false);
        if (credentials is null)
        {
            throw new RemoteApiException(
                HttpStatusCode.NotFound,
                "authentication_disabled",
                "This server does not require authentication.");
        }

        if (!credentials.Verify(loginRequest.Username ?? string.Empty, loginRequest.Password ?? string.Empty))
        {
            throw new RemoteApiException(
                HttpStatusCode.Unauthorized,
                "invalid_credentials",
                "The user name or password is incorrect.");
        }

        context.Response.Headers["Cache-Control"] = "no-store";
        await WriteJsonAsync(context, tokens!.Issue()).ConfigureAwait(false);
        return true;
    }

    public bool AuthorizePacketSocket(string? token) =>
        tokens is null ||
        (!string.IsNullOrWhiteSpace(token) && tokens.Validate(token));
}

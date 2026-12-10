using System;
using System.Net;

namespace LightStudio.RemoteApi;

/// <summary>A rejected request, answered with its status and a problem body naming the code.</summary>
internal sealed class RemoteApiException(HttpStatusCode status, string code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    public string Code { get; } = code;
}

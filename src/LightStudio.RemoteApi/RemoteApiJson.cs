using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using LightStudio.LightPlayer.Remote;

namespace LightStudio.RemoteApi;

/// <summary>JSON request and response bodies of the remote API, through generated metadata only.</summary>
internal static class RemoteApiJson
{
    private const int MaximumRequestBodyBytes = 2 * 1024 * 1024;

    /// <summary>
    /// How long a request body may take to arrive. The listener's request stream ignores
    /// cancellation, so a client that stops sending is cut off instead of holding its request slot.
    /// </summary>
    private static readonly TimeSpan RequestBodyTimeout = TimeSpan.FromSeconds(30);

    public static async Task<T> ReadJsonAsync<T>(HttpListenerContext context, CancellationToken cancellationToken)
    {
        // A cross-site form or text/plain post skips the CORS preflight; requiring JSON makes the
        // browser ask first, so only listed origins can send a body at all.
        var mediaType = context.Request.ContentType?.Split(';', 2)[0].Trim();
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new RemoteApiException(
                HttpStatusCode.UnsupportedMediaType,
                "unsupported_media_type",
                "The request body must be application/json.");
        }

        EnsureRequestBodySize(context.Request);
        using var bodyTimeout = new CancellationTokenSource(RequestBodyTimeout);
        using var abortStalled = bodyTimeout.Token.Register(static state => AbortStalled((HttpListenerResponse)state!), context.Response);
        using var input = new LimitedReadStream(context.Request.InputStream, MaximumRequestBodyBytes);
        T? value;
        try
        {
            value = await JsonSerializer.DeserializeAsync(
                input,
                JsonTypeInfo<T>(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (bodyTimeout.IsCancellationRequested && exception is not RemoteApiException)
        {
            throw new HttpListenerException((int)SocketError.TimedOut, "The request body did not arrive in time.");
        }

        return value ?? throw new RemoteApiException(HttpStatusCode.BadRequest, "empty_body", "A JSON request body is required.");
    }

    /// <summary>The managed listener sends the response head when aborting, so it is made a timeout first.</summary>
    private static void AbortStalled(HttpListenerResponse response)
    {
        try
        {
            response.StatusCode = (int)HttpStatusCode.RequestTimeout;
            response.KeepAlive = false;
            response.ContentLength64 = 0;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        response.Abort();
    }

    private static void EnsureRequestBodySize(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaximumRequestBodyBytes)
        {
            throw new RemoteApiException(HttpStatusCode.RequestEntityTooLarge, "body_too_large", "The request body is too large.");
        }
    }

    public static async Task WriteJsonAsync<T>(HttpListenerContext context, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonTypeInfo<T>());
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.LongLength;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private static JsonTypeInfo<T> JsonTypeInfo<T>() =>
        (JsonTypeInfo<T>?)RemoteApiJsonContext.Default.GetTypeInfo(typeof(T))
        ?? throw new InvalidOperationException($"No generated JSON metadata exists for {typeof(T)}.");

    private sealed class LimitedReadStream(Stream inner, long maximumBytes) : Stream
    {
        private long bytesRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => bytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Record(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            Record(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Record(read);
            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            var read = await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Record(read);
            return read;
        }

        private void Record(int read)
        {
            bytesRead += read;
            if (bytesRead > maximumBytes)
            {
                throw new RemoteApiException(
                    HttpStatusCode.RequestEntityTooLarge,
                    "body_too_large",
                    "The request body is too large.");
            }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

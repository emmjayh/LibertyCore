using System.Buffers;
using System.Diagnostics;
using LibertyCore.ControlApi.Capture;
using LibertyCore.ControlApi.Configuration;
using Microsoft.Extensions.Options;

namespace LibertyCore.ControlApi.Middleware;

/// <summary>
/// Intercepts every incoming HTTP/HTTPS request early in the pipeline and logs decrypted metadata and body payloads.
/// </summary>
public sealed class HttpCaptureMiddleware(
    RequestDelegate next,
    ILogger<HttpCaptureMiddleware> logger,
    IOptions<ControlApiOptions> options,
    HttpCaptureWriter captureWriter)
{
    private readonly int _maxCaptureBodyBytes = options.Value.MaxCaptureBodyBytes > 0
        ? options.Value.MaxCaptureBodyBytes
        : 1_048_576;

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.WebSockets.IsWebSocketRequest)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        DateTimeOffset timestamp = DateTimeOffset.Now;

        context.Request.EnableBuffering();
        (CapturedRequestBody body, int byteCount) = await ReadRequestBodyAsync(context.Request, context.RequestAborted);
        context.Request.Body.Position = 0;

        var headers = new List<KeyValuePair<string, string>>(context.Request.Headers.Count);
        foreach (var header in context.Request.Headers)
        {
            headers.Add(new KeyValuePair<string, string>(header.Key, header.Value.ToString()));
        }

        string host = context.Request.Host.HasValue ? context.Request.Host.Value : "localhost";
        string pathAndQuery = $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
        if (string.IsNullOrEmpty(pathAndQuery))
        {
            pathAndQuery = "/";
        }

        string remoteEndPoint = context.Connection.RemoteIpAddress is not null
            ? $"{context.Connection.RemoteIpAddress}:{context.Connection.RemotePort}"
            : "unknown";

        try
        {
            await next(context);
        }
        finally
        {
            int statusCode = context.Response.StatusCode;
            long elapsedMs = stopwatch.ElapsedMilliseconds;

            captureWriter.Enqueue(new HttpCaptureEntry(
                timestamp,
                context.Request.Scheme,
                context.Request.Protocol,
                context.Request.Method,
                host,
                pathAndQuery,
                remoteEndPoint,
                headers,
                body,
                statusCode,
                elapsedMs));

            logger.LogInformation(
                "Captured {Method} {Scheme}://{Host}{PathAndQuery} ({BodyBytes} bytes) -> {StatusCode}",
                context.Request.Method,
                context.Request.Scheme,
                host,
                pathAndQuery,
                byteCount,
                statusCode);
        }
    }

    private async Task<(CapturedRequestBody Body, int ByteCount)> ReadRequestBodyAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        using var bufferStream = new MemoryStream();
        int remaining = _maxCaptureBodyBytes + 1;
        bool truncated = false;
        byte[] rent = ArrayPool<byte>.Shared.Rent(Math.Min(8192, remaining));

        try
        {
            while (remaining > 0)
            {
                int toRead = Math.Min(rent.Length, remaining);
                int read = await request.Body.ReadAsync(rent.AsMemory(0, toRead), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                int allowed = Math.Min(read, _maxCaptureBodyBytes - (int)bufferStream.Length);
                if (allowed > 0)
                {
                    bufferStream.Write(rent, 0, allowed);
                }

                if (bufferStream.Length >= _maxCaptureBodyBytes && read > allowed)
                {
                    truncated = true;
                    break;
                }

                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rent);
        }

        if (bufferStream.Length == 0)
        {
            return (new EmptyRequestBody(), 0);
        }

        byte[] capturedBytes = bufferStream.ToArray();
        return (new BufferedRequestBody(capturedBytes, truncated), capturedBytes.Length);
    }
}

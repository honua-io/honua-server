// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Honua.Infrastructure.Middleware;

// An HTTP/1.x client rejected on its Content-Length is usually still sending. Closing the
// connection with that body unread resets it, and the client reports a broken pipe instead of the
// 413. The response closes the connection, and a body within the drain bound is read and discarded
// so the client finishes sending and reads the answer. HTTP/2 and later reset only the stream, so
// those requests get the 413 alone.
internal static class OversizedPayloadRejection
{
    internal const long DrainLimitBytes = 32L * 1024 * 1024;

    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    public static async Task WriteAsync(HttpContext context, long ceiling)
    {
        var closesConnection = HttpProtocol.IsHttp11(context.Request.Protocol) || HttpProtocol.IsHttp10(context.Request.Protocol);
        if (closesConnection)
        {
            context.Response.Headers.Connection = "close";
        }

        var errorResponse = new StandardErrorResponse(
            StatusCodes.Status413PayloadTooLarge,
            "Request payload exceeds maximum allowed size",
            $"Maximum payload size is {ceiling:N0} bytes");
        await StandardErrorResponseFormatter.FormatError(context, errorResponse).ExecuteAsync(context).ConfigureAwait(false);
        if (closesConnection)
        {
            await context.Response.CompleteAsync().ConfigureAwait(false);
            await DrainAsync(context).ConfigureAwait(false);
        }
    }

    private static async Task DrainAsync(HttpContext context)
    {
        // A client that asked for 100-continue has not sent the body and reads the final status instead.
        if (context.Request.ContentLength is not { } contentLength
            || contentLength > DrainLimitBytes
            || context.Request.Headers.ContainsKey(HeaderNames.Expect)
            || context.Features.Get<IHttpMaxRequestBodySizeFeature>() is not { IsReadOnly: false } bodyLimit)
        {
            return;
        }

        bodyLimit.MaxRequestBodySize = contentLength;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(DrainTimeout);
        var buffer = new byte[81920];
        try
        {
            int read;
            do
            {
                read = await context.Request.Body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            }
            while (read > 0);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or BadHttpRequestException)
        {
            // The connection closes after the response either way.
        }
    }
}

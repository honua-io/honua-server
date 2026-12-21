// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin;

// A declared Content-Length is checked first; a chunked body is counted as it streams.
internal static class BoundedRequestBodyReader
{
    private const int ChunkBytes = 8192;

    // Null when the body is larger than maxBytes.
    public static async Task<byte[]?> ReadAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength > maxBytes)
        {
            return null;
        }

        using var memory = new MemoryStream();
        var chunk = new byte[ChunkBytes];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > maxBytes)
            {
                return null;
            }

            memory.Write(chunk, 0, read);
        }

        return memory.ToArray();
    }

    // UTF-8 unless a byte-order mark names another encoding; null when the body is larger than maxBytes.
    public static async Task<string?> ReadTextAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        if (await ReadAsync(request, maxBytes, cancellationToken).ConfigureAwait(false) is not { } body)
        {
            return null;
        }

        using var reader = new StreamReader(new MemoryStream(body), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    public static IResult PayloadTooLarge(HttpContext context, string payloadName, int maxBytes)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status413PayloadTooLarge,
            $"{payloadName} exceeds the {maxBytes}-byte limit.");
}

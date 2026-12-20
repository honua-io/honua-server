// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Server.Features.Admin;

internal static class BoundedRequestBodyReader
{
    private const int ChunkSize = 8192;

    internal static async Task<byte[]?> ReadBytesAsync(
        HttpRequest request,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            return null;
        }

        using var memory = new MemoryStream();
        var buffer = new byte[ChunkSize];
        while (true)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return memory.ToArray();
            }

            if (memory.Length + read > maxBytes)
            {
                return null;
            }

            memory.Write(buffer, 0, read);
        }
    }

    internal static async Task<string?> ReadUtf8StringAsync(
        HttpRequest request,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesAsync(request, maxBytes, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        using var memory = new MemoryStream(bytes);
        using var reader = new StreamReader(memory, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }
}

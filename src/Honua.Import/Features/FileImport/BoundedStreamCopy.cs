// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Import.FileImport;

internal readonly record struct BoundedStreamCopyRequest(Stream Source, Stream Destination, long Limit);

internal static class BoundedStreamCopy
{
    private const int BufferSize = 81920;

    internal static async Task<long?> CopyAsync(
        BoundedStreamCopyRequest request,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[BufferSize];
        long total = 0;
        int read;
        while ((read = await request.Source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (read > request.Limit - total)
            {
                return null;
            }

            total += read;
            await request.Destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return total;
    }
}
